using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Client.Services.WeChat4Db;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace Client.Services
{
    public sealed class AudioPlaybackDeviceInfo
    {
        public uint DeviceId { get; init; }
        public string Name { get; init; } = string.Empty;
        public bool IsVirtualCable { get; init; }
        public string DisplayLabel => IsVirtualCable ? $"{Name}（虚拟声卡）" : Name;
    }

    public sealed class CoreAudioEndpointInfo
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public bool IsCapture { get; init; }
        public bool IsVirtualCable { get; init; }
    }

    public sealed class PreparedPcmChunk
    {
        public int SampleRate { get; init; }
        public short Channels { get; init; }
        public short BitsPerSample { get; init; }
        public byte[] PcmData { get; init; } = [];
        public double DurationSeconds { get; init; }
    }

    /// <summary>
    /// All-in-one Windows Virtual Sound Card &amp; Voice Engine (zero third-party NuGet dependencies):
    /// 1. Built-in WHQL-signed VB-CABLE driver pack auto-loader (extracts Assets\Drivers\VBCABLE_Driver_Pack45.zip,
    ///    runs silent VBCABLE_Setup_x64.exe -i -h, and immediately restores the user's original default speaker &amp; mic!)
    /// 2. Windows Core Audio (IMMDeviceEnumerator + IPolicyConfig) temporary default-microphone switcher:
    ///    switches default recording device to CABLE Output right before clicking WeChat's voice icon and ALWAYS
    ///    restores the user's original microphone in Dispose()!
    /// 3. Full audio decoder: WAV + Tencent SILK v3 (Konata.Codec) + MP3/M4A/AAC/OGG/WMA (WinRT MediaTranscoder)
    ///    with WeChat 4.x conditioning (260ms pre-silence, 320ms post-silence, &gt;=1.35s pad, &lt;=54s auto-chunk)
    /// 4. Silent 1:1 WinMM waveOut streaming directly into CABLE Input (zero speaker playback noise)
    /// 5. Live physical microphone recorder (WinMM waveIn) for sending voice directly from the chat bar.
    /// </summary>
    public sealed class VirtualAudioVoiceService
    {
        private const string FallbackDriverZipUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip";
        private static readonly HttpClient DriverHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

        // Only identify true virtual loopback sound cards (VB-CABLE / Voicemeeter / Virtual Audio Cable)
        // used to inject audio into WeChat; NEVER block or misclassify normal/remote devices such as UU Remote.
        private static readonly string[] VirtualPlaybackKeywords =
        [
            "cable input", "vb-audio", "voicemeeter", "virtual audio cable", "virtual cable", "line 1 (virtual"
        ];

        private static readonly string[] VirtualCaptureKeywords =
        [
            "cable output", "vb-audio", "voicemeeter", "virtual audio cable", "virtual cable", "line 1 (virtual"
        ];

        private readonly SemaphoreSlim _streamGate = new(1, 1);
        private readonly SemaphoreSlim _driverInstallGate = new(1, 1);
        private readonly object _recLock = new();
        private bool _startupBootstrapAttempted;

        // Live physical microphone recording state (WinMM waveIn using lock-free CALLBACK_EVENT + single owner thread)
        private sealed class MicRecordingSession
        {
            public nint HWaveIn;
            public required AutoResetEvent DataEvent;
            public required ManualResetEventSlim StopRequested;
            public required MemoryStream PcmStream;
            public required List<GCHandle> BufHandles;
            public required List<nint> HdrPtrs;
            public DateTimeOffset StartedUtc;
            public Task<byte[]> WorkerTask = Task.FromResult(Array.Empty<byte>());
        }

        private MicRecordingSession? _activeRecSession;
        private DateTimeOffset _recStartedUtc;
        private volatile bool _isRecording;
        private volatile float _currentMicLevel;
        private readonly object _levelLock = new();
        private readonly float[] _micLevelRing = new float[16];
        private int _micLevelRingHead;

        public bool IsRecordingMic => _isRecording;
        public TimeSpan CurrentRecordingDuration => _isRecording ? DateTimeOffset.UtcNow - _recStartedUtc : TimeSpan.Zero;
        public float CurrentMicLevel => _isRecording ? _currentMicLevel : 0f;

        /// <summary>
        /// Copies the most recent normalized microphone loudness samples (0.0..1.0, oldest to newest)
        /// into <paramref name="destination"/> for real-time equalizer animation.
        /// </summary>
        public void CopyRecentMicLevels(float[] destination)
        {
            if (destination is null || destination.Length == 0) return;
            if (!_isRecording)
            {
                Array.Clear(destination);
                return;
            }

            lock (_levelLock)
            {
                int n = destination.Length;
                int ringLen = _micLevelRing.Length;
                for (int i = 0; i < n; i++)
                {
                    int idx = (_micLevelRingHead - n + i) % ringLen;
                    if (idx < 0) idx += ringLen;
                    destination[i] = _micLevelRing[idx];
                }
            }
        }

        private void PushMicPcmLoudness(byte[] pcm16)
        {
            if (pcm16.Length < 4) return;
            double sumSq = 0;
            int samples = pcm16.Length / 2;
            for (int i = 0; i + 1 < pcm16.Length; i += 2)
            {
                short s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
                double norm = s / 32768.0;
                sumSq += norm * norm;
            }
            double rms = Math.Sqrt(sumSq / Math.Max(1, samples));
            // Perceptual loudness mapping: room noise (<0.008) stays tiny, speaking voice dances cleanly in 0.25..0.98
            float level = rms < 0.004
                ? 0f
                : (float)Math.Clamp(Math.Pow((rms - 0.004) * 7.2, 0.56), 0.0, 1.0);
            _currentMicLevel = level;
            lock (_levelLock)
            {
                _micLevelRing[_micLevelRingHead] = level;
                _micLevelRingHead = (_micLevelRingHead + 1) % _micLevelRing.Length;
            }
        }

        private void ResetMicLoudness()
        {
            _currentMicLevel = 0f;
            lock (_levelLock)
            {
                Array.Clear(_micLevelRing);
                _micLevelRingHead = 0;
            }
        }
        public event Action? DevicesChanged;

        // =========================================================================
        // 1. Playback & Capture Device Enumeration
        // =========================================================================

        public IReadOnlyList<AudioPlaybackDeviceInfo> ListPlaybackDevices()
        {
            var list = new List<AudioPlaybackDeviceInfo>();
            uint count = waveOutGetNumDevs();
            uint capsSize = (uint)Marshal.SizeOf<WAVEOUTCAPSW>();

            for (uint i = 0; i < count; i++)
            {
                if (waveOutGetDevCapsW(i, out var caps, capsSize) == 0)
                {
                    string name = (caps.szPname ?? string.Empty).Trim('\0', ' ');
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    bool isVirtual = VirtualPlaybackKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
                    list.Add(new AudioPlaybackDeviceInfo
                    {
                        DeviceId = i,
                        Name = name,
                        IsVirtualCable = isVirtual
                    });
                }
            }
            return list;
        }

        public AudioPlaybackDeviceInfo? ResolveTargetDevice(string? preferredName = null)
        {
            var devices = ListPlaybackDevices();
            if (devices.Count == 0) return null;

            string pref = (preferredName ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(pref))
            {
                var exact = devices.FirstOrDefault(d => string.Equals(d.Name, pref, StringComparison.OrdinalIgnoreCase));
                if (exact is not null) return exact;

                var partial = devices.FirstOrDefault(d => d.Name.Contains(pref, StringComparison.OrdinalIgnoreCase));
                if (partial is not null) return partial;
            }

            return devices
                .Where(d => d.IsVirtualCable)
                .OrderByDescending(d => d.Name.Contains("cable input", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => d.Name.Contains("vb-audio", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
        }

        public CoreAudioEndpointInfo? ResolveVirtualCaptureEndpoint(string? preferredPlaybackName = null)
        {
            var captures = ListCoreAudioEndpoints(isCapture: true);
            if (captures.Count == 0) return null;

            // If user picked e.g. "CABLE Input (VB-Audio Virtual Cable)", prefer the matching "CABLE Output"
            string pref = (preferredPlaybackName ?? string.Empty).Trim();
            if (pref.Contains("cable input", StringComparison.OrdinalIgnoreCase))
            {
                var cableOut = captures.FirstOrDefault(c => c.Name.Contains("cable output", StringComparison.OrdinalIgnoreCase));
                if (cableOut is not null) return cableOut;
            }
            if (pref.Contains("voicemeeter", StringComparison.OrdinalIgnoreCase))
            {
                var vmOut = captures.FirstOrDefault(c => c.Name.Contains("voicemeeter", StringComparison.OrdinalIgnoreCase));
                if (vmOut is not null) return vmOut;
            }

            return captures
                .Where(c => c.IsVirtualCable)
                .OrderByDescending(c => c.Name.Contains("cable output", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => c.Name.Contains("vb-audio", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
        }

        public bool HasVirtualCableInstalled(string? preferredName = null) =>
            ResolveTargetDevice(preferredName) is not null;

        public bool IsVirtualCablePairReady(string? preferredName = null) =>
            ResolveTargetDevice(preferredName) is not null && ResolveVirtualCaptureEndpoint(preferredName) is not null;

        public string GetStatusSummary(string? preferredName = null)
        {
            var play = ResolveTargetDevice(preferredName);
            var cap = ResolveVirtualCaptureEndpoint(preferredName);
            if (play is not null && cap is not null)
            {
                return $"已就绪 · 灌流：{play.Name} / 虚拟麦：{cap.Name}";
            }
            if (play is not null)
            {
                return $"部分就绪 · 灌流：{play.Name}（未检测到配对虚拟麦克风）";
            }
            return "未检测到内置虚拟声卡（将自动降级为音频文件发送）";
        }

        // =========================================================================
        // 2. Built-In VB-CABLE Driver Auto-Loader (Zero Manual Client Setup)
        // =========================================================================

        public string GetBundledDriverZipPath()
        {
            string baseDir = AppContext.BaseDirectory;
            string p1 = Path.Combine(baseDir, "Assets", "Drivers", "VBCABLE_Driver_Pack45.zip");
            if (File.Exists(p1)) return p1;
            string p2 = Path.Combine(baseDir, "Assets", "Drivers", "VBCABLE_Driver_Pack.zip");
            if (File.Exists(p2)) return p2;
            return p1;
        }

        public async Task<(bool Ok, bool AlreadyInstalled, string Message)> EnsureVirtualCableLoadedAsync(
            bool isStartupAuto = false,
            CancellationToken ct = default)
        {
            string pref = AppServices.Settings.Current.VirtualAudioDeviceName;
            if (IsVirtualCablePairReady(pref))
            {
                return (true, true, GetStatusSummary(pref));
            }

            if (isStartupAuto && _startupBootstrapAttempted)
            {
                return (false, false, "本次会话已尝试自动加载内置虚拟声卡。");
            }

            await _driverInstallGate.WaitAsync(ct);
            try
            {
                if (IsVirtualCablePairReady(pref))
                {
                    return (true, true, GetStatusSummary(pref));
                }

                if (isStartupAuto) _startupBootstrapAttempted = true;

                // Step 1: Locate bundled driver zip (or fallback download to local appdata)
                string extractDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "weixinORC", "drivers", "vbcable");
                Directory.CreateDirectory(extractDir);

                string setupExe = Path.Combine(extractDir, "VBCABLE_Setup_x64.exe");
                if (!File.Exists(setupExe))
                {
                    string zipPath = GetBundledDriverZipPath();
                    if (!File.Exists(zipPath))
                    {
                        string dlZip = Path.Combine(extractDir, "VBCABLE_Driver_Pack45.zip");
                        try
                        {
                            AppServices.Logs.Info("VOICE", "本地未找到内置驱动包，尝试从官方源拉取 VB-CABLE 驱动...");
                            byte[] bytes = await DriverHttp.GetByteArrayAsync(FallbackDriverZipUrl, ct);
                            await File.WriteAllBytesAsync(dlZip, bytes, ct);
                            zipPath = dlZip;
                        }
                        catch (Exception ex)
                        {
                            string err = $"未找到内置虚拟声卡驱动包且下载失败：{ex.Message}";
                            AppServices.Logs.Warn("VOICE", err);
                            return (false, false, err);
                        }
                    }

                    try
                    {
                        ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
                    }
                    catch (Exception ex)
                    {
                        return (false, false, $"解压内置虚拟声卡驱动包失败：{ex.Message}");
                    }
                }

                if (!File.Exists(setupExe))
                {
                    return (false, false, "内置驱动包中缺少 VBCABLE_Setup_x64.exe。");
                }

                // Step 2: Snapshot user's current default speakers & mic BEFORE installing VB-CABLE
                // (VB-CABLE installer changes Windows default audio devices to CABLE Input/Output!)
                var savedRender = SnapshotDefaultEndpoints(isCapture: false);
                var savedCapture = SnapshotDefaultEndpoints(isCapture: true);

                AppServices.Logs.Info("VOICE", $"开始加载内置虚拟声卡驱动（{setupExe} -i -h，当前权限={(IsProcessElevated() ? "管理员" : "普通用户")}）...");

                bool elevated = IsProcessElevated();
                var psi = new ProcessStartInfo
                {
                    FileName = setupExe,
                    Arguments = "-i -h",
                    WorkingDirectory = extractDir,
                    UseShellExecute = !elevated,
                    Verb = elevated ? string.Empty : "runas",
                    CreateNoWindow = elevated,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                try
                {
                    using var proc = Process.Start(psi);
                    if (proc is null)
                    {
                        return (false, false, "未能启动内置虚拟声卡驱动加载程序。");
                    }
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
                    await proc.WaitForExitAsync(timeoutCts.Token);
                    AppServices.Logs.Info("VOICE", $"内置虚拟声卡驱动安装进程已退出（ExitCode={proc.ExitCode}）。");
                }
                catch (System.ComponentModel.Win32Exception w32) when (w32.NativeErrorCode == 1223)
                {
                    AppServices.Logs.Warn("VOICE", "用户取消了管理员授权，暂未加载内置虚拟声卡（将自动降级为音频文件发送）。");
                    return (false, false, "已取消管理员授权，未加载虚拟声卡（可在设置→通用随时点击「加载内置声卡」）。");
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("VOICE", $"执行内置虚拟声卡加载失败：{ex.Message}");
                    return (false, false, $"加载虚拟声卡驱动失败：{ex.Message}");
                }

                // Step 3: Poll up to 8 seconds for Windows Audio Service to register CABLE Input & Output
                bool online = false;
                for (int i = 0; i < 16; i++)
                {
                    await Task.Delay(500, ct);
                    if (IsVirtualCablePairReady(pref))
                    {
                        online = true;
                        break;
                    }
                }

                // Step 4: IMMEDIATELY restore user's original default speaker & microphone so system audio is NEVER stolen!
                // Do a second restore pass after 800ms in case Windows PnP finishes switching defaults asynchronously.
                if (savedRender.Count > 0) RestoreDefaultEndpoints(savedRender);
                if (savedCapture.Count > 0) RestoreDefaultEndpoints(savedCapture);
                await Task.Delay(800, ct);
                if (savedRender.Count > 0) RestoreDefaultEndpoints(savedRender);
                if (savedCapture.Count > 0) RestoreDefaultEndpoints(savedCapture);

                DevicesChanged?.Invoke();

                if (online)
                {
                    string okMsg = $"内置虚拟声卡加载成功并已保持原系统扬声器/麦克风不变（{GetStatusSummary(pref)}）。";
                    AppServices.Logs.Success("VOICE", okMsg);
                    return (true, false, okMsg);
                }

                string rebootMsg = "虚拟声卡驱动已写入系统，但音频端点尚未立即生效（重启电脑后即可自动就绪）。";
                AppServices.Logs.Warn("VOICE", rebootMsg);
                return (false, false, rebootMsg);
            }
            finally
            {
                _driverInstallGate.Release();
            }
        }

        // =========================================================================
        // 3. Temporary Default Capture (Microphone) Switcher (Core Audio COM)
        // =========================================================================

        public sealed class TemporaryDefaultMicScope : IDisposable
        {
            private readonly Dictionary<int, string> _originalByRole;
            private readonly string _originalName;
            private readonly string _switchedName;
            private bool _disposed;

            public bool Switched { get; }
            public string Detail { get; }

            internal TemporaryDefaultMicScope(bool switched, string originalName, string switchedName, Dictionary<int, string> originalByRole, string detail)
            {
                Switched = switched;
                _originalName = originalName;
                _switchedName = switchedName;
                _originalByRole = originalByRole;
                Detail = detail;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (Switched && _originalByRole.Count > 0)
                {
                    bool restored = RestoreDefaultEndpoints(_originalByRole);
                    string targetLabel = string.IsNullOrWhiteSpace(_originalName) ? "原默认设备" : $"「{_originalName}」";
                    AppServices.Logs.Info("VOICE", restored
                        ? $"已自动将默认麦克风从「{_switchedName}」切回 {targetLabel}。"
                        : $"尝试恢复原默认麦克风 {targetLabel} 失败（当前可能仍为「{_switchedName}」）。");
                }
            }
        }

        /// <summary>
        /// Temporarily switches the Windows default recording (microphone) device to the virtual cable capture endpoint
        /// (e.g. CABLE Output) ONLY while injecting audio into WeChat 4.x's voice recorder. Disposing the returned scope
        /// ALWAYS restores the user's original default microphone across all 3 Windows audio roles!
        /// </summary>
        public TemporaryDefaultMicScope BeginTemporaryDefaultCaptureScope(string? preferredPlaybackName = null)
        {
            var cap = ResolveVirtualCaptureEndpoint(preferredPlaybackName);
            if (cap is null)
            {
                return new TemporaryDefaultMicScope(false, string.Empty, string.Empty, [], "未找到虚拟麦克风端点（CABLE Output），跳过默认麦切换。");
            }

            var origByRole = SnapshotDefaultEndpoints(isCapture: true);
            bool alreadyDefault = origByRole.Count > 0 &&
                                  origByRole.Values.All(id => string.Equals(id, cap.Id, StringComparison.OrdinalIgnoreCase));
            if (alreadyDefault)
            {
                return new TemporaryDefaultMicScope(false, cap.Name, cap.Name, [], $"系统默认麦克风已是「{cap.Name}」。");
            }

            string origName = string.Empty;
            if (origByRole.TryGetValue(0, out string? origConsoleId) || origByRole.Values.FirstOrDefault() is string anyOrigId && (origConsoleId = anyOrigId) is not null)
            {
                var captures = ListCoreAudioEndpoints(isCapture: true);
                origName = captures.FirstOrDefault(c => string.Equals(c.Id, origConsoleId, StringComparison.OrdinalIgnoreCase))?.Name ?? string.Empty;
            }

            bool ok = SetDefaultEndpointAllRoles(cap.Id);
            if (!ok)
            {
                return new TemporaryDefaultMicScope(false, origName, cap.Name, [], $"切换默认麦克风至「{cap.Name}」失败。");
            }

            string fromLabel = string.IsNullOrWhiteSpace(origName) ? "原默认麦克风" : $"「{origName}」";
            AppServices.Logs.Info("VOICE", $"已临时将系统默认麦克风从 {fromLabel} 切至「{cap.Name}」（微信语音发出后自动切回）。");
            return new TemporaryDefaultMicScope(true, origName, cap.Name, origByRole, $"已临时切至「{cap.Name}」");
        }

        /// <summary>
        /// Runs a comprehensive 4-step self-check for Settings -> General:
        /// 1. Check virtual playback device (CABLE Input)
        /// 2. Check paired virtual capture device (CABLE Output)
        /// 3. Verify temporary default-mic switch &amp; instant restore
        /// 4. Stream a silent 1.15s test chime into CABLE Input.
        /// </summary>
        public async Task<(bool Ok, string Message)> RunFullDiagnosticCheckAsync(string? preferredPlaybackName = null, CancellationToken ct = default)
        {
            var play = ResolveTargetDevice(preferredPlaybackName);
            if (play is null)
            {
                return (false, "未检测到虚拟声卡播放设备（CABLE Input），请先点击「加载内置声卡」。");
            }

            var cap = ResolveVirtualCaptureEndpoint(play.Name);
            if (cap is null)
            {
                return (false, $"检测到播放端「{play.Name}」，但未检测到配对的虚拟麦克风（CABLE Output），请重新加载驱动或检查声音设备是否被禁用。");
            }

            bool switchOk;
            using (var scope = BeginTemporaryDefaultCaptureScope(play.Name))
            {
                await Task.Delay(120, ct);
                var currentDefault = SnapshotDefaultEndpoints(isCapture: true);
                switchOk = currentDefault.Values.Any(id => string.Equals(id, cap.Id, StringComparison.OrdinalIgnoreCase));
            }

            var (chimeOk, chimeMsg) = await PlayTestChimeAsync(play.Name, ct);
            if (!chimeOk)
            {
                return (false, $"默认麦切换={(switchOk ? "正常" : "异常")}，但灌流测试失败：{chimeMsg}");
            }

            return (true,
                $"✓ 全部通过！灌流端「{play.Name}」+ 虚拟麦「{cap.Name}」已配对，默认麦自动切换/还原{(switchOk ? "正常" : "无需切换")}，静音灌流测试成功。");
        }

        // =========================================================================
        // 4. Audio Decoding (WAV + SILK v3 + MP3/M4A/AAC/OGG) & Silent Streaming
        // =========================================================================

        public async Task<(bool Ok, List<PreparedPcmChunk> Chunks, string Error)> PrepareAudioChunksForWeChatAsync(
            string audioFilePath,
            double maxChunkSeconds = 54.0,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(audioFilePath) || !File.Exists(audioFilePath))
            {
                return (false, [], "待发送的音频文件不存在。");
            }

            string? tempTranscodedWav = null;
            try
            {
                byte[] rawBytes = await File.ReadAllBytesAsync(audioFilePath, ct);

                // A. Check Tencent/Standard SILK v3 voice blob first -> decode via Konata.Codec!
                byte[]? decodedSilkWav = WeChat4MediaDecoder.DecodeSilkToWav(rawBytes);
                if (decodedSilkWav is { Length: > 44 })
                {
                    rawBytes = decodedSilkWav;
                }

                // B. Parse standard PCM/Float WAV directly, otherwise transcode MP3/M4A/AAC/OGG/WMA via WinRT MediaTranscoder
                if (!TryParsePcmWav(rawBytes, out int sampleRate, out short channels, out short bitsPerSample, out byte[] rawPcm))
                {
                    tempTranscodedWav = Path.Combine(Path.GetTempPath(), $"wxorc_vvoice_{Guid.NewGuid():N}.wav");
                    var transRes = await TranscodeToPcmWavAsync(audioFilePath, tempTranscodedWav, ct);
                    if (!transRes.Ok)
                    {
                        return (false, [], transRes.Error);
                    }
                    byte[] transcodedBytes = await File.ReadAllBytesAsync(tempTranscodedWav, ct);
                    if (!TryParsePcmWav(transcodedBytes, out sampleRate, out channels, out bitsPerSample, out rawPcm))
                    {
                        return (false, [], "音频转码后的 WAV 头部无法解析（仅支持标准 PCM 音频）。");
                    }
                }

                if (rawPcm.Length == 0 || sampleRate <= 0 || channels <= 0 || bitsPerSample <= 0 || bitsPerSample % 8 != 0)
                {
                    return (false, [], "音频内容为空或采样参数无效。");
                }

                long blockAlignLong = (long)channels * (bitsPerSample / 8);
                long bytesPerSecondLong = (long)sampleRate * blockAlignLong;
                if (blockAlignLong <= 0 || blockAlignLong > 64 || bytesPerSecondLong <= 0 || bytesPerSecondLong > int.MaxValue / 60)
                {
                    return (false, [], "音频字节对齐参数异常。");
                }
                int blockAlign = (int)blockAlignLong;
                int bytesPerSecond = (int)bytesPerSecondLong;

                int maxPayloadBytes = AlignToBlock((int)Math.Floor(Math.Clamp(maxChunkSeconds, 10, 56) * bytesPerSecond), blockAlign);
                int preSilenceBytes = AlignToBlock((int)Math.Round(0.26 * bytesPerSecond), blockAlign);
                int postSilenceBytes = AlignToBlock((int)Math.Round(0.32 * bytesPerSecond), blockAlign);
                int minTotalBytes = AlignToBlock((int)Math.Round(1.35 * bytesPerSecond), blockAlign);

                var chunks = new List<PreparedPcmChunk>();
                int offset = 0;
                while (offset < rawPcm.Length)
                {
                    int take = AlignToBlock(Math.Min(maxPayloadBytes, rawPcm.Length - offset), blockAlign);
                    if (take <= 0) break;

                    int totalLen = preSilenceBytes + take + postSilenceBytes;
                    if (totalLen < minTotalBytes) totalLen = minTotalBytes;

                    byte[] padded = new byte[totalLen];
                    Buffer.BlockCopy(rawPcm, offset, padded, preSilenceBytes, take);

                    chunks.Add(new PreparedPcmChunk
                    {
                        SampleRate = sampleRate,
                        Channels = channels,
                        BitsPerSample = bitsPerSample,
                        PcmData = padded,
                        DurationSeconds = (double)totalLen / bytesPerSecond
                    });
                    offset += take;
                }

                return chunks.Count > 0
                    ? (true, chunks, string.Empty)
                    : (false, [], "音频切片结果为空。");
            }
            catch (OperationCanceledException)
            {
                return (false, [], "音频预处理已取消。");
            }
            catch (Exception ex)
            {
                return (false, [], $"音频预处理失败：{ex.Message}");
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(tempTranscodedWav))
                {
                    try { File.Delete(tempTranscodedWav); } catch { }
                }
            }
        }

        public async Task<(bool Ok, string Error)> StreamChunkToDeviceAsync(
            uint deviceId,
            PreparedPcmChunk chunk,
            CancellationToken ct = default)
        {
            await _streamGate.WaitAsync(ct);
            try
            {
                return await Task.Run(() => PlayPcmBlocking(deviceId, chunk, ct), ct);
            }
            finally
            {
                _streamGate.Release();
            }
        }

        public async Task<(bool Ok, string Message)> PlayTestChimeAsync(string? preferredDeviceName = null, CancellationToken ct = default)
        {
            var dev = ResolveTargetDevice(preferredDeviceName);
            if (dev is null)
            {
                return (false, "未检测到可用的虚拟声卡播放设备（如 CABLE Input）。");
            }

            const int sampleRate = 24000;
            int totalSamples = (int)(sampleRate * 1.15);
            byte[] pcm = new byte[totalSamples * 2];

            for (int i = 0; i < totalSamples; i++)
            {
                double t = (double)i / sampleRate;
                double freq = t < 0.38 ? 523.25 : (t < 0.76 ? 659.25 : 783.99);
                double env = Math.Min(1.0, t / 0.04) * Math.Min(1.0, (1.15 - t) / 0.08);
                short sample = (short)(Math.Sin(2.0 * Math.PI * freq * t) * 10500 * env);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), sample);
            }

            var chunk = new PreparedPcmChunk
            {
                SampleRate = sampleRate,
                Channels = 1,
                BitsPerSample = 16,
                PcmData = pcm,
                DurationSeconds = 1.15
            };

            var (ok, err) = await StreamChunkToDeviceAsync(dev.DeviceId, chunk, ct);
            return ok
                ? (true, $"已向「{dev.Name}」成功输出测试音频（1.15 秒）。")
                : (false, $"向「{dev.Name}」输出测试音频失败：{err}");
        }

        // =========================================================================
        // 5. Live Physical Microphone Recorder (WinMM waveIn CALLBACK_EVENT -> WAV)
        //    Uses CALLBACK_EVENT + single dedicated background owner thread so
        //    waveInStop / waveInReset / waveInClose NEVER deadlock with a callback
        //    or block the WinUI 3 UI thread!
        // =========================================================================

        public (bool Ok, string Error) StartMicRecording()
        {
            lock (_recLock)
            {
                if (_isRecording || _activeRecSession is not null)
                {
                    return (false, "当前正在录音中。");
                }

                uint devId = ResolveDefaultMicDeviceId();
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 1,
                    nChannels = 1,
                    nSamplesPerSec = 24000,
                    nAvgBytesPerSec = 48000,
                    nBlockAlign = 2,
                    wBitsPerSample = 16,
                    cbSize = 0
                };

                var dataEvent = new AutoResetEvent(false);
                nint hEvent = dataEvent.SafeWaitHandle.DangerousGetHandle();
                uint openRes = waveInOpen(out nint hWaveIn, devId, ref fmt, hEvent, nint.Zero, CALLBACK_EVENT);
                if (openRes != 0 || hWaveIn == nint.Zero)
                {
                    dataEvent.Dispose();
                    return (false, $"无法打开物理麦克风录音设备（请检查系统麦克风权限，错误码={openRes}）。");
                }

                const int bufferCount = 6;
                const int bufferBytes = 2400; // 50ms @ 24kHz 16-bit mono -> silky 20Hz live loudness meter
                int hdrSize = Marshal.SizeOf<WAVEHDR>();
                var bufHandles = new List<GCHandle>(bufferCount);
                var hdrPtrs = new List<nint>(bufferCount);

                try
                {
                    for (int i = 0; i < bufferCount; i++)
                    {
                        byte[] buf = new byte[bufferBytes];
                        var hBuf = GCHandle.Alloc(buf, GCHandleType.Pinned);
                        bufHandles.Add(hBuf);

                        var hdr = new WAVEHDR
                        {
                            lpData = hBuf.AddrOfPinnedObject(),
                            dwBufferLength = bufferBytes,
                            dwFlags = 0
                        };
                        nint pHdr = Marshal.AllocHGlobal(hdrSize);
                        Marshal.StructureToPtr(hdr, pHdr, false);
                        hdrPtrs.Add(pHdr);

                        _ = waveInPrepareHeader(hWaveIn, pHdr, (uint)hdrSize);
                        _ = waveInAddBuffer(hWaveIn, pHdr, (uint)hdrSize);
                    }

                    uint startRes = waveInStart(hWaveIn);
                    if (startRes != 0)
                    {
                        CleanupNativeWaveIn(hWaveIn, hdrPtrs, bufHandles);
                        dataEvent.Dispose();
                        return (false, $"启动麦克风录音失败（错误码={startRes}）。");
                    }
                }
                catch (Exception ex)
                {
                    CleanupNativeWaveIn(hWaveIn, hdrPtrs, bufHandles);
                    dataEvent.Dispose();
                    return (false, $"初始化麦克风录音失败：{ex.Message}");
                }

                var session = new MicRecordingSession
                {
                    HWaveIn = hWaveIn,
                    DataEvent = dataEvent,
                    StopRequested = new ManualResetEventSlim(false),
                    PcmStream = new MemoryStream(),
                    BufHandles = bufHandles,
                    HdrPtrs = hdrPtrs,
                    StartedUtc = DateTimeOffset.UtcNow
                };

                ResetMicLoudness();
                _recStartedUtc = session.StartedUtc;
                _isRecording = true;
                _activeRecSession = session;
                session.WorkerTask = Task.Run(() => RunMicCaptureLoop(session));
                return (true, string.Empty);
            }
        }

        public async Task<(bool Ok, string WavPath, double DurationSec, string Error)> StopMicRecordingToTempWavAsync()
        {
            MicRecordingSession? session;
            double durSec;
            lock (_recLock)
            {
                session = _activeRecSession;
                _activeRecSession = null;
                _isRecording = false;
                durSec = session is not null
                    ? Math.Max(0.1, (DateTimeOffset.UtcNow - session.StartedUtc).TotalSeconds)
                    : 0;
            }
            ResetMicLoudness();

            if (session is null)
            {
                return (false, string.Empty, 0, "当前未在录音。");
            }

            // Signal worker thread to stop & drain cleanly OFF the UI thread (zero deadlock!)
            try { session.StopRequested.Set(); } catch { }
            try { session.DataEvent.Set(); } catch { }

            byte[] pcmBytes;
            try
            {
                pcmBytes = await session.WorkerTask.WaitAsync(TimeSpan.FromSeconds(4));
            }
            catch (TimeoutException)
            {
                AppServices.Logs.Warn("VOICE", "停止麦克风录音等待驱动释放超时，已安全放弃本次录音。");
                return (false, string.Empty, durSec, "停止录音超时，请检查麦克风设备状态后重试。");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, durSec, $"停止录音异常：{ex.Message}");
            }

            if (pcmBytes.Length < 4800)
            {
                return (false, string.Empty, durSec, "录音时间过短或未采集到声音。");
            }

            try
            {
                byte[] wav = WeChat4MediaDecoder.BuildStandardPcmWav(pcmBytes, sampleRate: 24000, channels: 1, bitsPerSample: 16);
                string dir = Path.Combine(Path.GetTempPath(), "weixinORC_voice");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"mic_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.wav");
                await File.WriteAllBytesAsync(path, wav);
                return (true, path, (double)pcmBytes.Length / 48000.0, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, durSec, $"保存录音文件失败：{ex.Message}");
            }
        }

        public void CancelMicRecording()
        {
            MicRecordingSession? session;
            lock (_recLock)
            {
                session = _activeRecSession;
                _activeRecSession = null;
                _isRecording = false;
            }
            ResetMicLoudness();

            if (session is not null)
            {
                // Non-blocking: signal worker thread to close waveIn and release buffers cleanly in background
                try { session.StopRequested.Set(); } catch { }
                try { session.DataEvent.Set(); } catch { }
            }
        }

        private byte[] RunMicCaptureLoop(MicRecordingSession session)
        {
            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            try
            {
                while (!session.StopRequested.IsSet)
                {
                    _ = session.DataEvent.WaitOne(35);
                    DrainCompletedBuffers(session, hdrSize, requeue: !session.StopRequested.IsSet);
                }

                // Stop & reset on this same worker thread (no CALLBACK_FUNCTION -> zero WinMM deadlock!)
                if (session.HWaveIn != nint.Zero)
                {
                    try { _ = waveInStop(session.HWaveIn); } catch { }
                    try { _ = waveInReset(session.HWaveIn); } catch { }
                    DrainCompletedBuffers(session, hdrSize, requeue: false);
                }

                return session.PcmStream.ToArray();
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("VOICE", $"麦克风采集循环异常：{ex.Message}");
                return session.PcmStream.ToArray();
            }
            finally
            {
                CleanupNativeWaveIn(session.HWaveIn, session.HdrPtrs, session.BufHandles);
                session.HWaveIn = nint.Zero;
                try { session.PcmStream.Dispose(); } catch { }
                try { session.DataEvent.Dispose(); } catch { }
                try { session.StopRequested.Dispose(); } catch { }
            }
        }

        private void DrainCompletedBuffers(MicRecordingSession session, int hdrSize, bool requeue)
        {
            foreach (nint pHdr in session.HdrPtrs)
            {
                var hdr = Marshal.PtrToStructure<WAVEHDR>(pHdr);
                if ((hdr.dwFlags & WHDR_DONE) == 0) continue;

                if (hdr.dwBytesRecorded > 0 && hdr.lpData != nint.Zero)
                {
                    byte[] tmp = new byte[hdr.dwBytesRecorded];
                    Marshal.Copy(hdr.lpData, tmp, 0, tmp.Length);
                    session.PcmStream.Write(tmp, 0, tmp.Length);
                    if (requeue) PushMicPcmLoudness(tmp);
                }

                // Clear dwBytesRecorded before re-queueing (or to prevent double-draining on final pass)
                hdr.dwBytesRecorded = 0;
                if (requeue && session.HWaveIn != nint.Zero)
                {
                    hdr.dwFlags &= ~WHDR_DONE;
                    Marshal.StructureToPtr(hdr, pHdr, false);
                    _ = waveInAddBuffer(session.HWaveIn, pHdr, (uint)hdrSize);
                }
                else
                {
                    Marshal.StructureToPtr(hdr, pHdr, false);
                }
            }
        }

        private static void CleanupNativeWaveIn(nint hWaveIn, List<nint> hdrPtrs, List<GCHandle> bufHandles)
        {
            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            if (hWaveIn != nint.Zero)
            {
                try { _ = waveInStop(hWaveIn); } catch { }
                try { _ = waveInReset(hWaveIn); } catch { }
                foreach (nint pHdr in hdrPtrs)
                {
                    try { _ = waveInUnprepareHeader(hWaveIn, pHdr, (uint)hdrSize); } catch { }
                }
                try { _ = waveInClose(hWaveIn); } catch { }
            }

            foreach (nint pHdr in hdrPtrs)
            {
                if (pHdr != nint.Zero)
                {
                    try { Marshal.FreeHGlobal(pHdr); } catch { }
                }
            }
            hdrPtrs.Clear();

            foreach (var gh in bufHandles)
            {
                if (gh.IsAllocated)
                {
                    try { gh.Free(); } catch { }
                }
            }
            bufHandles.Clear();
        }

        /// <summary>
        /// Always uses the current Windows default recording device (WAVE_MAPPER) without excluding
        /// any user or remote microphone (such as UU Remote).
        /// </summary>
        private static uint ResolveDefaultMicDeviceId() => unchecked((uint)-1); // WAVE_MAPPER

        // =========================================================================
        // Internal Helpers: WinMM Blocking Playback, MediaTranscoder, WAV Parser
        // =========================================================================

        private static (bool Ok, string Error) PlayPcmBlocking(uint deviceId, PreparedPcmChunk chunk, CancellationToken ct)
        {
            short blockAlign = (short)(chunk.Channels * (chunk.BitsPerSample / 8));
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = (ushort)chunk.Channels,
                nSamplesPerSec = (uint)chunk.SampleRate,
                nAvgBytesPerSec = (uint)(chunk.SampleRate * blockAlign),
                nBlockAlign = (ushort)blockAlign,
                wBitsPerSample = (ushort)chunk.BitsPerSample,
                cbSize = 0
            };

            uint openRes = waveOutOpen(out nint hWaveOut, deviceId, ref fmt, nint.Zero, nint.Zero, 0);
            if (openRes != 0 || hWaveOut == nint.Zero)
            {
                return (false, $"打开播放设备失败 (MMRESULT={openRes})");
            }

            GCHandle pcmHandle = default;
            nint hdrPtr = nint.Zero;
            bool prepared = false;
            try
            {
                pcmHandle = GCHandle.Alloc(chunk.PcmData, GCHandleType.Pinned);
                var hdr = new WAVEHDR
                {
                    lpData = pcmHandle.AddrOfPinnedObject(),
                    dwBufferLength = (uint)chunk.PcmData.Length,
                    dwFlags = 0,
                    dwLoops = 0
                };

                int hdrSize = Marshal.SizeOf<WAVEHDR>();
                hdrPtr = Marshal.AllocHGlobal(hdrSize);
                Marshal.StructureToPtr(hdr, hdrPtr, false);

                uint prepRes = waveOutPrepareHeader(hWaveOut, hdrPtr, (uint)hdrSize);
                if (prepRes != 0) return (false, $"准备音频缓冲失败 (MMRESULT={prepRes})");
                prepared = true;

                uint writeRes = waveOutWrite(hWaveOut, hdrPtr, (uint)hdrSize);
                if (writeRes != 0) return (false, $"写入虚拟声卡音频流失败 (MMRESULT={writeRes})");

                const uint WHDR_DONE = 0x00000001;
                long maxWaitMs = (long)Math.Ceiling(chunk.DurationSeconds * 1000) + 6000;
                var sw = Stopwatch.StartNew();

                while (sw.ElapsedMilliseconds < maxWaitMs)
                {
                    if (ct.IsCancellationRequested || Win32WindowHelper.IsEscapePressed())
                    {
                        _ = waveOutReset(hWaveOut);
                        return (false, "语音播放已中止。");
                    }

                    var curHdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
                    if ((curHdr.dwFlags & WHDR_DONE) != 0) return (true, string.Empty);
                    Thread.Sleep(25);
                }

                _ = waveOutReset(hWaveOut);
                return (true, string.Empty);
            }
            finally
            {
                if (prepared && hdrPtr != nint.Zero)
                {
                    try { _ = waveOutUnprepareHeader(hWaveOut, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>()); } catch { }
                }
                if (hdrPtr != nint.Zero) Marshal.FreeHGlobal(hdrPtr);
                if (pcmHandle.IsAllocated) pcmHandle.Free();
                try { _ = waveOutClose(hWaveOut); } catch { }
            }
        }

        private static async Task<(bool Ok, string Error)> TranscodeToPcmWavAsync(string sourcePath, string destWavPath, CancellationToken ct)
        {
            try
            {
                string destDir = Path.GetDirectoryName(destWavPath)!;
                string destName = Path.GetFileName(destWavPath);
                StorageFile srcFile = await StorageFile.GetFileFromPathAsync(sourcePath).AsTask(ct);
                StorageFolder dstFolder = await StorageFolder.GetFolderFromPathAsync(destDir).AsTask(ct);
                StorageFile dstFile = await dstFolder.CreateFileAsync(destName, CreationCollisionOption.ReplaceExisting).AsTask(ct);

                var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.Medium);
                profile.Audio = AudioEncodingProperties.CreatePcm(24000, 1, 16);

                var transcoder = new MediaTranscoder();
                var prep = await transcoder.PrepareFileTranscodeAsync(srcFile, dstFile, profile).AsTask(ct);
                if (!prep.CanTranscode)
                {
                    return (false, $"系统无法解码该音频格式（原因：{prep.FailureReason}），建议使用 WAV/MP3/M4A/SILK 格式。");
                }

                await prep.TranscodeAsync().AsTask(ct);
                return (true, string.Empty);
            }
            catch (OperationCanceledException)
            {
                return (false, "音频转码已取消。");
            }
            catch (Exception ex)
            {
                return (false, $"系统音频转码失败：{ex.Message}");
            }
        }

        private static int AlignToBlock(int bytes, int blockAlign) =>
            blockAlign <= 1 ? bytes : (bytes / blockAlign) * blockAlign;

        internal static bool TryParsePcmWav(
            byte[] wav,
            out int sampleRate,
            out short channels,
            out short bitsPerSample,
            out byte[] pcmData)
        {
            sampleRate = 0;
            channels = 0;
            bitsPerSample = 0;
            pcmData = [];

            if (wav is null || wav.Length < 44) return false;
            if (!wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
                !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            {
                return false;
            }

            ushort audioFormat = 0;
            bool foundFmt = false;
            int offset = 12;
            byte[]? foundData = null;

            while (offset >= 0 && offset + 8 <= wav.Length)
            {
                ReadOnlySpan<byte> chunkIdSpan = wav.AsSpan(offset, 4);
                uint rawChunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(offset + 4, 4));
                ulong payloadStart = (ulong)offset + 8UL;
                ulong payloadEnd = payloadStart + rawChunkSize;

                if (payloadEnd > (ulong)wav.Length)
                {
                    return false;
                }

                int chunkSize = (int)rawChunkSize;
                int payloadOffset = (int)payloadStart;

                if (chunkIdSpan.SequenceEqual("fmt "u8) && chunkSize >= 16)
                {
                    audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(payloadOffset, 2));
                    channels = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(payloadOffset + 2, 2));
                    sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(payloadOffset + 4, 4));
                    bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(payloadOffset + 14, 2));
                    foundFmt = true;
                    if (foundData is not null) break;
                }
                else if (chunkIdSpan.SequenceEqual("data"u8))
                {
                    foundData = new byte[chunkSize];
                    Buffer.BlockCopy(wav, payloadOffset, foundData, 0, chunkSize);
                    if (foundFmt) break;
                }

                ulong nextOffset = payloadEnd + (rawChunkSize & 1u);
                if (nextOffset > (ulong)wav.Length || nextOffset > int.MaxValue)
                {
                    break;
                }
                offset = (int)nextOffset;
            }

            if (foundData is null || foundData.Length == 0 || sampleRate <= 0 || channels <= 0 || bitsPerSample <= 0) return false;

            if (audioFormat == 1 && (bitsPerSample == 16 || bitsPerSample == 8))
            {
                pcmData = foundData;
                return true;
            }

            if (audioFormat == 3 && bitsPerSample == 32 && foundData.Length >= 4)
            {
                int sampleCount = foundData.Length / 4;
                byte[] pcm16 = new byte[sampleCount * 2];
                for (int i = 0; i < sampleCount; i++)
                {
                    float f = Math.Clamp(BitConverter.ToSingle(foundData, i * 4), -1.0f, 1.0f);
                    short s = (short)Math.Round(f * 32767.0f);
                    BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), s);
                }
                bitsPerSample = 16;
                pcmData = pcm16;
                return true;
            }

            return false;
        }

        private static bool IsProcessElevated()
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        // =========================================================================
        // Windows Core Audio COM Interop (IMMDeviceEnumerator + IPolicyConfig)
        // =========================================================================

        private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
        private static readonly Guid CLSID_CPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
        private static readonly Guid IID_IPolicyConfig = new("F8679F50-850A-41CF-9C72-430F290290C8");
        private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        private const int eRender = 0;
        private const int eCapture = 1;
        private const uint DEVICE_STATE_ACTIVE = 0x00000001;
        private const int STGM_READ = 0;
        private const uint CLSCTX_ALL = 23;

        public static List<CoreAudioEndpointInfo> ListCoreAudioEndpoints(bool isCapture)
        {
            var result = new List<CoreAudioEndpointInfo>();
            IMMDeviceEnumerator? enumerator = null;
            IMMDeviceCollection? collection = null;
            try
            {
                Guid clsid = CLSID_MMDeviceEnumerator;
                Guid iid = IID_IMMDeviceEnumerator;
                if (CoCreateInstance(ref clsid, nint.Zero, CLSCTX_ALL, ref iid, out object obj) != 0 || obj is not IMMDeviceEnumerator en)
                {
                    return result;
                }
                enumerator = en;

                if (enumerator.EnumAudioEndpoints(isCapture ? eCapture : eRender, DEVICE_STATE_ACTIVE, out collection) != 0 || collection is null)
                {
                    return result;
                }

                if (collection.GetCount(out uint count) != 0) return result;
                var keywords = isCapture ? VirtualCaptureKeywords : VirtualPlaybackKeywords;

                for (uint i = 0; i < count; i++)
                {
                    IMMDevice? dev = null;
                    IPropertyStore? store = null;
                    try
                    {
                        if (collection.Item(i, out dev) != 0 || dev is null) continue;
                        if (dev.GetId(out string id) != 0 || string.IsNullOrWhiteSpace(id)) continue;

                        string name = id;
                        if (dev.OpenPropertyStore(STGM_READ, out store) == 0 && store is not null)
                        {
                            var key = PKEY_Device_FriendlyName;
                            if (store.GetValue(ref key, out PROPVARIANT pv) == 0)
                            {
                                try
                                {
                                    if (pv.vt == 31 && pv.ptr != nint.Zero) // VT_LPWSTR
                                    {
                                        name = Marshal.PtrToStringUni(pv.ptr) ?? id;
                                    }
                                }
                                finally
                                {
                                    _ = PropVariantClear(ref pv);
                                }
                            }
                        }

                        bool isVirt = keywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
                        result.Add(new CoreAudioEndpointInfo
                        {
                            Id = id,
                            Name = name,
                            IsCapture = isCapture,
                            IsVirtualCable = isVirt
                        });
                    }
                    finally
                    {
                        if (store is not null) try { Marshal.ReleaseComObject(store); } catch { }
                        if (dev is not null) try { Marshal.ReleaseComObject(dev); } catch { }
                    }
                }
            }
            catch { }
            finally
            {
                if (collection is not null) try { Marshal.ReleaseComObject(collection); } catch { }
                if (enumerator is not null) try { Marshal.ReleaseComObject(enumerator); } catch { }
            }
            return result;
        }

        private static Dictionary<int, string> SnapshotDefaultEndpoints(bool isCapture)
        {
            var dict = new Dictionary<int, string>(3);
            IMMDeviceEnumerator? enumerator = null;
            try
            {
                Guid clsid = CLSID_MMDeviceEnumerator;
                Guid iid = IID_IMMDeviceEnumerator;
                if (CoCreateInstance(ref clsid, nint.Zero, CLSCTX_ALL, ref iid, out object obj) != 0 || obj is not IMMDeviceEnumerator en)
                {
                    return dict;
                }
                enumerator = en;

                int flow = isCapture ? eCapture : eRender;
                for (int role = 0; role <= 2; role++)
                {
                    IMMDevice? dev = null;
                    try
                    {
                        if (enumerator.GetDefaultAudioEndpoint(flow, role, out dev) == 0 && dev is not null &&
                            dev.GetId(out string id) == 0 && !string.IsNullOrWhiteSpace(id))
                        {
                            dict[role] = id;
                        }
                    }
                    finally
                    {
                        if (dev is not null) try { Marshal.ReleaseComObject(dev); } catch { }
                    }
                }
            }
            catch { }
            finally
            {
                if (enumerator is not null) try { Marshal.ReleaseComObject(enumerator); } catch { }
            }
            return dict;
        }

        private static bool SetDefaultEndpointAllRoles(string deviceId)
        {
            var roles = new Dictionary<int, string>
            {
                [0] = deviceId, // eConsole
                [1] = deviceId, // eMultimedia
                [2] = deviceId  // eCommunications
            };
            return RestoreDefaultEndpoints(roles);
        }

        private static bool RestoreDefaultEndpoints(Dictionary<int, string> byRole)
        {
            if (byRole.Count == 0) return false;
            IPolicyConfig? policy = null;
            try
            {
                Guid clsid = CLSID_CPolicyConfigClient;
                Guid iid = IID_IPolicyConfig;
                if (CoCreateInstance(ref clsid, nint.Zero, CLSCTX_ALL, ref iid, out object obj) != 0 || obj is not IPolicyConfig pc)
                {
                    return false;
                }
                policy = pc;
                bool anyOk = false;
                foreach (var kv in byRole)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value) && policy.SetDefaultEndpoint(kv.Value, kv.Key) == 0)
                    {
                        anyOk = true;
                    }
                }
                return anyOk;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (policy is not null) try { Marshal.ReleaseComObject(policy); } catch { }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt;
            public ushort r1;
            public ushort r2;
            public ushort r3;
            public nint ptr;
            public nint ptr2;
        }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            [PreserveSig] int RegisterEndpointNotificationCallback(nint pClient);
            [PreserveSig] int UnregisterEndpointNotificationCallback(nint pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint pcDevices);
            [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, nint pActivationParams, out nint ppInterface);
            [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig] int GetState(out uint pdwState);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        }

        [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out nint ppFormat);
            [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out nint ppFormat);
            [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
            [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint pEndpointFormat, nint mixFormat);
            [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);
            [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref long pmftPeriod);
            [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out nint pMode);
            [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint mode);
            [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, ref PROPERTYKEY key, out PROPVARIANT pv);
            [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, ref PROPERTYKEY key, ref PROPVARIANT pv);
            [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int eRole);
            [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int bVisible);
        }

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(
            ref Guid rclsid,
            nint pUnkOuter,
            uint dwClsContext,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppv);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        // =========================================================================
        // WinMM waveOut & waveIn P/Invoke
        // =========================================================================

        private const uint CALLBACK_EVENT = 0x00050000;
        private const uint WHDR_DONE = 0x00000001;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WAVEOUTCAPSW
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
            public uint dwSupport;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public nint lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public nint dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public nint lpNext;
            public nint reserved;
        }

        [DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint waveOutGetDevCapsW(uint uDeviceID, out WAVEOUTCAPSW pwoc, uint cbwoc);
        [DllImport("winmm.dll")] private static extern uint waveOutOpen(out nint phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, nint dwCallback, nint dwInstance, uint fdwOpen);
        [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(nint hwo, nint pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveOutWrite(nint hwo, nint pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(nint hwo, nint pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveOutReset(nint hwo);
        [DllImport("winmm.dll")] private static extern uint waveOutClose(nint hwo);

        [DllImport("winmm.dll")] private static extern uint waveInOpen(out nint phwi, uint uDeviceID, ref WAVEFORMATEX pwfx, nint dwCallback, nint dwInstance, uint fdwOpen);
        [DllImport("winmm.dll")] private static extern uint waveInPrepareHeader(nint hwi, nint pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveInAddBuffer(nint hwi, nint pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveInStart(nint hwi);
        [DllImport("winmm.dll")] private static extern uint waveInStop(nint hwi);
        [DllImport("winmm.dll")] private static extern uint waveInReset(nint hwi);
        [DllImport("winmm.dll")] private static extern uint waveInUnprepareHeader(nint hwi, nint pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveInClose(nint hwi);
    }
}
