using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Client.Services.WeChat4Db;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace Client.Services
{
    public sealed class VoiceTranscriptionResult
    {
        public bool Success { get; init; }
        public bool IsCancelled { get; init; }
        public string Text { get; init; } = string.Empty;
        public string EngineLabel { get; init; } = string.Empty;
        public string ErrorMessage { get; init; } = string.Empty;
    }

    /// <summary>
    /// Local offline voice-to-text transcription service:
    /// 1) Decodes Tencent/standard SILK v3 blobs via WeChat4MediaDecoder, repairs legacy Konata WAVs,
    ///    transcodes MP3/M4A/AMR/OGG/AAC/WMA via WinRT MediaTranscoder when needed, and canonicalizes
    ///    RIFF/WAVE chunks into a strict 44-byte 8/16-bit PCM WAV.
    /// 2) Runs Windows built-in offline SpeechRecognitionEngine via an isolated PowerShell process
    ///    using SetInputToWaveStream with EOF-safe looping, process-tree cleanup, and CLIXML sanitization.
    /// </summary>
    public static partial class VoiceTranscriptionService
    {
        private static readonly byte[] SilkHeader = "#!SILK_V3"u8.ToArray();
        private static readonly byte[] TencentSilkHeader = [0x02, (byte)'#', (byte)'!', (byte)'S', (byte)'I', (byte)'L', (byte)'K', (byte)'_', (byte)'V', (byte)'3'];
        private static readonly string[] StdinLineSeparators = ["\r\n", "\n", "\r"];

        [GeneratedRegex(@"^((?:🎤\s*)?\[语音(?:\s*\d+(?:""|秒)?)?\])(.*)$", RegexOptions.Singleline | RegexOptions.Compiled)]
        private static partial Regex VoiceHeaderRegex();

        public static string GetTempSttDirectory() =>
            Path.Combine(Path.GetTempPath(), "weixinORC_stt");

        public static string MergeTranscriptIntoContent(string existingContent, string transcript)
        {
            string cleanTranscript = (transcript ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            string raw = (existingContent ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            var m = VoiceHeaderRegex().Match(raw);
            string header = m.Success ? m.Groups[1].Value.Trim() : "🎤 [语音]";
            if (string.IsNullOrEmpty(cleanTranscript)) return header;
            return $"{header}\n{cleanTranscript}";
        }

        public static bool HasSavedTranscript(string? content) =>
            !string.IsNullOrWhiteSpace(TryExtractTranscript(content));

        public static string TryExtractTranscript(string? content)
        {
            if (string.IsNullOrWhiteSpace(content)) return string.Empty;
            var m = VoiceHeaderRegex().Match(content.Trim());
            return m.Success ? m.Groups[2].Value.Trim() : string.Empty;
        }

        public static async Task<VoiceTranscriptionResult> TranscribeAsync(string audioUrl, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(audioUrl))
            {
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    ErrorMessage = "该条语音音频尚未落盘，请稍候自动同步完成后再试。"
                };
            }

            if (ct.IsCancellationRequested)
            {
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    IsCancelled = true,
                    ErrorMessage = "已取消语音转文字。"
                };
            }

            try
            {
                byte[]? audioBytes = await AppServices.Backend.DownloadChatAudioBytesAsync(audioUrl, ct);
                if ((audioBytes is null || audioBytes.Length == 0) && TryResolveLocalAudioFilePath(audioUrl, out string localFilePath))
                {
                    audioBytes = await File.ReadAllBytesAsync(localFilePath, ct);
                }

                if (audioBytes is null || audioBytes.Length == 0)
                {
                    return new VoiceTranscriptionResult
                    {
                        Success = false,
                        ErrorMessage = "未能读取本地语音文件。"
                    };
                }

                return await TranscribeAudioBytesAsync(audioBytes, ct);
            }
            catch (OperationCanceledException)
            {
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    IsCancelled = true,
                    ErrorMessage = "已取消语音转文字。"
                };
            }
            catch (Exception ex)
            {
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    ErrorMessage = $"语音转文字异常：{ex.Message}"
                };
            }
        }

        internal static bool TryResolveLocalAudioFilePath(string? audioUrl, out string filePath)
        {
            filePath = string.Empty;
            if (string.IsNullOrWhiteSpace(audioUrl)) return false;

            string candidate = audioUrl.Trim();
            if (candidate.StartsWith(@"\\", StringComparison.Ordinal) ||
                candidate.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri))
            {
                if (!uri.IsFile || uri.IsUnc)
                {
                    return false;
                }

                candidate = uri.LocalPath;
                if (candidate.StartsWith(@"\\", StringComparison.Ordinal) ||
                    candidate.StartsWith("//", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (!Path.IsPathRooted(candidate) || candidate.StartsWith("/local-media/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!File.Exists(candidate)) return false;
            filePath = candidate;
            return true;
        }

        public static async Task<VoiceTranscriptionResult> TranscribeAudioBytesAsync(byte[] audioBytes, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested)
            {
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    IsCancelled = true,
                    ErrorMessage = "已取消语音转文字。"
                };
            }

            if (audioBytes is null || audioBytes.Length < 12)
            {
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    ErrorMessage = "未能读取本地语音文件。"
                };
            }

            try
            {
                byte[] canonicalWav;
                ReadOnlySpan<byte> span = audioBytes;

                if (span.StartsWith(TencentSilkHeader) || span.StartsWith(SilkHeader))
                {
                    byte[]? decoded = await Task.Run(() => WeChat4MediaDecoder.DecodeSilkToWav(audioBytes), ct);
                    if (decoded is null || decoded.Length < 44)
                    {
                        return new VoiceTranscriptionResult
                        {
                            Success = false,
                            ErrorMessage = "语音转文字失败：SILK 语音解码失败，请确认语音文件完整。"
                        };
                    }

                    if (!TryCanonicalizePcmWav(decoded, out canonicalWav, out string silkWavErr))
                    {
                        return new VoiceTranscriptionResult
                        {
                            Success = false,
                            ErrorMessage = $"语音转文字失败：{silkWavErr}"
                        };
                    }
                }
                else if (IsRiffWave(span))
                {
                    byte[] repaired = WeChat4MediaDecoder.RepairMalformedKonataWav(audioBytes);
                    if (!TryCanonicalizePcmWav(repaired, out canonicalWav, out string wavErr))
                    {
                        return new VoiceTranscriptionResult
                        {
                            Success = false,
                            ErrorMessage = $"语音转文字失败：{wavErr}"
                        };
                    }
                }
                else
                {
                    var (transcodeOk, transcodedWav, transcodeErr) = await TryTranscodeToCanonicalWavAsync(audioBytes, ct);
                    if (ct.IsCancellationRequested)
                    {
                        return new VoiceTranscriptionResult
                        {
                            Success = false,
                            IsCancelled = true,
                            ErrorMessage = "已取消语音转文字。"
                        };
                    }

                    if (!transcodeOk || transcodedWav.Length < 44)
                    {
                        string errDetail = !string.IsNullOrWhiteSpace(transcodeErr)
                            ? transcodeErr
                            : "当前语音格式暂不支持本机离线识别（仅支持 PCM WAV、SILK v3 或系统可解码的 MP3/M4A/AMR 音频）。";
                        return new VoiceTranscriptionResult
                        {
                            Success = false,
                            ErrorMessage = $"语音转文字失败：{errDetail}"
                        };
                    }

                    canonicalWav = transcodedWav;
                }

                var (localOk, localText, isCancelled, localErr) = await TryWindowsOfflineSpeechAsync(canonicalWav, ct);
                if (isCancelled || ct.IsCancellationRequested)
                {
                    return new VoiceTranscriptionResult
                    {
                        Success = false,
                        IsCancelled = true,
                        ErrorMessage = "已取消语音转文字。"
                    };
                }

                if (localOk && !string.IsNullOrWhiteSpace(localText))
                {
                    return new VoiceTranscriptionResult
                    {
                        Success = true,
                        Text = localText.Trim(),
                        EngineLabel = "本机离线识别"
                    };
                }

                string detail = !string.IsNullOrWhiteSpace(localErr) ? localErr : "未识别出清晰语音";
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    ErrorMessage = $"语音转文字失败：{detail}"
                };
            }
            catch (OperationCanceledException)
            {
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    IsCancelled = true,
                    ErrorMessage = "已取消语音转文字。"
                };
            }
            catch (Exception ex)
            {
                return new VoiceTranscriptionResult
                {
                    Success = false,
                    ErrorMessage = $"语音转文字异常：{ex.Message}"
                };
            }
        }

        public static bool TryCanonicalizePcmWav(ReadOnlySpan<byte> wavBytes, out byte[] canonicalWav, out string error)
        {
            canonicalWav = [];
            error = string.Empty;

            if (wavBytes.Length < 44)
            {
                error = "语音文件无效或过短";
                return false;
            }

            if (!IsRiffWave(wavBytes))
            {
                error = "仅支持 WAV 音频格式";
                return false;
            }

            bool hasFmt = false;
            bool hasData = false;
            ushort audioFormat = 0;
            ushort channels = 0;
            uint sampleRate = 0;
            ushort bitsPerSample = 0;
            int dataStart = 0;
            uint dataSize = 0;

            int offset = 12;
            while (offset + 8 <= wavBytes.Length)
            {
                ReadOnlySpan<byte> idSpan = wavBytes.Slice(offset, 4);
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(offset + 4, 4));
                ulong payloadStart = (ulong)offset + 8UL;
                if (payloadStart + chunkSize > (ulong)wavBytes.Length)
                {
                    if (idSpan.SequenceEqual("fmt "u8))
                    {
                        error = "WAV 音频格式头（fmt）损坏或截断";
                        return false;
                    }
                    if (idSpan.SequenceEqual("data"u8))
                    {
                        error = "WAV 音频数据块损坏或截断";
                        return false;
                    }
                    error = $"WAV 子块（{FormatFourCc(idSpan)}）损坏或超出文件边界";
                    return false;
                }

                if (idSpan.SequenceEqual("fmt "u8))
                {
                    if (chunkSize < 16)
                    {
                        error = $"WAV 音频格式头（fmt）长度无效（{chunkSize} < 16）";
                        return false;
                    }
                    if (!hasFmt)
                    {
                        int p = (int)payloadStart;
                        audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(p, 2));
                        channels = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(p + 2, 2));
                        sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(p + 4, 4));
                        bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(p + 14, 2));
                        hasFmt = true;
                    }
                }
                else if (idSpan.SequenceEqual("data"u8))
                {
                    if (!hasData)
                    {
                        dataStart = (int)payloadStart;
                        dataSize = chunkSize;
                        hasData = true;
                    }
                }

                ulong aligned = ((ulong)chunkSize + 1UL) & ~1UL;
                ulong nextOffset = payloadStart + aligned;
                if (nextOffset > (ulong)wavBytes.Length)
                {
                    break;
                }
                offset = (int)nextOffset;
            }

            if (!hasFmt)
            {
                error = "WAV 文件缺少有效的 fmt 格式头";
                return false;
            }
            if (audioFormat != 1)
            {
                error = $"本机离线识别仅支持 PCM 格式 WAV（当前音频格式码 {audioFormat}）";
                return false;
            }
            if (channels is < 1 or > 2)
            {
                error = $"WAV 声道数不支持（{channels}），仅支持单声道或双声道";
                return false;
            }
            if (sampleRate == 0)
            {
                error = "WAV 采样率无效（0 Hz）";
                return false;
            }
            if (bitsPerSample is not (8 or 16))
            {
                error = $"本机离线识别仅支持 8/16-bit PCM WAV（当前 {bitsPerSample}-bit）";
                return false;
            }
            if (!hasData || dataSize == 0)
            {
                error = "音频数据为空，未包含可识别人声";
                return false;
            }

            ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
            if (dataSize < blockAlign)
            {
                error = "WAV 音频数据不足一个采样帧";
                return false;
            }

            ulong byteRate64 = (ulong)sampleRate * blockAlign;
            if (byteRate64 > uint.MaxValue || 36UL + dataSize > uint.MaxValue || dataSize > (ulong)(int.MaxValue - 44))
            {
                error = "WAV 参数超出有效范围";
                return false;
            }

            uint byteRate = (uint)byteRate64;
            int intDataSize = (int)dataSize;
            canonicalWav = new byte[44 + intDataSize];

            "RIFF"u8.CopyTo(canonicalWav.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(canonicalWav.AsSpan(4, 4), 36u + dataSize);
            "WAVE"u8.CopyTo(canonicalWav.AsSpan(8, 4));
            "fmt "u8.CopyTo(canonicalWav.AsSpan(12, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(canonicalWav.AsSpan(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(canonicalWav.AsSpan(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(canonicalWav.AsSpan(22, 2), channels);
            BinaryPrimitives.WriteUInt32LittleEndian(canonicalWav.AsSpan(24, 4), sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(canonicalWav.AsSpan(28, 4), byteRate);
            BinaryPrimitives.WriteUInt16LittleEndian(canonicalWav.AsSpan(32, 2), blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(canonicalWav.AsSpan(34, 2), bitsPerSample);
            "data"u8.CopyTo(canonicalWav.AsSpan(36, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(canonicalWav.AsSpan(40, 4), dataSize);
            wavBytes.Slice(dataStart, intDataSize).CopyTo(canonicalWav.AsSpan(44));
            return true;
        }

        public static string SanitizePowerShellStderr(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            bool hasClixml = s.StartsWith("#< CLIXML", StringComparison.Ordinal) ||
                             s.Contains("<Objs ", StringComparison.Ordinal) ||
                             s.Contains("<Objs>", StringComparison.Ordinal);

            if (!hasClixml)
            {
                var plainClean = FilterPowerShellLines(s);
                return plainClean.Count > 0 ? string.Join(' ', plainClean) : "PowerShell 执行失败";
            }

            var xmlErrLines = new List<string>();
            var plainBuf = new StringBuilder();
            string rest = s;
            var readerSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true
            };

            while (rest.Length > 0)
            {
                int start = rest.IndexOf("<Objs", StringComparison.Ordinal);
                if (start < 0)
                {
                    plainBuf.Append(rest);
                    break;
                }

                plainBuf.Append(rest, 0, start);
                int end = rest.IndexOf("</Objs>", start, StringComparison.Ordinal);
                string xmlChunk;
                if (end >= 0)
                {
                    int chunkLen = end - start + "</Objs>".Length;
                    xmlChunk = rest.Substring(start, chunkLen);
                    rest = rest[(start + chunkLen)..];
                }
                else
                {
                    xmlChunk = rest[start..];
                    rest = string.Empty;
                }

                try
                {
                    using var sr = new StringReader(xmlChunk);
                    using var xr = XmlReader.Create(sr, readerSettings);
                    var doc = XDocument.Load(xr);
                    foreach (var elem in doc.Descendants())
                    {
                        if (elem.Name.LocalName != "S") continue;
                        string? stream = elem.Attribute("S")?.Value;
                        if (!string.IsNullOrEmpty(stream) && !string.Equals(stream, "Error", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        string decoded = DecodeClixmlEscapes(elem.Value);
                        xmlErrLines.AddRange(FilterPowerShellLines(decoded));
                    }
                }
                catch (XmlException)
                {
                    // Ignore malformed or truncated CLIXML fragment
                }
            }

            var plainLines = new List<string>();
            foreach (string line in plainBuf.ToString().Split(StdinLineSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#< CLIXML", StringComparison.Ordinal)) continue;
                if (IsPowerShellScriptNoiseLine(trimmed)) continue;
                plainLines.Add(trimmed);
            }

            if (plainLines.Count > 0) return string.Join(' ', plainLines);
            if (xmlErrLines.Count > 0) return string.Join(' ', xmlErrLines);
            return "PowerShell 执行失败";
        }

        private static bool IsRiffWave(ReadOnlySpan<byte> bytes) =>
            bytes.Length >= 12 &&
            bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'A' && bytes[10] == 'V' && bytes[11] == 'E';

        private static string FormatFourCc(ReadOnlySpan<byte> id)
        {
            Span<char> chars = stackalloc char[4];
            for (int i = 0; i < 4; i++)
            {
                byte b = id[i];
                chars[i] = b is >= 0x20 and <= 0x7E ? (char)b : '?';
            }
            return new string(chars);
        }

        private static string DecodeClixmlEscapes(string text) =>
            text.Replace("_x000D__x000A_", "\n", StringComparison.Ordinal)
                .Replace("_x000A_", "\n", StringComparison.Ordinal)
                .Replace("_x000D_", "\n", StringComparison.Ordinal);

        private static List<string> FilterPowerShellLines(string text)
        {
            var result = new List<string>();
            foreach (string rawLine in text.Split(StdinLineSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || IsPowerShellScriptNoiseLine(line)) continue;
                result.Add(line);
            }
            return result;
        }

        private static bool IsPowerShellScriptNoiseLine(string line) =>
            line.StartsWith("At line:", StringComparison.Ordinal) ||
            line.StartsWith("+ ", StringComparison.Ordinal) ||
            line.StartsWith("+", StringComparison.Ordinal) && line.Trim() == "+" ||
            line.StartsWith("所在位置 行:", StringComparison.Ordinal);

        private static string DetectAudioTempExtension(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length >= 6 && bytes[..5].SequenceEqual("#!AMR"u8)) return ".amr";
            if (bytes.Length >= 4 && bytes[..4].SequenceEqual("OggS"u8)) return ".ogg";
            if (bytes.Length >= 3 && bytes[..3].SequenceEqual("ID3"u8)) return ".mp3";
            if (bytes.Length >= 2 && bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0) return ".mp3";
            if (bytes.Length >= 8 && bytes[4..8].SequenceEqual("ftyp"u8)) return ".m4a";
            if (bytes.Length >= 4 && bytes[0] == 0x30 && bytes[1] == 0x26 && bytes[2] == 0xB2 && bytes[3] == 0x75) return ".wma";
            return ".bin";
        }

        private static async Task<(bool Ok, byte[] CanonicalWav, string Error)> TryTranscodeToCanonicalWavAsync(
            byte[] audioBytes,
            CancellationToken ct)
        {
            string tempDir = GetTempSttDirectory();
            Directory.CreateDirectory(tempDir);
            string ext = DetectAudioTempExtension(audioBytes);
            string srcPath = Path.Combine(tempDir, $"wx_stt_src_{Guid.NewGuid():N}{ext}");
            string dstPath = Path.Combine(tempDir, $"wx_stt_dst_{Guid.NewGuid():N}.wav");

            try
            {
                await File.WriteAllBytesAsync(srcPath, audioBytes, ct);
                StorageFile srcFile = await StorageFile.GetFileFromPathAsync(srcPath).AsTask(ct);
                StorageFolder dstFolder = await StorageFolder.GetFolderFromPathAsync(tempDir).AsTask(ct);
                StorageFile dstFile = await dstFolder.CreateFileAsync(Path.GetFileName(dstPath), CreationCollisionOption.ReplaceExisting).AsTask(ct);

                var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.Medium);
                profile.Audio = AudioEncodingProperties.CreatePcm(24000, 1, 16);

                var transcoder = new MediaTranscoder();
                var prep = await transcoder.PrepareFileTranscodeAsync(srcFile, dstFile, profile).AsTask(ct);
                if (!prep.CanTranscode)
                {
                    return (false, [], "当前语音格式暂不支持本机离线识别（仅支持 PCM WAV、SILK v3 或系统可解码的 MP3/M4A/AMR 音频）。");
                }

                await prep.TranscodeAsync().AsTask(ct);
                byte[] transcoded = await File.ReadAllBytesAsync(dstPath, ct);
                if (!TryCanonicalizePcmWav(transcoded, out byte[] canonical, out string wavErr))
                {
                    return (false, [], wavErr);
                }

                return (true, canonical, string.Empty);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (false, [], "当前语音格式暂不支持本机离线识别（可能为加密或专有格式，仅支持 PCM WAV、SILK v3 或系统可解码的 MP3/M4A/AMR 音频）。");
            }
            finally
            {
                try { if (File.Exists(srcPath)) File.Delete(srcPath); } catch { }
                try { if (File.Exists(dstPath)) File.Delete(dstPath); } catch { }
            }
        }

        private static async Task<(bool Ok, string Text, bool IsCancelled, string Error)> TryWindowsOfflineSpeechAsync(
            byte[] canonicalWav,
            CancellationToken ct)
        {
            string tempDir = GetTempSttDirectory();
            Directory.CreateDirectory(tempDir);
            string tempWav = Path.Combine(tempDir, $"wx_stt_{Guid.NewGuid():N}.wav");
            Process? proc = null;
            Task<string>? stdoutTask = null;
            Task<string>? stderrTask = null;

            try
            {
                await File.WriteAllBytesAsync(tempWav, canonicalWav, ct);

                uint byteRate = BinaryPrimitives.ReadUInt32LittleEndian(canonicalWav.AsSpan(28, 4));
                double estDurationSec = byteRate > 0 ? Math.Max(0.0, (canonicalWav.Length - 44) / (double)byteRate) : 0.0;
                TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(30 + (int)Math.Ceiling(estDurationSec), 30, 60));

                const string psScript = @"
param([string]$WavPath)
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$engine = $null
$fs = $null
try {
    Add-Type -AssemblyName System.Speech
    $recognizers = [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers()
    $target = $recognizers | Where-Object { $_.Culture.Name -like 'zh*' } | Select-Object -First 1
    if ($null -eq $target) {
        $target = $recognizers | Select-Object -First 1
    }
    if ($null -eq $target) {
        [Console]::Error.WriteLine('本机未安装 Windows 离线语音识别包')
        exit 2
    }
    $engine = New-Object System.Speech.Recognition.SpeechRecognitionEngine($target)
    $engine.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar))
    $fs = [System.IO.File]::OpenRead($WavPath)
    $engine.SetInputToWaveStream($fs)
    $parts = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt 200 -and $fs.Position -lt $fs.Length; $i++) {
        $r = $null
        try {
            $r = $engine.Recognize()
        } catch [System.Management.Automation.MethodInvocationException] {
            if (($_.Exception.InnerException -is [System.InvalidOperationException]) -and ($fs.Position -ge $fs.Length)) {
                break
            }
            throw
        }
        if ($null -eq $r) {
            if ($fs.Position -ge $fs.Length) { break }
            continue
        }
        if (-not [string]::IsNullOrWhiteSpace($r.Text)) {
            $parts.Add($r.Text.Trim())
        }
    }
    [Console]::Write(($parts -join ''))
} catch {
    $msg = $_.Exception.Message
    if ($null -ne $_.Exception.InnerException -and -not [string]::IsNullOrWhiteSpace($_.Exception.InnerException.Message)) {
        $msg = $_.Exception.InnerException.Message
    }
    if ([string]::IsNullOrWhiteSpace($msg)) {
        $msg = $_.ToString()
    }
    [Console]::Error.WriteLine($msg)
    exit 1
} finally {
    if ($null -ne $engine) {
        try { $engine.SetInputToNull() } catch {}
        $engine.Dispose()
    }
    if ($null -ne $fs) {
        $fs.Dispose()
    }
}
";
                string encodedCmd = Convert.ToBase64String(Encoding.Unicode.GetBytes(
                    $"& {{ {psScript} }} -WavPath '{tempWav.Replace("'", "''")}'"));

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand {encodedCmd}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                proc = Process.Start(psi);
                if (proc is null)
                {
                    return (false, string.Empty, false, "无法启动本机语音识别进程");
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);

                stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
                stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                await proc.WaitForExitAsync(timeoutCts.Token);

                string text = (await stdoutTask).Trim();
                string err = (await stderrTask).Trim();

                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(text))
                {
                    return (true, text, false, string.Empty);
                }
                if (proc.ExitCode == 0)
                {
                    return (false, string.Empty, false, "未识别出有效人声内容");
                }

                string cleanErr = SanitizePowerShellStderr(err);
                return (false, string.Empty, false, string.IsNullOrWhiteSpace(cleanErr) ? "本机离线识别未返回结果" : cleanErr);
            }
            catch (OperationCanceledException)
            {
                if (proc is not null)
                {
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                    }
                    catch { }

                    try
                    {
                        await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
                    }
                    catch { }
                }

                if (stdoutTask is not null)
                {
                    try { await stdoutTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
                }
                if (stderrTask is not null)
                {
                    try { await stderrTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
                }

                if (ct.IsCancellationRequested)
                {
                    return (false, string.Empty, true, "已取消语音转文字。");
                }
                return (false, string.Empty, false, "本机离线语音识别超时");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, false, ex.Message);
            }
            finally
            {
                try { proc?.Dispose(); } catch { }
                if (!string.IsNullOrEmpty(tempWav))
                {
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        try
                        {
                            if (!File.Exists(tempWav))
                            {
                                break;
                            }
                            File.Delete(tempWav);
                            break;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            if (attempt < 9)
                            {
                                await Task.Delay(30, CancellationToken.None);
                            }
                        }
                        catch
                        {
                            break;
                        }
                    }
                }
            }
        }
    }
}
