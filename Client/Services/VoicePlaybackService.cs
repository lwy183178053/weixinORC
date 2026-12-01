using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Client.Services
{
    /// <summary>
    /// Lightweight single-active-track voice message player using native WinRT MediaPlayer.
    /// Plays WAV/SILK/MP3/AMR/OGG/FLAC/MP4 voice audio fetched from the backend and notifies UI bubbles on state changes.
    /// </summary>
    public sealed class VoicePlaybackService : IDisposable
    {
        public static VoicePlaybackService Shared { get; } = new();

        private readonly object _lock = new();
        private MediaPlayer? _player;
        private MediaSource? _currentSource;
        private InMemoryRandomAccessStream? _currentStream;
        private TypedEventHandler<MediaPlayer, object>? _endedHandler;
        private TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs>? _failedHandler;
        private DispatcherQueue? _uiDispatcher;
        private string? _currentUrl;
        private bool _isPlaying;
        private int _playGeneration;
        private int _activeSourceGeneration;

        public string? CurrentUrl => _currentUrl;
        public bool IsPlaying => _isPlaying;

        public event Action<string?, bool>? PlaybackStateChanged;

        private VoicePlaybackService() { }

        internal static byte[]? PreparePlayableAudioBytes(byte[]? rawBytes, out string contentType)
        {
            contentType = "audio/mpeg";
            if (rawBytes is null || rawBytes.Length < 12)
            {
                return null;
            }

            if (IsSilkVoicePayload(rawBytes))
            {
                byte[]? decodedWav = WeChat4Db.WeChat4MediaDecoder.DecodeSilkToWav(rawBytes);
                if (decodedWav is null || decodedWav.Length < 44)
                {
                    return null;
                }
                contentType = "audio/wav";
                return decodedWav;
            }

            byte[] audioBytes = WeChat4Db.WeChat4MediaDecoder.RepairMalformedKonataWav(rawBytes);
            contentType = DetectAudioContentType(audioBytes);
            return audioBytes;
        }

        private static bool IsSilkVoicePayload(ReadOnlySpan<byte> data)
        {
            if (data.Length >= 10 && data[0] == 0x02 && data.Slice(1, 9).SequenceEqual("#!SILK_V3"u8))
            {
                return true;
            }
            if (data.Length >= 9 && data[..9].SequenceEqual("#!SILK_V3"u8))
            {
                return true;
            }
            return false;
        }

        private static string DetectAudioContentType(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
                return "audio/wav";
            if (bytes.Length >= 5 && bytes[..5].SequenceEqual("#!AMR"u8))
                return "audio/amr";
            if (bytes.Length >= 4 && bytes[..4].SequenceEqual("OggS"u8))
                return "audio/ogg";
            if (bytes.Length >= 4 && bytes[..4].SequenceEqual("fLaC"u8))
                return "audio/flac";
            if (bytes.Length >= 8 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8))
                return "audio/mp4";
            if (bytes.Length >= 3 && bytes[..3].SequenceEqual("ID3"u8))
                return "audio/mpeg";
            if (bytes.Length >= 2 && bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0)
                return "audio/mpeg";
            return "audio/mpeg";
        }

        public async Task<(bool Ok, string Error)> TogglePlayAsync(string audioUrl)
        {
            if (string.IsNullOrWhiteSpace(audioUrl))
            {
                return (false, "暂无可播放的语音文件。");
            }

            var currentDispatcher = DispatcherQueue.GetForCurrentThread();
            if (currentDispatcher is not null)
            {
                _uiDispatcher = currentDispatcher;
            }

            if (_isPlaying && string.Equals(_currentUrl, audioUrl, StringComparison.Ordinal))
            {
                Stop();
                return (true, string.Empty);
            }

            int myGen = Interlocked.Increment(ref _playGeneration);
            StopInternal(incrementGeneration: false);

            byte[]? rawBytes = await AppServices.Backend.DownloadChatAudioBytesAsync(audioUrl);
            if (Volatile.Read(ref _playGeneration) != myGen)
            {
                return (true, string.Empty);
            }

            byte[]? bytes = PreparePlayableAudioBytes(rawBytes, out string contentType);
            if (bytes is null)
            {
                return (false, "语音文件加载失败、格式不支持或暂未同步。");
            }

            InMemoryRandomAccessStream? stream = null;
            MediaSource? source = null;
            try
            {
                stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);

                if (Volatile.Read(ref _playGeneration) != myGen)
                {
                    stream.Dispose();
                    return (true, string.Empty);
                }

                source = MediaSource.CreateFromStream(stream, contentType);

                lock (_lock)
                {
                    if (Volatile.Read(ref _playGeneration) != myGen)
                    {
                        source.Dispose();
                        stream.Dispose();
                        return (true, string.Empty);
                    }

                    DetachPlayerHandlersLocked();
                    if (_player is not null)
                    {
                        try { _player.Source = null; } catch { }
                    }
                    if (_currentSource is not null)
                    {
                        try { _currentSource.Dispose(); } catch { }
                    }
                    if (_currentStream is not null)
                    {
                        try { _currentStream.Dispose(); } catch { }
                    }

                    _currentSource = source;
                    source = null;
                    _currentStream = stream;
                    stream = null;
                    _currentUrl = audioUrl;
                    _isPlaying = true;
                    _activeSourceGeneration = myGen;

                    _player ??= new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Media };
                    _endedHandler = (_, _) => StopForGeneration(myGen);
                    _failedHandler = (_, args) =>
                    {
                        AppServices.Logs.Warn("AUDIO", $"语音播放失败：{args.Error} ({args.ErrorMessage})");
                        StopForGeneration(myGen);
                    };
                    _player.MediaEnded += _endedHandler;
                    _player.MediaFailed += _failedHandler;
                    _player.Source = _currentSource;
                    _player.Play();
                }

                RaisePlaybackStateChanged(audioUrl, true);
                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                try { source?.Dispose(); } catch { }
                try { stream?.Dispose(); } catch { }
                if (Volatile.Read(ref _playGeneration) == myGen)
                {
                    Stop();
                }
                return (false, $"语音播放失败：{ex.Message}");
            }
        }

        private void StopForGeneration(int expectedGeneration)
        {
            StopInternal(incrementGeneration: true, expectedGeneration: expectedGeneration);
        }

        private void DetachPlayerHandlersLocked()
        {
            if (_player is null) return;
            if (_endedHandler is not null)
            {
                try { _player.MediaEnded -= _endedHandler; } catch { }
                _endedHandler = null;
            }
            if (_failedHandler is not null)
            {
                try { _player.MediaFailed -= _failedHandler; } catch { }
                _failedHandler = null;
            }
        }

        private void RaisePlaybackStateChanged(string? url, bool isPlaying)
        {
            var handler = PlaybackStateChanged;
            if (handler is null) return;
            var dispatcher = _uiDispatcher;
            if (dispatcher is not null && !dispatcher.HasThreadAccess)
            {
                if (!dispatcher.TryEnqueue(() => handler(url, isPlaying)))
                {
                    handler(url, isPlaying);
                }
                return;
            }
            handler(url, isPlaying);
        }

        public void Stop() => StopInternal(incrementGeneration: true);

        private void StopInternal(bool incrementGeneration, int? expectedGeneration = null)
        {
            string? prevUrl;
            lock (_lock)
            {
                if (expectedGeneration.HasValue &&
                    (!_isPlaying || _activeSourceGeneration != expectedGeneration.Value))
                {
                    return;
                }

                if (incrementGeneration)
                {
                    Interlocked.Increment(ref _playGeneration);
                }

                prevUrl = _currentUrl;
                _currentUrl = null;
                _isPlaying = false;
                _activeSourceGeneration = 0;

                DetachPlayerHandlersLocked();
                if (_player is not null)
                {
                    try
                    {
                        _player.Pause();
                        _player.Source = null;
                    }
                    catch { }
                }
                if (_currentSource is not null)
                {
                    try { _currentSource.Dispose(); } catch { }
                    _currentSource = null;
                }
                if (_currentStream is not null)
                {
                    try { _currentStream.Dispose(); } catch { }
                    _currentStream = null;
                }
            }

            if (prevUrl is not null)
            {
                RaisePlaybackStateChanged(null, false);
            }
        }

        public void Dispose()
        {
            Stop();
            lock (_lock)
            {
                DetachPlayerHandlersLocked();
                try { _player?.Dispose(); } catch { }
                _player = null;
            }
        }
    }
}
