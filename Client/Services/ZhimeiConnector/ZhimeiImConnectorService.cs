using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;

namespace Client.Services.ZhimeiConnector
{
    public enum ImConnectorState
    {
        Stopped,
        CheckingAccount,
        Connecting,
        Authenticating,
        Running,
        PausedByEnvironment,
        AuthBlocked,
        Reconnecting
    }

    public sealed class ConnectorLogEntry
    {
        public DateTimeOffset Time { get; init; } = DateTimeOffset.Now;
        public string Level { get; init; } = "INFO"; // INFO / OK / WARN / ERR
        public string Category { get; init; } = "IM";
        public string Message { get; init; } = string.Empty;

        public string FormattedLine => $"[{Time:HH:mm:ss}] [{Level}] [{Category}] {Message}";
    }

    /// <summary>
    /// Direct Zhimei IM WebSocket Connector (Chapters 3-5 of 接口文档.md + 2026-11-29 spec):
    /// - Connects directly from our hookless EXE to Zhimei IM WebSocket (/platform/ws)
    /// - Enforces two-level licence (org_preset.json + config.json connector_key) and account binding
    /// - Collects current logged-in account ID &amp; avatar; halts cleanly on 2006 mismatch or account switch
    /// - Runs 30s ping/pong + 300s pong timeout + 90s event-loop stall detection + 5s..60s jittered reconnect
    /// - Runs 15s health patrol + 5-min steady wechat_ready_changed + Windows lock/RDP pause guard
    /// - Streams upstream messages + /files/upload OSS transfer with strict anti-echo &amp; history watermark
    /// - Executes serialized downlink text/image/file/video/@mention tasks with original_message_id dedupe &amp; receipts
    /// </summary>
    public sealed class ZhimeiImConnectorService : IDisposable
    {
        private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(300);
        private static readonly TimeSpan LoopStallThreshold = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan HealthPatrolInterval = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan SteadyReadyRefreshInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan PeriodicFullSyncInterval = TimeSpan.FromHours(24);
        private static readonly HttpClient UploadHttp = new() { Timeout = TimeSpan.FromSeconds(45) };
        private static readonly HttpClient DownloadHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

        private readonly object _lifecycleLock = new();
        private readonly object _logLock = new();
        private readonly LinkedList<ConnectorLogEntry> _logs = new();
        private readonly SemaphoreSlim _wsSendLock = new(1, 1);

        // Deduplication caches
        private readonly ConcurrentDictionary<string, DateTimeOffset> _processedDownlinkIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTimeOffset> _outboundEchoFingerprints = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _outboundMediaEchoTickets = new(StringComparer.OrdinalIgnoreCase);

        // Personal WeChat delta watcher baseline (prevents historical messages from flooding AI)
        private readonly Dictionary<string, long> _wxSessionWatermark = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _wxReportedExtIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Name, HashSet<string> Members)> _wxGroupSnapshots = new(StringComparer.OrdinalIgnoreCase);
        private long _wxConnectBaselineUnix;
        private bool _wxBaselineReady;

        private CancellationTokenSource? _runCts;
        private ClientWebSocket? _activeSocket;
        private Channel<ImDownlinkMessage>? _downlinkChannel;
        private DateTimeOffset _lastPingSentUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _lastPongReceivedUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _lastReadySentUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _lastFullSyncUtc = DateTimeOffset.MinValue;
        private bool _hasSentInitialReady;
        private bool _lastReportedReady;
        private string _lastReportedReadyReason = string.Empty;
        private string _simWsUrl = string.Empty;
        private string _simHttpBaseUrl = string.Empty;
        private string _simPlatform = "wechat";
        private bool _disposed;

        public ConnectorConfigService Config { get; } = new();

        public bool IsSimulationMode { get; private set; }
        public bool IsUsingOfflineMockIdentity { get; private set; }
        public ImConnectorState State { get; private set; } = ImConnectorState.Stopped;
        public bool IsRunning => State is not (ImConnectorState.Stopped or ImConnectorState.AuthBlocked);
        public string ConnectorId { get; private set; } = string.Empty;
        public int ActiveThirdAccountId { get; private set; }
        public string BoundPlatform { get; private set; } = "wechat";
        public string BoundAccountId { get; private set; } = string.Empty;
        public string BoundAccountName { get; private set; } = string.Empty;
        public string BoundAccountAvatarUrl { get; private set; } = string.Empty;
        public int TargetProcessPid { get; private set; }
        public long LastPingRttMs { get; private set; } = -1;
        public DateTimeOffset? LastPongUtc => _lastPongReceivedUtc > DateTimeOffset.MinValue ? _lastPongReceivedUtc : null;
        public bool LastWeChatReady => _lastReportedReady;
        public string EnvironmentStatusText { get; private set; } = "待检测";
        public string LastError { get; private set; } = string.Empty;
        public long UpstreamSentCount { get; private set; }
        public long DownlinkExecutedCount { get; private set; }
        public long DownlinkFailedCount { get; private set; }

        private string EffectiveRunPlatform => IsSimulationMode ? _simPlatform : Config.EffectivePlatform;
        private string EffectiveRunWsUrl => IsSimulationMode ? _simWsUrl : Config.EffectiveImWsUrl;
        private string EffectiveRunHttpBaseUrl => IsSimulationMode ? _simHttpBaseUrl : Config.EffectiveImHttpBaseUrl;
        private string EffectiveRunConnectorKey => IsSimulationMode ? "sim_local_test_key" : Config.Local.ConnectorKey;
        private string EffectiveRunOrgLicence => IsSimulationMode ? "sim_local_org_key" : Config.EffectiveOrgLicence;

        public string StateText => State switch
        {
            ImConnectorState.Stopped => "已停止",
            ImConnectorState.CheckingAccount => "检测登录账号中...",
            ImConnectorState.Connecting => IsSimulationMode ? "连接模拟 IM 中..." : "连接智美 IM 中...",
            ImConnectorState.Authenticating => "授权校验中...",
            ImConnectorState.Running => IsSimulationMode ? "模拟联调中（本地模拟 IM）" : "运行中（已连智美 IM）",
            ImConnectorState.PausedByEnvironment => "已暂停（桌面锁屏/窗口不可用）",
            ImConnectorState.AuthBlocked => "授权拦截已停用",
            ImConnectorState.Reconnecting => "断线重连中...",
            _ => "未知状态"
        };

        public event Action? StateChanged;
        public event Action<ConnectorLogEntry>? LogAdded;

        public IReadOnlyList<ConnectorLogEntry> GetRecentLogs()
        {
            lock (_logLock) return _logs.ToList();
        }

        public void ClearLogs()
        {
            lock (_logLock) _logs.Clear();
        }

        public string ExportLogsToFile(string? targetPath = null)
        {
            string path = string.IsNullOrWhiteSpace(targetPath)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "weixinORC",
                    $"connector_logs_{DateTime.Now:yyyyMMdd_HHmmss}.log")
                : targetPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var lines = GetRecentLogs().Reverse().Select(l => l.FormattedLine);
            File.WriteAllLines(path, lines, Encoding.UTF8);
            return path;
        }

        public void StartIfConfigured()
        {
            if (Config.Local.AutoStartConnector && !string.IsNullOrWhiteSpace(Config.Local.ConnectorKey))
            {
                Start();
            }
        }

        public void Start()
        {
            if (IsSimulationMode)
            {
                Stop("switch_to_production");
            }

            lock (_lifecycleLock)
            {
                if (_disposed) return;
                if (_runCts is not null && !_runCts.IsCancellationRequested) return;

                Config.Load();
                if (string.IsNullOrWhiteSpace(Config.Local.ConnectorKey))
                {
                    LastError = "请先填写账号 licence（connector_key）并保存，再点击运行。";
                    SetState(ImConnectorState.Stopped);
                    AddLog("WARN", "AUTH", LastError);
                    return;
                }

                IsSimulationMode = false;
                IsUsingOfflineMockIdentity = false;
                _simWsUrl = string.Empty;
                _simHttpBaseUrl = string.Empty;
                LastError = string.Empty;
                BoundPlatform = Config.EffectivePlatform;
                _wxBaselineReady = false;
                _wxSessionWatermark.Clear();
                _wxGroupSnapshots.Clear();
                _runCts = new CancellationTokenSource();
                var ct = _runCts.Token;

                AppServices.WeComSync.EventDetected -= OnWeComEventDetected;
                AppServices.WeComSync.EventDetected += OnWeComEventDetected;
                if (BoundPlatform == "wechat_work")
                {
                    AppServices.WeComSync.StartWatching();
                }

                SetState(ImConnectorState.CheckingAccount);
                AddLog("INFO", "SYS",
                    $"启动智美 IM 连接器（平台={BoundPlatform}，账号 licence={ConnectorConfigService.MaskSecret(Config.Local.ConnectorKey)}，机构 licence={ConnectorConfigService.MaskSecret(Config.EffectiveOrgLicence)}）");

                _ = Task.Run(() => RunMainReconnectLoopAsync(ct), ct);
            }
        }

        public void StartSimulated(string wsUrl, string httpBaseUrl, string platform)
        {
            if (IsRunning)
            {
                Stop("switch_to_simulation");
            }

            lock (_lifecycleLock)
            {
                if (_disposed) return;
                if (_runCts is not null && !_runCts.IsCancellationRequested) return;

                IsSimulationMode = true;
                IsUsingOfflineMockIdentity = false;
                _simWsUrl = (wsUrl ?? string.Empty).Trim();
                _simHttpBaseUrl = (httpBaseUrl ?? string.Empty).Trim().TrimEnd('/');
                _simPlatform = ConnectorConfigService.NormalizePlatform(platform);
                LastError = string.Empty;
                BoundPlatform = _simPlatform;
                _wxBaselineReady = false;
                _wxSessionWatermark.Clear();
                _wxGroupSnapshots.Clear();
                _runCts = new CancellationTokenSource();
                var ct = _runCts.Token;

                AppServices.WeComSync.EventDetected -= OnWeComEventDetected;
                AppServices.WeComSync.EventDetected += OnWeComEventDetected;
                if (BoundPlatform == "wechat_work")
                {
                    AppServices.WeComSync.StartWatching();
                }

                SetState(ImConnectorState.CheckingAccount);
                AddLog("INFO", "SIM",
                    $"启动本地模拟接入联调（平台={BoundPlatform}，目标={_simWsUrl}，不修改生产 config.json）");

                _ = Task.Run(() => RunMainReconnectLoopAsync(ct), ct);
            }
        }

        public async Task<(bool Ok, string Message)> SendSimulatedUpstreamMessageAsync(
            string externalId,
            string targetType,
            string contentType,
            string textContent,
            string? localFilePath,
            string senderType,
            string? senderExternalId = null,
            IReadOnlyList<string>? atList = null,
            CancellationToken ct = default)
        {
            if (!IsSimulationMode)
            {
                return (false, "仅允许在「模拟测试系统」模式下发送模拟上行消息，避免污染正式生产服务端。");
            }
            var ws = _activeSocket;
            if (ws is null || ws.State != WebSocketState.Open || State != ImConnectorState.Running)
            {
                return (false, "模拟连接器尚未建连成功，请先启动模拟接入。");
            }

            string cleanExt = (externalId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanExt))
            {
                return (false, "请选择或填写会话目标 ID（external_id）。");
            }

            string cleanTargetType = string.Equals(targetType, "group", StringComparison.OrdinalIgnoreCase) ? "group" : "person";
            string cleanContentType = ZhimeiImProtocol.NormalizeContentType(contentType);

            string finalContent = (textContent ?? string.Empty).Trim();
            ImUploadFileResult? uploaded = null;
            int audioDurationSec = 0;

            if (cleanContentType != "text")
            {
                if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
                {
                    return (false, $"当前上行类型为 {cleanContentType}，请先选择一个本地测试文件。");
                }
                byte[] bytes = await File.ReadAllBytesAsync(localFilePath, ct);
                string fileName = Path.GetFileName(localFilePath);
                string mime = ZhimeiImProtocol.GuessMimeType(fileName, bytes);
                if (cleanContentType == "audio")
                {
                    audioDurationSec = EstimateWavDurationSeconds(bytes);
                }
                uploaded = await UploadFileBytesAsync(bytes, fileName, mime, ct);
                if (!uploaded.Success)
                {
                    return (false, $"模拟上行文件上传失败：{uploaded.ErrorMessage}");
                }
                finalContent = uploaded.FileUrl;
            }
            else if (string.IsNullOrWhiteSpace(finalContent))
            {
                return (false, "请输入要模拟上行的文本消息内容。");
            }

            string cleanSenderType = string.Equals(senderType, "user", StringComparison.OrdinalIgnoreCase) ? "user" : "customer";
            string msgId = $"sim_up_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

            // Reuse canonical local contact_info serializer for realistic payload
            Action<Utf8JsonWriter>? writeContact = cleanTargetType == "person"
                ? BuildLocalContactInfoWriter(BoundPlatform, cleanExt)
                : null;

            byte[] frame = ZhimeiImProtocol.BuildUpstreamMessage(
                externalId: cleanExt,
                targetType: cleanTargetType,
                content: finalContent,
                contentType: cleanContentType,
                thirdPartyMsgId: msgId,
                senderType: cleanSenderType,
                senderExternalId: cleanTargetType == "group" ? (string.IsNullOrWhiteSpace(senderExternalId) ? "sim_member_001" : senderExternalId.Trim()) : null,
                atList: atList,
                timestamp: DateTimeOffset.UtcNow,
                writeContactInfo: writeContact,
                writeContentAttributes: uploaded is null || !uploaded.Success
                    ? null
                    : w => ZhimeiImProtocol.WriteMediaContentAttributes(w, uploaded, durationSeconds: audioDurationSec),
                writeExtra: w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("simulated_test", true);
                    w.WriteString("platform", BoundPlatform);
                    w.WriteEndObject();
                },
                connectorId: ConnectorId,
                thirdAccountId: ActiveThirdAccountId);

            if (!await SendWsFrameSafeAsync(ws, frame, ct))
            {
                return (false, "发送模拟上行 WebSocket 帧失败。");
            }

            UpstreamSentCount++;
            AddLog("OK", "SIM-UP", $"已发送模拟上行消息 id={msgId} ({cleanContentType}) -> {cleanTargetType}:{cleanExt}");
            StateChanged?.Invoke();
            return (true, uploaded is not null
                ? $"已上传文件并推送模拟上行消息 {msgId}，请查看下方抓包与服务端 ACK。"
                : $"已推送模拟上行消息 {msgId}，请查看下方抓包与服务端 ACK。");
        }

        private Action<Utf8JsonWriter>? BuildLocalContactInfoWriter(string platform, string externalId)
        {
            if (platform == "wechat_work")
            {
                var reader = AppServices.WeComSync.GetReaderForAccount(BoundAccountId) ?? AppServices.WeComSync.ActiveReader;
                var peer = reader?.FindUser(externalId);
                return peer is null ? null : w =>
                {
                    w.WriteStartObject();
                    w.WriteString("name", peer.Name);
                    w.WriteString("remark", peer.Remark);
                    w.WriteString("notes", peer.Description);
                    w.WriteString("avatar_url", peer.AvatarUrl);
                    w.WriteString("phone", peer.Phone);
                    w.WriteNumber("gender", peer.Gender);
                    w.WriteEndObject();
                };
            }

            var wxPeer = AppServices.WeChat4Sync.ActiveReader?.FindContact(externalId);
            return wxPeer is null ? null : w =>
            {
                w.WriteStartObject();
                w.WriteString("name", wxPeer.NickName);
                w.WriteString("remark", wxPeer.Remark);
                w.WriteString("notes", wxPeer.Description);
                w.WriteString("avatar_url", wxPeer.AvatarUrl);
                w.WriteString("phone", wxPeer.Phone);
                w.WriteNumber("gender", wxPeer.Gender == "男" ? 1 : wxPeer.Gender == "女" ? 2 : 0);
                w.WriteEndObject();
            };
        }

        private static int EstimateWavDurationSeconds(byte[] wavBytes)
        {
            if (wavBytes.Length < 44) return 0;
            if (wavBytes[0] == (byte)'R' && wavBytes[1] == (byte)'I' && wavBytes[2] == (byte)'F' && wavBytes[3] == (byte)'F' &&
                wavBytes[8] == (byte)'W' && wavBytes[9] == (byte)'A' && wavBytes[10] == (byte)'V' && wavBytes[11] == (byte)'E')
            {
                int byteRate = BitConverter.ToInt32(wavBytes, 28);
                if (byteRate > 0)
                {
                    return Math.Max(1, (int)Math.Round((wavBytes.Length - 44.0) / byteRate));
                }
            }
            return 0;
        }

        public void Stop(string reason = "connector_stopped")
        {
            CancellationTokenSource? cts;
            ClientWebSocket? ws;
            lock (_lifecycleLock)
            {
                AppServices.WeComSync.EventDetected -= OnWeComEventDetected;
                cts = _runCts;
                _runCts = null;
                ws = _activeSocket;
                _activeSocket = null;
            }

            if (ws is not null && ws.State == WebSocketState.Open)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var closeCts = new CancellationTokenSource(CloseTimeout);
                        byte[] readyFalse = ZhimeiImProtocol.BuildWeChatReadyChanged(
                            false, reason, BoundAccountId, ConnectorId, ActiveThirdAccountId);
                        await SendWsFrameSafeAsync(ws, readyFalse, closeCts.Token);
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, closeCts.Token);
                    }
                    catch { }
                    finally { try { ws.Dispose(); } catch { } }
                });
            }

            try { cts?.Cancel(); } catch { }
            try { cts?.Dispose(); } catch { }

            bool wasSim = IsSimulationMode;
            IsSimulationMode = false;
            IsUsingOfflineMockIdentity = false;
            ConnectorId = string.Empty;
            LastPingRttMs = -1;
            _lastReportedReady = false;
            if (wasSim && AppServices.MockImServer.IsRunning)
            {
                try { AppServices.MockImServer.Stop(); } catch { }
            }
            SetState(ImConnectorState.Stopped);
            AddLog("INFO", "SYS", $"连接器已停止（{reason}）。");
        }

        public async Task<(bool Ok, string Message)> ManualTriggerFullSyncAsync(CancellationToken ct = default)
        {
            if (State != ImConnectorState.Running || _activeSocket is null || _activeSocket.State != WebSocketState.Open)
            {
                return (false, "连接器当前未处于运行连接状态，无法触发同步。");
            }
            try
            {
                await ExecuteInitialAndFullSyncAsync(_activeSocket, ct);
                return (true, "已向智美 IM 上报账号资料、群列表与联系人快照。");
            }
            catch (Exception ex)
            {
                return (false, $"同步失败：{ex.Message}");
            }
        }

        // =========================================================================
        // Main Lifecycle & Exponential Backoff Reconnect Loop
        // =========================================================================

        private async Task RunMainReconnectLoopAsync(CancellationToken ct)
        {
            int attempt = 0;
            var rng = new Random();

            while (!ct.IsCancellationRequested)
            {
                bool immediateReconnect = false;
                try
                {
                    // Step 1: Collect currently logged-in WeChat / WeCom identity & avatar
                    SetState(ImConnectorState.CheckingAccount);
                    var identity = await CollectCurrentPlatformIdentityAsync(ct);
                    if (!identity.Found)
                    {
                        LastError = identity.Message;
                        EnvironmentStatusText = identity.Message;
                        AddLog("WARN", "ACCT", identity.Message);
                        await DelayWithJitterAsync(5, rng, ct);
                        continue;
                    }

                    BoundPlatform = identity.Platform;
                    BoundAccountId = identity.ThirdPartyUserId;
                    BoundAccountName = identity.DisplayName;
                    BoundAccountAvatarUrl = identity.AvatarUrl;
                    TargetProcessPid = identity.Pid;
                    LastError = string.Empty;
                    StateChanged?.Invoke();

                    // If local avatar only exists as raw bytes (e.g. head_image.db), upload to /files/upload best-effort
                    if (string.IsNullOrWhiteSpace(BoundAccountAvatarUrl) && identity.AvatarBytes is { Length: > 0 })
                    {
                        var up = await UploadFileBytesAsync(identity.AvatarBytes, "self_avatar.jpg", "image/jpeg", ct);
                        if (up.Success)
                        {
                            BoundAccountAvatarUrl = up.FileUrl;
                            AddLog("INFO", "AUTH", "已上传当前登录账号头像用于授权校验。");
                        }
                    }

                    // Step 2: Optional independent pre-auth HTTP check (skipped in local simulation mode)
                    int effectiveThirdAccountId = IsSimulationMode ? 99001 : Config.Local.ThirdAccountId;
                    string preAuthUrl = IsSimulationMode ? string.Empty : Config.EffectivePreAuthHttpUrl;
                    if (!string.IsNullOrWhiteSpace(preAuthUrl))
                    {
                        var pre = await RunOptionalPreAuthHttpAsync(preAuthUrl, identity, BoundAccountAvatarUrl, ct);
                        if (!pre.Allowed)
                        {
                            LastError = pre.Message;
                            AddLog("ERR", "AUTH", $"前置授权校验拒绝：{pre.Message}");
                            if (pre.IsFatal)
                            {
                                SetState(ImConnectorState.AuthBlocked);
                                return;
                            }
                            await DelayWithJitterAsync(ComputeBackoffSec(++attempt), rng, ct);
                            continue;
                        }
                        if (pre.ThirdAccountId > 0)
                        {
                            effectiveThirdAccountId = pre.ThirdAccountId;
                        }
                    }

                    // Step 3: Open WebSocket & authenticate (Chapter 3.1)
                    SetState(attempt == 0 ? ImConnectorState.Connecting : ImConnectorState.Reconnecting);
                    string fullWsUrl = ZhimeiImProtocol.BuildAuthWebSocketUrl(
                        baseWsUrl: EffectiveRunWsUrl,
                        thirdAccountId: effectiveThirdAccountId,
                        connectorKey: EffectiveRunConnectorKey,
                        thirdPartyUserId: BoundAccountId,
                        platform: BoundPlatform,
                        version: Config.OrgPreset.ConnectorVersion,
                        connectorInstanceId: Config.Local.ConnectorInstanceId,
                        orgLicence: EffectiveRunOrgLicence,
                        orgLicenceFieldName: Config.OrgPreset.OrgLicenceFieldName,
                        avatarUrl: BoundAccountAvatarUrl,
                        avatarFieldName: Config.OrgPreset.AvatarFieldName);

                    AddLog("INFO", "WS", $"正在握手连接：{ZhimeiImProtocol.MaskAuthUrlForLog(fullWsUrl)}");

                    using var ws = new ClientWebSocket();
                    ws.Options.KeepAliveInterval = TimeSpan.Zero; // We manage explicit protocol ping/pong
                    using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        hsCts.CancelAfter(HandshakeTimeout);
                        await ws.ConnectAsync(new Uri(fullWsUrl), hsCts.Token);
                    }

                    SetState(ImConnectorState.Authenticating);
                    var auth = await WaitForAuthResponseAsync(ws, ct);
                    if (!auth.Success)
                    {
                        LastError = auth.Message;
                        AddLog("ERR", "AUTH", auth.Message);
                        try
                        {
                            using var cc = new CancellationTokenSource(CloseTimeout);
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "auth_failed", cc.Token);
                        }
                        catch { }

                        if (auth.IsFatalStop)
                        {
                            SetState(ImConnectorState.AuthBlocked);
                            return;
                        }

                        await DelayWithJitterAsync(ComputeBackoffSec(++attempt), rng, ct);
                        continue;
                    }

                    // Auth succeeded! Persist binding metadata cleanly (never overwrite production config.json in simulation mode)
                    attempt = 0;
                    ConnectorId = auth.ConnectorId;
                    ActiveThirdAccountId = auth.ThirdAccountId > 0 ? auth.ThirdAccountId : effectiveThirdAccountId;
                    if (!IsSimulationMode)
                    {
                        if (ActiveThirdAccountId > 0) Config.Local.ThirdAccountId = ActiveThirdAccountId;
                        Config.Local.LastBoundThirdPartyUserId = BoundAccountId;
                        Config.Local.LastBoundDisplayName = BoundAccountName;
                        Config.Local.LastBoundAvatarUrl = BoundAccountAvatarUrl;
                        Config.Save();
                    }

                    lock (_lifecycleLock) _activeSocket = ws;
                    _lastPongReceivedUtc = DateTimeOffset.UtcNow;
                    _lastPingSentUtc = DateTimeOffset.MinValue;
                    _hasSentInitialReady = false;
                    _lastReadySentUtc = DateTimeOffset.MinValue;
                    _downlinkChannel = Channel.CreateUnbounded<ImDownlinkMessage>(new UnboundedChannelOptions
                    {
                        SingleReader = true,
                        SingleWriter = false
                    });

                    SetState(ImConnectorState.Running);
                    AddLog("OK", "AUTH", $"智美 IM 认证通过（connector_id={ConnectorId}, third_account_id={ActiveThirdAccountId}, 账号={BoundAccountName}）");

                    // Step 4: Run concurrent session workers until disconnect, pong timeout, stall, or account switch
                    using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var reconnectReason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

                    var recvTask = ReceiveLoopAsync(ws, sessionCts.Token, reason => reconnectReason.TrySetResult(reason));
                    var pingTask = PingAndWatchdogLoopAsync(ws, sessionCts.Token, reason => reconnectReason.TrySetResult(reason));
                    var healthTask = HealthAndSyncPatrolLoopAsync(ws, sessionCts.Token, reason => reconnectReason.TrySetResult(reason));
                    var deltaTask = BoundPlatform == "wechat"
                        ? PersonalWeChatDeltaWatcherAsync(ws, sessionCts.Token)
                        : Task.Delay(Timeout.Infinite, sessionCts.Token);
                    var downlinkTask = DownlinkWorkerLoopAsync(ws, _downlinkChannel.Reader, sessionCts.Token);

                    // Wait for ANY critical trigger (receive ended / pong timeout / loop stall / account switched)
                    await Task.WhenAny(recvTask, pingTask, healthTask, reconnectReason.Task);

                    string stopTrigger = reconnectReason.Task.IsCompletedSuccessfully
                        ? reconnectReason.Task.Result
                        : "connection_closed";

                    immediateReconnect = stopTrigger is "pong_timeout" or "ping_send_failed" or "event_loop_stall" or "account_switched";

                    try { sessionCts.Cancel(); } catch { }
                    _downlinkChannel.Writer.TryComplete();
                    try
                    {
                        await Task.WhenAll(
                            SuppressCancelAsync(recvTask),
                            SuppressCancelAsync(pingTask),
                            SuppressCancelAsync(healthTask),
                            SuppressCancelAsync(deltaTask),
                            SuppressCancelAsync(downlinkTask));
                    }
                    catch { }

                    lock (_lifecycleLock)
                    {
                        if (ReferenceEquals(_activeSocket, ws)) _activeSocket = null;
                    }

                    if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        try
                        {
                            using var closeCts = new CancellationTokenSource(CloseTimeout);
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, stopTrigger, closeCts.Token);
                        }
                        catch { }
                    }

                    if (ct.IsCancellationRequested) break;
                    AddLog("WARN", "WS", $"会话已断开（原因={stopTrigger}），{(immediateReconnect ? "立即重连..." : "按退避策略重连...")}");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    AddLog("ERR", "WS", $"连接异常：{ex.Message}");
                }

                if (ct.IsCancellationRequested) break;
                SetState(ImConnectorState.Reconnecting);
                if (!immediateReconnect)
                {
                    int waitSec = ComputeBackoffSec(++attempt);
                    await DelayWithJitterAsync(waitSec, rng, ct);
                }
                else
                {
                    await Task.Delay(500, ct);
                }
            }
        }

        private static int ComputeBackoffSec(int attempt)
        {
            double raw = 5.0 * Math.Pow(2.0, Math.Clamp(attempt - 1, 0, 5));
            return (int)Math.Min(60.0, Math.Max(5.0, raw));
        }

        private static Task DelayWithJitterAsync(int baseSec, Random rng, CancellationToken ct)
        {
            double jitterFactor = 0.8 + rng.NextDouble() * 0.4; // +-20%
            int ms = Math.Max(1000, (int)Math.Round(baseSec * 1000.0 * jitterFactor));
            return Task.Delay(ms, ct);
        }

        private static async Task SuppressCancelAsync(Task task)
        {
            try { await task; }
            catch (OperationCanceledException) { }
            catch { }
        }

        // =========================================================================
        // Account Identity, Avatar & Optional Pre-Auth
        // =========================================================================

        private sealed record PlatformIdentity(
            bool Found,
            string Platform,
            string ThirdPartyUserId,
            string DisplayName,
            string AvatarUrl,
            byte[]? AvatarBytes,
            int Pid,
            string Message);

        private async Task<PlatformIdentity> CollectCurrentPlatformIdentityAsync(CancellationToken ct)
        {
            string platform = EffectiveRunPlatform;
            PlatformIdentity resolved;
            if (platform == "wechat_work")
            {
                int pid = WeComPaths.GetPrimaryWXWorkPid();
                var snap = await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false, ct: ct);
                var reader = AppServices.WeComSync.ActiveReader;
                if (reader is null || string.IsNullOrWhiteSpace(reader.AccountId))
                {
                    resolved = new PlatformIdentity(false, platform, "", "", "", null, pid,
                        pid > 0 ? "企业微信已运行，但尚未读取到已登录账号资料（请等待加载或刷新）。" : "未检测到运行中的企业微信（WXWork.exe），请先登录企业微信。");
                }
                else if (pid <= 0)
                {
                    resolved = new PlatformIdentity(false, platform, reader.AccountId, reader.SelfUser?.DisplayName ?? reader.AccountId,
                        reader.SelfUser?.AvatarUrl ?? string.Empty, null, 0,
                        "未检测到运行中的企业微信进程，请先启动并登录企业微信。");
                }
                else
                {
                    resolved = new PlatformIdentity(
                        true,
                        platform,
                        reader.AccountId,
                        reader.SelfUser?.DisplayName ?? reader.AccountId,
                        reader.SelfUser?.AvatarUrl ?? string.Empty,
                        null,
                        pid,
                        "OK");
                }
            }
            else
            {
                var procs = WeChat4Paths.FindWeixinProcesses();
                int pid = procs.Count > 0 ? procs[0].Pid : 0;
                if (pid <= 0)
                {
                    resolved = new PlatformIdentity(false, platform, "", "", "", null, 0,
                        "未检测到运行中的个人微信进程（Weixin.exe），请先登录个人微信。");
                }
                else
                {
                    var snap = await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false, ct: ct);
                    var reader = AppServices.WeChat4Sync.ActiveReader;
                    if (!snap.Success || reader is null || string.IsNullOrWhiteSpace(reader.SelfWxid))
                    {
                        resolved = new PlatformIdentity(false, platform, "", "", "", null, pid,
                            $"个人微信已运行 (PID={pid})，但尚未解析到登录账号 wx_id：{snap.ErrorMessage}");
                    }
                    else
                    {
                        string avatarUrl = reader.SelfContact?.AvatarUrl ?? string.Empty;
                        byte[]? avatarBytes = null;
                        if (string.IsNullOrWhiteSpace(avatarUrl))
                        {
                            try { avatarBytes = await reader.TryGetAvatarBytesAsync(reader.SelfWxid, ct); } catch { }
                        }

                        resolved = new PlatformIdentity(
                            true,
                            platform,
                            reader.SelfWxid,
                            reader.SelfContact?.DisplayName ?? reader.SelfWxid,
                            avatarUrl,
                            avatarBytes,
                            pid,
                            "OK");
                    }
                }
            }

            if (resolved.Found)
            {
                IsUsingOfflineMockIdentity = false;
                return resolved;
            }

            // In simulation mode, fall back gracefully to a protocol-only mock identity when desktop WeChat/WeCom isn't running
            if (IsSimulationMode)
            {
                IsUsingOfflineMockIdentity = true;
                string fallbackId = !string.IsNullOrWhiteSpace(resolved.ThirdPartyUserId)
                    ? resolved.ThirdPartyUserId
                    : (platform == "wechat_work" ? "sim_wecom_user_001" : "sim_wxid_local_001");
                string fallbackName = !string.IsNullOrWhiteSpace(resolved.DisplayName)
                    ? $"{resolved.DisplayName}（离线模拟）"
                    : (platform == "wechat_work" ? "模拟企微测试号（未运行企微）" : "模拟微信测试号（未运行微信）");
                return new PlatformIdentity(true, platform, fallbackId, fallbackName, resolved.AvatarUrl, null, 0, "SIM_OFFLINE");
            }

            return resolved;
        }

        private async Task<(bool Allowed, int ThirdAccountId, bool IsFatal, string Message)> RunOptionalPreAuthHttpAsync(
            string url,
            PlatformIdentity id,
            string avatarUrl,
            CancellationToken ct)
        {
            try
            {
                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString(Config.OrgPreset.OrgLicenceFieldName, Config.EffectiveOrgLicence);
                    w.WriteString("connector_key", Config.Local.ConnectorKey);
                    w.WriteString("third_party_user_id", id.ThirdPartyUserId);
                    w.WriteString("platform", id.Platform);
                    w.WriteString(Config.OrgPreset.AvatarFieldName, avatarUrl);
                    w.WriteString("nick_name", id.DisplayName);
                    w.WriteString("connector_instance_id", Config.Local.ConnectorInstanceId);
                    w.WriteEndObject();
                }

                using var content = new ByteArrayContent(ms.ToArray());
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var resp = await UploadHttp.PostAsync(url, content, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);

                if (!resp.IsSuccessStatusCode)
                {
                    return (false, 0, (int)resp.StatusCode is 401 or 403, $"HTTP {(int)resp.StatusCode}: {body}");
                }

                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                var data = r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : r;
                int errCode = ZhimeiImProtocol.GetInt(data, "error_code", ZhimeiImProtocol.GetInt(r, "error_code"));
                bool ok = !r.TryGetProperty("success", out var okEl) || okEl.ValueKind != JsonValueKind.False;
                if (!ok || errCode > 0)
                {
                    var (desc, fatal) = ZhimeiImProtocol.ClassifyAuthError(errCode, ZhimeiImProtocol.GetStr(data, "reason", ZhimeiImProtocol.GetStr(r, "message")));
                    return (false, 0, fatal, desc);
                }

                int tid = ZhimeiImProtocol.GetInt(data, "third_account_id", ZhimeiImProtocol.GetInt(r, "third_account_id"));
                return (true, tid, false, "OK");
            }
            catch (Exception ex)
            {
                return (false, 0, false, $"前置校验请求异常：{ex.Message}");
            }
        }

        private async Task<ImAuthResult> WaitForAuthResponseAsync(ClientWebSocket ws, CancellationToken ct)
        {
            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            authCts.CancelAfter(HandshakeTimeout);
            string? raw = await ReceiveTextMessageAsync(ws, authCts.Token);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new ImAuthResult { Success = false, Message = "服务端在认证响应前关闭了连接。" };
            }
            using var doc = JsonDocument.Parse(raw);
            var parsed = ZhimeiImProtocol.TryParseAuthFrame(doc.RootElement);
            return parsed ?? new ImAuthResult { Success = false, Message = $"收到非预期首帧：{raw[..Math.Min(raw.Length, 200)]}" };
        }

        // =========================================================================
        // Receive, Ping/Watchdog, Health Patrol & Account Switch Detection
        // =========================================================================

        private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct, Action<string> requestReconnect)
        {
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    string? raw = await ReceiveTextMessageAsync(ws, ct);
                    if (raw is null)
                    {
                        requestReconnect("server_closed");
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    HandleIncomingFrame(ws, raw, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AddLog("WARN", "WS", $"接收循环中断：{ex.Message}");
                requestReconnect("receive_error");
            }
        }

        private void HandleIncomingFrame(ClientWebSocket ws, string rawJson, CancellationToken ct)
        {
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                string type = ZhimeiImProtocol.GetStr(root, "type").ToLowerInvariant();

                switch (type)
                {
                    case "ping":
                    {
                        byte[] pong = ZhimeiImProtocol.BuildPong(ConnectorId, ActiveThirdAccountId);
                        _ = SendWsFrameSafeAsync(ws, pong, ct);
                        return;
                    }
                    case "pong":
                    {
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        _lastPongReceivedUtc = now;
                        if (_lastPingSentUtc > DateTimeOffset.MinValue)
                        {
                            LastPingRttMs = Math.Max(0, (long)(now - _lastPingSentUtc).TotalMilliseconds);
                        }
                        StateChanged?.Invoke();
                        return;
                    }
                    case "message_sent":
                    {
                        var data = root.TryGetProperty("data", out var d) ? d : root;
                        string oid = ZhimeiImProtocol.GetStr(data, "original_message_id");
                        AddLog("OK", "ACK", $"上行消息已落库确认：{oid}");
                        return;
                    }
                    case "message_failed":
                    {
                        var data = root.TryGetProperty("data", out var d) ? d : root;
                        string oid = ZhimeiImProtocol.GetStr(data, "original_message_id");
                        string err = ZhimeiImProtocol.GetStr(data, "error_message", "unknown");
                        AddLog("WARN", "ACK", $"上行消息落库失败：{oid} ({err})");
                        return;
                    }
                }

                // Check system sync commands first
                var sysCmd = ZhimeiImProtocol.TryParseSystemCommand(root, rawJson);
                if (sysCmd is not null)
                {
                    AddLog("INFO", "CMD", $"收到 IM 同步指令：{sysCmd.CommandName} (group={sysCmd.GroupExternalId})");
                    _ = Task.Run(() => ExecuteSystemCommandAsync(ws, sysCmd, ct), ct);
                    return;
                }

                // Check downlink message task
                var downlink = ZhimeiImProtocol.TryParseDownlinkMessage(root, rawJson);
                if (downlink is not null)
                {
                    AddLog("INFO", "DOWN",
                        $"收到下行发送任务 id={downlink.OriginalMessageId}, target={downlink.TargetType}:{downlink.ExternalId}, type={downlink.ContentType}, at={downlink.AtList.Count}");
                    _downlinkChannel?.Writer.TryWrite(downlink);
                    return;
                }

                AddLog("INFO", "WS", $"收到未处理帧 type={type}");
            }
            catch (Exception ex)
            {
                AddLog("WARN", "WS", $"解析下行 JSON 失败：{ex.Message}");
            }
        }

        private async Task PingAndWatchdogLoopAsync(ClientWebSocket ws, CancellationToken ct, Action<string> requestReconnect)
        {
            DateTimeOffset lastTickUtc = DateTimeOffset.UtcNow;
            using var timer = new PeriodicTimer(PingInterval);

            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;

                    // Event-loop / system sleep stall detection (Chapter 3.1: 90s threshold)
                    if (now - lastTickUtc > LoopStallThreshold)
                    {
                        AddLog("WARN", "HEARTBEAT", $"检测到系统休眠或事件循环停顿超过 {(int)(now - lastTickUtc).TotalSeconds}s，触发立即重连。");
                        requestReconnect("event_loop_stall");
                        return;
                    }
                    lastTickUtc = now;

                    // PONG timeout detection (Chapter 3.1: 300s threshold)
                    if (now - _lastPongReceivedUtc > PongTimeout)
                    {
                        AddLog("WARN", "HEARTBEAT", $"超过 {(int)PongTimeout.TotalSeconds}s 未收到服务端 PONG，触发立即重连。");
                        requestReconnect("pong_timeout");
                        return;
                    }

                    _lastPingSentUtc = now;
                    byte[] ping = ZhimeiImProtocol.BuildPing(BoundAccountId, ConnectorId, ActiveThirdAccountId);
                    bool sent = await SendWsFrameSafeAsync(ws, ping, ct);
                    if (!sent)
                    {
                        AddLog("WARN", "HEARTBEAT", "发送 ping 心跳失败，触发立即重连。");
                        requestReconnect("ping_send_failed");
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task HealthAndSyncPatrolLoopAsync(ClientWebSocket ws, CancellationToken ct, Action<string> requestReconnect)
        {
            try
            {
                // Run initial readiness check + startup sync (Profile -> Groups -> Contacts)
                await EvaluateHealthAndReportAsync(ws, ct, requestReconnect);
                if (ct.IsCancellationRequested) return;

                await ExecuteInitialAndFullSyncAsync(ws, ct);
                _lastFullSyncUtc = DateTimeOffset.UtcNow;

                using var timer = new PeriodicTimer(HealthPatrolInterval);
                while (await timer.WaitForNextTickAsync(ct))
                {
                    await EvaluateHealthAndReportAsync(ws, ct, requestReconnect);
                    if (ct.IsCancellationRequested) return;

                    if (DateTimeOffset.UtcNow - _lastFullSyncUtc >= PeriodicFullSyncInterval && _lastReportedReady)
                    {
                        AddLog("INFO", "SYNC", "触发 24 小时周期全量同步（账号资料/群列表/联系人）...");
                        await ExecuteInitialAndFullSyncAsync(ws, ct);
                        _lastFullSyncUtc = DateTimeOffset.UtcNow;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AddLog("WARN", "HEALTH", $"健康巡检异常：{ex.Message}");
            }
        }

        private async Task EvaluateHealthAndReportAsync(ClientWebSocket ws, CancellationToken ct, Action<string> requestReconnect)
        {
            var identity = await CollectCurrentPlatformIdentityAsync(ct);
            TargetProcessPid = identity.Pid;

            // 1. Check if WeChat/WeCom exited (or pure protocol simulation when client not running)
            if (IsSimulationMode && IsUsingOfflineMockIdentity)
            {
                EnvironmentStatusText = "纯协议模拟模式（未检测到桌面微信/企微；协议收发正常，真机 OCR 下行需先登录客户端）";
                await EmitReadyStateIfNeededAsync(ws, ready: false, reason: "sim_client_not_running", ct);
                return;
            }
            if (!identity.Found)
            {
                EnvironmentStatusText = identity.Message;
                SetState(ImConnectorState.PausedByEnvironment);
                await EmitReadyStateIfNeededAsync(ws, ready: false, reason: "wechat_not_running", ct);
                if (BoundPlatform == "wechat_work")
                {
                    await SendWsFrameSafeAsync(ws,
                        ZhimeiImProtocol.BuildPlatformEvent("logout", BoundAccountId, w => { w.WriteStartObject(); w.WriteEndObject(); }, ConnectorId, ActiveThirdAccountId),
                        ct);
                }
                return;
            }

            // 2. Account switch detection! Pause old account tasks, report ready=false, close WS and re-auth!
            if (!string.Equals(identity.ThirdPartyUserId, BoundAccountId, StringComparison.OrdinalIgnoreCase))
            {
                AddLog("WARN", "ACCT",
                    $"检测到微信账号切换（原={BoundAccountId} -> 新={identity.ThirdPartyUserId}），立即暂停原账号任务并重新鉴权！");
                EnvironmentStatusText = "检测到微信换号，正在暂停任务并重新鉴权...";
                await EmitReadyStateIfNeededAsync(ws, ready: false, reason: "account_switched", ct);
                requestReconnect("account_switched");
                return;
            }

            // 3. Check Windows interactive desktop (lock screen / RDP disconnect) & target window state
            var desk = WindowsSessionGuard.CheckInteractiveStatus();
            if (!desk.IsInteractive)
            {
                EnvironmentStatusText = desk.Message;
                SetState(ImConnectorState.PausedByEnvironment);
                await EmitReadyStateIfNeededAsync(ws, ready: false, reason: desk.ReasonCode, ct);
                return;
            }

            nint targetHwnd = FindPrimaryTargetWindowHandle(BoundPlatform);
            if (targetHwnd != 0)
            {
                string cls = Win32WindowHelper.GetWindowClassName(targetHwnd);
                if (BoundPlatform == "wechat_work" &&
                    (cls.Equals("WeChatLogin", StringComparison.OrdinalIgnoreCase) ||
                     cls.Equals("WeWorkLoginWindow", StringComparison.OrdinalIgnoreCase)))
                {
                    EnvironmentStatusText = "企业微信正处于扫码/安全验证界面，请在手机端完成验证后自动恢复";
                    SetState(ImConnectorState.PausedByEnvironment);
                    await EmitReadyStateIfNeededAsync(ws, ready: false, reason: "wechat_security_verify", ct);
                    return;
                }

                var winHealth = WindowsSessionGuard.CheckTargetWindowForHealth(
                    targetHwnd,
                    BoundPlatform == "wechat_work" ? "企业微信" : "个人微信");
                if (!winHealth.IsInteractive)
                {
                    EnvironmentStatusText = winHealth.Message;
                    SetState(ImConnectorState.PausedByEnvironment);
                    await EmitReadyStateIfNeededAsync(ws, ready: false, reason: winHealth.ReasonCode, ct);
                    return;
                }
            }

            EnvironmentStatusText = $"桌面可交互 · {(BoundPlatform == "wechat_work" ? "企业微信" : "个人微信")} PID={TargetProcessPid} 正常";
            if (State == ImConnectorState.PausedByEnvironment)
            {
                SetState(ImConnectorState.Running);
            }
            await EmitReadyStateIfNeededAsync(ws, ready: true, reason: null, ct);
        }

        private async Task EmitReadyStateIfNeededAsync(ClientWebSocket ws, bool ready, string? reason, CancellationToken ct)
        {
            string cleanReason = reason ?? string.Empty;
            bool changed = !_hasSentInitialReady || ready != _lastReportedReady || !string.Equals(cleanReason, _lastReportedReadyReason, StringComparison.Ordinal);
            bool steadyDue = DateTimeOffset.UtcNow - _lastReadySentUtc >= SteadyReadyRefreshInterval;

            if (!changed && !steadyDue) return;

            byte[] frame = ZhimeiImProtocol.BuildWeChatReadyChanged(ready, reason, BoundAccountId, ConnectorId, ActiveThirdAccountId);
            if (await SendWsFrameSafeAsync(ws, frame, ct))
            {
                _hasSentInitialReady = true;
                _lastReportedReady = ready;
                _lastReportedReadyReason = cleanReason;
                _lastReadySentUtc = DateTimeOffset.UtcNow;
                if (changed)
                {
                    AddLog(ready ? "OK" : "WARN", "HEALTH", $"已上报 wechat_ready_changed(ready={ready}, reason={cleanReason})");
                }
                StateChanged?.Invoke();
            }
        }

        private static nint FindPrimaryTargetWindowHandle(string platform)
        {
            try
            {
                // Prefer visible, un-minimized main chat windows; never pick hidden WeCom --broker helper windows!
                var wins = AppServices.WeChatWindows.EnumerateWindows(includeAllVisibleWindows: false);
                bool wantWeCom = platform == "wechat_work";
                var candidates = wins.Where(w =>
                    wantWeCom
                        ? w.ProcessName.Contains("WXWork", StringComparison.OrdinalIgnoreCase)
                        : (w.ProcessName.Equals("Weixin", StringComparison.OrdinalIgnoreCase) ||
                           w.ProcessName.Equals("WeChat", StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(w => w.WindowRole == "主窗口")
                    .ThenByDescending(w => w.IsVisible && !w.IsMinimized)
                    .ThenByDescending(w => w.Width * w.Height)
                    .ToList();
                return candidates.FirstOrDefault()?.Hwnd ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        // =========================================================================
        // System Sync Commands & Full Sync (Profile -> Groups -> Contacts -> Members)
        // =========================================================================

        private async Task ExecuteInitialAndFullSyncAsync(ClientWebSocket ws, CancellationToken ct)
        {
            await SendAccountProfileSyncResultAsync(ws, ct);
            await SendGroupListSyncResultAsync(ws, ct);
            await SendAllContactsUpdateAsync(ws, ct);
        }

        private async Task ExecuteSystemCommandAsync(ClientWebSocket ws, ImSystemCommand cmd, CancellationToken ct)
        {
            try
            {
                switch (cmd.CommandName)
                {
                    case "sync_account_profile":
                        await SendAccountProfileSyncResultAsync(ws, ct);
                        break;
                    case "sync_contacts":
                        await SendAllContactsUpdateAsync(ws, ct);
                        break;
                    case "sync_group_list":
                        await SendGroupListSyncResultAsync(ws, ct);
                        break;
                    case "get_group_info":
                        await SendGroupInfoResultAsync(ws, cmd.GroupExternalId, ct);
                        break;
                    case "sync_group_members":
                        await SendGroupMembersSyncResultAsync(ws, cmd.GroupExternalId, ct);
                        break;
                    case "get_group_member_names":
                        await SendGroupMemberNamesResultAsync(ws, cmd.GroupExternalId, cmd.MemberIds, ct);
                        break;
                }
            }
            catch (Exception ex)
            {
                AddLog("WARN", "CMD", $"执行指令 {cmd.CommandName} 异常：{ex.Message}");
            }
        }

        private async Task SendAccountProfileSyncResultAsync(ClientWebSocket ws, CancellationToken ct)
        {
            var id = await CollectCurrentPlatformIdentityAsync(ct);
            byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("account_profile_sync_result", BoundAccountId, w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("success", id.Found);
                if (!id.Found) w.WriteString("reason", id.Message);
                else w.WriteNull("reason");
                w.WritePropertyName("profile");
                w.WriteStartObject();
                w.WriteString("third_party_user_id", id.ThirdPartyUserId);
                w.WriteString("wx_id", id.ThirdPartyUserId);
                w.WriteString("nick_name", id.DisplayName);
                w.WriteString("avatar_url", !string.IsNullOrWhiteSpace(id.AvatarUrl) ? id.AvatarUrl : BoundAccountAvatarUrl);
                w.WriteString("platform", BoundPlatform);
                w.WriteEndObject();
                w.WriteEndObject();
            }, ConnectorId, ActiveThirdAccountId);
            await SendWsFrameSafeAsync(ws, frame, ct);
        }

        private async Task SendGroupListSyncResultAsync(ClientWebSocket ws, CancellationToken ct)
        {
            if (BoundPlatform == "wechat_work")
            {
                await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false, ct: ct);
                var reader = AppServices.WeComSync.ActiveReader;
                var groups = reader?.Groups ?? [];
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_list_sync_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("success", reader is not null);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    foreach (var g in groups)
                    {
                        w.WriteStartObject();
                        w.WriteString("external_id", g.ConversationId);
                        w.WriteString("chat_room_id", g.ConversationId);
                        w.WriteString("room_id", g.RoomId);
                        w.WriteString("name", g.DisplayName);
                        w.WriteString("remark", g.Remark);
                        w.WriteString("avatar_url", g.AvatarUrl);
                        w.WriteNumber("member_count", g.Members.Count);
                        w.WriteString("group_category", g.GroupCategory);
                        w.WriteBoolean("is_external_group", g.IsExternalGroup);
                        w.WriteBoolean("is_full_snapshot", g.IsFullSnapshot);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);
                AddLog("OK", "SYNC", $"已上报企微群列表 {groups.Count} 个（外部群 {groups.Count(x => x.IsExternalGroup)} / 内部群 {groups.Count(x => !x.IsExternalGroup)}）。");
            }
            else
            {
                await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false, ct: ct);
                var reader = AppServices.WeChat4Sync.ActiveReader;
                var groups = reader?.Groups ?? [];
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_list_sync_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("success", reader is not null);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    foreach (var g in groups)
                    {
                        w.WriteStartObject();
                        w.WriteString("external_id", g.Username);
                        w.WriteString("chat_room_id", g.Username);
                        w.WriteString("name", g.GroupName);
                        w.WriteString("avatar_url", g.AvatarUrl);
                        w.WriteNumber("member_count", g.MemberCount);
                        w.WriteString("group_category", g.GroupCategory);
                        w.WriteBoolean("is_wecom_group", g.IsWeComGroup);
                        w.WriteBoolean("has_wecom_members", g.HasWeComMembers);
                        w.WriteBoolean("is_full_snapshot", g.IsFullSnapshot);
                        if (!string.IsNullOrWhiteSpace(g.SnapshotNote)) w.WriteString("snapshot_note", g.SnapshotNote);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);
                AddLog("OK", "SYNC", $"已上报个微群列表 {groups.Count} 个（企微外部群 {groups.Count(x => x.IsWeComGroup)} 个）。");
            }
        }

        private async Task SendGroupInfoResultAsync(ClientWebSocket ws, string groupExternalId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(groupExternalId)) return;
            if (BoundPlatform == "wechat_work")
            {
                var g = AppServices.WeComSync.ActiveReader?.FindGroup(groupExternalId);
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_info_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("group_external_id", groupExternalId);
                    w.WriteBoolean("success", g is not null);
                    if (g is not null)
                    {
                        w.WritePropertyName("item");
                        w.WriteStartObject();
                        w.WriteString("external_id", g.ConversationId);
                        w.WriteString("name", g.DisplayName);
                        w.WriteString("announcement", g.Announcement);
                        w.WriteString("owner_id", g.OwnerUserId);
                        w.WriteNumber("member_count", g.Members.Count);
                        w.WriteString("group_category", g.GroupCategory);
                        w.WriteBoolean("is_external_group", g.IsExternalGroup);
                        w.WriteBoolean("is_full_snapshot", g.IsFullSnapshot);
                        w.WriteEndObject();
                    }
                    else w.WriteNull("item");
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);
            }
            else
            {
                var g = AppServices.WeChat4Sync.ActiveReader?.Groups
                    .FirstOrDefault(x => string.Equals(x.Username, groupExternalId, StringComparison.OrdinalIgnoreCase));
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_info_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("group_external_id", groupExternalId);
                    w.WriteBoolean("success", g is not null);
                    if (g is not null)
                    {
                        w.WritePropertyName("item");
                        w.WriteStartObject();
                        w.WriteString("external_id", g.Username);
                        w.WriteString("name", g.GroupName);
                        w.WriteString("announcement", g.Announcement);
                        w.WriteNumber("member_count", g.MemberCount);
                        w.WriteString("group_category", g.GroupCategory);
                        w.WriteBoolean("is_wecom_group", g.IsWeComGroup);
                        w.WriteBoolean("is_full_snapshot", g.IsFullSnapshot);
                        w.WriteEndObject();
                    }
                    else w.WriteNull("item");
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);
            }
        }

        private async Task SendGroupMembersSyncResultAsync(ClientWebSocket ws, string groupExternalId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(groupExternalId)) return;
            if (BoundPlatform == "wechat_work")
            {
                await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false, ct: ct);
                var g = AppServices.WeComSync.ActiveReader?.FindGroup(groupExternalId);
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_members_sync_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("group_external_id", groupExternalId);
                    w.WriteBoolean("success", g is not null);
                    w.WriteBoolean("is_full_snapshot", g?.IsFullSnapshot ?? false);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    if (g is not null)
                    {
                        foreach (var m in g.Members)
                        {
                            w.WriteStartObject();
                            w.WriteString("external_id", m.UserId);
                            w.WriteString("user_id", m.UserId);
                            w.WriteString("display_name", m.DisplayName);
                            w.WriteString("group_nickname", m.GroupNickname);
                            w.WriteString("name", m.Name);
                            w.WriteString("remark", m.Remark);
                            w.WriteString("avatar_url", m.AvatarUrl);
                            w.WriteString("unionid", m.UnionId);
                            w.WriteBoolean("is_external", m.IsExternal);
                            w.WriteBoolean("is_friend", m.IsFriend);
                            w.WriteBoolean("is_admin", m.IsAdmin);
                            w.WriteEndObject();
                        }
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);
            }
            else
            {
                await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false, ct: ct);
                var g = AppServices.WeChat4Sync.ActiveReader?.Groups
                    .FirstOrDefault(x => string.Equals(x.Username, groupExternalId, StringComparison.OrdinalIgnoreCase));
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_members_sync_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("group_external_id", groupExternalId);
                    w.WriteBoolean("success", g is not null);
                    w.WriteBoolean("is_full_snapshot", g?.IsFullSnapshot ?? false);
                    if (g is not null && !string.IsNullOrWhiteSpace(g.SnapshotNote))
                        w.WriteString("snapshot_note", g.SnapshotNote);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    if (g is not null)
                    {
                        foreach (var m in g.Members)
                        {
                            w.WriteStartObject();
                            w.WriteString("external_id", m.Username);
                            w.WriteString("wx_id", m.Username);
                            w.WriteString("native_id_kind", m.NativeIdKind);
                            w.WriteString("wechat", m.Alias);
                            w.WriteString("display_name", m.DisplayName);
                            w.WriteString("group_nickname", m.GroupNickname);
                            w.WriteString("name", m.NickName);
                            w.WriteString("remark", m.Remark);
                            w.WriteString("avatar_url", m.AvatarUrl);
                            w.WriteBoolean("is_friend", m.IsFriend);
                            w.WriteBoolean("is_wecom_contact", m.IsWeComContact);
                            w.WriteString("role", m.Role);
                            w.WriteEndObject();
                        }
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);
            }
        }

        private async Task SendGroupMemberNamesResultAsync(ClientWebSocket ws, string groupExternalId, List<string> memberIds, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(groupExternalId)) return;
            var filter = memberIds.Count > 0 ? new HashSet<string>(memberIds, StringComparer.OrdinalIgnoreCase) : null;

            if (BoundPlatform == "wechat_work")
            {
                var g = AppServices.WeComSync.ActiveReader?.FindGroup(groupExternalId);
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_member_names_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("group_external_id", groupExternalId);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    if (g is not null)
                    {
                        foreach (var m in g.Members)
                        {
                            if (filter is not null && !filter.Contains(m.UserId)) continue;
                            w.WriteStartObject();
                            w.WriteString("external_id", m.UserId);
                            w.WriteString("group_nickname", m.GroupNickname);
                            w.WriteString("display_name", m.DisplayName);
                            w.WriteEndObject();
                        }
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);
            }
            else
            {
                var g = AppServices.WeChat4Sync.ActiveReader?.Groups
                    .FirstOrDefault(x => string.Equals(x.Username, groupExternalId, StringComparison.OrdinalIgnoreCase));
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_member_names_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("group_external_id", groupExternalId);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    if (g is not null)
                    {
                        foreach (var m in g.Members)
                        {
                            if (filter is not null && !filter.Contains(m.Username)) continue;
                            w.WriteStartObject();
                            w.WriteString("external_id", m.Username);
                            w.WriteString("group_nickname", m.GroupNickname);
                            w.WriteString("display_name", m.DisplayName);
                            w.WriteEndObject();
                        }
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);
            }
        }

        private async Task SendAllContactsUpdateAsync(ClientWebSocket ws, CancellationToken ct)
        {
            int sent = 0;
            if (BoundPlatform == "wechat_work")
            {
                await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false, ct: ct);
                var reader = AppServices.WeComSync.ActiveReader;
                if (reader is null) return;
                foreach (var u in reader.Users)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] frame = ZhimeiImProtocol.BuildContactUpdate(
                        externalId: u.UserId,
                        name: u.Name,
                        remarkName: u.Remark,
                        notes: u.Description,
                        avatarUrl: u.AvatarUrl,
                        phone: u.Phone,
                        wechat: u.Account,
                        email: u.Email,
                        gender: u.Gender,
                        writeAdditionalInfo: w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("contact_category", u.ContactCategory);
                            w.WriteBoolean("is_external", u.IsExternal);
                            w.WriteString("company", u.ExternalCorpName);
                            w.WriteString("unionid", u.UnionId);
                            w.WriteEndObject();
                        },
                        connectorId: ConnectorId,
                        thirdAccountId: ActiveThirdAccountId);
                    if (!await SendWsFrameSafeAsync(ws, frame, ct)) break;
                    sent++;
                    if (sent % 50 == 0) await Task.Delay(20, ct);
                }
            }
            else
            {
                await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false, ct: ct);
                var reader = AppServices.WeChat4Sync.ActiveReader;
                if (reader is null) return;
                foreach (var f in reader.Friends)
                {
                    ct.ThrowIfCancellationRequested();
                    int gender = f.Gender == "男" ? 1 : f.Gender == "女" ? 2 : 0;
                    byte[] frame = ZhimeiImProtocol.BuildContactUpdate(
                        externalId: f.Username,
                        name: f.NickName,
                        remarkName: f.Remark,
                        notes: f.Description,
                        avatarUrl: f.AvatarUrl,
                        phone: f.Phone,
                        wechat: f.Alias,
                        email: string.Empty,
                        gender: gender,
                        writeAdditionalInfo: w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("contact_category", f.ContactCategory);
                            w.WriteBoolean("is_wecom_contact", f.IsWeComContact);
                            w.WriteString("region", f.Region);
                            w.WriteString("tags", f.Tags);
                            w.WriteEndObject();
                        },
                        connectorId: ConnectorId,
                        thirdAccountId: ActiveThirdAccountId);
                    if (!await SendWsFrameSafeAsync(ws, frame, ct)) break;
                    sent++;
                    if (sent % 50 == 0) await Task.Delay(20, ct);
                }
            }
            AddLog("OK", "SYNC", $"已完成联系人同步上报：{sent} 条 contact_update。");
        }

        // =========================================================================
        // Upstream Message Watchers (Personal WeChat WAL + WeCom EventDetected)
        // =========================================================================

        private async Task PersonalWeChatDeltaWatcherAsync(ClientWebSocket ws, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (State is not (ImConnectorState.Running or ImConnectorState.PausedByEnvironment)) continue;
                    var snap = await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true, ct: ct);
                    var reader = AppServices.WeChat4Sync.ActiveReader;
                    if (!snap.Success || reader is null) continue;
                    if (!string.Equals(reader.SelfWxid, BoundAccountId, StringComparison.OrdinalIgnoreCase)) continue;

                    await ProcessWeChatDeltaAsync(ws, reader, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AddLog("WARN", "UP", $"个人微信增量监听异常：{ex.Message}");
            }
        }

        private async Task ProcessWeChatDeltaAsync(ClientWebSocket ws, WeChat4Reader reader, CancellationToken ct)
        {
            if (!_wxBaselineReady)
            {
                _wxConnectBaselineUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5;
                foreach (var kv in reader.SessionStates) _wxSessionWatermark[kv.Key] = kv.Value.LastTimestamp;
                foreach (var g in reader.Groups)
                {
                    _wxGroupSnapshots[g.Username] = (g.GroupName, g.Members.Select(m => m.Username).ToHashSet(StringComparer.OrdinalIgnoreCase));
                }
                _wxBaselineReady = true;
                AddLog("INFO", "UP", $"个微上行基线水位已锁定（{_wxSessionWatermark.Count} 个会话，历史消息不回流）。");
                return;
            }

            foreach (var kv in reader.SessionStates)
            {
                string sessionKey = kv.Key;
                long ts = kv.Value.LastTimestamp;
                if (ts <= 0) continue;
                bool hadPrev = _wxSessionWatermark.TryGetValue(sessionKey, out long prevTs);
                if (hadPrev && ts <= prevTs) continue;
                _wxSessionWatermark[sessionKey] = ts;

                long effectiveFloorTs = hadPrev ? prevTs : _wxConnectBaselineUnix;
                bool isGroup = WeChat4Reader.IsGroupUsername(sessionKey);
                var recent = reader.ReadMessages(sessionKey, maxCount: 20, skipSystem: true, ct: ct);
                foreach (var m in recent)
                {
                    if (m.CreateTime <= effectiveFloorTs) continue;
                    if (m.IsSystemEvent || m.Kind is "system" or "friend_request") continue;
                    if (!_wxReportedExtIds.Add(m.ExternalId)) continue;
                    if (_wxReportedExtIds.Count > 15000) _wxReportedExtIds.Clear();

                    string mappedContentType = MapWeChatKindToProtocolType(m.Kind);
                    if (m.IsOutgoing && TryConsumeOutboundEcho("wechat", sessionKey, mappedContentType, m.Content))
                    {
                        AddLog("INFO", "UP", $"已过滤本机下行回流消息：wechat:{sessionKey} ({mappedContentType})");
                        continue; // Anti-echo: suppress RPA-sent text/image/voice/file messages from looping back to AI
                    }

                    await ReportWeChatMessageUpstreamAsync(ws, reader, sessionKey, isGroup, m, ct);
                }
            }

            // Detect group name & member diffs
            foreach (var g in reader.Groups)
            {
                var curMembers = g.Members.Select(m => m.Username).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (_wxGroupSnapshots.TryGetValue(g.Username, out var prev))
                {
                    if (!string.IsNullOrWhiteSpace(prev.Name) && !string.IsNullOrWhiteSpace(g.GroupName) &&
                        !string.Equals(prev.Name, g.GroupName, StringComparison.Ordinal))
                    {
                        await SendWsFrameSafeAsync(ws, ZhimeiImProtocol.BuildPlatformEvent("group_name_changed", BoundAccountId, w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("chat_room_id", g.Username);
                            w.WriteString("old_name", prev.Name);
                            w.WriteString("new_name", g.GroupName);
                            w.WriteEndObject();
                        }, ConnectorId, ActiveThirdAccountId), ct);
                    }

                    var joined = curMembers.Except(prev.Members, StringComparer.OrdinalIgnoreCase).ToList();
                    if (joined.Count > 0)
                    {
                        await SendWsFrameSafeAsync(ws, ZhimeiImProtocol.BuildPlatformEvent("group_member_joined", BoundAccountId, w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("chat_room_id", g.Username);
                            w.WritePropertyName("member_list");
                            w.WriteStartArray();
                            foreach (string mid in joined) w.WriteStringValue(mid);
                            w.WriteEndArray();
                            w.WriteEndObject();
                        }, ConnectorId, ActiveThirdAccountId), ct);
                    }

                    var left = prev.Members.Except(curMembers, StringComparer.OrdinalIgnoreCase).ToList();
                    if (left.Count > 0)
                    {
                        await SendWsFrameSafeAsync(ws, ZhimeiImProtocol.BuildPlatformEvent("group_member_left", BoundAccountId, w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("chat_room_id", g.Username);
                            w.WritePropertyName("member_list");
                            w.WriteStartArray();
                            foreach (string mid in left) w.WriteStringValue(mid);
                            w.WriteEndArray();
                            w.WriteEndObject();
                        }, ConnectorId, ActiveThirdAccountId), ct);
                    }
                }
                _wxGroupSnapshots[g.Username] = (g.GroupName, curMembers);
            }
        }

        private static string MapWeChatKindToProtocolType(string kind) =>
            kind switch
            {
                "image" or "emoji" => "image",
                "voice" => "audio",
                "video" => "video",
                "file" => "file",
                _ => "text"
            };

        private static string MapWeComKindToProtocolType(string kind) =>
            kind switch
            {
                "image" or "emoji" => "image",
                "audio" or "voice" => "audio",
                "video" => "video",
                "file" => "file",
                _ => "text"
            };

        private async Task ReportWeChatMessageUpstreamAsync(
            ClientWebSocket ws,
            WeChat4Reader reader,
            string sessionKey,
            bool isGroup,
            WeChat4Message m,
            CancellationToken ct)
        {
            string contentType = MapWeChatKindToProtocolType(m.Kind);
            string contentValue = m.Content;
            ImUploadFileResult? uploaded = null;
            int durationSeconds = 0;

            if (contentType == "image")
            {
                byte[]? bytes = await reader.TryResolveMessageImageBytesAsync(sessionKey, m, ct);
                if (bytes is null or { Length: 0 })
                {
                    // Short retry in case WeChat 4.x finishes flushing .dat right after message_N.db-wal
                    await Task.Delay(450, ct);
                    bytes = await reader.TryResolveMessageImageBytesAsync(sessionKey, m, ct);
                }
                if (bytes is { Length: > 0 })
                {
                    string mime = ZhimeiImProtocol.GuessMimeType(null, bytes);
                    string ext = ZhimeiImProtocol.GuessExtensionFromMime(mime, "image");
                    uploaded = await UploadFileBytesAsync(bytes, $"{m.LocalId}{ext}", mime, ct);
                    if (uploaded.Success) contentValue = uploaded.FileUrl;
                }
            }
            else if (contentType == "audio")
            {
                byte[]? wav = reader.TryResolveVoiceWavBytes(sessionKey, m);
                if (wav is null or { Length: 0 })
                {
                    // Short retry for media_N.db-wal VoiceInfo flush
                    await Task.Delay(500, ct);
                    await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true, ct: ct);
                    var freshReader = AppServices.WeChat4Sync.ActiveReader ?? reader;
                    wav = freshReader.TryResolveVoiceWavBytes(sessionKey, m);
                }
                if (wav is { Length: > 0 })
                {
                    durationSeconds = EstimateWavDurationSeconds(wav);
                    uploaded = await UploadFileBytesAsync(wav, $"{m.LocalId}.wav", "audio/wav", ct);
                    if (uploaded.Success) contentValue = uploaded.FileUrl;
                }
            }
            else if (contentType == "video")
            {
                var (_, videoPath) = reader.TryResolveVideoAssets(m);
                if (!string.IsNullOrWhiteSpace(videoPath) && File.Exists(videoPath))
                {
                    long maxBytes = Math.Max(1, Config.Local.MaxUploadFileMb) * 1024L * 1024L;
                    if (new FileInfo(videoPath).Length <= maxBytes)
                    {
                        byte[] bytes = await File.ReadAllBytesAsync(videoPath, ct);
                        string fname = Path.GetFileName(videoPath);
                        uploaded = await UploadFileBytesAsync(bytes, fname, ZhimeiImProtocol.GuessMimeType(fname, bytes), ct);
                        if (uploaded.Success) contentValue = uploaded.FileUrl;
                    }
                }
            }
            else if (contentType == "file")
            {
                string? filePath = reader.TryResolveMessageFilePath(m);
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    await Task.Delay(500, ct);
                    filePath = reader.TryResolveMessageFilePath(m);
                }
                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                {
                    long maxBytes = Math.Max(1, Config.Local.MaxUploadFileMb) * 1024L * 1024L;
                    if (new FileInfo(filePath).Length <= maxBytes)
                    {
                        byte[] bytes = await File.ReadAllBytesAsync(filePath, ct);
                        string fname = Path.GetFileName(filePath);
                        uploaded = await UploadFileBytesAsync(bytes, fname, ZhimeiImProtocol.GuessMimeType(fname, bytes), ct);
                        if (uploaded.Success) contentValue = uploaded.FileUrl;
                    }
                }
            }

            Action<Utf8JsonWriter>? writeContact = isGroup ? null : BuildLocalContactInfoWriter("wechat", sessionKey);
            byte[] frame = ZhimeiImProtocol.BuildUpstreamMessage(
                externalId: sessionKey,
                targetType: isGroup ? "group" : "person",
                content: contentValue,
                contentType: contentType,
                thirdPartyMsgId: !string.IsNullOrWhiteSpace(m.ServerId) && m.ServerId != "0" ? m.ServerId : m.ExternalId,
                senderType: m.IsOutgoing ? "user" : "customer",
                senderExternalId: isGroup ? m.SenderWxid : null,
                atList: m.AtUsernames,
                timestamp: m.SentAtUtc,
                writeContactInfo: writeContact,
                writeContentAttributes: uploaded is null || !uploaded.Success
                    ? null
                    : w => ZhimeiImProtocol.WriteMediaContentAttributes(
                        w, uploaded, durationSeconds: durationSeconds, originalMsgType: m.BaseType),
                writeExtra: w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("is_wecom_group", WeChat4Reader.IsWeComGroupUsername(sessionKey));
                    w.WriteString("sender_name", m.SenderName);
                    w.WriteEndObject();
                },
                connectorId: ConnectorId,
                thirdAccountId: ActiveThirdAccountId);

            if (await SendWsFrameSafeAsync(ws, frame, ct))
            {
                UpstreamSentCount++;
                string mediaNote = uploaded is { Success: true } ? $" [已上传 {uploaded.OriginalFilename}]" : string.Empty;
                AddLog("INFO", "UP", $"上行个微{(isGroup ? "群" : "私聊")}消息 ({contentType}){mediaNote} -> {sessionKey}");
                StateChanged?.Invoke();
            }
        }

        private void OnWeComEventDetected(WeComEvent ev)
        {
            if (BoundPlatform != "wechat_work") return;
            if (!string.IsNullOrWhiteSpace(ev.AccountId) &&
                !string.IsNullOrWhiteSpace(BoundAccountId) &&
                !string.Equals(ev.AccountId, BoundAccountId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            var ws = _activeSocket;
            if (ws is null || ws.State != WebSocketState.Open || State is not (ImConnectorState.Running or ImConnectorState.PausedByEnvironment))
                return;

            _ = Task.Run(async () =>
            {
                var ct = _runCts?.Token ?? CancellationToken.None;
                try
                {
                    if (ev.EventKind == "message" && ev.Message is not null)
                    {
                        var m = ev.Message;
                        if (m.Kind == "system" || (m.Kind == "unknown" && string.IsNullOrWhiteSpace(m.Content)))
                        {
                            return;
                        }

                        string contentType = MapWeComKindToProtocolType(m.Kind);
                        string extId = m.IsGroup ? m.ConversationId : m.PeerId;
                        if (m.IsOutgoing &&
                            (TryConsumeOutboundEcho("wechat_work", m.ConversationId, contentType, m.Content) ||
                             TryConsumeOutboundEcho("wechat_work", extId, contentType, m.Content)))
                        {
                            AddLog("INFO", "UP", $"已过滤本机下行回流消息：wechat_work:{extId} ({contentType})");
                            return; // Anti-echo
                        }

                        var reader = AppServices.WeComSync.GetReaderForAccount(BoundAccountId) ?? AppServices.WeComSync.ActiveReader;
                        string contentValue = m.Content;
                        ImUploadFileResult? uploaded = null;
                        int durationSeconds = 0;

                        if (contentType != "text")
                        {
                            string localPath = m.LocalFilePath;
                            if ((string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) && reader is not null)
                            {
                                // WXWork often writes Cache\Image|File asynchronously right after message.db-wal commit
                                for (int attempt = 0; attempt < 3; attempt++)
                                {
                                    await Task.Delay(400, ct);
                                    string? located = reader.TryLocateLocalMediaFile(m.FileMd5, m.FileName, m.CdnKey, m.Kind);
                                    if (!string.IsNullOrWhiteSpace(located) && File.Exists(located))
                                    {
                                        localPath = located;
                                        break;
                                    }
                                }
                            }

                            if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
                            {
                                long maxBytes = Math.Max(1, Config.Local.MaxUploadFileMb) * 1024L * 1024L;
                                if (new FileInfo(localPath).Length <= maxBytes)
                                {
                                    byte[] bytes = await File.ReadAllBytesAsync(localPath, ct);
                                    string uploadName = !string.IsNullOrWhiteSpace(m.FileName)
                                        ? Path.GetFileName(m.FileName)
                                        : Path.GetFileName(localPath);
                                    string mime = ZhimeiImProtocol.GuessMimeType(uploadName, bytes);
                                    if (string.IsNullOrWhiteSpace(Path.GetExtension(uploadName)))
                                    {
                                        uploadName += ZhimeiImProtocol.GuessExtensionFromMime(mime, contentType);
                                    }
                                    if (contentType == "audio")
                                    {
                                        durationSeconds = EstimateWavDurationSeconds(bytes);
                                    }
                                    uploaded = await UploadFileBytesAsync(bytes, uploadName, mime, ct);
                                    if (uploaded.Success) contentValue = uploaded.FileUrl;
                                }
                            }
                            else if (!string.IsNullOrWhiteSpace(m.MediaUrl) &&
                                     (m.MediaUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                      m.MediaUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                            {
                                contentValue = m.MediaUrl;
                            }
                        }

                        Action<Utf8JsonWriter>? writeContact = m.IsGroup ? null : BuildLocalContactInfoWriter("wechat_work", m.PeerId);

                        byte[] frame = ZhimeiImProtocol.BuildUpstreamMessage(
                            externalId: extId,
                            targetType: m.IsGroup ? "group" : "person",
                            content: contentValue,
                            contentType: contentType,
                            thirdPartyMsgId: m.ServerId > 0 ? m.ServerId.ToString() : m.MessageId.ToString(),
                            senderType: m.IsOutgoing ? "user" : "customer",
                            senderExternalId: m.IsGroup ? m.SenderId : null,
                            atList: m.AtUserIds,
                            timestamp: m.SentAtUtc,
                            writeContactInfo: writeContact,
                            writeContentAttributes: uploaded is null || !uploaded.Success
                                ? null
                                : w => ZhimeiImProtocol.WriteMediaContentAttributes(
                                    w,
                                    uploaded,
                                    durationSeconds: durationSeconds,
                                    originalMsgType: m.ContentType,
                                    cdnKey: m.CdnKey,
                                    aesKey: m.AesKey),
                            writeExtra: w =>
                            {
                                w.WriteStartObject();
                                w.WriteString("sender_name", m.SenderName);
                                w.WriteString("conversation_id", m.ConversationId);
                                w.WriteEndObject();
                            },
                            connectorId: ConnectorId,
                            thirdAccountId: ActiveThirdAccountId);

                        if (await SendWsFrameSafeAsync(ws, frame, ct))
                        {
                            UpstreamSentCount++;
                            string mediaNote = uploaded is { Success: true } ? $" [已上传 {uploaded.OriginalFilename}]" : string.Empty;
                            AddLog("INFO", "UP", $"上行企微{(m.IsGroup ? "群" : "私聊")}消息 ({contentType}){mediaNote} -> {extId}");
                            StateChanged?.Invoke();
                        }
                    }
                    else if (ev.EventKind == "group_name_changed")
                    {
                        await SendWsFrameSafeAsync(ws, ZhimeiImProtocol.BuildPlatformEvent("group_name_changed", BoundAccountId, w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("chat_room_id", ev.ConversationId);
                            w.WriteString("old_name", ev.OldGroupName);
                            w.WriteString("new_name", ev.NewGroupName);
                            w.WriteEndObject();
                        }, ConnectorId, ActiveThirdAccountId), ct);
                    }
                    else if (ev.EventKind is "group_member_joined" or "group_member_left")
                    {
                        await SendWsFrameSafeAsync(ws, ZhimeiImProtocol.BuildPlatformEvent(ev.EventKind, BoundAccountId, w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("chat_room_id", ev.ConversationId);
                            w.WritePropertyName("member_list");
                            w.WriteStartArray();
                            foreach (string mid in ev.MemberIds) w.WriteStringValue(mid);
                            w.WriteEndArray();
                            w.WriteEndObject();
                        }, ConnectorId, ActiveThirdAccountId), ct);
                    }
                }
                catch (Exception ex)
                {
                    AddLog("WARN", "UP", $"上报企微事件失败：{ex.Message}");
                }
            });
        }

        // =========================================================================
        // Downlink Serialized Execution Worker + Media Download + Receipts
        // =========================================================================

        private async Task DownlinkWorkerLoopAsync(ClientWebSocket ws, ChannelReader<ImDownlinkMessage> reader, CancellationToken ct)
        {
            await foreach (var msg in reader.ReadAllAsync(ct))
            {
                if (IsDuplicateDownlink(msg.OriginalMessageId))
                {
                    AddLog("WARN", "DOWN", $"跳过重复下行任务：{msg.OriginalMessageId}");
                    continue;
                }

                var (ok, errMsg) = await ExecuteSingleDownlinkAsync(msg, ct);
                if (ok) DownlinkExecutedCount++;
                else DownlinkFailedCount++;

                byte[] receipt = ZhimeiImProtocol.BuildDownlinkReceipt(
                    msg.OriginalMessageId, ok, errMsg, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, receipt, ct);

                AddLog(ok ? "OK" : "ERR", "RECEIPT",
                    $"回执 {(ok ? "message_connector_sent" : "message_connector_failed")} id={msg.OriginalMessageId} {(ok ? "" : $"reason={errMsg}")}");
                StateChanged?.Invoke();
            }
        }

        private async Task<(bool Success, string ErrorMessage)> ExecuteSingleDownlinkAsync(ImDownlinkMessage msg, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(msg.ExternalId))
            {
                return (false, "下行消息缺少目标 external_id");
            }

            var desk = WindowsSessionGuard.CheckInteractiveStatus();
            if (!desk.IsInteractive)
            {
                return (false, desk.Message);
            }

            string contentType = ZhimeiImProtocol.NormalizeContentType(msg.ContentType);
            bool isWeCom = BoundPlatform == "wechat_work";
            string? tempFile = null;
            try
            {
                // Download remote media if image/file/video/audio (Chapter 5.1)
                if (contentType is "image" or "file" or "video" or "audio")
                {
                    if (string.IsNullOrWhiteSpace(msg.FileUrl))
                    {
                        return (false, $"下行 {contentType} 消息缺少可下载的 file_url");
                    }
                    var dl = await DownloadRemoteFileToTempAsync(msg.FileUrl, msg.FileName, contentType, ct);
                    if (!dl.Success || string.IsNullOrWhiteSpace(dl.LocalPath))
                    {
                        return (false, dl.ErrorMessage);
                    }
                    tempFile = dl.LocalPath;
                    if (contentType == "audio")
                    {
                        if (isWeCom)
                        {
                            AddLog("INFO", "DOWN", "企业微信 PC 端支持文字/图片/文件（无原生语音条），下行音频将自动作为音频文件附件发送。");
                        }
                        else
                        {
                            bool canNativeVoice =
                                AppServices.AutoReplyAgent.Config.PreferNativeWeChatVoiceBubble &&
                                AppServices.VirtualAudio.HasVirtualCableInstalled(AppServices.AutoReplyAgent.Config.VirtualAudioDeviceName);
                            AddLog("INFO", "DOWN", canNativeVoice
                                ? "检测到虚拟声卡就绪，将通过微信 4.x 原生绿色语音条发送下行音频（自动切麦灌流并恢复）。"
                                : "当前未就绪虚拟声卡，将自动降级为音频文件附件发送下行音频。");
                        }
                    }
                }

                string textToSend = contentType == "text" ? msg.Content : string.Empty;
                var wwReader = isWeCom
                    ? (AppServices.WeComSync.GetReaderForAccount(BoundAccountId) ?? AppServices.WeComSync.ActiveReader)
                    : null;
                bool isGroup = string.Equals(msg.TargetType, "group", StringComparison.OrdinalIgnoreCase) ||
                               WeChat4Reader.IsGroupUsername(msg.ExternalId) ||
                               msg.ExternalId.StartsWith("R:", StringComparison.OrdinalIgnoreCase) ||
                               (isWeCom && wwReader?.FindGroup(msg.ExternalId) is not null);

                string echoPlatform = isWeCom ? "wechat_work" : "wechat";
                var echoTargetIds = new List<string>(2) { msg.ExternalId };
                if (isWeCom && wwReader is not null)
                {
                    string? convId = isGroup
                        ? wwReader.FindGroup(msg.ExternalId)?.ConversationId
                        : wwReader.FindUser(msg.ExternalId)?.ConversationId;
                    if (!string.IsNullOrWhiteSpace(convId) &&
                        !echoTargetIds.Contains(convId, StringComparer.OrdinalIgnoreCase))
                    {
                        echoTargetIds.Add(convId);
                    }
                }

                // Register echo suppression BEFORE sending (covers text, @mentions, AND image/audio/video/file!)
                bool expectNativeVoice = !isWeCom &&
                    contentType == "audio" &&
                    AppServices.AutoReplyAgent.Config.PreferNativeWeChatVoiceBubble &&
                    AppServices.VirtualAudio.HasVirtualCableInstalled(AppServices.AutoReplyAgent.Config.VirtualAudioDeviceName);
                string echoContentType = contentType == "audio" && !expectNativeVoice ? "file" : contentType;
                RecordOutboundEcho(echoPlatform, echoTargetIds, echoContentType, textToSend);

                bool isVoiceAudio = contentType == "audio" && !string.IsNullOrWhiteSpace(tempFile);
                var result = await AppServices.ImOutbound.SendAsync(new ImOutboundRequest
                {
                    Platform = isWeCom ? ImPlatform.WeCom : ImPlatform.WeChat,
                    IsGroup = isGroup,
                    TargetId = msg.ExternalId,
                    AccountId = isWeCom ? BoundAccountId : string.Empty,
                    Text = textToSend,
                    FilePaths = !isVoiceAudio && !string.IsNullOrWhiteSpace(tempFile) ? [tempFile] : [],
                    VoiceAudioPath = isVoiceAudio ? tempFile : null,
                    AtTargets = msg.AtList,
                    AutoSend = true,
                    VerifyWal = true,
                    CallerTag = "IM-DOWN"
                }, ct);

                if (result.Success)
                {
                    string modeTag = result.UsedNativeVoiceBubble
                        ? "原生绿色语音条"
                        : (isVoiceAudio ? "音频文件附件" : contentType);
                    string walTag = result.VerifiedWal ? "WAL=已确权" : "WAL=已触发";
                    AddLog("OK", "DOWN",
                        $"下行送达 [{modeTag}] -> {result.ResolvedDisplayName}（{result.ElapsedMs} ms，{walTag}）");
                }

                return (result.Success, result.Success ? string.Empty : result.Message);
            }
            catch (Exception ex)
            {
                return (false, $"执行下行发送异常：{ex.Message}");
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(tempFile))
                {
                    try { File.Delete(tempFile); } catch { }
                }
            }
        }

        // =========================================================================
        // File Transfer (Chapter 4 /files/upload & Chapter 5 GET Download)
        // =========================================================================

        public async Task<ImUploadFileResult> UploadFileBytesAsync(
            byte[] data,
            string fileName,
            string mimeType,
            CancellationToken ct)
        {
            long maxBytes = Math.Max(1, Config.Local.MaxUploadFileMb) * 1024L * 1024L;
            if (data.Length == 0)
            {
                return new ImUploadFileResult { Success = false, ErrorMessage = "文件内容为空" };
            }
            if (data.Length > maxBytes)
            {
                return new ImUploadFileResult { Success = false, ErrorMessage = $"文件超过上限 {Config.Local.MaxUploadFileMb} MB" };
            }

            string uploadUrl = EffectiveRunHttpBaseUrl + "/files/upload";
            try
            {
                using var form = new MultipartFormDataContent();
                var fileContent = new ByteArrayContent(data);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
                form.Add(fileContent, "file", string.IsNullOrWhiteSpace(fileName) ? "upload.bin" : fileName);

                using var resp = await UploadHttp.PostAsync(uploadUrl, form, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                return ZhimeiImProtocol.ParseUploadResponse(body, (int)resp.StatusCode);
            }
            catch (Exception ex)
            {
                return new ImUploadFileResult { Success = false, ErrorMessage = $"上传文件失败：{ex.Message}" };
            }
        }

        private async Task<(bool Success, string LocalPath, string ErrorMessage)> DownloadRemoteFileToTempAsync(
            string url,
            string preferredFileName,
            string contentType,
            CancellationToken ct)
        {
            long maxBytes = Math.Max(1, Config.Local.MaxUploadFileMb) * 1024L * 1024L;
            try
            {
                using var resp = await DownloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, string.Empty, $"下载下行媒体失败：HTTP {(int)resp.StatusCode}");
                }
                if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes)
                {
                    return (false, string.Empty, $"下行媒体超过大小限制（{Config.Local.MaxUploadFileMb} MB）");
                }

                string ext = Path.GetExtension(preferredFileName);
                if (string.IsNullOrWhiteSpace(ext))
                {
                    try { ext = Path.GetExtension(Uri.UnescapeDataString(new Uri(url).AbsolutePath)); } catch { }
                }
                if (string.IsNullOrWhiteSpace(ext))
                {
                    string? respMime = resp.Content.Headers.ContentType?.MediaType;
                    ext = ZhimeiImProtocol.GuessExtensionFromMime(respMime, contentType);
                }

                string tempDir = Path.Combine(Path.GetTempPath(), "ZhimeiConnectorDownloads");
                Directory.CreateDirectory(tempDir);
                string safeName = !string.IsNullOrWhiteSpace(preferredFileName)
                    ? string.Join("_", Path.GetFileName(preferredFileName).Split(Path.GetInvalidFileNameChars()))
                    : $"dl_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}";
                if (string.IsNullOrWhiteSpace(Path.GetExtension(safeName)) && !string.IsNullOrWhiteSpace(ext))
                {
                    safeName += ext;
                }
                string destPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}_{safeName}");

                long total = 0;
                byte[] buffer = new byte[8192];
                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = File.Create(destPath))
                {
                    int n;
                    while ((n = await src.ReadAsync(buffer, ct)) > 0)
                    {
                        total += n;
                        if (total > maxBytes)
                        {
                            dst.Close();
                            try { File.Delete(destPath); } catch { }
                            return (false, string.Empty, $"下行媒体超过大小限制（{Config.Local.MaxUploadFileMb} MB）");
                        }
                        await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                    }
                }

                if (total <= 0 || !File.Exists(destPath))
                {
                    return (false, string.Empty, "下载的下行媒体文件为空");
                }
                return (true, destPath, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, $"下载下行媒体异常：{ex.Message}");
            }
        }

        // =========================================================================
        // Low-level WS IO, Dedupe & Logging
        // =========================================================================

        private async Task<bool> SendWsFrameSafeAsync(ClientWebSocket ws, byte[] utf8Payload, CancellationToken ct)
        {
            if (ws.State != WebSocketState.Open) return false;
            await _wsSendLock.WaitAsync(ct);
            try
            {
                if (ws.State != WebSocketState.Open) return false;
                await ws.SendAsync(new ArraySegment<byte>(utf8Payload), WebSocketMessageType.Text, endOfMessage: true, ct);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _wsSendLock.Release();
            }
        }

        private static async Task<string?> ReceiveTextMessageAsync(ClientWebSocket ws, CancellationToken ct)
        {
            byte[] buf = new byte[16 * 1024];
            using var ms = new MemoryStream();
            while (true)
            {
                var res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (res.MessageType == WebSocketMessageType.Close) return null;
                if (res.Count > 0) ms.Write(buf, 0, res.Count);
                if (res.EndOfMessage) break;
                if (ms.Length > 4 * 1024 * 1024) throw new InvalidOperationException("WS frame exceeded 4MB limit");
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private bool IsDuplicateDownlink(string originalMessageId)
        {
            if (string.IsNullOrWhiteSpace(originalMessageId)) return false;
            var now = DateTimeOffset.UtcNow;
            if (_processedDownlinkIds.Count > 2000)
            {
                foreach (var kv in _processedDownlinkIds)
                {
                    if (now - kv.Value > TimeSpan.FromMinutes(15))
                        _processedDownlinkIds.TryRemove(kv.Key, out _);
                }
            }
            return !_processedDownlinkIds.TryAdd(originalMessageId, now);
        }

        private void RecordOutboundEcho(string platform, IReadOnlyList<string> targetIds, string contentType, string textContent)
        {
            var now = DateTimeOffset.UtcNow;
            string normType = ZhimeiImProtocol.NormalizeContentType(contentType);

            foreach (string tid in targetIds)
            {
                if (string.IsNullOrWhiteSpace(tid)) continue;
                string normTid = tid.Trim().ToLowerInvariant();
                if (normType == "text")
                {
                    string key = BuildEchoKey(platform, normTid, textContent);
                    if (!string.IsNullOrEmpty(key))
                    {
                        _outboundEchoFingerprints[key] = now;
                    }
                }
                else
                {
                    string mediaKey = $"{platform}|{normTid}|{normType}";
                    var q = _outboundMediaEchoTickets.GetOrAdd(mediaKey, _ => new ConcurrentQueue<DateTimeOffset>());
                    q.Enqueue(now);
                }
            }
        }

        private bool TryConsumeOutboundEcho(string platform, string targetId, string contentType, string content)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return false;
            var now = DateTimeOffset.UtcNow;
            string normTid = targetId.Trim().ToLowerInvariant();
            string normType = ZhimeiImProtocol.NormalizeContentType(contentType);

            if (normType == "text")
            {
                if (_outboundEchoFingerprints.Count > 500)
                {
                    foreach (var kv in _outboundEchoFingerprints)
                    {
                        if (now - kv.Value > TimeSpan.FromSeconds(75))
                            _outboundEchoFingerprints.TryRemove(kv.Key, out _);
                    }
                }
                string key = BuildEchoKey(platform, normTid, content);
                if (!string.IsNullOrEmpty(key) &&
                    _outboundEchoFingerprints.TryGetValue(key, out var ts) &&
                    (now - ts) <= TimeSpan.FromSeconds(75))
                {
                    _outboundEchoFingerprints.TryRemove(key, out _);
                    return true;
                }
                return false;
            }

            // Consumable media-type echo ticket (60s window): accurately suppresses our own downlink image/voice/file/video!
            string mediaKey = $"{platform}|{normTid}|{normType}";
            if (_outboundMediaEchoTickets.TryGetValue(mediaKey, out var queue))
            {
                while (queue.TryDequeue(out var ts))
                {
                    if ((now - ts) <= TimeSpan.FromSeconds(60))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static string BuildEchoKey(string platform, string targetId, string content)
        {
            string norm = StripLeadingAtMentionsForEcho(content);
            if (norm.Length > 64) norm = norm[..64];
            if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(norm)) return string.Empty;
            return $"{platform}|{targetId.Trim().ToLowerInvariant()}|{norm.ToLowerInvariant()}";
        }

        /// <summary>
        /// Strips leading group "@nickname " / "@nickname\u2005" prefixes and collapses whitespace so
        /// downlink group texts with at_list match their echoed WAL body cleanly.
        /// </summary>
        private static string StripLeadingAtMentionsForEcho(string? raw)
        {
            string s = (raw ?? string.Empty).Trim();
            while (s.StartsWith("@", StringComparison.Ordinal))
            {
                int sep = s.IndexOfAny([' ', '\u2005', '\u00A0', '\t', '\r', '\n']);
                if (sep <= 0 || sep >= s.Length - 1) break;
                s = s[(sep + 1)..].TrimStart();
            }
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (!char.IsWhiteSpace(c) && c != '\u2005' && c != '\u200B') sb.Append(c);
            }
            return sb.ToString();
        }

        private void SetState(ImConnectorState newState)
        {
            if (State != newState)
            {
                State = newState;
                StateChanged?.Invoke();
            }
        }

        private void AddLog(string level, string category, string message)
        {
            var entry = new ConnectorLogEntry
            {
                Time = DateTimeOffset.Now,
                Level = level,
                Category = category,
                Message = message
            };
            lock (_logLock)
            {
                _logs.AddFirst(entry);
                while (_logs.Count > 240) _logs.RemoveLast();
            }
            LogAdded?.Invoke(entry);

            if (level == "ERR") AppServices.Logs.Error($"IM-{category}", message);
            else if (level == "WARN") AppServices.Logs.Warn($"IM-{category}", message);
            else if (level == "OK") AppServices.Logs.Success($"IM-{category}", message);
            else AppServices.Logs.Info($"IM-{category}", message);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop("app_exit");
            _wsSendLock.Dispose();
        }
    }
}
