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
        public string PlatformTag { get; init; } = "系统"; // 个微 / 企微 / 系统
        public string Level { get; init; } = "INFO"; // INFO / OK / WARN / ERR
        public string Category { get; init; } = "IM";
        public string Message { get; init; } = string.Empty;

        public string FormattedLine => $"[{Time:HH:mm:ss}] [{PlatformTag}] [{Level}] [{Category}] {Message}";
    }

    public sealed record PlatformIdentity(
        bool Found,
        string Platform,
        string ThirdPartyUserId,
        string DisplayName,
        string AvatarUrl,
        byte[]? AvatarBytes,
        int Pid,
        string Message,
        string CorpName = "",
        string Alias = "",
        string Phone = "",
        string CorpLogoUrl = "");

    /// <summary>
    /// Single-platform Zhimei IM WebSocket Channel ("wechat" or "wechat_work").
    /// Two independent instances run concurrently inside ZhimeiImConnectorService so one machine
    /// can host both a Personal WeChat personal-license channel and an Enterprise WeCom personal-license channel.
    /// </summary>
    public sealed class ZhimeiPlatformChannel : IDisposable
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
        private readonly OutboundEchoTracker _echoTracker = new();
        private readonly ConcurrentDictionary<string, string> _uploadedAvatarUrlCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _avatarHydrationInFlight = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _avatarHydrationGate = new(3, 3);
        private readonly ConcurrentQueue<byte[]> _pendingReceiptFrames = new();

        // Personal WeChat delta watcher baseline (prevents historical messages from flooding AI)
        private readonly Dictionary<string, long> _wxSessionWatermark = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _wxSessionLocalIdWatermark = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _wxSessionSummaryWatermark = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _wxSessionLagRetries = new(StringComparer.OrdinalIgnoreCase);
        private readonly BoundedDedupSet _wxReportedExtIds = new(maxEntries: 20_000, StringComparer.Ordinal);
        private readonly Dictionary<string, (string Name, HashSet<string> Members)> _wxGroupSnapshots = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _wxSyncedContactSnapshots = new(StringComparer.OrdinalIgnoreCase);
        private long _wxConnectBaselineUnix;
        private bool _wxBaselineReady;

        private CancellationTokenSource? _runCts;
        private Task? _mainLoopTask;
        private string _stopReason = string.Empty;
        private ClientWebSocket? _activeSocket;
        private Channel<ImDownlinkMessage>? _downlinkChannel;
        private Channel<WeComEvent>? _wecomEventChannel;
        private DateTimeOffset _lastPingSentUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _lastPongReceivedUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _lastReadySentUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _lastFullSyncUtc = DateTimeOffset.MinValue;
        private bool _hasSentInitialReady;
        private bool _lastReportedReady;
        private string _lastReportedReadyReason = string.Empty;
        private volatile bool _disposed;

        public string Platform { get; }
        public string PlatformDisplayName => Platform == "wechat_work" ? "企业微信" : "个人微信";
        public string PlatformTag => Platform == "wechat_work" ? "企微" : "个微";
        public ConnectorConfigService Config { get; }
        public PlatformLicenseSlotConfig Slot => Config.GetSlot(Platform);

        public ZhimeiPlatformChannel(string platform, ConnectorConfigService config)
        {
            Platform = ConnectorConfigService.NormalizePlatform(platform);
            Config = config;
            BoundPlatform = Platform;
            BoundAccountId = Slot.BoundAccountId;
            BoundAccountName = Slot.BoundDisplayName;
            BoundCorpName = Slot.BoundCorpName;
            BoundAccountAvatarUrl = Slot.BoundAvatarUrl;
            ActiveThirdAccountId = Slot.ThirdAccountId;
        }

        public ImConnectorState State { get; private set; } = ImConnectorState.Stopped;
        public bool IsRunning => State is not (ImConnectorState.Stopped or ImConnectorState.AuthBlocked);
        public string ConnectorId { get; private set; } = string.Empty;
        public int ActiveThirdAccountId { get; private set; }
        public string BoundPlatform { get; private set; }
        public string BoundAccountId { get; private set; } = string.Empty;
        public string BoundAccountName { get; private set; } = string.Empty;
        public string BoundCorpName { get; private set; } = string.Empty;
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
        internal OutboundEchoTracker EchoTracker => _echoTracker;

        public string StateText => State switch
        {
            ImConnectorState.Stopped => "已停止",
            ImConnectorState.CheckingAccount => "检测登录账号中...",
            ImConnectorState.Connecting => "连接智美 IM 中...",
            ImConnectorState.Authenticating => "授权校验中...",
            ImConnectorState.Running => "运行中（已连接）",
            ImConnectorState.PausedByEnvironment => "已暂停（等待窗口/登录就绪）",
            ImConnectorState.AuthBlocked => "授权拦截已暂停",
            ImConnectorState.Reconnecting => "断线重连中...",
            _ => "未知状态"
        };

        public event Action? StateChanged;
        public event Action<ConnectorLogEntry>? LogAdded;
        public event Action<string>? OrgRevoked;

        public IReadOnlyList<ConnectorLogEntry> GetRecentLogs()
        {
            lock (_logLock) return _logs.ToList();
        }

        public void ClearLogs()
        {
            lock (_logLock) _logs.Clear();
        }

        public void StartIfConfigured()
        {
            if (Slot.AutoStart && Slot.IsReadyForMode(Config.RequiresOrgLicense) &&
                (!Config.RequiresOrgLicense || Config.HasValidOrgLicense))
            {
                Start();
            }
        }

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (_disposed) return;
                if (_runCts is not null && !_runCts.IsCancellationRequested) return;

                if (Config.RequiresOrgLicense && !Config.HasValidOrgLicense)
                {
                    LastError = "编译配置 build_config.ini 中未注入有效的机构 License。";
                    SetState(ImConnectorState.AuthBlocked);
                    AddLog("ERR", "AUTH", LastError);
                    return;
                }

                if (!Slot.IsConfigured)
                {
                    LastError = Config.RequiresOrgLicense
                        ? $"请先配置{PlatformDisplayName}个人 License。"
                        : $"请先配置{PlatformDisplayName}的 Connector Key。";
                    SetState(ImConnectorState.Stopped);
                    AddLog("WARN", "AUTH", LastError);
                    return;
                }

                if (!Config.RequiresOrgLicense && Slot.ThirdAccountId <= 0)
                {
                    LastError = $"请先配置有效的{PlatformDisplayName} third_account_id（正整数）。";
                    SetState(ImConnectorState.Stopped);
                    AddLog("WARN", "AUTH", LastError);
                    return;
                }

                LastError = string.Empty;
                BoundPlatform = Platform;
                _wxBaselineReady = false;
                _wxSessionWatermark.Clear();
                _wxSessionLocalIdWatermark.Clear();
                _wxSessionSummaryWatermark.Clear();
                _wxSessionLagRetries.Clear();
                _wxGroupSnapshots.Clear();
                _wxSyncedContactSnapshots.Clear();
                _echoTracker.Clear();
                while (_pendingReceiptFrames.TryDequeue(out _)) { }
                _stopReason = string.Empty;
                PruneStaleDownlinkTempFiles();
                var cts = new CancellationTokenSource();
                _runCts = cts;
                var ct = cts.Token;

                if (Platform == "wechat_work")
                {
                    AppServices.WeComSync.EventDetected -= OnWeComEventDetected;
                    AppServices.WeComSync.EventDetected += OnWeComEventDetected;
                    AppServices.WeComSync.StartWatching();
                }

                SetState(ImConnectorState.CheckingAccount);
                AddLog("INFO", "SYS", Config.RequiresOrgLicense
                    ? $"启动{PlatformDisplayName}通道（个人 License={ConnectorConfigService.MaskSecret(Slot.PersonalLicense)}，机构={Config.OrgName}）"
                    : $"启动{PlatformDisplayName}通道（直连模式，third_account_id={Slot.ThirdAccountId}，Connector Key={ConnectorConfigService.MaskSecret(Slot.PersonalLicense)}）");

                _mainLoopTask = Task.Run(() => RunMainReconnectLoopAsync(cts, ct));
            }
        }

        public void Stop(string reason = "connector_stopped")
        {
            CancellationTokenSource? cts;
            Channel<ImDownlinkMessage>? dlChan;
            Channel<WeComEvent>? wcChan;
            lock (_lifecycleLock)
            {
                if (Platform == "wechat_work")
                {
                    AppServices.WeComSync.EventDetected -= OnWeComEventDetected;
                }
                _stopReason = reason;
                cts = _runCts;
                _runCts = null;
                dlChan = _downlinkChannel;
                wcChan = _wecomEventChannel;
            }
            _avatarHydrationInFlight.Clear();
            dlChan?.Writer.TryComplete();
            wcChan?.Writer.TryComplete();

            try { cts?.Cancel(); } catch { }

            ConnectorId = string.Empty;
            LastPingRttMs = -1;
            _lastReportedReady = false;
            SetState(ImConnectorState.Stopped);
            AddLog("INFO", "SYS", $"{PlatformDisplayName}通道已停止（{reason}）。");
        }

        public async Task<(bool Ok, string Message)> ManualTriggerFullSyncAsync(CancellationToken ct = default)
        {
            if (State != ImConnectorState.Running || _activeSocket is null || _activeSocket.State != WebSocketState.Open)
            {
                return (false, $"{PlatformDisplayName}通道当前未连接，无法触发同步。");
            }
            try
            {
                await ExecuteInitialAndFullSyncAsync(_activeSocket, ct);
                return (true, $"已上报{PlatformDisplayName}账号资料、群列表与联系人快照。");
            }
            catch (Exception ex)
            {
                return (false, $"同步失败：{ex.Message}");
            }
        }

        public void SyncBindingSnapshotFromSlot()
        {
            BoundAccountId = Slot.BoundAccountId;
            BoundAccountName = Slot.BoundDisplayName;
            BoundCorpName = Slot.BoundCorpName;
            BoundAccountAvatarUrl = Slot.BoundAvatarUrl;
            ActiveThirdAccountId = Slot.ThirdAccountId;
            StateChanged?.Invoke();
        }

        /// <summary>
        /// Triggered automatically after personal WeChat auto-accepts new friend requests so newly added contacts
        /// are incrementally pushed to the IM server via contact_update without re-uploading all existing friends.
        /// </summary>
        public void NotifyFriendsAutoAccepted(int acceptedCount)
        {
            if (Platform != "wechat" || acceptedCount <= 0) return;
            ClientWebSocket? ws;
            CancellationToken ct;
            lock (_lifecycleLock)
            {
                ws = _activeSocket;
                if (ws is null || ws.State != WebSocketState.Open || State != ImConnectorState.Running || _runCts is null)
                    return;
                ct = _runCts.Token;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // Allow WeChat 4.x contact store a brief settle window after clicking Confirm
                    await Task.Delay(1600, ct);
                    await TriggerIncrementalContactsSyncAsync(ws, ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    AddLog("WARN", "SYNC", $"好友自动通过后的联系人增量同步异常：{ex.Message}");
                }
            }, ct);
        }

        // =========================================================================
        // Main Lifecycle & Exponential Backoff Reconnect Loop
        // =========================================================================

        private async Task RunMainReconnectLoopAsync(CancellationTokenSource runCts, CancellationToken ct)
        {
            using var ownedCts = runCts;
            int attempt = 0;
            var rng = new Random();

            try
            {
                while (!ct.IsCancellationRequested)
            {
                bool immediateReconnect = false;
                try
                {
                    // Step 1: Collect currently logged-in WeChat / WeCom identity & avatar
                    SetState(ImConnectorState.CheckingAccount);
                    var identity = await DetectLocalLoginAsync(ct, Slot.BoundAccountId);
                    if (!identity.Found)
                    {
                        LastError = identity.Message;
                        EnvironmentStatusText = identity.Message;
                        AddLog("WARN", "ACCT", identity.Message);
                        await DelayWithJitterAsync(5, rng, ct);
                        continue;
                    }

                    // Local fast guard: if this slot is already bound to a specific account and user switched accounts,
                    // pause cleanly without hammering the server and auto-recover once switched back!
                    if (!string.IsNullOrWhiteSpace(Slot.BoundAccountId) &&
                        !string.Equals(identity.ThirdPartyUserId, Slot.BoundAccountId, StringComparison.OrdinalIgnoreCase))
                    {
                        string expectedAcct = string.IsNullOrWhiteSpace(Slot.BoundDisplayName) ? Slot.BoundAccountId : Slot.BoundDisplayName;
                        string expectedLabel = Platform == "wechat_work" && !string.IsNullOrWhiteSpace(Slot.BoundCorpName)
                            ? $"{Slot.BoundCorpName} · {expectedAcct}"
                            : expectedAcct;
                        string actualLabel = Platform == "wechat_work" && !string.IsNullOrWhiteSpace(identity.CorpName)
                            ? $"{identity.CorpName} · {identity.DisplayName}"
                            : identity.DisplayName;
                        LastError = Platform == "wechat_work"
                            ? $"该 License 已绑定企业微信【{expectedLabel}】，未检测到该企业在线（当前：【{actualLabel}】），请切回或登录原企业（恢复后自动重连）。"
                            : $"该 License 已绑定账号【{expectedLabel}】，与当前登录账号【{actualLabel}】不一致，请切回原账号（切回后自动恢复）。";
                        EnvironmentStatusText = LastError;
                        if (State != ImConnectorState.AuthBlocked)
                        {
                            AddLog("ERR", "AUTH", LastError);
                            SetState(ImConnectorState.AuthBlocked);
                        }
                        await Task.Delay(TimeSpan.FromSeconds(8), ct);
                        continue;
                    }

                    BoundPlatform = Platform;
                    BoundAccountId = identity.ThirdPartyUserId;
                    BoundAccountName = identity.DisplayName;
                    BoundCorpName = identity.CorpName;
                    BoundAccountAvatarUrl = (identity.AvatarUrl ?? string.Empty).Trim();
                    TargetProcessPid = identity.Pid;
                    LastError = string.Empty;
                    StateChanged?.Invoke();

                    int effectiveThirdAccountId = Slot.ThirdAccountId;

                    // Step 2: Verify/refresh binding with License HTTP adapter ONLY when OrgLicense mode is enabled
                    if (Config.RequiresOrgLicense)
                    {
                        SetState(ImConnectorState.Authenticating);
                        string bindLabel = FormatServerBindDisplayName(Platform, BoundAccountName, BoundCorpName);
                        var bindRes = await ZhimeiLicenseClient.BindAsync(
                            Config.ImHttpBaseUrl,
                            Config.OrgLicense,
                            Slot.PersonalLicense,
                            Platform,
                            BoundAccountId,
                            bindLabel,
                            BoundAccountAvatarUrl,
                            ct);

                        if (!bindRes.Success)
                        {
                            LastError = bindRes.Message;
                            AddLog("ERR", "AUTH", $"授权校验未通过：{bindRes.Message}");
                            bool isAccountMismatch = bindRes.ErrorCode == 2006;
                            if (isAccountMismatch)
                            {
                                if (!string.IsNullOrWhiteSpace(bindRes.BoundUserId))
                                {
                                    Slot.BoundAccountId = bindRes.BoundUserId;
                                    Slot.BoundDisplayName = bindRes.BoundDisplayName;
                                    Config.Save();
                                }
                                SetState(ImConnectorState.AuthBlocked);
                                await Task.Delay(TimeSpan.FromSeconds(8), ct);
                                continue;
                            }
                            if (bindRes.ErrorCode is 2001 or 2002 or 2003 or 2005)
                            {
                                AbortChannelForFatalAuth(bindRes.ErrorCode, bindRes.Message);
                                return;
                            }
                            await DelayWithJitterAsync(ComputeBackoffSec(++attempt), rng, ct);
                            continue;
                        }

                        if (bindRes.ThirdAccountId > 0) effectiveThirdAccountId = bindRes.ThirdAccountId;
                    }

                    // Step 3: Open WebSocket & authenticate (Chapter 3.1)
                    SetState(attempt == 0 ? ImConnectorState.Connecting : ImConnectorState.Reconnecting);
                    string fullWsUrl = ZhimeiImProtocol.BuildAuthWebSocketUrl(
                        baseWsUrl: Config.ImWsUrl,
                        thirdAccountId: effectiveThirdAccountId,
                        connectorKey: Slot.PersonalLicense,
                        thirdPartyUserId: BoundAccountId,
                        platform: Platform,
                        version: Config.ConnectorVersion,
                        connectorInstanceId: Slot.ConnectorInstanceId,
                        orgLicence: Config.RequiresOrgLicense ? Config.OrgLicense : null,
                        orgLicenceFieldName: "org_license",
                        avatarUrl: Config.RequiresOrgLicense ? BoundAccountAvatarUrl : null,
                        avatarFieldName: "avatar_url");
                    AddLog("INFO", "WS", $"发起连接：{ZhimeiImProtocol.MaskAuthUrlForLog(fullWsUrl)}");

                    using var ws = new ClientWebSocket();
                    ws.Options.KeepAliveInterval = TimeSpan.Zero; // Explicit protocol ping/pong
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
                            AbortChannelForFatalAuth(auth.ErrorCode, auth.Message);
                            return;
                        }

                        await DelayWithJitterAsync(ComputeBackoffSec(++attempt), rng, ct);
                        continue;
                    }

                    // Auth succeeded! Persist binding snapshot cleanly
                    attempt = 0;
                    ConnectorId = auth.ConnectorId;
                    ActiveThirdAccountId = auth.ThirdAccountId > 0 ? auth.ThirdAccountId : effectiveThirdAccountId;
                    if (ActiveThirdAccountId > 0) Slot.ThirdAccountId = ActiveThirdAccountId;
                    Slot.BoundAccountId = BoundAccountId;
                    Slot.BoundDisplayName = BoundAccountName;
                    if (!string.IsNullOrWhiteSpace(BoundCorpName)) Slot.BoundCorpName = BoundCorpName;
                    Slot.BoundAvatarUrl = BoundAccountAvatarUrl;
                    Config.Save();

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
                    _wecomEventChannel = Platform == "wechat_work"
                        ? Channel.CreateUnbounded<WeComEvent>(new UnboundedChannelOptions
                        {
                            SingleReader = true,
                            SingleWriter = false
                        })
                        : null;

                    SetState(ImConnectorState.Running);
                    AddLog("OK", "AUTH", $"智美 IM 认证通过（connector_id={ConnectorId}, account_id={ActiveThirdAccountId}, 账号={BoundAccountName}）");

                    // Flush any downlink receipts buffered while WebSocket was transiently disconnected
                    await FlushPendingReceiptsAsync(ws, ct);

                    // Step 4: Run concurrent session workers until disconnect, pong timeout, stall, or account switch
                    using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var reconnectReason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

                    var recvTask = ReceiveLoopAsync(ws, sessionCts.Token, reason => reconnectReason.TrySetResult(reason));
                    var pingTask = PingAndWatchdogLoopAsync(ws, sessionCts.Token, reason => reconnectReason.TrySetResult(reason));
                    var healthTask = HealthAndSyncPatrolLoopAsync(ws, sessionCts.Token, reason => reconnectReason.TrySetResult(reason));
                    var deltaTask = Platform == "wechat"
                        ? PersonalWeChatDeltaWatcherAsync(ws, sessionCts.Token)
                        : Task.Delay(Timeout.Infinite, sessionCts.Token);
                    var downlinkTask = DownlinkWorkerLoopAsync(ws, _downlinkChannel.Reader, sessionCts.Token);
                    var wecomEventTask = _wecomEventChannel is not null
                        ? WeComEventWorkerLoopAsync(ws, _wecomEventChannel.Reader, sessionCts.Token)
                        : Task.CompletedTask;

                    await Task.WhenAny(recvTask, pingTask, healthTask, reconnectReason.Task);

                    string stopTrigger = reconnectReason.Task.IsCompletedSuccessfully
                        ? reconnectReason.Task.Result
                        : "connection_closed";

                    immediateReconnect = stopTrigger is "pong_timeout" or "ping_send_failed" or "event_loop_stall" or "account_switched";

                    try { sessionCts.Cancel(); } catch { }
                    _downlinkChannel.Writer.TryComplete();
                    _wecomEventChannel?.Writer.TryComplete();
                    try
                    {
                        await Task.WhenAll(
                            SuppressCancelAsync(recvTask),
                            SuppressCancelAsync(pingTask),
                            SuppressCancelAsync(healthTask),
                            SuppressCancelAsync(deltaTask),
                            SuppressCancelAsync(downlinkTask),
                            SuppressCancelAsync(wecomEventTask));
                    }
                    catch { }

                    lock (_lifecycleLock)
                    {
                        if (ReferenceEquals(_activeSocket, ws)) _activeSocket = null;
                        _downlinkChannel = null;
                        _wecomEventChannel = null;
                    }

                    if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        try
                        {
                            using var closeCts = new CancellationTokenSource(CloseTimeout);
                            string closeReason = !string.IsNullOrEmpty(_stopReason) ? _stopReason : stopTrigger;
                            if (ws.State == WebSocketState.Open && !string.IsNullOrEmpty(_stopReason) && !_disposed)
                            {
                                byte[] readyFalse = ZhimeiImProtocol.BuildWeChatReadyChanged(
                                    false, closeReason, BoundAccountId, ConnectorId, ActiveThirdAccountId);
                                await SendWsFrameSafeAsync(ws, readyFalse, closeCts.Token);
                            }
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, closeReason, closeCts.Token);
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
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_runCts, ownedCts))
                    {
                        _runCts = null;
                    }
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
        // Account Identity & Avatar Detection (Enforces Login-Before-Bind)
        // =========================================================================

        public static string FormatServerBindDisplayName(string platform, string displayName, string corpName)
        {
            string dn = (displayName ?? string.Empty).Trim();
            string cn = (corpName ?? string.Empty).Trim();
            if (platform == "wechat_work" && !string.IsNullOrWhiteSpace(cn) &&
                !dn.Contains(cn, StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(dn) ? cn : $"{dn}（{cn}）";
            }
            return dn;
        }

        public async Task<PlatformIdentity> DetectLocalLoginAsync(
            CancellationToken ct = default,
            string? preferredAccountId = null,
            bool allowHeavyRefresh = true)
        {
            if (Platform == "wechat_work")
            {
                int pid = WeComPaths.GetPrimaryWXWorkPid();
                if (pid <= 0)
                {
                    return new PlatformIdentity(false, Platform, "", "", "", null, 0,
                        "未检测到企业微信登录，请先启动并登录电脑版企业微信。");
                }

                if (allowHeavyRefresh || (AppServices.WeComSync.LiveLoggedInAccounts.Count == 0 && AppServices.WeComSync.ActiveReader is null))
                {
                    await AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: false, ct: ct);
                }

                var liveAccounts = AppServices.WeComSync.LiveLoggedInAccounts;

                // Strict 1-License-1-Enterprise matching against LIVE logged-in enterprises in WXWork.exe
                if (!string.IsNullOrWhiteSpace(preferredAccountId))
                {
                    var exact = liveAccounts.FirstOrDefault(a =>
                        string.Equals(a.AccountId, preferredAccountId, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a.SelfUser.UserId, preferredAccountId, StringComparison.OrdinalIgnoreCase));
                    if (exact is not null)
                    {
                        return new PlatformIdentity(
                            true,
                            Platform,
                            exact.AccountId,
                            exact.SelfUser.DisplayName,
                            exact.SelfUser.AvatarUrl,
                            null,
                            pid,
                            "OK",
                            exact.CorpName,
                            exact.SelfUser.Account,
                            exact.SelfUser.Phone,
                            exact.CorpLogoUrl);
                    }
                }

                var primary = liveAccounts.FirstOrDefault(a => a.IsPrimary) ?? liveAccounts.FirstOrDefault();
                if (primary is null)
                {
                    return new PlatformIdentity(false, Platform, "", "", "", null, pid,
                        "已检测到企业微信进程，正在等待当前登录企业数据加载完成...");
                }

                return new PlatformIdentity(
                    true,
                    Platform,
                    primary.AccountId,
                    primary.SelfUser.DisplayName,
                    primary.SelfUser.AvatarUrl,
                    null,
                    pid,
                    "OK",
                    primary.CorpName,
                    primary.SelfUser.Account,
                    primary.SelfUser.Phone,
                    primary.CorpLogoUrl);
            }
            else
            {
                var procs = WeChat4Paths.FindWeixinProcesses();
                int pid = procs.Count > 0 ? procs[0].Pid : 0;
                if (pid <= 0)
                {
                    return new PlatformIdentity(false, Platform, "", "", "", null, 0,
                        "未检测到个人微信登录，请先启动并登录电脑版微信。");
                }

                var reader = AppServices.WeChat4Sync.ActiveReader;
                if (allowHeavyRefresh || reader is null)
                {
                    var snap = await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false, ct: ct);
                    reader = AppServices.WeChat4Sync.ActiveReader;
                    if (!snap.Success || reader is null || string.IsNullOrWhiteSpace(reader.SelfWxid))
                    {
                        return new PlatformIdentity(false, Platform, "", "", "", null, pid,
                            $"已检测到电脑微信 (PID={pid})，请完成扫码登录后重试。");
                    }
                }
                if (string.IsNullOrWhiteSpace(reader.SelfWxid))
                {
                    return new PlatformIdentity(false, Platform, "", "", "", null, pid,
                        $"已检测到电脑微信 (PID={pid})，请完成扫码登录后重试。");
                }

                string avatarUrl = reader.SelfContact?.AvatarUrl ?? string.Empty;
                byte[]? avatarBytes = null;
                if (allowHeavyRefresh && string.IsNullOrWhiteSpace(avatarUrl))
                {
                    try { avatarBytes = await reader.TryGetAvatarBytesAsync(reader.SelfWxid, ct); } catch { }
                }

                return new PlatformIdentity(
                    true,
                    Platform,
                    reader.SelfWxid,
                    reader.SelfContact?.DisplayName ?? reader.SelfWxid,
                    avatarUrl,
                    avatarBytes,
                    pid,
                    "OK",
                    string.Empty,
                    reader.SelfContact?.Alias ?? string.Empty,
                    reader.SelfContact?.Phone ?? string.Empty);
            }
        }

        public Task<string> UploadSelfAvatarIfNeededAsync(PlatformIdentity identity, CancellationToken ct = default)
        {
            // Per Party A protocol: avatar_url must pass WeChat/WeCom's own CDN/OSS URL directly
            // (e.g. https://wx.qlogo.cn/mmhead/...) instead of re-uploading avatar files to /files/upload.
            return Task.FromResult((identity.AvatarUrl ?? string.Empty).Trim());
        }

        public bool MatchesAnyLoggedInWeComAccount(string targetAccountId)
        {
            if (Platform != "wechat_work" || string.IsNullOrWhiteSpace(targetAccountId)) return false;
            return AppServices.WeComSync.LiveLoggedInAccounts.Any(a =>
                string.Equals(a.AccountId, targetAccountId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.SelfUser.UserId, targetAccountId, StringComparison.OrdinalIgnoreCase));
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
                    case "message_received":
                    {
                        var data = root.TryGetProperty("data", out var d) ? d : root;
                        string oid = ZhimeiImProtocol.GetStr(data, "original_message_id");
                        if (!string.IsNullOrWhiteSpace(oid))
                        {
                            AddLog("OK", "ACK", $"服务端已确认收到上行消息：{oid}");
                        }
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
                    case "auth_failed":
                    {
                        var data = root.TryGetProperty("data", out var d) ? d : root;
                        int errCode = ZhimeiImProtocol.GetInt(data, "error_code");
                        string reason = ZhimeiImProtocol.GetStr(data, "reason", ZhimeiImProtocol.GetStr(data, "message", "授权已失效"));
                        AddLog("ERR", "AUTH", $"服务端终止授权（code={errCode}）：{reason}");
                        if (errCode is 2001 or 2002 or 2003 or 2005 or 2006 or 2008)
                        {
                            AbortChannelForFatalAuth(errCode, reason);
                        }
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
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                AddLog("WARN", "HEALTH", $"健康巡检初始化异常（将继续周期巡检）：{ex.Message}");
            }

            using var timer = new PeriodicTimer(HealthPatrolInterval);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!await timer.WaitForNextTickAsync(ct)) break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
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
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AddLog("WARN", "HEALTH", $"健康巡检异常（将继续下次巡检）：{ex.Message}");
                }
            }
        }

        private async Task EvaluateHealthAndReportAsync(ClientWebSocket ws, CancellationToken ct, Action<string> requestReconnect)
        {
            var identity = await DetectLocalLoginAsync(ct, BoundAccountId);
            TargetProcessPid = identity.Pid;

            // 1. Check if WeChat/WeCom exited
            if (!identity.Found)
            {
                bool wasReady = _lastReportedReady;
                EnvironmentStatusText = identity.Message;
                SetState(ImConnectorState.PausedByEnvironment);
                await EmitReadyStateIfNeededAsync(ws, ready: false, reason: "wechat_not_running", ct);
                if (Platform == "wechat_work" && wasReady)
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
                    $"检测到账号切换（原={BoundAccountId} -> 新={identity.ThirdPartyUserId}），立即暂停原账号任务并重新鉴权！");
                EnvironmentStatusText = "检测到账号切换，正在暂停任务并重新鉴权...";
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
                if (changed && !ready)
                {
                    AddLog("WARN", "HEALTH", $"运行环境暂不可用（{cleanReason}），已上报暂停接收下行任务。");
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
                    case "sync_all":
                        await ExecuteInitialAndFullSyncAsync(ws, ct);
                        break;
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
                    case "sync_avatar":
                    case "sync_avatars":
                        if (cmd.AvatarTargets.Count > 0)
                        {
                            await HydrateAvatarTargetsAsync(ws, cmd.AvatarTargets, ct);
                        }
                        break;
                    case "prepare_chat":
                        if (BoundPlatform == "wechat" && !string.IsNullOrWhiteSpace(cmd.GroupExternalId))
                        {
                            bool isGrp = string.Equals(cmd.TargetType, "group", StringComparison.OrdinalIgnoreCase) ||
                                         WeChat4Reader.IsGroupUsername(cmd.GroupExternalId);
                            _ = AppServices.ImOutbound.TryPreWarmWeChatTargetAsync(cmd.GroupExternalId, isGrp, ct);
                        }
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
            var id = await DetectLocalLoginAsync(ct, Slot.BoundAccountId);
            // Always pass native WeChat/WeCom OSS avatar URL directly without re-uploading avatar bytes to /files/upload
            string avatarUrl = !string.IsNullOrWhiteSpace(id.AvatarUrl) ? id.AvatarUrl.Trim() : BoundAccountAvatarUrl;
            if (!string.IsNullOrWhiteSpace(avatarUrl))
            {
                BoundAccountAvatarUrl = avatarUrl;
            }

            byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("account_profile_sync_result", BoundAccountId, w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("success", id.Found);
                if (!id.Found) w.WriteString("reason", id.Message);
                else w.WriteNull("reason");
                w.WritePropertyName("profile");
                w.WriteStartObject();
                w.WriteString("third_party_user_id", id.ThirdPartyUserId);
                if (BoundPlatform == "wechat_work") w.WriteString("user_id", id.ThirdPartyUserId);
                w.WriteString("wx_id", id.ThirdPartyUserId);
                w.WriteString("nick_name", id.DisplayName);
                w.WriteString("avatar_url", avatarUrl);
                if (!string.IsNullOrWhiteSpace(id.Phone)) w.WriteString("mobile", id.Phone);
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
                var reader = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId);
                var groups = (reader?.Groups ?? [])
                    .OrderByDescending(g => g.LastMessageTime)
                    .ThenByDescending(g => g.Members.Count)
                    .ThenBy(g => g.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_list_sync_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("success", reader is not null);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    foreach (var g in groups)
                    {
                        string av = GetCachedOrRawAvatarUrl("group", g.ConversationId, g.AvatarUrl);
                        w.WriteStartObject();
                        w.WriteString("external_id", g.ConversationId);
                        w.WriteString("chat_room_id", g.ConversationId);
                        w.WriteString("room_id", g.RoomId);
                        w.WriteString("name", g.DisplayName);
                        w.WriteString("remark", g.Remark);
                        w.WriteString("avatar_url", av);
                        w.WriteNumber("member_count", g.Members.Count);
                        w.WriteNumber("last_active_ts", g.LastMessageTime);
                        if (!string.IsNullOrWhiteSpace(g.LastMessageSummary)) w.WriteString("last_message_summary", g.LastMessageSummary);
                        w.WriteString("group_category", g.GroupCategory);
                        w.WriteBoolean("is_external_group", g.IsExternalGroup);
                        w.WriteBoolean("is_full_snapshot", g.IsFullSnapshot);
                        if (!string.IsNullOrWhiteSpace(g.OwnerCorpName)) w.WriteString("corp_name", g.OwnerCorpName);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }, ConnectorId, ActiveThirdAccountId);
                await SendWsFrameSafeAsync(ws, frame, ct);

                string corpNote = !string.IsNullOrWhiteSpace(reader?.SelfCorpName) ? $"（企业：{reader.SelfCorpName}）" : string.Empty;
                AddLog("OK", "SYNC", $"已上报企微群列表 {groups.Count} 个{corpNote}。");
            }
            else
            {
                await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false, ct: ct);
                var (reader, _, groupSnapshot) = AppServices.WeChat4Sync.GetActiveSnapshot();
                var groups = groupSnapshot
                    .OrderByDescending(g => g.LastMessageTime)
                    .ThenByDescending(g => g.HasMessages)
                    .ThenBy(g => g.GroupName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("group_list_sync_result", BoundAccountId, w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("success", reader is not null);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    foreach (var g in groups)
                    {
                        string av = GetCachedOrRawAvatarUrl("group", g.Username, g.AvatarUrl);
                        w.WriteStartObject();
                        w.WriteString("external_id", g.Username);
                        w.WriteString("chat_room_id", g.Username);
                        w.WriteString("name", g.GroupName);
                        w.WriteString("avatar_url", av);
                        w.WriteNumber("member_count", g.MemberCount);
                        if (!string.IsNullOrWhiteSpace(g.MyNickname)) w.WriteString("my_nickname", g.MyNickname);
                        if (!string.IsNullOrWhiteSpace(g.Announcement)) w.WriteString("announcement", g.Announcement);
                        w.WriteNumber("last_active_ts", g.LastMessageTime);
                        if (!string.IsNullOrWhiteSpace(g.LastMessageSummary)) w.WriteString("last_message_summary", g.LastMessageSummary);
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
                var g = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId)?.FindGroup(groupExternalId);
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
                        w.WriteString("chat_room_id", g.ConversationId);
                        w.WriteString("name", g.DisplayName);
                        w.WriteString("avatar_url", GetCachedOrRawAvatarUrl("group", g.ConversationId, g.AvatarUrl));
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
                var g = AppServices.WeChat4Sync.GetActiveSnapshot().Groups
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
                        w.WriteString("chat_room_id", g.Username);
                        w.WriteString("name", g.GroupName);
                        w.WriteString("avatar_url", GetCachedOrRawAvatarUrl("group", g.Username, g.AvatarUrl));
                        w.WriteString("my_nickname", g.MyNickname);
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
                var g = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId)?.FindGroup(groupExternalId);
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
                var g = AppServices.WeChat4Sync.GetActiveSnapshot().Groups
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
                            w.WriteNumber("gender", m.Gender == "男" ? 1 : m.Gender == "女" ? 2 : 0);
                            w.WriteString("region", m.Region);
                            w.WriteString("signature", m.Signature);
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
                var g = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId)?.FindGroup(groupExternalId);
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
                var g = AppServices.WeChat4Sync.GetActiveSnapshot().Groups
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
                var reader = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId);
                if (reader is null) return;

                var users = reader.Users
                    .OrderByDescending(u => u.LastMessageTime)
                    .ThenBy(u => u.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                // 1. Optional batch snapshot for local Mock server; direct standard mode uses pure §3.5 contact_update frames
                if (Config.RequiresOrgLicense)
                {
                    const int contactBatchChunk = 200;
                    for (int offset = 0; offset < users.Count; offset += contactBatchChunk)
                    {
                        int take = Math.Min(contactBatchChunk, users.Count - offset);
                        byte[] batchFrame = ZhimeiImProtocol.BuildPlatformEvent("contact_list_sync_result", BoundAccountId, w =>
                        {
                            w.WriteStartObject();
                            w.WriteBoolean("success", true);
                            w.WritePropertyName("items");
                            w.WriteStartArray();
                            for (int idx = offset; idx < offset + take; idx++)
                            {
                                var u = users[idx];
                                w.WriteStartObject();
                                w.WriteString("external_id", u.UserId);
                                w.WriteString("name", u.Name);
                                w.WriteString("remark_name", u.Remark);
                                w.WriteString("notes", u.Description);
                                w.WriteString("avatar_url", GetCachedOrRawAvatarUrl("person", u.UserId, u.AvatarUrl));
                                w.WriteString("phone", u.Phone);
                                w.WriteString("wechat", u.Account);
                                w.WriteNumber("gender", u.Gender);
                                w.WriteNumber("last_active_ts", u.LastMessageTime);
                                if (!string.IsNullOrWhiteSpace(u.LastMessageSummary)) w.WriteString("last_message_summary", u.LastMessageSummary);
                                w.WriteString("contact_category", u.ContactCategory);
                                w.WriteBoolean("is_external", u.IsExternal);
                                w.WriteString("company", u.ExternalCorpName);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                            w.WriteEndObject();
                        }, ConnectorId, ActiveThirdAccountId);
                        if (!await SendWsFrameSafeAsync(ws, batchFrame, ct)) return;
                    }
                }

                // 2. Standard per-contact protocol frames (doc §3.5)
                foreach (var u in users)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] frame = ZhimeiImProtocol.BuildContactUpdate(
                        externalId: u.UserId,
                        name: u.Name,
                        remarkName: u.Remark,
                        notes: u.Description,
                        avatarUrl: GetCachedOrRawAvatarUrl("person", u.UserId, u.AvatarUrl),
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
                            w.WriteString("owner_corp", u.OwnerCorpName);
                            w.WriteString("unionid", u.UnionId);
                            w.WriteNumber("last_active_ts", u.LastMessageTime);
                            if (!string.IsNullOrWhiteSpace(u.LastMessageSummary)) w.WriteString("last_message_summary", u.LastMessageSummary);
                            w.WriteEndObject();
                        },
                        connectorId: ConnectorId,
                        thirdAccountId: ActiveThirdAccountId);
                    if (!await SendWsFrameSafeAsync(ws, frame, ct)) return;
                    sent++;
                    if (sent % 150 == 0) await Task.Yield();
                }
            }
            else
            {
                await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false, ct: ct);
                var (reader, friendSnapshot, _) = AppServices.WeChat4Sync.GetActiveSnapshot();
                if (reader is null) return;

                var friends = friendSnapshot
                    .OrderByDescending(f => f.LastMessageTime)
                    .ThenByDescending(f => f.HasMessages)
                    .ThenBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                // 1. Optional batch snapshot for local Mock server; direct standard mode uses pure §3.5 contact_update frames
                if (Config.RequiresOrgLicense)
                {
                    const int wxBatchChunk = 200;
                    for (int offset = 0; offset < friends.Count; offset += wxBatchChunk)
                    {
                        int take = Math.Min(wxBatchChunk, friends.Count - offset);
                        byte[] batchFrame = ZhimeiImProtocol.BuildPlatformEvent("contact_list_sync_result", BoundAccountId, w =>
                        {
                            w.WriteStartObject();
                            w.WriteBoolean("success", true);
                            w.WritePropertyName("items");
                            w.WriteStartArray();
                            for (int idx = offset; idx < offset + take; idx++)
                            {
                                var f = friends[idx];
                                int gender = f.Gender == "男" ? 1 : f.Gender == "女" ? 2 : 0;
                                w.WriteStartObject();
                                w.WriteString("external_id", f.Username);
                                w.WriteString("name", f.NickName);
                                w.WriteString("remark_name", f.Remark);
                                w.WriteString("notes", f.Description);
                                w.WriteString("avatar_url", GetCachedOrRawAvatarUrl("person", f.Username, f.AvatarUrl));
                                w.WriteString("phone", f.Phone);
                                w.WriteString("wechat", f.Alias);
                                w.WriteNumber("gender", gender);
                                w.WriteNumber("last_active_ts", f.LastMessageTime);
                                if (!string.IsNullOrWhiteSpace(f.LastMessageSummary)) w.WriteString("last_message_summary", f.LastMessageSummary);
                                w.WriteString("contact_category", f.ContactCategory);
                                w.WriteBoolean("is_wecom_contact", f.IsWeComContact);
                                w.WriteString("region", f.Region);
                                w.WriteString("signature", f.Signature);
                                w.WriteString("tags", f.Tags);
                                if (!string.IsNullOrWhiteSpace(f.AddedDate)) w.WriteString("added_date", f.AddedDate);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                            w.WriteEndObject();
                        }, ConnectorId, ActiveThirdAccountId);
                        if (!await SendWsFrameSafeAsync(ws, batchFrame, ct)) return;
                    }
                }

                // 2. Standard per-contact protocol frames (doc §3.5)
                foreach (var f in friends)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!await SendSingleWeChatContactUpdateAsync(ws, f, ct)) break;
                    _wxSyncedContactSnapshots[f.Username] = ComputeWeChatContactFingerprint(f);
                    sent++;
                    if (sent % 150 == 0) await Task.Yield();
                }
            }
            AddLog("OK", "SYNC", $"已完成联系人同步上报：{sent} 条。");
        }

        private async Task TriggerIncrementalContactsSyncAsync(ClientWebSocket ws, CancellationToken ct)
        {
            if (BoundPlatform != "wechat") return;
            var snap = await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true, ct: ct);
            var (reader, friendSnapshot, _) = AppServices.WeChat4Sync.GetActiveSnapshot();
            if (!snap.Success || reader is null) return;
            if (!string.Equals(reader.SelfWxid, BoundAccountId, StringComparison.OrdinalIgnoreCase)) return;

            int sent = 0;
            foreach (var f in friendSnapshot)
            {
                ct.ThrowIfCancellationRequested();
                string fp = ComputeWeChatContactFingerprint(f);
                if (_wxSyncedContactSnapshots.TryGetValue(f.Username, out string? oldFp) &&
                    string.Equals(oldFp, fp, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!await SendSingleWeChatContactUpdateAsync(ws, f, ct)) break;
                _wxSyncedContactSnapshots[f.Username] = fp;
                sent++;
            }

            if (sent > 0)
            {
                AddLog("OK", "SYNC", $"自动同意好友后已增量同步 {sent} 位新/变更联系人（contact_update）。");
            }
        }

        private async Task<bool> SendSingleWeChatContactUpdateAsync(ClientWebSocket ws, WeChat4Contact f, CancellationToken ct)
        {
            int gender = f.Gender == "男" ? 1 : f.Gender == "女" ? 2 : 0;
            byte[] frame = ZhimeiImProtocol.BuildContactUpdate(
                externalId: f.Username,
                name: f.NickName,
                remarkName: f.Remark,
                notes: f.Description,
                avatarUrl: GetCachedOrRawAvatarUrl("person", f.Username, f.AvatarUrl),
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
                    w.WriteString("signature", f.Signature);
                    w.WriteString("tags", f.Tags);
                    if (!string.IsNullOrWhiteSpace(f.AddedDate)) w.WriteString("added_date", f.AddedDate);
                    w.WriteNumber("last_active_ts", f.LastMessageTime);
                    if (!string.IsNullOrWhiteSpace(f.LastMessageSummary)) w.WriteString("last_message_summary", f.LastMessageSummary);
                    w.WriteEndObject();
                },
                connectorId: ConnectorId,
                thirdAccountId: ActiveThirdAccountId);
            return await SendWsFrameSafeAsync(ws, frame, ct);
        }

        private static string ComputeWeChatContactFingerprint(WeChat4Contact f) =>
            $"{f.NickName}|{f.Remark}|{f.Description}|{f.Phone}|{f.Alias}|{f.AvatarUrl}|{f.Tags}|{f.Region}";

        // =========================================================================
        // Background & On-Demand Real Avatar Upload (Local DB / Group 9-Grid Collage)
        // =========================================================================

        private string BuildAvatarCacheKey(string targetType, string externalId) =>
            $"{BoundPlatform}|{(targetType == "group" ? "group" : "person")}|{externalId.Trim()}";

        private string GetCachedOrRawAvatarUrl(string targetType, string externalId, string? rawUrl)
        {
            // Prefer native WeChat/WeCom OSS avatar URL (e.g. https://wx.qlogo.cn/mmhead/...) directly;
            // never overwrite a real Tencent CDN URL with a re-uploaded /files/upload copy.
            if (!string.IsNullOrWhiteSpace(rawUrl))
            {
                return rawUrl.Trim();
            }
            if (!string.IsNullOrWhiteSpace(externalId) &&
                _uploadedAvatarUrlCache.TryGetValue(BuildAvatarCacheKey(targetType, externalId), out string? cached) &&
                !string.IsNullOrWhiteSpace(cached))
            {
                return cached;
            }
            return string.Empty;
        }

        private async Task HydrateAvatarTargetsAsync(
            ClientWebSocket ws,
            IReadOnlyList<(string ExternalId, string TargetType)> targets,
            CancellationToken ct)
        {
            if (targets.Count == 0 || ws.State != WebSocketState.Open) return;

            var pendingBatch = new ConcurrentQueue<(string TargetType, string ExternalId, string AvatarUrl)>();
            var flushLock = new SemaphoreSlim(1, 1);

            async Task FlushBatchAsync(bool force)
            {
                if (!force && pendingBatch.Count < 4) return;
                await flushLock.WaitAsync(ct);
                try
                {
                    var items = new List<(string TargetType, string ExternalId, string AvatarUrl)>(12);
                    while (pendingBatch.TryDequeue(out var item))
                    {
                        items.Add(item);
                    }
                    if (items.Count == 0 || ws.State != WebSocketState.Open) return;

                    byte[] frame = ZhimeiImProtocol.BuildPlatformEvent("avatar_batch_updated", BoundAccountId, w =>
                    {
                        w.WriteStartObject();
                        w.WritePropertyName("items");
                        w.WriteStartArray();
                        foreach (var it in items)
                        {
                            w.WriteStartObject();
                            w.WriteString("target_type", it.TargetType);
                            w.WriteString("external_id", it.ExternalId);
                            w.WriteString("avatar_url", it.AvatarUrl);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }, ConnectorId, ActiveThirdAccountId);
                    await SendWsFrameSafeAsync(ws, frame, ct);
                }
                finally
                {
                    flushLock.Release();
                }
            }

            var tasks = new List<Task>(targets.Count);
            foreach (var (rawId, rawType) in targets)
            {
                string extId = (rawId ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(extId)) continue;
                string targetType = string.Equals(rawType, "group", StringComparison.OrdinalIgnoreCase) ? "group" : "person";
                string cacheKey = BuildAvatarCacheKey(targetType, extId);

                if (_uploadedAvatarUrlCache.TryGetValue(cacheKey, out string? already) && !string.IsNullOrWhiteSpace(already))
                {
                    pendingBatch.Enqueue((targetType, extId, already));
                    continue;
                }
                if (!_avatarHydrationInFlight.TryAdd(cacheKey, 1)) continue;

                tasks.Add(Task.Run(async () =>
                {
                    bool entered = false;
                    try
                    {
                        await _avatarHydrationGate.WaitAsync(ct);
                        entered = true;
                        if (ws.State != WebSocketState.Open) return;

                        string url = await TryHydrateAndUploadSingleAvatarAsync(targetType, extId, ct);
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            pendingBatch.Enqueue((targetType, extId, url));
                            await FlushBatchAsync(force: false);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch { }
                    finally
                    {
                        if (entered)
                        {
                            try { _avatarHydrationGate.Release(); } catch (ObjectDisposedException) { }
                        }
                        _avatarHydrationInFlight.TryRemove(cacheKey, out _);
                    }
                }, ct));
            }

            try
            {
                await Task.WhenAll(tasks);
                await FlushBatchAsync(force: true);
            }
            catch (OperationCanceledException) { }
            finally
            {
                flushLock.Dispose();
            }
        }

        private async Task<string> TryHydrateAndUploadSingleAvatarAsync(string targetType, string externalId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(externalId)) return string.Empty;

            // Always prefer native WeChat/WeCom CDN avatar URL (never re-upload avatar files to /files/upload)
            string rawPlatformUrl = ResolveRawPlatformAvatarUrl(targetType, externalId);
            if (!string.IsNullOrWhiteSpace(rawPlatformUrl))
            {
                return rawPlatformUrl;
            }

            // Direct standard IM mode strictly avoids uploading avatar files to /files/upload
            if (!Config.RequiresOrgLicense)
            {
                return string.Empty;
            }

            string cacheKey = BuildAvatarCacheKey(targetType, externalId);
            if (_uploadedAvatarUrlCache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
            {
                return cached;
            }

            byte[]? bytes = null;
            try
            {
                if (BoundPlatform == "wechat_work")
                {
                    var reader = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId);
                    if (reader is not null)
                    {
                        if (targetType == "group")
                        {
                            var g = reader.FindGroup(externalId);
                            if (g is not null)
                            {
                                bytes = await reader.TryGetGroupAvatarOrCollageBytesAsync(g, ct);
                            }
                        }
                        else
                        {
                            var u = reader.FindUser(externalId);
                            bytes = await reader.TryGetUserAvatarBytesAsync(externalId, u?.AvatarUrl, u?.ConversationId, ct);
                        }
                    }
                }
                else
                {
                    var reader = AppServices.WeChat4Sync.ActiveReader;
                    if (reader is not null)
                    {
                        bytes = targetType == "group"
                            ? await reader.TryGetGroupAvatarOrCollageBytesAsync(externalId, ct)
                            : await reader.TryGetAvatarBytesAsync(externalId, ct);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            if (bytes is not { Length: >= 32 }) return string.Empty;

            bool isPng = bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
            string ext = isPng ? ".png" : ".jpg";
            string mime = isPng ? "image/png" : "image/jpeg";
            string safeShort = SanitizeAvatarFilenameToken(externalId);
            var up = await UploadFileBytesAsync(bytes, $"avatar_{targetType}_{safeShort}{ext}", mime, ct);
            if (up.Success && !string.IsNullOrWhiteSpace(up.FileUrl))
            {
                _uploadedAvatarUrlCache[cacheKey] = up.FileUrl;
                return up.FileUrl;
            }
            return string.Empty;
        }

        private string ResolveRawPlatformAvatarUrl(string targetType, string externalId)
        {
            if (BoundPlatform == "wechat_work")
            {
                var reader = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId);
                if (reader is null) return string.Empty;
                return targetType == "group"
                    ? (reader.FindGroup(externalId)?.AvatarUrl ?? string.Empty).Trim()
                    : (reader.FindUser(externalId)?.AvatarUrl ?? string.Empty).Trim();
            }

            var wxReader = AppServices.WeChat4Sync.ActiveReader;
            if (wxReader is null) return string.Empty;
            if (targetType == "group")
            {
                var g = AppServices.WeChat4Sync.GetActiveSnapshot().Groups
                    .FirstOrDefault(x => string.Equals(x.Username, externalId, StringComparison.OrdinalIgnoreCase));
                return (g?.AvatarUrl ?? string.Empty).Trim();
            }
            return (wxReader.FindContact(externalId)?.AvatarUrl ?? string.Empty).Trim();
        }

        private static string SanitizeAvatarFilenameToken(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "item";
            var sb = new StringBuilder(24);
            foreach (char c in raw)
            {
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                {
                    sb.Append(c);
                    if (sb.Length >= 24) break;
                }
            }
            return sb.Length > 0 ? sb.ToString() : "item";
        }

        // =========================================================================
        // Upstream Message Watchers (Personal WeChat WAL + WeCom EventDetected)
        // =========================================================================

        private async Task PersonalWeChatDeltaWatcherAsync(ClientWebSocket ws, CancellationToken ct)
        {
            AppServices.WeChat4Sync.EnsureFileWatcherForSignals();
            long seenGen = AppServices.WeChat4Sync.CurrentAnyDbChangeGen;
            bool firstPass = true;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!firstPass)
                    {
                        // Event-driven wakeup via FileSystemWatcher (~70ms latency!) with a 12s safety patrol cap
                        bool wokeByFsw = await AppServices.WeChat4Sync.WaitForAnyDbChangeAsync(seenGen, maxWaitMs: 12_000, ct);
                        if (wokeByFsw)
                        {
                            await Task.Delay(70, ct);
                        }
                        seenGen = AppServices.WeChat4Sync.CurrentAnyDbChangeGen;
                    }
                    firstPass = false;

                    if (State is not (ImConnectorState.Running or ImConnectorState.PausedByEnvironment)) continue;
                    var snap = await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true, ct: ct);
                    var reader = AppServices.WeChat4Sync.ActiveReader;
                    if (!snap.Success || reader is null) continue;
                    if (!string.Equals(reader.SelfWxid, BoundAccountId, StringComparison.OrdinalIgnoreCase)) continue;

                    await ProcessWeChatDeltaAsync(ws, reader, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    AddLog("WARN", "UP", $"个人微信增量监听异常（将自动继续）：{ex.Message}");
                    try { await Task.Delay(1500, ct); } catch (OperationCanceledException) { return; }
                }
            }
        }

        private async Task ProcessWeChatDeltaAsync(ClientWebSocket ws, WeChat4Reader reader, CancellationToken ct)
        {
            if (!_wxBaselineReady)
            {
                _wxConnectBaselineUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5;
                foreach (var kv in reader.SessionStates)
                {
                    _wxSessionWatermark[kv.Key] = kv.Value.LastTimestamp;
                    if (kv.Value.LastMsgLocalId > 0) _wxSessionLocalIdWatermark[kv.Key] = kv.Value.LastMsgLocalId;
                    _wxSessionSummaryWatermark[kv.Key] = kv.Value.Summary ?? string.Empty;
                }
                foreach (var g in reader.GetGroupsSnapshot())
                {
                    _wxGroupSnapshots[g.Username] = (g.GroupName, g.Members.Select(m => m.Username).ToHashSet(StringComparer.OrdinalIgnoreCase));
                }
                _wxBaselineReady = true;
                return;
            }

            foreach (var kv in reader.SessionStates)
            {
                string sessionKey = kv.Key;
                long ts = kv.Value.LastTimestamp;
                long msgLocalId = kv.Value.LastMsgLocalId;
                string curSummary = kv.Value.Summary ?? string.Empty;
                if (ts <= 0 && msgLocalId <= 0) continue;
                bool hadPrev = _wxSessionWatermark.TryGetValue(sessionKey, out long prevTs);
                bool hadPrevLocal = _wxSessionLocalIdWatermark.TryGetValue(sessionKey, out long prevLocalId);
                bool hadPrevSummary = _wxSessionSummaryWatermark.TryGetValue(sessionKey, out string? prevSummary);
                bool localIdAdvanced = msgLocalId > 0 && (!hadPrevLocal || msgLocalId != prevLocalId);
                bool summaryChanged = !string.IsNullOrEmpty(curSummary) &&
                                      (!hadPrevSummary || !string.Equals(prevSummary, curSummary, StringComparison.Ordinal));
                bool hasLagRetry = _wxSessionLagRetries.TryGetValue(sessionKey, out int lagRetryCount) && lagRetryCount > 0;
                if (hadPrev && ts <= prevTs && !localIdAdvanced && !summaryChanged && !hasLagRetry) continue;

                // Strictly gate personal WeChat upstream & OCR reading to real personal friends and group chats:
                // official accounts (gh_*), WeChat Pay, system notices, folded boxes, and strangers are ignored.
                var sessionContact = reader.FindContact(sessionKey);
                var sessionEligibility = WeChat4Reader.EvaluateChatSessionEligibility(sessionKey, sessionContact, reader.SelfWxid);
                if (sessionEligibility == WeChatSessionChatEligibility.RejectNonChat)
                {
                    if (ts > 0) _wxSessionWatermark[sessionKey] = ts;
                    if (msgLocalId > 0) _wxSessionLocalIdWatermark[sessionKey] = msgLocalId;
                    _wxSessionSummaryWatermark[sessionKey] = curSummary;
                    _wxSessionLagRetries.Remove(sessionKey);
                    continue;
                }
                if (sessionEligibility == WeChatSessionChatEligibility.DeferUnknownPendingContact)
                {
                    if (lagRetryCount >= 2)
                    {
                        if (ts > 0) _wxSessionWatermark[sessionKey] = ts;
                        if (msgLocalId > 0) _wxSessionLocalIdWatermark[sessionKey] = msgLocalId;
                        _wxSessionSummaryWatermark[sessionKey] = curSummary;
                        _wxSessionLagRetries.Remove(sessionKey);
                    }
                    else
                    {
                        _wxSessionLagRetries[sessionKey] = lagRetryCount + 1;
                    }
                    continue;
                }

                if (msgLocalId > 0) _wxSessionLocalIdWatermark[sessionKey] = msgLocalId;
                _wxSessionSummaryWatermark[sessionKey] = curSummary;

                // Keep a 5-second lookback window deduplicated by _wxReportedExtIds so same-second messages
                // and slight session/message flush skew are never missed!
                long effectiveFloorTs = hadPrev
                    ? Math.Max(_wxConnectBaselineUnix, prevTs - 5)
                    : _wxConnectBaselineUnix;
                bool isGroup = sessionEligibility == WeChatSessionChatEligibility.AllowGroup;
                var recent = reader.ReadMessages(sessionKey, maxCount: 20, skipSystem: true, ct: ct);

                long maxObservedCreateTime = 0;
                foreach (var m in recent)
                {
                    if (m.CreateTime > maxObservedCreateTime) maxObservedCreateTime = m.CreateTime;

                    // Handle WeChat 4.x recall (10002 / in-place overwritten row) BEFORE skipping system events!
                    if (m.Kind == "recall")
                    {
                        string recalledSvr = !string.IsNullOrWhiteSpace(m.ReferencedServerId)
                            ? m.ReferencedServerId
                            : (!string.IsNullOrWhiteSpace(m.ServerId) && m.ServerId != "0" ? m.ServerId : string.Empty);
                        bool recentEnough = m.CreateTime >= effectiveFloorTs ||
                                            (!string.IsNullOrWhiteSpace(recalledSvr) && _wxReportedExtIds.Contains($"wx4:s:{recalledSvr}"));
                        if (recentEnough)
                        {
                            string recallDedupKey = $"recall:{sessionKey}:{(!string.IsNullOrWhiteSpace(recalledSvr) ? recalledSvr : m.ExternalId)}";
                            if (_wxReportedExtIds.Add(recallDedupKey))
                            {
                                string recallSenderName = !string.IsNullOrWhiteSpace(m.SenderWxid)
                                    ? reader.ResolveDisplayName(m.SenderWxid)
                                    : m.SenderName;
                                await SendWsFrameSafeAsync(ws, ZhimeiImProtocol.BuildPlatformEvent("message_recalled", BoundAccountId, w =>
                                {
                                    w.WriteStartObject();
                                    w.WriteString("external_id", sessionKey);
                                    w.WriteString("target_type", isGroup ? "group" : "person");
                                    if (!string.IsNullOrWhiteSpace(recalledSvr))
                                    {
                                        w.WriteString("recalled_server_id", recalledSvr);
                                        w.WriteString("recalled_external_id", $"wx4:s:{recalledSvr}");
                                    }
                                    w.WriteString("sender_external_id", m.SenderWxid ?? string.Empty);
                                    w.WriteString("sender_name", recallSenderName);
                                    w.WriteString("summary", m.Content);
                                    w.WriteEndObject();
                                }, ConnectorId, ActiveThirdAccountId), ct);
                                AddLog("INFO", "UP", $"[撤回同步] 会话={sessionKey}，撤回ID={(string.IsNullOrEmpty(recalledSvr) ? "未知" : recalledSvr)}，{m.Content}");
                            }
                        }
                        continue;
                    }

                    if (m.CreateTime < effectiveFloorTs) continue;
                    if (m.IsSystemEvent || m.Kind is "system" or "friend_request") continue;
                    if (!_wxReportedExtIds.Add(m.ExternalId)) continue;

                    string mappedContentType = MapWeChatKindToProtocolType(m.Kind);
                    if (m.IsOutgoing &&
                        _echoTracker.TrySuppressIncomingObservation("wechat", sessionKey, m.Shard, m.LocalId, mappedContentType, m.Content))
                    {
                        continue; // Anti-echo: suppress RPA-sent text/image/voice/file messages from looping back to AI
                    }

                    await ReportWeChatMessageUpstreamAsync(ws, reader, sessionKey, isGroup, m, ct);
                    if (!m.IsOutgoing && AppServices.Settings.Current.RpaAutoOcrRead)
                    {
                        try
                        {
                            string sessionTitle = isGroup
                                ? (reader.GetGroupsSnapshot().FirstOrDefault(g => string.Equals(g.Username, sessionKey, StringComparison.OrdinalIgnoreCase))?.GroupName ?? sessionKey)
                                : reader.ResolveDisplayName(sessionKey);
                            List<string>? altNames = null;
                            if (!isGroup)
                            {
                                var friend = reader.GetFriendsSnapshot()
                                    .FirstOrDefault(c => string.Equals(c.Username, sessionKey, StringComparison.OrdinalIgnoreCase));
                                if (friend is not null)
                                {
                                    altNames = new List<string>(3);
                                    if (!string.IsNullOrWhiteSpace(friend.Remark)) altNames.Add(friend.Remark);
                                    if (!string.IsNullOrWhiteSpace(friend.NickName)) altNames.Add(friend.NickName);
                                    if (!string.IsNullOrWhiteSpace(friend.Alias)) altNames.Add(friend.Alias);
                                }
                            }
                            AppServices.WeChatOcrRead.EnqueueAutoRead(new WeChatOcrReadTrigger
                            {
                                SessionUsername = sessionKey,
                                DisplayName = sessionTitle,
                                AlternateDisplayNames = altNames is { Count: > 0 } ? altNames : null,
                                MessagePreview = m.Content,
                                IsGroup = isGroup,
                                TriggerSource = "connector_auto",
                                ScenarioMask = 0b101
                            });
                        }
                        catch { }
                    }
                }

                // Only advance watermark once message stream catches up to session timestamp
                // (re-check up to 2 extra ticks = 6s if message flush lags slightly, then accept ts)
                if (maxObservedCreateTime >= ts || lagRetryCount >= 2)
                {
                    _wxSessionWatermark[sessionKey] = Math.Max(ts, maxObservedCreateTime);
                    _wxSessionLagRetries.Remove(sessionKey);
                }
                else
                {
                    if (maxObservedCreateTime > prevTs)
                    {
                        _wxSessionWatermark[sessionKey] = maxObservedCreateTime;
                    }
                    _wxSessionLagRetries[sessionKey] = lagRetryCount + 1;
                }
            }

            // Detect group name & member diffs
            foreach (var g in reader.GetGroupsSnapshot())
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
                    // Short retry in case WeChat 4.x finishes flushing image asset right after message commit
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
                    // Short retry for voice asset flush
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

            // Resolve structured quoted/referenced message (<refermsg>) — including uploading the referenced historical
            // image or voice WAV when a customer quotes an older media message so the backend Agent can see/hear it!
            bool hasQuote = m.Kind == "quote" || !string.IsNullOrWhiteSpace(m.ReferencedServerId);
            string quotedServerId = m.ReferencedServerId ?? string.Empty;
            string quotedSenderName = m.ReferencedSenderName ?? string.Empty;
            string quotedSenderExtId = string.Empty;
            string quotedContentType = "text";
            string quotedContent = m.ReferencedContent ?? string.Empty;
            string quotedMediaUrl = string.Empty;

            if (hasQuote)
            {
                WeChat4Message? refMsg = !string.IsNullOrWhiteSpace(quotedServerId)
                    ? await Task.Run(() => reader.FindMessageByServerId(sessionKey, quotedServerId), ct)
                    : null;

                if (refMsg is not null)
                {
                    if (string.IsNullOrWhiteSpace(quotedSenderName)) quotedSenderName = refMsg.SenderName;
                    quotedSenderExtId = refMsg.SenderWxid;
                    quotedContentType = MapWeChatKindToProtocolType(refMsg.Kind);
                    if (quotedContentType == "text" && !string.IsNullOrWhiteSpace(refMsg.Content))
                    {
                        quotedContent = refMsg.Content.Length > 500 ? refMsg.Content[..500] + "..." : refMsg.Content;
                    }
                    else if (string.IsNullOrWhiteSpace(quotedContent))
                    {
                        quotedContent = refMsg.Content;
                    }

                    if (!m.IsOutgoing)
                    {
                        if (quotedContentType == "image")
                        {
                            byte[]? qBytes = await reader.TryResolveMessageImageBytesAsync(sessionKey, refMsg, ct);
                            if (qBytes is { Length: > 0 })
                            {
                                string mime = ZhimeiImProtocol.GuessMimeType(null, qBytes);
                                string ext = ZhimeiImProtocol.GuessExtensionFromMime(mime, "image");
                                var qUp = await UploadFileBytesAsync(qBytes, $"quote_{refMsg.LocalId}{ext}", mime, ct);
                                if (qUp.Success) quotedMediaUrl = qUp.FileUrl;
                            }
                        }
                        else if (quotedContentType == "audio")
                        {
                            byte[]? qWav = reader.TryResolveVoiceWavBytes(sessionKey, refMsg);
                            if (qWav is { Length: > 0 })
                            {
                                var qUp = await UploadFileBytesAsync(qWav, $"quote_{refMsg.LocalId}.wav", "audio/wav", ct);
                                if (qUp.Success) quotedMediaUrl = qUp.FileUrl;
                            }
                        }
                    }
                }
                else
                {
                    quotedContentType = m.ReferencedMsgType switch
                    {
                        3 => "image",
                        34 => "audio",
                        43 or 62 => "video",
                        49 => "file",
                        _ => "text"
                    };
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
                    if (hasQuote && (!string.IsNullOrWhiteSpace(quotedContent) || !string.IsNullOrWhiteSpace(quotedMediaUrl) || !string.IsNullOrWhiteSpace(quotedServerId)))
                    {
                        w.WritePropertyName("quoted_message");
                        w.WriteStartObject();
                        if (!string.IsNullOrWhiteSpace(quotedServerId)) w.WriteString("server_id", quotedServerId);
                        if (!string.IsNullOrWhiteSpace(quotedSenderName)) w.WriteString("sender_name", quotedSenderName);
                        if (!string.IsNullOrWhiteSpace(quotedSenderExtId)) w.WriteString("sender_external_id", quotedSenderExtId);
                        w.WriteString("content_type", quotedContentType);
                        if (!string.IsNullOrWhiteSpace(quotedContent)) w.WriteString("content", quotedContent);
                        if (!string.IsNullOrWhiteSpace(quotedMediaUrl)) w.WriteString("media_url", quotedMediaUrl);
                        w.WriteEndObject();
                    }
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
            // Strict 1-License-1-Enterprise isolation: ONLY accept events from the exact bound enterprise!
            if (string.IsNullOrWhiteSpace(ev.AccountId) ||
                string.IsNullOrWhiteSpace(BoundAccountId) ||
                !string.Equals(ev.AccountId, BoundAccountId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Channel<WeComEvent>? ch;
            lock (_lifecycleLock)
            {
                var ws = _activeSocket;
                if (ws is null || ws.State != WebSocketState.Open ||
                    State is not (ImConnectorState.Running or ImConnectorState.PausedByEnvironment))
                {
                    return;
                }
                ch = _wecomEventChannel;
            }
            ch?.Writer.TryWrite(ev);
        }

        private Task WeComEventWorkerLoopAsync(ClientWebSocket ws, ChannelReader<WeComEvent> reader, CancellationToken ct) =>
            RunWeComEventConsumerAsync(
                reader,
                (ev, token) => ProcessSingleWeComEventAsync(ws, ev, token),
                ct,
                ex => AddLog("WARN", "UP", $"上报企微事件失败：{ex.Message}"));

        internal static async Task RunWeComEventConsumerAsync(
            ChannelReader<WeComEvent> reader,
            Func<WeComEvent, CancellationToken, Task> handler,
            CancellationToken ct,
            Action<Exception>? onError = null)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!await reader.WaitToReadAsync(ct)) break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                while (reader.TryRead(out var ev))
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        await handler(ev, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        onError?.Invoke(ex);
                    }
                }
            }
        }

        private async Task ProcessSingleWeComEventAsync(ClientWebSocket ws, WeComEvent ev, CancellationToken ct)
        {
            if (ev.EventKind == "message" && ev.Message is not null)
            {
                var m = ev.Message;
                var reader = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId);
                if (WeComReader.EvaluateMessageEligibility(m, reader, BoundAccountId) == WeComSessionChatEligibility.RejectNonChat)
                {
                    return;
                }

                string contentType = MapWeComKindToProtocolType(m.Kind);
                string extId = m.IsGroup ? m.ConversationId : m.PeerId;
                if (m.IsOutgoing &&
                    _echoTracker.TrySuppressIncomingObservation(
                        "wechat_work",
                        m.ConversationId,
                        0,
                        m.MessageId,
                        contentType,
                        m.Content,
                        secondaryTargetId: extId))
                {
                    return; // Anti-echo
                }

                string contentValue = m.Content;
                ImUploadFileResult? uploaded = null;
                int durationSeconds = 0;

                if (contentType != "text")
                {
                    string localPath = m.LocalFilePath;
                    if ((string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) && reader is not null)
                    {
                        // WeCom often writes Cache\Image|File asynchronously right after message commit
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

                    if (!m.IsOutgoing && AppServices.Settings.Current.RpaAutoOcrRead)
                    {
                        try
                        {
                            string sessionTitle;
                            List<string>? altNames = null;
                            if (m.IsGroup)
                            {
                                var grp = reader?.FindGroup(m.ConversationId);
                                sessionTitle = grp?.DisplayName ?? m.ConversationId;
                                if (grp is not null)
                                {
                                    var alts = new List<string>(2);
                                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    void AddAlt(string? val)
                                    {
                                        string t = (val ?? string.Empty).Trim();
                                        if (!string.IsNullOrWhiteSpace(t) &&
                                            !string.Equals(t, sessionTitle, StringComparison.OrdinalIgnoreCase) &&
                                            seen.Add(t))
                                        {
                                            alts.Add(t);
                                        }
                                    }
                                    AddAlt(grp.Name);
                                    AddAlt(grp.Remark);
                                    if (alts.Count > 0) altNames = alts;
                                }
                            }
                            else
                            {
                                var user = reader?.FindUser(m.PeerId);
                                sessionTitle = user?.DisplayName ?? (!string.IsNullOrWhiteSpace(m.SenderName) ? m.SenderName : m.PeerId);
                                var alts = new List<string>(5);
                                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                void AddAlt(string? val)
                                {
                                    string t = (val ?? string.Empty).Trim();
                                    if (!string.IsNullOrWhiteSpace(t) &&
                                        !string.Equals(t, sessionTitle, StringComparison.OrdinalIgnoreCase) &&
                                        seen.Add(t))
                                    {
                                        alts.Add(t);
                                    }
                                }
                                if (user is not null)
                                {
                                    AddAlt(user.Remark);
                                    AddAlt(user.Name);
                                    AddAlt(user.RealName);
                                    AddAlt(user.EnglishName);
                                }
                                AddAlt(m.SenderName);
                                if (alts.Count > 0) altNames = alts;
                            }

                            AppServices.WeChatOcrRead.EnqueueAutoRead(new WeChatOcrReadTrigger
                            {
                                Platform = ImPlatform.WeCom,
                                SessionUsername = m.ConversationId,
                                DisplayName = sessionTitle,
                                AlternateDisplayNames = altNames,
                                MessagePreview = m.Content,
                                IsGroup = m.IsGroup,
                                AccountId = BoundAccountId,
                                CorpName = !string.IsNullOrWhiteSpace(BoundCorpName) ? BoundCorpName : reader?.SelfCorpName,
                                TriggerSource = "connector_auto"
                            });
                        }
                        catch { }
                    }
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

        // =========================================================================
        // Downlink Serialized Execution Worker + Parallel Media Prefetch + Receipts
        // =========================================================================

        private void EnqueuePendingReceipt(byte[] receiptFrame)
        {
            _pendingReceiptFrames.Enqueue(receiptFrame);
            while (_pendingReceiptFrames.Count > 100)
            {
                _pendingReceiptFrames.TryDequeue(out _);
            }
        }

        private async Task FlushPendingReceiptsAsync(ClientWebSocket ws, CancellationToken ct)
        {
            if (_pendingReceiptFrames.IsEmpty) return;
            int flushed = 0;
            while (_pendingReceiptFrames.TryPeek(out var frame))
            {
                if (!await SendWsFrameSafeAsync(ws, frame, ct))
                {
                    break;
                }
                _pendingReceiptFrames.TryDequeue(out _);
                flushed++;
            }
            if (flushed > 0)
            {
                AddLog("OK", "RECEIPT", $"重连后已自动补发断线期间缓存的 {flushed} 条下行回执。");
            }
        }

        private async Task DownlinkWorkerLoopAsync(ClientWebSocket ws, ChannelReader<ImDownlinkMessage> reader, CancellationToken ct)
        {
            var localQueue = new Queue<ImDownlinkMessage>();
            var prefetchedDownloads = new Dictionary<string, Task<(bool Success, string LocalPath, string ErrorMessage)>>(StringComparer.OrdinalIgnoreCase);

            void DrainAndPrefetchUpcoming()
            {
                while (reader.TryRead(out var incoming))
                {
                    localQueue.Enqueue(incoming);
                }

                // Pre-download up to 2 upcoming queued media files in parallel while RPA delivers the current message!
                int prefetchedCount = 0;
                foreach (var upcoming in localQueue)
                {
                    if (prefetchedCount >= 2) break;
                    string uType = ZhimeiImProtocol.NormalizeContentType(upcoming.ContentType);
                    if (uType is not ("image" or "file" or "video" or "audio") || string.IsNullOrWhiteSpace(upcoming.FileUrl))
                    {
                        continue;
                    }
                    string key = upcoming.OriginalMessageId;
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    if (!prefetchedDownloads.ContainsKey(key))
                    {
                        prefetchedDownloads[key] = DownloadRemoteFileToTempAsync(upcoming.FileUrl, upcoming.FileName, uType, ct);
                    }
                    prefetchedCount++;
                }
            }

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        DrainAndPrefetchUpcoming();
                        if (localQueue.Count == 0)
                        {
                            bool hasItem;
                            try
                            {
                                hasItem = await reader.WaitToReadAsync(ct);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                            if (!hasItem) break;
                            DrainAndPrefetchUpcoming();
                            if (localQueue.Count == 0) continue;
                        }

                        var msg = localQueue.Dequeue();
                        // Re-check queue & prefetch the next media item BEFORE RPA starts executing current message!
                        DrainAndPrefetchUpcoming();

                        Task<(bool Success, string LocalPath, string ErrorMessage)>? prefetchedTask = null;
                        if (!string.IsNullOrWhiteSpace(msg.OriginalMessageId) &&
                            prefetchedDownloads.Remove(msg.OriginalMessageId, out var existingTask))
                        {
                            prefetchedTask = existingTask;
                        }

                        if (IsDuplicateDownlink(msg.OriginalMessageId))
                        {
                            if (prefetchedTask is not null)
                            {
                                _ = CleanupUnusedPrefetchAsync(prefetchedTask);
                            }
                            AddLog("WARN", "DOWN", $"跳过重复下行任务：{msg.OriginalMessageId}");
                            continue;
                        }

                        bool ok;
                        string errMsg;
                        try
                        {
                            (ok, errMsg) = await ExecuteSingleDownlinkAsync(msg, prefetchedTask, ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            ok = false;
                            errMsg = $"下行任务执行异常：{ex.Message}";
                            AddLog("ERR", "DOWN", errMsg);
                        }
                        if (ok) DownlinkExecutedCount++;
                        else DownlinkFailedCount++;

                        byte[] receipt = ZhimeiImProtocol.BuildDownlinkReceipt(
                            msg.OriginalMessageId, ok, errMsg, ConnectorId, ActiveThirdAccountId);
                        bool receiptSent = await SendWsFrameSafeAsync(ws, receipt, CancellationToken.None);
                        if (!receiptSent)
                        {
                            EnqueuePendingReceipt(receipt);
                            AddLog("WARN", "RECEIPT",
                                $"发送回执时连接中断，已缓存 id={msg.OriginalMessageId}（{(ok ? "sent" : "failed")}），重连后将自动补发。");
                        }
                        else
                        {
                            AddLog(ok ? "OK" : "ERR", "RECEIPT",
                                $"回执 {(ok ? "message_connector_sent" : "message_connector_failed")} id={msg.OriginalMessageId} {(ok ? "" : $"reason={errMsg}")}");
                        }
                        StateChanged?.Invoke();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        AddLog("ERR", "DOWN", $"下行工作循环单次处理异常（将继续监听）：{ex.Message}");
                    }
                }
            }
            finally
            {
                foreach (var pendingDl in prefetchedDownloads.Values)
                {
                    _ = CleanupUnusedPrefetchAsync(pendingDl);
                }
                prefetchedDownloads.Clear();
            }
        }

        private static async Task CleanupUnusedPrefetchAsync(Task<(bool Success, string LocalPath, string ErrorMessage)> dlTask)
        {
            try
            {
                var res = await dlTask;
                if (res.Success && !string.IsNullOrWhiteSpace(res.LocalPath) && File.Exists(res.LocalPath))
                {
                    File.Delete(res.LocalPath);
                }
            }
            catch { }
        }

        private async Task<(bool Success, string ErrorMessage)> ExecuteSingleDownlinkAsync(
            ImDownlinkMessage msg,
            Task<(bool Success, string LocalPath, string ErrorMessage)>? prefetchedDownload,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(msg.ExternalId))
            {
                if (prefetchedDownload is not null) _ = CleanupUnusedPrefetchAsync(prefetchedDownload);
                return (false, "下行消息缺少目标 external_id");
            }

            var desk = WindowsSessionGuard.CheckInteractiveStatus();
            if (!desk.IsInteractive)
            {
                if (prefetchedDownload is not null) _ = CleanupUnusedPrefetchAsync(prefetchedDownload);
                return (false, desk.Message);
            }

            string contentType = ZhimeiImProtocol.NormalizeContentType(msg.ContentType);
            bool isWeCom = BoundPlatform == "wechat_work";
            string? tempFile = null;
            long echoTicketId = 0;
            bool ticketResolved = false;
            try
            {
                // Download remote media if image/file/video/audio (Chapter 5.1) — reuse parallel prefetched file when ready!
                if (contentType is "image" or "file" or "video" or "audio")
                {
                    if (string.IsNullOrWhiteSpace(msg.FileUrl))
                    {
                        return (false, $"下行 {contentType} 消息缺少可下载的 file_url");
                    }
                    var dl = prefetchedDownload is not null
                        ? await prefetchedDownload
                        : await DownloadRemoteFileToTempAsync(msg.FileUrl, msg.FileName, contentType, ct);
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
                            var audioCfg = AppServices.Settings.Current;
                            bool canNativeVoice =
                                audioCfg.PreferNativeWeChatVoiceBubble &&
                                AppServices.VirtualAudio.HasVirtualCableInstalled(audioCfg.VirtualAudioDeviceName);
                            AddLog("INFO", "DOWN", canNativeVoice
                                ? "检测到虚拟声卡就绪，将通过微信 4.x 原生绿色语音条发送下行音频（自动切麦灌流并恢复）。"
                                : "当前未就绪虚拟声卡，将自动降级为音频文件附件发送下行音频。");
                        }
                    }
                }

                string textToSend = contentType == "text" ? msg.Content : string.Empty;
                var wwReader = isWeCom
                    ? AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId)
                    : null;
                var wwGrp = isWeCom ? wwReader?.FindGroup(msg.ExternalId) : null;
                var wwUser = isWeCom ? wwReader?.FindUser(msg.ExternalId) : null;
                bool isGroup = string.Equals(msg.TargetType, "group", StringComparison.OrdinalIgnoreCase) ||
                               WeChat4Reader.IsGroupUsername(msg.ExternalId) ||
                               msg.ExternalId.StartsWith("R:", StringComparison.OrdinalIgnoreCase) ||
                               (isWeCom && wwGrp is not null);
                string resolvedCorpName = isWeCom
                    ? (!string.IsNullOrWhiteSpace(BoundCorpName) ? BoundCorpName : (wwReader?.SelfCorpName ?? string.Empty))
                    : string.Empty;

                string echoPlatform = isWeCom ? "wechat_work" : "wechat";
                var echoTargetIds = new List<string>(2) { msg.ExternalId };
                if (isWeCom)
                {
                    string? convId = isGroup ? wwGrp?.ConversationId : wwUser?.ConversationId;
                    if (string.IsNullOrWhiteSpace(convId) &&
                        !isGroup &&
                        wwReader is not null &&
                        !msg.ExternalId.StartsWith("S:", StringComparison.OrdinalIgnoreCase))
                    {
                        convId = wwReader.BuildSingleConversationId(msg.ExternalId);
                    }
                    if (!string.IsNullOrWhiteSpace(convId) &&
                        !echoTargetIds.Contains(convId, StringComparer.OrdinalIgnoreCase))
                    {
                        echoTargetIds.Add(convId);
                    }
                }

                // Register echo suppression BEFORE sending (covers text, @mentions, AND image/audio/video/file!)
                var settings = AppServices.Settings.Current;
                bool expectNativeVoice = !isWeCom &&
                    contentType == "audio" &&
                    settings.PreferNativeWeChatVoiceBubble &&
                    AppServices.VirtualAudio.HasVirtualCableInstalled(settings.VirtualAudioDeviceName);
                IReadOnlyList<string> echoContentTypes = expectNativeVoice
                    ? ["audio", "file"]
                    : [contentType == "audio" && !expectNativeVoice ? "file" : contentType];
                echoTicketId = _echoTracker.ArmTicket(
                    echoPlatform,
                    echoTargetIds,
                    echoContentTypes,
                    textToSend,
                    hasAtMentions: isGroup && msg.AtList.Count > 0,
                    downlinkMessageId: msg.OriginalMessageId);

                bool isVoiceAudio = contentType == "audio" && !string.IsNullOrWhiteSpace(tempFile);
                var result = await AppServices.ImOutbound.SendAsync(new ImOutboundRequest
                {
                    Platform = isWeCom ? ImPlatform.WeCom : ImPlatform.WeChat,
                    IsGroup = isGroup,
                    TargetId = msg.ExternalId,
                    AccountId = isWeCom ? BoundAccountId : string.Empty,
                    CorpName = resolvedCorpName,
                    Text = textToSend,
                    FilePaths = !isVoiceAudio && !string.IsNullOrWhiteSpace(tempFile) ? [tempFile] : [],
                    VoiceAudioPath = isVoiceAudio ? tempFile : null,
                    AtTargets = msg.AtList,
                    AutoSend = true,
                    VerifyWal = true,
                    Priority = ImOutboundPriority.High,
                    CallerTag = "IM-DOWN"
                }, ct);

                if (result.Success && result.VerifiedWal)
                {
                    var confirmTargetIds = new List<string>(echoTargetIds.Count + 1);
                    confirmTargetIds.AddRange(echoTargetIds);
                    if (!string.IsNullOrWhiteSpace(result.ResolvedVerifyId) &&
                        !confirmTargetIds.Contains(result.ResolvedVerifyId, StringComparer.OrdinalIgnoreCase))
                    {
                        confirmTargetIds.Add(result.ResolvedVerifyId);
                    }

                    var rows = result.ConfirmedRows.Select(r => (r.Shard, r.LocalId)).ToList();
                    _echoTracker.ConfirmDelivery(
                        echoTicketId,
                        echoPlatform,
                        confirmTargetIds,
                        rows,
                        result.EffectiveSentText);
                    ticketResolved = true;
                }
                else if (!result.Success && !result.VerifiedWal &&
                         result.Message.Contains("发送未确权", StringComparison.Ordinal))
                {
                    _echoTracker.DowngradeToShortGrace(echoTicketId, TimeSpan.FromSeconds(3));
                    ticketResolved = true;
                }
                else
                {
                    _echoTracker.CancelTicket(echoTicketId);
                    ticketResolved = true;
                }

                // Defense-in-depth receipt gate: NEVER emit message_connector_sent unless local DB/WAL confirmed the send!
                if (result.Success && !result.VerifiedWal)
                {
                    string reason = string.IsNullOrWhiteSpace(result.Message)
                        ? "未在本地聊天记录中检测到该消息落库，已拒绝上报发送成功"
                        : result.Message;
                    AddLog("ERR", "DOWN", $"下行未通过本地DB确权 -> {result.ResolvedDisplayName}：{reason}");
                    return (false, reason);
                }

                if (result.Success)
                {
                    string modeTag = result.UsedNativeVoiceBubble
                        ? "原生绿色语音条"
                        : (isVoiceAudio ? "音频文件附件" : contentType);
                    AddLog("OK", "DOWN",
                        $"下行送达 [{modeTag}] -> {result.ResolvedDisplayName}（{result.ElapsedMs} ms，本地DB已确权）");
                }
                else
                {
                    AddLog("ERR", "DOWN",
                        $"下行失败 [{contentType}] -> {result.ResolvedDisplayName}（{result.ElapsedMs} ms）：{result.Message}");
                }

                return (result.Success, result.Success ? string.Empty : result.Message);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (false, $"执行下行发送异常：{ex.Message}");
            }
            finally
            {
                if (echoTicketId > 0 && !ticketResolved)
                {
                    _echoTracker.CancelTicket(echoTicketId);
                }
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

            string uploadUrl = Config.ImUploadUrl;
            try
            {
                using var form = new MultipartFormDataContent();
                var fileContent = new ByteArrayContent(data);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
                form.Add(fileContent, "file", string.IsNullOrWhiteSpace(fileName) ? "upload.bin" : fileName);

                using var resp = await UploadHttp.PostAsync(uploadUrl, form, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode && !body.TrimStart().StartsWith('{'))
                {
                    return new ImUploadFileResult { Success = false, ErrorMessage = $"上传文件失败：HTTP {(int)resp.StatusCode}" };
                }
                return ZhimeiImProtocol.ParseUploadResponse(body, (int)resp.StatusCode);
            }
            catch (Exception ex)
            {
                return new ImUploadFileResult { Success = false, ErrorMessage = $"上传文件失败：{ex.Message}" };
            }
        }

        private static string DefaultDownlinkTempDir => Path.Combine(Path.GetTempPath(), "ZhimeiConnectorDownloads");

        internal static void PruneStaleDownlinkTempFiles(string? tempDir = null, TimeSpan? maxAge = null)
        {
            try
            {
                string dir = string.IsNullOrWhiteSpace(tempDir) ? DefaultDownlinkTempDir : tempDir;
                if (!Directory.Exists(dir)) return;
                DateTime cutoffUtc = DateTime.UtcNow - (maxAge ?? TimeSpan.FromHours(24));
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                        {
                            File.Delete(file);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        internal static async Task<(bool Success, string ErrorMessage)> CopyStreamToTempFileAsync(
            Stream src,
            string destPath,
            long maxBytes,
            CancellationToken ct)
        {
            long total = 0;
            bool succeeded = false;
            byte[] buffer = new byte[8192];
            try
            {
                await using (var dst = File.Create(destPath))
                {
                    int n;
                    while ((n = await src.ReadAsync(buffer, ct)) > 0)
                    {
                        total += n;
                        if (total > maxBytes)
                        {
                            return (false, "超过下行媒体大小限制");
                        }
                        await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                    }
                }

                if (total <= 0 || !File.Exists(destPath))
                {
                    return (false, "下载的下行媒体文件为空");
                }
                succeeded = true;
                return (true, string.Empty);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (false, $"下载下行媒体异常：{ex.Message}");
            }
            finally
            {
                if (!succeeded)
                {
                    try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                }
            }
        }

        private async Task<(bool Success, string LocalPath, string ErrorMessage)> DownloadRemoteFileToTempAsync(
            string url,
            string preferredFileName,
            string contentType,
            CancellationToken ct)
        {
            long maxBytes = Math.Max(1, Config.Local.MaxUploadFileMb) * 1024L * 1024L;
            string? destPath = null;
            bool succeeded = false;
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var remoteUri) ||
                    (remoteUri.Scheme != Uri.UriSchemeHttp && remoteUri.Scheme != Uri.UriSchemeHttps))
                {
                    return (false, string.Empty, $"无效的下行媒体地址：{url}");
                }
                using var resp = await DownloadHttp.GetAsync(remoteUri, HttpCompletionOption.ResponseHeadersRead, ct);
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
                    try { ext = Path.GetExtension(Uri.UnescapeDataString(remoteUri.AbsolutePath)); } catch { }
                }
                if (string.IsNullOrWhiteSpace(ext))
                {
                    string? respMime = resp.Content.Headers.ContentType?.MediaType;
                    ext = ZhimeiImProtocol.GuessExtensionFromMime(respMime, contentType);
                }

                string tempDir = DefaultDownlinkTempDir;
                Directory.CreateDirectory(tempDir);
                string safeName = !string.IsNullOrWhiteSpace(preferredFileName)
                    ? string.Join("_", Path.GetFileName(preferredFileName).Split(Path.GetInvalidFileNameChars()))
                    : $"dl_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}";
                if (string.IsNullOrWhiteSpace(Path.GetExtension(safeName)) && !string.IsNullOrWhiteSpace(ext))
                {
                    safeName += ext;
                }
                // Clamp filename length to avoid Windows MAX_PATH errors
                if (safeName.Length > 80)
                {
                    string safeExt = Path.GetExtension(safeName);
                    string stem = Path.GetFileNameWithoutExtension(safeName);
                    safeName = stem[..Math.Max(8, 80 - safeExt.Length)] + safeExt;
                }
                destPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}_{safeName}");

                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                var (ok, copyErr) = await CopyStreamToTempFileAsync(src, destPath, maxBytes, ct);
                if (!ok)
                {
                    string errText = copyErr == "超过下行媒体大小限制"
                        ? $"下行媒体超过大小限制（{Config.Local.MaxUploadFileMb} MB）"
                        : copyErr;
                    return (false, string.Empty, errText);
                }
                succeeded = true;
                return (true, destPath, string.Empty);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (false, string.Empty, "已取消下载下行媒体");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, $"下载下行媒体异常：{ex.Message}");
            }
            finally
            {
                if (!succeeded && !string.IsNullOrWhiteSpace(destPath))
                {
                    try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                }
            }
        }

        // =========================================================================
        // Low-level WS IO, Dedupe & Logging
        // =========================================================================

        private async Task<bool> SendWsFrameSafeAsync(ClientWebSocket ws, byte[] utf8Payload, CancellationToken ct)
        {
            if (_disposed || ws.State != WebSocketState.Open) return false;
            bool entered = false;
            try
            {
                await _wsSendLock.WaitAsync(ct);
                entered = true;
                if (_disposed || ws.State != WebSocketState.Open) return false;
                await ws.SendAsync(new ArraySegment<byte>(utf8Payload), WebSocketMessageType.Text, endOfMessage: true, ct);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (entered)
                {
                    try { _wsSendLock.Release(); } catch (ObjectDisposedException) { }
                }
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

        private void AbortChannelForFatalAuth(int errCode, string reason)
        {
            LastError = reason;
            SetState(ImConnectorState.AuthBlocked);
            lock (_lifecycleLock)
            {
                try { _runCts?.Cancel(); } catch { }
                _runCts = null;
            }
            if (errCode == 2001 && Config.RequiresOrgLicense)
            {
                OrgRevoked?.Invoke(reason);
            }
        }

        private Action<Utf8JsonWriter>? BuildLocalContactInfoWriter(string platform, string externalId)
        {
            if (platform == "wechat_work")
            {
                var peer = AppServices.WeComSync.GetExactReaderForAccount(BoundAccountId)?.FindUser(externalId);
                return peer is null ? null : w =>
                {
                    w.WriteStartObject();
                    w.WriteString("name", peer.Name);
                    w.WriteString("remark", peer.Remark);
                    w.WriteString("notes", peer.Description);
                    w.WriteString("avatar_url", GetCachedOrRawAvatarUrl("person", externalId, peer.AvatarUrl));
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
                w.WriteString("avatar_url", GetCachedOrRawAvatarUrl("person", externalId, wxPeer.AvatarUrl));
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
                PlatformTag = PlatformTag,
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

            string prefixed = $"[{PlatformTag}] {message}";
            if (level == "ERR") AppServices.Logs.Error($"IM-{PlatformTag}-{category}", prefixed);
            else if (level == "WARN") AppServices.Logs.Warn($"IM-{PlatformTag}-{category}", prefixed);
            else if (level == "OK") AppServices.Logs.Success($"IM-{PlatformTag}-{category}", prefixed);
            else AppServices.Logs.Info($"IM-{PlatformTag}-{category}", prefixed);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop("app_exit");
            Task? mainTask;
            lock (_lifecycleLock)
            {
                mainTask = _mainLoopTask;
            }
            if (mainTask is not null)
            {
                try { mainTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            }
            try { _wsSendLock.Dispose(); } catch { }
            try { _avatarHydrationGate.Dispose(); } catch { }
        }
    }

    internal sealed class BoundedDedupSet
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _set;
        private readonly Queue<string> _order = new();

        public int MaxEntries { get; }

        public BoundedDedupSet(int maxEntries = 20_000, IEqualityComparer<string>? comparer = null)
        {
            MaxEntries = Math.Max(1, maxEntries);
            _set = new HashSet<string>(comparer ?? StringComparer.Ordinal);
        }

        public int Count
        {
            get
            {
                lock (_gate) return _set.Count;
            }
        }

        public bool Add(string key)
        {
            lock (_gate)
            {
                if (!_set.Add(key)) return false;
                _order.Enqueue(key);
                while (_set.Count > MaxEntries && _order.TryDequeue(out string? oldest))
                {
                    _set.Remove(oldest);
                }
                return true;
            }
        }

        public bool Contains(string key)
        {
            lock (_gate) return _set.Contains(key);
        }

        public void Clear()
        {
            lock (_gate)
            {
                _set.Clear();
                _order.Clear();
            }
        }
    }
}
