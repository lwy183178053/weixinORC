using System.Diagnostics;
using Client.Models;
using Client.Services.WeChat4Db;

namespace Client.Services
{
    public sealed class FriendAutoAcceptRecord
    {
        public DateTime Timestamp { get; init; } = DateTime.Now;
        public string RequesterName { get; init; } = string.Empty;
        public string VerifyMessage { get; init; } = string.Empty;
        public string ActionSummary { get; init; } = string.Empty;
        public bool Succeeded { get; init; }
        public bool Skipped { get; init; }
        public long ElapsedMs { get; init; }

        public string FormattedLine
        {
            get
            {
                string tag = Succeeded ? "✓ 已同意" : (Skipped ? "• 已跳过" : "! 异常");
                string who = string.IsNullOrWhiteSpace(RequesterName) ? "好友申请" : $"「{RequesterName}」";
                string detail = string.IsNullOrWhiteSpace(ActionSummary) ? string.Empty : $" · {ActionSummary}";
                string cost = ElapsedMs > 0 ? $" ({ElapsedMs}ms)" : string.Empty;
                return $"[{Timestamp:HH:mm:ss}] {tag} {who}{detail}{cost}";
            }
        }
    }

    public sealed class FriendAutoAcceptPassResult
    {
        public bool Success { get; init; }
        public bool CancelledByEsc { get; init; }
        public bool DeferredByBusy { get; init; }
        public int AcceptedCount { get; init; }
        public int SkippedCount { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    internal readonly record struct FriendDbTriggerEvaluation(
        bool ShouldTrigger,
        string Reason);

    internal readonly record struct TicketTableMetrics(
        string TableName,
        long Count,
        long MaxRowId,
        long TotalLength,
        string TailHash);

    internal readonly record struct FmessageDbSnapshot(
        long SessionLastTimestamp,
        long SessionLastMsgLocalId,
        string LatestMsgId,
        long LatestMsgCreateTime,
        long LatestMsgLocalId)
    {
        public bool HasData =>
            SessionLastTimestamp > 0 ||
            SessionLastMsgLocalId > 0 ||
            !string.IsNullOrEmpty(LatestMsgId) ||
            LatestMsgCreateTime > 0 ||
            LatestMsgLocalId > 0;
    }

    /// <summary>
    /// Strict local-persistence trigger state machine for background friend auto-accept.
    /// Fires ONLY when a genuine friend verification record persists into local WeChat data:
    /// 1) Strict verification ticket tables (ticket_info / stranger_ticket_info) insert or update
    ///    (explicitly ignoring noisy group-member stranger / encrypt_name2id writes and pure deletions);
    /// 2) Local fmessage session or local_type=37 friend_request record advances monotonically
    ///    (explicitly ignoring unread-count clears and manual-accept summary edits).
    /// Never triggers on startup baseline initialization, missing snapshots, or pixel red-dot heuristics.
    /// </summary>
    internal sealed class FriendAutoAcceptDbTriggerState
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, TicketTableMetrics> _lastTicketTables = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _seenFmessageIds = new(StringComparer.Ordinal);
        private string _lastOpaqueTicketFp = string.Empty;
        private string _lastContactWriteFp = string.Empty;
        private bool _hasTicketBaseline;
        private bool _hasFmessageBaseline;
        private long _lastObservedSyncRevision = -1;
        private long _maxFmsgSessionTs;
        private long _maxFmsgSessionLocalId;
        private long _maxFmsgCreateTime;
        private long _maxFmsgLocalId;

        public string LastContactWriteFp { get { lock (_sync) return _lastContactWriteFp; } }
        public bool HasTicketBaseline { get { lock (_sync) return _hasTicketBaseline; } }
        public bool HasFmessageBaseline { get { lock (_sync) return _hasFmessageBaseline; } }
        public long LastObservedSyncRevision { get { lock (_sync) return _lastObservedSyncRevision; } }

        public void Reset()
        {
            lock (_sync)
            {
                _lastTicketTables.Clear();
                _seenFmessageIds.Clear();
                _lastOpaqueTicketFp = string.Empty;
                _maxFmsgSessionTs = 0;
                _maxFmsgSessionLocalId = 0;
                _maxFmsgCreateTime = 0;
                _maxFmsgLocalId = 0;
                _lastContactWriteFp = string.Empty;
                _hasTicketBaseline = false;
                _hasFmessageBaseline = false;
                _lastObservedSyncRevision = -1;
            }
        }

        public static bool TryParseStrictTicketTables(
            string? rawTicketFp,
            out Dictionary<string, TicketTableMetrics> strictTables,
            out string? opaqueFallback)
        {
            strictTables = new Dictionary<string, TicketTableMetrics>(StringComparer.OrdinalIgnoreCase);
            opaqueFallback = null;
            if (string.IsNullOrWhiteSpace(rawTicketFp))
            {
                return false;
            }

            string trimmed = rawTicketFp.Trim();
            string[] segments = trimmed.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool sawKnownTablePrefix = false;

            foreach (string seg in segments)
            {
                string[] parts = seg.Split(':');
                if (parts.Length < 4) continue;

                string table = parts[0].Trim();
                if (table.Equals("ticket_info", StringComparison.OrdinalIgnoreCase) ||
                    table.Equals("stranger_ticket_info", StringComparison.OrdinalIgnoreCase))
                {
                    sawKnownTablePrefix = true;
                    if (!long.TryParse(parts[1], out long count) || !long.TryParse(parts[2], out long maxRowId))
                    {
                        continue;
                    }

                    long totalLen = 0;
                    string tailHash;
                    if (parts.Length >= 5 && long.TryParse(parts[3], out long parsedLen))
                    {
                        totalLen = parsedLen;
                        tailHash = parts[4];
                    }
                    else
                    {
                        tailHash = parts[3];
                    }

                    strictTables[table] = new TicketTableMetrics(table, count, maxRowId, totalLen, tailHash);
                }
                else if (table.Equals("stranger", StringComparison.OrdinalIgnoreCase) ||
                         table.Equals("encrypt_name2id", StringComparison.OrdinalIgnoreCase))
                {
                    // Group chat activity constantly mutates stranger / encrypt_name2id without any friend request.
                    sawKnownTablePrefix = true;
                }
            }

            if (strictTables.Count > 0)
            {
                return true;
            }

            if (sawKnownTablePrefix)
            {
                return false;
            }

            opaqueFallback = trimmed;
            return true;
        }

        public static FmessageDbSnapshot BuildFmessageSnapshot(
            WeChatSessionState? fmessageSession,
            IReadOnlyList<WeChat4Message>? recentFmessages)
        {
            long sessionTs = 0;
            long sessionLocalId = 0;
            if (fmessageSession is not null)
            {
                sessionTs = fmessageSession.LastTimestamp > 0 ? fmessageSession.LastTimestamp : 0;
                sessionLocalId = fmessageSession.LastMsgLocalId > 0 ? fmessageSession.LastMsgLocalId : 0;
            }

            WeChat4Message? latest = null;
            if (recentFmessages is { Count: > 0 })
            {
                foreach (var m in recentFmessages)
                {
                    if (m is null || m.IsOutgoing) continue;
                    if (m.BaseType != 37 &&
                        !string.Equals(m.Kind, "friend_request", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (latest is null ||
                        m.CreateTime > latest.CreateTime ||
                        (m.CreateTime == latest.CreateTime && m.SortSeq > latest.SortSeq) ||
                        (m.CreateTime == latest.CreateTime && m.SortSeq == latest.SortSeq && m.LocalId > latest.LocalId))
                    {
                        latest = m;
                    }
                }
            }

            string latestId = string.Empty;
            long latestCreateTime = 0;
            long latestLocalId = 0;
            if (latest is not null)
            {
                latestId = !string.IsNullOrWhiteSpace(latest.ExternalId)
                    ? latest.ExternalId.Trim()
                    : (!string.IsNullOrWhiteSpace(latest.ServerId) && latest.ServerId != "0"
                        ? latest.ServerId.Trim()
                        : latest.LocalId.ToString());
                latestCreateTime = latest.CreateTime;
                latestLocalId = latest.LocalId;
            }

            return new FmessageDbSnapshot(sessionTs, sessionLocalId, latestId, latestCreateTime, latestLocalId);
        }

        public void SeedBaseline(
            string? contactWriteFp,
            string? rawTicketFp,
            bool snapshotReady,
            FmessageDbSnapshot? fmessageSnap,
            long syncRevision)
        {
            lock (_sync)
            {
                if (!string.IsNullOrWhiteSpace(contactWriteFp))
                {
                    _lastContactWriteFp = contactWriteFp.Trim();
                }

                SeedTicketBaselineUnlocked(rawTicketFp);

                if (snapshotReady)
                {
                    SeedFmessageBaselineUnlocked(fmessageSnap ?? default, syncRevision);
                }
            }
        }

        public void SeedContactWriteBaseline(string? contactWriteFp)
        {
            if (string.IsNullOrWhiteSpace(contactWriteFp)) return;
            lock (_sync)
            {
                _lastContactWriteFp = contactWriteFp.Trim();
            }
        }

        public void SeedTicketBaseline(string? rawTicketFp)
        {
            lock (_sync)
            {
                SeedTicketBaselineUnlocked(rawTicketFp);
            }
        }

        private void SeedTicketBaselineUnlocked(string? rawTicketFp)
        {
            if (!TryParseStrictTicketTables(rawTicketFp, out var parsed, out string? opaque))
            {
                return;
            }

            _lastTicketTables.Clear();
            foreach (var kv in parsed)
            {
                _lastTicketTables[kv.Key] = kv.Value;
            }
            _lastOpaqueTicketFp = opaque ?? string.Empty;
            _hasTicketBaseline = true;
        }

        public void SeedFmessageBaseline(FmessageDbSnapshot snap, long syncRevision)
        {
            lock (_sync)
            {
                SeedFmessageBaselineUnlocked(snap, syncRevision);
            }
        }

        private void SeedFmessageBaselineUnlocked(FmessageDbSnapshot snap, long syncRevision)
        {
            _lastObservedSyncRevision = syncRevision;
            if (snap.SessionLastTimestamp > _maxFmsgSessionTs)
            {
                _maxFmsgSessionTs = snap.SessionLastTimestamp;
                _maxFmsgSessionLocalId = snap.SessionLastMsgLocalId;
            }
            else if (snap.SessionLastTimestamp == _maxFmsgSessionTs && snap.SessionLastMsgLocalId > _maxFmsgSessionLocalId)
            {
                _maxFmsgSessionLocalId = snap.SessionLastMsgLocalId;
            }
            if (snap.LatestMsgCreateTime > _maxFmsgCreateTime)
            {
                _maxFmsgCreateTime = snap.LatestMsgCreateTime;
                _maxFmsgLocalId = snap.LatestMsgLocalId;
            }
            else if (snap.LatestMsgCreateTime == _maxFmsgCreateTime && snap.LatestMsgLocalId > _maxFmsgLocalId)
            {
                _maxFmsgLocalId = snap.LatestMsgLocalId;
            }
            if (!string.IsNullOrEmpty(snap.LatestMsgId))
            {
                RecordSeenFmessageId(snap.LatestMsgId);
            }
            _hasFmessageBaseline = true;
        }

        public bool ConsumeContactWriteChanged(string? contactWriteFp)
        {
            if (string.IsNullOrWhiteSpace(contactWriteFp)) return false;
            string fp = contactWriteFp.Trim();
            lock (_sync)
            {
                if (string.IsNullOrEmpty(_lastContactWriteFp))
                {
                    _lastContactWriteFp = fp;
                    return false;
                }
                if (string.Equals(fp, _lastContactWriteFp, StringComparison.Ordinal))
                {
                    return false;
                }
                _lastContactWriteFp = fp;
                return true;
            }
        }

        public FriendDbTriggerEvaluation EvaluateStrictTicketSample(string? rawTicketFp)
        {
            if (!TryParseStrictTicketTables(rawTicketFp, out var curTables, out string? opaque))
            {
                return new FriendDbTriggerEvaluation(false, string.Empty);
            }

            lock (_sync)
            {
                if (!_hasTicketBaseline)
                {
                    SeedTicketBaselineUnlocked(rawTicketFp);
                    return new FriendDbTriggerEvaluation(false, string.Empty);
                }

                bool triggered = false;
                if (curTables.Count > 0)
                {
                    foreach (var kv in curTables)
                    {
                        var cur = kv.Value;
                        if (!_lastTicketTables.TryGetValue(kv.Key, out var prev))
                        {
                            if (cur.Count > 0 || cur.MaxRowId > 0)
                            {
                                triggered = true;
                            }
                            continue;
                        }

                        if (cur.Count > prev.Count || cur.MaxRowId > prev.MaxRowId)
                        {
                            triggered = true;
                        }
                        else if (cur.Count < prev.Count && cur.MaxRowId <= prev.MaxRowId)
                        {
                            // Pure ticket deletion / expiration / manual-accept cleanup: update baseline without triggering.
                        }
                        else if (cur.Count >= prev.Count &&
                                 (cur.TotalLength != prev.TotalLength ||
                                  !string.Equals(cur.TailHash, prev.TailHash, StringComparison.Ordinal)))
                        {
                            triggered = true;
                        }
                    }

                    _lastTicketTables.Clear();
                    foreach (var kv in curTables)
                    {
                        _lastTicketTables[kv.Key] = kv.Value;
                    }
                    _lastOpaqueTicketFp = string.Empty;
                }
                else if (!string.IsNullOrEmpty(opaque))
                {
                    if (!string.IsNullOrEmpty(_lastOpaqueTicketFp) &&
                        !string.Equals(opaque, _lastOpaqueTicketFp, StringComparison.Ordinal))
                    {
                        triggered = true;
                    }
                    _lastOpaqueTicketFp = opaque;
                }

                return triggered
                    ? new FriendDbTriggerEvaluation(true, "检测到微信本地好友验证票据真实入库")
                    : new FriendDbTriggerEvaluation(false, string.Empty);
            }
        }

        public FriendDbTriggerEvaluation EvaluateFmessageSample(
            bool snapshotReady,
            FmessageDbSnapshot snap,
            long syncRevision)
        {
            if (!snapshotReady)
            {
                return new FriendDbTriggerEvaluation(false, string.Empty);
            }

            lock (_sync)
            {
                _lastObservedSyncRevision = syncRevision;
                if (!_hasFmessageBaseline)
                {
                    SeedFmessageBaselineUnlocked(snap, syncRevision);
                    return new FriendDbTriggerEvaluation(false, string.Empty);
                }

                if (!snap.HasData)
                {
                    return new FriendDbTriggerEvaluation(false, string.Empty);
                }

                bool msgAdvanced = false;
                if (!string.IsNullOrEmpty(snap.LatestMsgId))
                {
                    bool isNewId = !_seenFmessageIds.Contains(snap.LatestMsgId);
                    if (snap.LatestMsgCreateTime > _maxFmsgCreateTime)
                    {
                        msgAdvanced = true;
                    }
                    else if (snap.LatestMsgCreateTime == _maxFmsgCreateTime &&
                             (isNewId || snap.LatestMsgLocalId > _maxFmsgLocalId))
                    {
                        msgAdvanced = true;
                    }
                }

                bool sessionAdvanced = false;
                if (snap.SessionLastTimestamp > _maxFmsgSessionTs)
                {
                    sessionAdvanced = true;
                }
                else if (snap.SessionLastTimestamp == _maxFmsgSessionTs &&
                         snap.SessionLastTimestamp > 0 &&
                         snap.SessionLastMsgLocalId > _maxFmsgSessionLocalId)
                {
                    sessionAdvanced = true;
                }

                // Advance monotonic watermarks before returning
                SeedFmessageBaselineUnlocked(snap, syncRevision);

                if (msgAdvanced || sessionAdvanced)
                {
                    return new FriendDbTriggerEvaluation(true, "检测到微信本地好友申请记录（fmessage）真实入库");
                }

                return new FriendDbTriggerEvaluation(false, string.Empty);
            }
        }

        private void RecordSeenFmessageId(string id)
        {
            if (_seenFmessageIds.Count >= 64)
            {
                _seenFmessageIds.Clear();
            }
            _seenFmessageIds.Add(id);
        }
    }

    /// <summary>
    /// OCR + Win32 hardware-input RPA engine for automatically accepting incoming personal WeChat
    /// friend verification requests (WeChat 4.x / 3.x):
    /// 1. Brings personal WeChat window forward (respecting user idle guard in background mode)
    /// 2. Visually locates and clicks the「通讯录」icon on WeChat's left rail (verified by OCR)
    /// 3. Expands「新的朋友」and scans pending requests (「接受」/「通过验证」/ optional「已过期 -> 前往验证」)
    /// 4. Optionally filters by verification keywords, then opens the floating「通过朋友验证」dialog
    /// 5. Optionally prepends Remark prefix, assigns Tag, sets「仅聊天」permission, and clicks「确定」
    /// 6. Optionally switches back to the「聊天」tab. Pressing ESC aborts immediately at any step.
    /// </summary>
    public sealed class WeChatFriendAutoAcceptService : IDisposable
    {
        private static readonly string[] NextSectionHeaders =
        [
            "企业微信联系人", "企业微信", "我的企业", "公众号", "服务号", "群聊", "联系人", "标签", "星标朋友", "通讯录"
        ];

        // WeChat 3.x direct accept buttons in the left list
        private static readonly string[] DirectAcceptListButtons =
        [
            "接受", "通过验证", "同意", "接受申请", "添加到通讯录"
        ];

        // WeChat 4.x row status labels in「新的朋友」that require clicking the row -> clicking middle pane「前往验证 / 添加到通讯录」
        private static readonly string[] RowSelectPendingLabels =
        [
            "等待验证", "待验证", "等待验", "待确认", "前往验证", "查看"
        ];

        private static readonly string[] MiddlePaneActionButtons =
        [
            "前往验证", "添加到通讯录", "通过验证", "接受", "同意", "确认添加"
        ];

        private static readonly char[] KeywordSeparators = [',', '，', ';', '；', '/', '|', '\n', '\r'];

        private readonly SemaphoreSlim _execGate = new(1, 1);
        private readonly object _stateLock = new();
        private readonly LinkedList<FriendAutoAcceptRecord> _records = new();
        private readonly Dictionary<string, DateTimeOffset> _recentAttemptedKeys = new(StringComparer.OrdinalIgnoreCase);

        private CancellationTokenSource? _loopCts;
        private Task? _loopTask;
        private readonly FriendAutoAcceptDbTriggerState _triggerState = new();
        private bool _isExecuting;
        private volatile bool _disposed;

        public bool IsWatcherRunning
        {
            get
            {
                lock (_stateLock)
                {
                    return _loopCts is not null && !_loopCts.IsCancellationRequested;
                }
            }
        }
        public bool IsExecuting => _isExecuting;
        public string StatusText { get; private set; } = "自动同意好友：未开启";
        public DateTimeOffset? LastCheckedAt { get; private set; }

        public event Action? StateChanged;
        public event Action<FriendAutoAcceptRecord>? RecordAdded;

        public IReadOnlyList<FriendAutoAcceptRecord> GetRecentRecords()
        {
            lock (_stateLock)
            {
                return _records.ToList();
            }
        }

        public void ClearRecords()
        {
            lock (_stateLock)
            {
                _records.Clear();
            }
            StateChanged?.Invoke();
        }

        public void StartIfConfigured()
        {
            if (AppServices.Settings.Current.AutoAcceptFriendEnabled)
            {
                StartWatching();
            }
            else
            {
                UpdateStatus("自动同意好友：未开启");
            }
        }

        public void ConfigureEnabled(bool enabled)
        {
            AppServices.Settings.Current.AutoAcceptFriendEnabled = enabled;
            AppServices.Settings.Save();
            if (enabled)
            {
                _triggerState.Reset();
                StartWatching(runInitialPass: true);
            }
            else
            {
                StopWatching();
            }
        }

        public void NotifyConfigUpdated()
        {
            if (AppServices.Settings.Current.AutoAcceptFriendEnabled)
            {
                if (!IsWatcherRunning) StartWatching();
                else
                {
                    UpdateStatus(BuildIdleStatusLabel());
                }
            }
            else
            {
                UpdateStatus("自动同意好友：未开启");
            }
        }

        public void StartWatching(bool runInitialPass = false)
        {
            CancellationTokenSource cts;
            CancellationToken token;
            lock (_stateLock)
            {
                if (_disposed || (_loopCts is not null && !_loopCts.IsCancellationRequested)) return;
                cts = new CancellationTokenSource();
                _loopCts = cts;
                token = cts.Token;
            }

            UpdateStatus(BuildIdleStatusLabel());

            _loopTask = Task.Run(async () =>
            {
                using var ownedCts = cts;
                try
                {
                    // Silently establish baseline on startup — NEVER pop open WeChat unprompted when no new request arrived!
                    // When the user explicitly toggles the switch ON (runInitialPass=true), run one pass automatically once ready.
                    try
                    {
                        string initContactFp = FetchContactWriteFingerprint();
                        string? initTicketFp = await AppServices.WeChat4Sync.TryGetFriendTicketFingerprintAsync(
                            refreshIfChanged: false, ct: token);
                        var initReader = AppServices.WeChat4Sync.ActiveReader;
                        FmessageDbSnapshot? initFmsg = initReader is not null
                            ? ReadFmessageDbSnapshot(initReader, token)
                            : null;
                        _triggerState.SeedBaseline(
                            initContactFp,
                            initTicketFp,
                            snapshotReady: initReader is not null,
                            initFmsg,
                            AppServices.WeChat4Sync.SyncRevision);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        AppServices.Logs.Warn("FRIEND", $"自动同意好友基线初始化异常（将继续巡检）：{ex.Message}");
                    }

                    // Persistent pending flag across ticks so busy RPA / cooldown NEVER drops a detected request!
                    bool pendingPass = runInitialPass;
                    string pendingReason = runInitialPass ? "手动开启自动同意首次检测" : string.Empty;

                    DateTimeOffset lastRunUtc = DateTimeOffset.MinValue;

                    await RunPeriodicTickLoopAsync(
                        TimeSpan.FromSeconds(4),
                        async tickToken =>
                        {
                            var cfg = AppServices.Settings.Current;
                            if (!cfg.AutoAcceptFriendEnabled) return false;

                            if (WeChat4Paths.FindWeixinProcesses().Count == 0 &&
                                !AppServices.WeChatWindows.EnumerateWindows(false).Any(w => w.AccountType == WeChatAccountType.Personal))
                            {
                                return true;
                            }

                            var nowUtc = DateTimeOffset.UtcNow;
                            string mode = cfg.AutoAcceptTriggerMode ?? "smart";

                            // Strict local-persistence monitoring: ONLY trigger OCR when a verified friend
                            // request ticket (ticket_info / stranger_ticket_info) or fmessage record is persisted.
                            // Never triggers on group stranger syncs, blind offline fallbacks, or pixel red dots.
                            if (!pendingPass && string.Equals(mode, "smart", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!_triggerState.HasTicketBaseline)
                                {
                                    string? initTicket = await AppServices.WeChat4Sync.TryGetFriendTicketFingerprintAsync(
                                        refreshIfChanged: false, ct: tickToken);
                                    _triggerState.SeedTicketBaseline(initTicket);
                                }

                                string contactFp = FetchContactWriteFingerprint();
                                bool contactWriteChanged = _triggerState.ConsumeContactWriteChanged(contactFp);
                                if (contactWriteChanged)
                                {
                                    // Brief settle delay for WeChat WAL flush before checking strict verification tickets
                                    await Task.Delay(900, tickToken);
                                    string? rawTicketFp = await AppServices.WeChat4Sync.TryGetFriendTicketFingerprintAsync(
                                        refreshIfChanged: true, ct: tickToken);
                                    var ticketEval = _triggerState.EvaluateStrictTicketSample(rawTicketFp);
                                    if (ticketEval.ShouldTrigger)
                                    {
                                        pendingPass = true;
                                        pendingReason = ticketEval.Reason;
                                    }
                                }

                                if (!pendingPass)
                                {
                                    var reader = AppServices.WeChat4Sync.ActiveReader;
                                    long syncRev = AppServices.WeChat4Sync.SyncRevision;
                                    if (reader is not null &&
                                        (!_triggerState.HasFmessageBaseline ||
                                         syncRev != _triggerState.LastObservedSyncRevision ||
                                         contactWriteChanged))
                                    {
                                        var fmsgSnap = ReadFmessageDbSnapshot(reader, tickToken);
                                        var fmsgEval = _triggerState.EvaluateFmessageSample(
                                            snapshotReady: true,
                                            fmsgSnap,
                                            syncRev);
                                        if (fmsgEval.ShouldTrigger)
                                        {
                                            pendingPass = true;
                                            pendingReason = fmsgEval.Reason;
                                        }
                                    }
                                }
                            }
                            else if (!pendingPass)
                            {
                                int intervalSec = mode switch
                                {
                                    "interval_30" => 30,
                                    "interval_60" => 60,
                                    "interval_120" => 120,
                                    _ => 60
                                };
                                if ((nowUtc - lastRunUtc).TotalSeconds >= intervalSec)
                                {
                                    pendingPass = true;
                                    pendingReason = $"定时巡检（每 {intervalSec} 秒）";
                                }
                            }

                            if (!pendingPass) return true;

                            // Wait safely while IM downlink / RPA / modal dialog is active — NEVER clear pendingPass!
                            if (AppServices.ImOutbound.IsDesktopRpaBusy ||
                                AppServices.ImOutbound.HasPendingHighPriority ||
                                AppServices.IsModalDialogOpen)
                            {
                                return true;
                            }

                            // Short anti-bounce cooldown without losing pendingPass
                            if ((nowUtc - lastRunUtc).TotalSeconds < 8)
                            {
                                return true;
                            }

                            if (!string.IsNullOrWhiteSpace(pendingReason))
                            {
                                AppServices.Logs.Info("FRIEND", $"{pendingReason}，开始执行自动通过好友。");
                            }

                            var passRes = await RunPassInternalAsync(tickToken);
                            if (passRes.DeferredByBusy)
                            {
                                // Desktop RPA mutex was busy -> keep pendingPass=true to retry on next tick!
                                return true;
                            }

                            pendingPass = false;
                            pendingReason = string.Empty;
                            lastRunUtc = DateTimeOffset.UtcNow;

                            // Refresh strict baselines after our own pass (forcing refresh if any friend was accepted)
                            // so accepting a friend never self-retriggers on the next tick.
                            if (passRes.AcceptedCount > 0)
                            {
                                await Task.Delay(550, tickToken);
                            }
                            string postContactFp = FetchContactWriteFingerprint();
                            string? postTicketFp = await AppServices.WeChat4Sync.TryGetFriendTicketFingerprintAsync(
                                refreshIfChanged: true, ct: tickToken);
                            var postReader = AppServices.WeChat4Sync.ActiveReader;
                            FmessageDbSnapshot? postFmsg = postReader is not null
                                ? ReadFmessageDbSnapshot(postReader, tickToken)
                                : null;
                            _triggerState.SeedBaseline(
                                postContactFp,
                                postTicketFp,
                                snapshotReady: postReader is not null,
                                postFmsg,
                                AppServices.WeChat4Sync.SyncRevision);
                            return true;
                        },
                        token,
                        ex => AppServices.Logs.Warn("FRIEND", $"自动同意好友单轮巡检异常（将继续下次巡检）：{ex.Message}"));
                }
                finally
                {
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_loopCts, ownedCts))
                        {
                            _loopCts = null;
                        }
                    }
                }
            });
        }

        internal static async Task RunPeriodicTickLoopAsync(
            TimeSpan interval,
            Func<CancellationToken, Task<bool>> tickAsync,
            CancellationToken ct,
            Action<Exception>? onError = null)
        {
            using var timer = new PeriodicTimer(interval);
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
                    bool keepRunning = await tickAsync(ct);
                    if (!keepRunning) break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    onError?.Invoke(ex);
                }
            }
        }

        public void StopWatching()
        {
            CancellationTokenSource? cts;
            lock (_stateLock)
            {
                cts = _loopCts;
                _loopCts = null;
            }
            try { cts?.Cancel(); } catch { }
            UpdateStatus("自动同意好友：已关闭");
        }

        private string BuildIdleStatusLabel()
        {
            string mode = AppServices.Settings.Current.AutoAcceptTriggerMode ?? "smart";
            return mode switch
            {
                "interval_30" => "自动同意好友：每 30 秒巡检",
                "interval_60" => "自动同意好友：每 60 秒巡检",
                "interval_120" => "自动同意好友：每 120 秒巡检",
                _ => "自动同意好友：智能免打扰监听中"
            };
        }

        private async Task<FriendAutoAcceptPassResult> RunPassInternalAsync(CancellationToken ct)
        {
            if (_disposed)
            {
                return new FriendAutoAcceptPassResult { Success = false, Message = "服务已停止。" };
            }

            bool entered = false;
            try
            {
                entered = await _execGate.WaitAsync(TimeSpan.Zero, ct);
            }
            catch (ObjectDisposedException)
            {
                return new FriendAutoAcceptPassResult { Success = false, Message = "服务已停止。" };
            }

            if (!entered)
            {
                return new FriendAutoAcceptPassResult { Success = false, Message = "已有一次好友申请检测正在执行中，请稍候。" };
            }

            try
            {
                var (acquired, result) = await AppServices.ImOutbound.TryRunExclusiveDesktopRpaAsync(
                    mutatesWeChatUi: true,
                    token => RunPassLockedCoreAsync(token),
                    ct);
                if (!acquired || result is null)
                {
                    return new FriendAutoAcceptPassResult
                    {
                        Success = false,
                        DeferredByBusy = true,
                        Message = "当前正在执行消息外发或自动回复任务，本轮自动同意好友已安全礼让顺延。"
                    };
                }
                return result;
            }
            finally
            {
                try { _execGate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        private async Task<FriendAutoAcceptPassResult> RunPassLockedCoreAsync(CancellationToken ct)
        {
            _isExecuting = true;
            UpdateStatus("自动同意好友：正在执行 OCR 检测...");

            var cfg = AppServices.Settings.Current;
            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(cfg, clickOverlayFactor: cfg.AutoAcceptShowClickOverlay);
            string? savedClipboard = Win32WindowHelper.TryGetClipboardUnicodeText();
            bool touchedClipboard = false;

            int acceptedCount = 0;
            int skippedCount = 0;

            try
            {
                if (!AppServices.Ocr.RapidEngine.IsAvailable)
                {
                    string err = $"本地 OCR 引擎不可用：{AppServices.Ocr.RapidEngine.AvailabilityNote}";
                    RecordEntry(new FriendAutoAcceptRecord { Succeeded = false, ActionSummary = err });
                    return new FriendAutoAcceptPassResult { Success = false, Message = err };
                }

                if (Win32WindowHelper.IsEscapePressed())
                {
                    return new FriendAutoAcceptPassResult { Success = false, CancelledByEsc = true, Message = "已按 ESC 中止操作。" };
                }

                // Step 1: Ensure personal WeChat window is foreground & visible
                var ensured = await AppServices.WeChatWindows.EnsurePersonalWeChatWindowReadyAsync(
                    autoLaunchIfClosed: false,
                    allowLoginPageSuccess: false,
                    ct: ct);

                if (!ensured.Success || ensured.Window is null)
                {
                    return new FriendAutoAcceptPassResult { Success = false, Message = ensured.Message };
                }

                nint hwnd = ensured.Window.Hwnd;
                int pid = ensured.Window.ProcessId;

                string? uipiErr = Win32WindowHelper.GetPrivilegeMismatchDetail(hwnd);
                if (!string.IsNullOrWhiteSpace(uipiErr))
                {
                    RecordEntry(new FriendAutoAcceptRecord { Succeeded = false, ActionSummary = "微信为管理员权限，请以管理员重启本工作台" });
                    return new FriendAutoAcceptPassResult { Success = false, Message = uipiErr };
                }

                if (Win32WindowHelper.EnsureFixedOcrWindowLayout(
                        hwnd,
                        Win32WindowHelper.StandardOcrWeChatLogicalWidth,
                        Win32WindowHelper.StandardOcrWeChatLogicalHeight))
                {
                    _ = Win32WindowHelper.EnsureWindowTrulyActive(hwnd);
                    await Task.Delay(180, ct);
                }

                if (!Win32WindowHelper.GetWindowRect(hwnd, out var rawRect) || rawRect.Width < 360 || rawRect.Height < 300)
                {
                    return new FriendAutoAcceptPassResult { Success = false, Message = "无法读取微信主窗口有效区域，请确认微信窗口未被最小化。" };
                }

                uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
                double scale = dpi >= 96 ? dpi / 96.0 : 1.0;

                // Step 2: Detect left rail icons & switch to「通讯录」tab
                var (railFound, chatIconScreenX, chatIconScreenY, contactsIconScreenX, contactsIconScreenY) =
                    DetectLeftRailTargets(hwnd, rawRect, scale);

                bool onContactsTab = await EnsureOnContactsTabAsync(
                    hwnd, rawRect, scale, contactsIconScreenX, contactsIconScreenY, ct);

                if (!onContactsTab)
                {
                    string err = "未能通过 OCR 确认进入微信「通讯录」页签，请检查微信主窗口是否被遮挡。";
                    return new FriendAutoAcceptPassResult { Success = false, Message = err };
                }

                // Step 3: Expand「新的朋友」and process pending requests one by one
                var keywords = ParseKeywords(cfg.AutoAcceptKeywordFilter);
                var processedThisPass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                const int maxPerPass = 10;

                for (int iter = 0; iter < maxPerPass; iter++)
                {
                    if (Win32WindowHelper.IsEscapePressed())
                    {
                        return new FriendAutoAcceptPassResult
                        {
                            Success = acceptedCount > 0,
                            CancelledByEsc = true,
                            AcceptedCount = acceptedCount,
                            SkippedCount = skippedCount,
                            Message = $"检测到 ESC，已中止（本次已同意 {acceptedCount} 位）。"
                        };
                    }

                    if (Win32WindowHelper.GetWindowRect(hwnd, out var latestRect) && latestRect.Width >= 360)
                    {
                        rawRect = latestRect;
                    }

                    var leftSnap = await EnsureNewFriendsExpandedAndScanAsync(hwnd, rawRect, scale, ct);
                    if (leftSnap is null) break;

                    var candidates = FindActionableFriendRequests(
                        leftSnap.Value.Ocr,
                        leftSnap.Value.CropRect,
                        scale,
                        includeExpired: cfg.AutoAcceptIncludeExpired);

                    var next = candidates.FirstOrDefault(c =>
                        !processedThisPass.Contains(c.Signature) &&
                        !IsRecentlyAttempted(c.Signature));

                    if (next is null)
                    {
                        // Fallback: if the currently highlighted row's status text was faint (white-on-green)
                        // and missed by left-pane OCR, check whether the right detail pane ALREADY displays
                        //「前往验证」/「添加到通讯录」/「通过验证」for a NON-EXPIRED pending request!
                        var fallbackMid = await TryHandleAlreadySelectedDetailPaneAsync(
                            hwnd, pid, rawRect, scale, cfg, keywords, processedThisPass, leftSnap.Value.Ocr, ct);
                        if (fallbackMid.Handled)
                        {
                            if (fallbackMid.TouchedClipboard) touchedClipboard = true;
                            if (fallbackMid.Accepted) acceptedCount++;
                            if (fallbackMid.Skipped) skippedCount++;
                            await Task.Delay(420, ct);
                            continue;
                        }
                        break;
                    }

                    processedThisPass.Add(next.Signature);
                    MarkAttempted(next.Signature);

                    var itemSw = Stopwatch.StartNew();
                    string requesterName = next.RequesterName;
                    string verifyText = next.VerifyPreview;

                    // Optional keyword check (if left preview doesn't match, click row to inspect full detail card)
                    if (keywords.Count > 0 && !MatchesAnyKeyword(requesterName + " " + verifyText, keywords))
                    {
                        Win32WindowHelper.LeftClickAt(next.RowSelectScreenX, next.RowSelectScreenY, hwnd, $"选中好友申请「{requesterName}」查验关键词");
                        await Task.Delay(340, ct);
                        var midSnap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.35, 0.10, 0.64, 0.78, "核验申请验证语", ct);
                        if (midSnap is not null)
                        {
                            verifyText = string.Join(" ", midSnap.Value.Ocr.Lines.Select(l => l.Text.Trim()));
                        }
                        if (!MatchesAnyKeyword(requesterName + " " + verifyText, keywords))
                        {
                            skippedCount++;
                            itemSw.Stop();
                            RecordEntry(new FriendAutoAcceptRecord
                            {
                                RequesterName = requesterName,
                                VerifyMessage = verifyText,
                                Skipped = true,
                                ActionSummary = $"验证语未命中关键词（{cfg.AutoAcceptKeywordFilter}）",
                                ElapsedMs = itemSw.ElapsedMilliseconds
                            });
                            continue;
                        }
                    }

                    // Trigger the「通过朋友验证」popup dialog
                    bool popupOpened = false;
                    bool acceptedDirectlyWithoutPopup = false;
                    (nint PopupHwnd, Win32WindowHelper.RECT PopupRect, OcrRecognitionResult PopupOcr)? verifyPopup = null;

                    if (next.IsDirectAcceptButton)
                    {
                        // WeChat 3.x / direct list button: click right-side「接受」/「通过验证」/「添加到通讯录」directly
                        Win32WindowHelper.LeftClickAt(next.ButtonScreenX, next.ButtonScreenY, hwnd, $"点击好友申请「{next.ButtonLabel}」({requesterName})");
                        await Task.Delay(450, ct);
                        verifyPopup = await WaitForVerifyPopupAsync(hwnd, pid, rawRect, timeoutMs: 900, allowProactiveAdd: cfg.AutoAcceptIncludeExpired, ct);
                        popupOpened = verifyPopup is not null;
                    }

                    // WeChat 4.x flow (「等待验证」/「查看」/「已过期」or direct-click fallback):
                    // Click row -> inspect right detail panel -> click「前往验证」/「添加到通讯录」/「通过验证」/「接受」
                    if (!popupOpened)
                    {
                        Win32WindowHelper.LeftClickAt(next.RowSelectScreenX, next.RowSelectScreenY, hwnd, $"点选「{requesterName}」({next.ButtonLabel}) 进入验证详情");
                        await Task.Delay(360, ct);

                        var midSnap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.35, 0.10, 0.64, 0.80, "识别右侧详情页验证按钮", ct);
                        if (midSnap is not null)
                        {
                            if (await TryDismissExpiredRequestDialogInOcrAsync(hwnd, midSnap.Value.CropRect, midSnap.Value.Ocr, ct))
                            {
                                continue;
                            }
                            var verifyBtn = LocateMiddlePaneActionButton(midSnap.Value.Ocr);
                            if (verifyBtn is not null)
                            {
                                string btnText = verifyBtn.Text.Trim();
                                OcrVisualOverlay.ShowOcrResult(
                                    midSnap.Value.CropRect, midSnap.Value.Ocr, "识别右侧详情页验证按钮",
                                    verdictText: $"✓ 命中：{btnText}",
                                    tone: OcrVisualTone.Success,
                                    matchedBounds: verifyBtn.Bounds,
                                    matchedTag: "验证按钮");
                                var (vx, vy) = ImageCenterToScreen(midSnap.Value.CropRect, midSnap.Value.Ocr, verifyBtn.Bounds);
                                Win32WindowHelper.LeftClickAt(vx, vy, hwnd, $"点击详情页「{btnText}」");
                                await Task.Delay(520, ct);
                                verifyPopup = await WaitForVerifyPopupAsync(hwnd, pid, rawRect, timeoutMs: 1800, allowProactiveAdd: cfg.AutoAcceptIncludeExpired, ct);
                                popupOpened = verifyPopup is not null;

                                // If clicking「添加到通讯录」succeeded directly without a secondary modal (e.g. button turned into「发消息」)
                                if (!popupOpened)
                                {
                                    var afterMid = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.35, 0.10, 0.64, 0.80, "核验详情页是否已直接通过", ct);
                                    if (afterMid is not null && afterMid.Value.Ocr.Lines.Any(l => l.Text.Contains("发消息", StringComparison.Ordinal)))
                                    {
                                        acceptedDirectlyWithoutPopup = true;
                                    }
                                }
                            }
                            else
                            {
                                string seenMid = string.Join(" | ", midSnap.Value.Ocr.Lines.Take(10).Select(l => l.Text.Trim()));
                                AppServices.Logs.Warn("FRIEND", $"点选「{requesterName}」后右侧详情页未识别到「前往验证/添加到通讯录」，OCR内容：{seenMid}");
                            }
                        }
                    }

                    if (acceptedDirectlyWithoutPopup)
                    {
                        itemSw.Stop();
                        acceptedCount++;
                        cfg.AutoAcceptTotalAcceptedCount++;
                        AppServices.Settings.Save();
                        RecordEntry(new FriendAutoAcceptRecord
                        {
                            RequesterName = requesterName,
                            VerifyMessage = verifyText,
                            Succeeded = true,
                            ActionSummary = "已点击添加到通讯录并直接成为好友",
                            ElapsedMs = itemSw.ElapsedMilliseconds
                        });
                        await Task.Delay(420, ct);
                        continue;
                    }

                    if (!popupOpened || verifyPopup is null)
                    {
                        itemSw.Stop();
                        RecordEntry(new FriendAutoAcceptRecord
                        {
                            RequesterName = requesterName,
                            VerifyMessage = verifyText,
                            Succeeded = false,
                            ActionSummary = "未检测到「通过朋友验证」弹窗",
                            ElapsedMs = itemSw.ElapsedMilliseconds
                        });
                        continue;
                    }

                    // Step 4: Fill optional remark/tag/permission and click green「确定」inside「通过朋友验证」popup
                    var (confirmed, appliedNote, usedClipboard) = await CompleteVerifyPopupAsync(
                        verifyPopup.Value.PopupHwnd,
                        verifyPopup.Value.PopupRect,
                        verifyPopup.Value.PopupOcr,
                        hwnd,
                        scale,
                        cfg,
                        ct);
                    if (usedClipboard) touchedClipboard = true;

                    itemSw.Stop();
                    if (confirmed)
                    {
                        acceptedCount++;
                        cfg.AutoAcceptTotalAcceptedCount++;
                        AppServices.Settings.Save();
                        RecordEntry(new FriendAutoAcceptRecord
                        {
                            RequesterName = requesterName,
                            VerifyMessage = verifyText,
                            Succeeded = true,
                            ActionSummary = string.IsNullOrWhiteSpace(appliedNote) ? "已点击确定通过验证" : appliedNote,
                            ElapsedMs = itemSw.ElapsedMilliseconds
                        });
                        await Task.Delay(450, ct);
                    }
                    else
                    {
                        RecordEntry(new FriendAutoAcceptRecord
                        {
                            RequesterName = requesterName,
                            VerifyMessage = verifyText,
                            Succeeded = false,
                            ActionSummary = appliedNote,
                            ElapsedMs = itemSw.ElapsedMilliseconds
                        });
                        // Dismiss stuck popup safely with ESC
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                        await Task.Delay(250, ct);
                    }
                }

                // Step 5: Dismiss any stray expired-request dialog and reliably return WeChat back to「聊天」tab
                if (!Win32WindowHelper.IsEscapePressed())
                {
                    _ = await TryDismissExpiredRequestDialogOnWindowAsync(hwnd, rawRect, ct);
                }
                if (cfg.AutoAcceptReturnToChatTab && !Win32WindowHelper.IsEscapePressed())
                {
                    await EnsureReturnedToChatTabAsync(
                        hwnd, rawRect, scale, railFound, chatIconScreenX, chatIconScreenY, ct);
                }

                LastCheckedAt = DateTimeOffset.Now;
                _triggerState.SeedContactWriteBaseline(FetchContactWriteFingerprint());
                string summary = acceptedCount > 0
                    ? $"本次自动同意了 {acceptedCount} 位微信好友申请" + (skippedCount > 0 ? $"（跳过 {skippedCount} 位）" : string.Empty)
                    : (skippedCount > 0
                        ? $"检测到 {skippedCount} 条申请但均未命中关键词，已跳过"
                        : "已检查「新的朋友」，当前暂无待处理的微信好友申请");

                if (acceptedCount > 0)
                {
                    _ = AppServices.WeChat4Sync.DetectAndSyncCurrentWeChatAccountAsync(forceReload: false);
                    AppServices.ZhimeiConnector.WeChat.NotifyFriendsAutoAccepted(acceptedCount);
                }

                return new FriendAutoAcceptPassResult
                {
                    Success = true,
                    AcceptedCount = acceptedCount,
                    SkippedCount = skippedCount,
                    Message = summary
                };
            }
            catch (OperationCanceledException)
            {
                return new FriendAutoAcceptPassResult { Success = false, CancelledByEsc = true, Message = "好友自动同意已取消。" };
            }
            catch (Exception ex)
            {
                AppServices.Logs.Error("FRIEND", $"自动同意好友执行异常：{ex.Message}");
                RecordEntry(new FriendAutoAcceptRecord { Succeeded = false, ActionSummary = $"执行异常：{ex.Message}" });
                return new FriendAutoAcceptPassResult { Success = false, Message = $"执行异常：{ex.Message}" };
            }
            finally
            {
                if (touchedClipboard && savedClipboard is not null)
                {
                    try { _ = Win32WindowHelper.SetClipboardUnicodeText(savedClipboard); } catch { }
                }
                _isExecuting = false;
                UpdateStatus(cfg.AutoAcceptFriendEnabled ? BuildIdleStatusLabel() : "自动同意好友：未开启");
            }
        }

        private static (bool Found, int ChatX, int ChatY, int ContactsX, int ContactsY) DetectLeftRailTargets(
            nint hwnd, Win32WindowHelper.RECT rawRect, double scale)
        {
            try
            {
                int railW = Math.Clamp((int)Math.Ceiling(140 * scale), 125, Math.Min(240, rawRect.Width));
                int railH = Math.Min(rawRect.Height, Math.Max(260, (int)Math.Ceiling(440 * scale)));
                using var bmp = Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(rawRect.Left, rawRect.Top, railW, railH);
                if (bmp is not null)
                {
                    var icons = Win32WindowHelper.DetectWeChatLeftRailIcons(bmp, scale);
                    if (icons.Count >= 3)
                    {
                        // Run 0 = Avatar, Run 1 = Chat, Run 2 = Contacts
                        var chat = icons[1];
                        var contacts = icons[2];
                        return (true,
                            rawRect.Left + chat.CenterX,
                            rawRect.Top + chat.CenterY,
                            rawRect.Left + contacts.CenterX,
                            rawRect.Top + contacts.CenterY);
                    }
                }
            }
            catch { }

            // Reliable WeChat 4.x DPI-scaled fallback coordinates
            int rx = rawRect.Left + (int)Math.Round(28 * scale);
            return (true,
                rx,
                rawRect.Top + (int)Math.Round(104 * scale),
                rx,
                rawRect.Top + (int)Math.Round(154 * scale));
        }

        private async Task<bool> EnsureOnContactsTabAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            int contactsX,
            int contactsY,
            CancellationToken ct)
        {
            var pre = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.04, 0.02, 0.36, 0.44, "检测当前是否在通讯录", ct);
            if (pre is not null && IsContactsPaneVisible(pre.Value.Ocr))
            {
                return true;
            }

            // Try detected Contacts icon first, then WeChat 4.x / 3.x DPI-scaled vertical fallbacks
            int railX = rawRect.Left + (int)Math.Round(28 * scale);
            (int X, int Y)[] attempts =
            [
                (contactsX, contactsY),
                (railX, rawRect.Top + (int)Math.Round(154 * scale)),
                (railX, rawRect.Top + (int)Math.Round(184 * scale)),
                (railX, rawRect.Top + (int)Math.Round(134 * scale))
            ];

            foreach (var (cx, cy) in attempts)
            {
                if (Win32WindowHelper.IsEscapePressed()) return false;
                Win32WindowHelper.LeftClickAt(cx, cy, hwnd, "点击微信左侧「通讯录」图标");
                await Task.Delay(340, ct);
                var check = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.04, 0.02, 0.36, 0.44, "核验已切入通讯录", ct);
                if (check is not null && IsContactsPaneVisible(check.Value.Ocr))
                {
                    return true;
                }
            }

            return false;
        }

        private async Task<bool> EnsureReturnedToChatTabAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            bool railFound,
            int chatIconScreenX,
            int chatIconScreenY,
            CancellationToken ct)
        {
            if (Win32WindowHelper.GetWindowRect(hwnd, out var latestRect) && latestRect.Width >= 360)
            {
                rawRect = latestRect;
            }

            int railX = rawRect.Left + (int)Math.Round(28 * scale);
            var attempts = new List<(int X, int Y)>(5);

            // Include pixel-detected chat icon first if its vertical coordinate sits inside the upper rail icon zone
            int minValidY = rawRect.Top + (int)Math.Round(66 * scale);
            int maxValidY = rawRect.Top + (int)Math.Round(148 * scale);
            if (railFound && chatIconScreenY >= minValidY && chatIconScreenY <= maxValidY)
            {
                attempts.Add((chatIconScreenX, chatIconScreenY));
            }

            (int X, int Y)[] fallbacks =
            [
                (railX, rawRect.Top + (int)Math.Round(96 * scale)),
                (railX, rawRect.Top + (int)Math.Round(108 * scale)),
                (railX, rawRect.Top + (int)Math.Round(84 * scale)),
                (railX, rawRect.Top + (int)Math.Round(122 * scale))
            ];
            foreach (var pt in fallbacks)
            {
                if (!attempts.Any(a => Math.Abs(a.X - pt.X) <= 6 && Math.Abs(a.Y - pt.Y) <= 6))
                {
                    attempts.Add(pt);
                }
            }

            foreach (var (cx, cy) in attempts)
            {
                if (Win32WindowHelper.IsEscapePressed()) return false;
                Win32WindowHelper.LeftClickAt(cx, cy, hwnd, "切回微信「聊天」页签");
                await Task.Delay(240, ct);

                var check = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.04, 0.02, 0.36, 0.44, "核验已切回聊天页签", ct);
                if (check is null || !IsContactsPaneVisible(check.Value.Ocr))
                {
                    AppServices.Logs.Info("FRIEND", $"已确认切回微信「聊天」主界面 ({cx},{cy})。");
                    return true;
                }
            }

            AppServices.Logs.Warn("FRIEND", "多次尝试切回微信「聊天」页签后仍检测到通讯录界面，后续自动回复执行前将自动再次纠正。");
            return false;
        }

        private static bool IsContactsPaneVisible(OcrRecognitionResult ocr)
        {
            return ocr.Lines.Any(l =>
                l.Text.Contains("通讯录管理", StringComparison.Ordinal) ||
                l.Text.Contains("新的朋友", StringComparison.Ordinal));
        }

        private async Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> EnsureNewFriendsExpandedAndScanAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double scale,
            CancellationToken ct)
        {
            // Cover 5%..45% of window width so WeChat 4.x's right-aligned「等待验证 / 已添加 / 接受」never clips
            var snap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.05, 0.04, 0.40, 0.94, "扫描通讯录新的朋友列表", ct);
            if (snap is null) return null;

            var newFriendLine = FindNewFriendsHeaderLine(snap.Value.Ocr);
            if (newFriendLine is null)
            {
                // Scroll left pane to top and re-scan
                int scrollX = rawRect.Left + (int)Math.Round(165 * scale);
                int scrollY = rawRect.Top + (int)Math.Round(240 * scale);
                Win32WindowHelper.ScrollWheelAt(scrollX, scrollY, 8);
                await Task.Delay(260, ct);
                snap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.05, 0.04, 0.40, 0.94, "回滚顶部后扫描新的朋友", ct);
                if (snap is null) return null;
                newFriendLine = FindNewFriendsHeaderLine(snap.Value.Ocr);
                if (newFriendLine is null) return snap;
            }

            // Determine whether「新的朋友」is currently collapsed
            double nfBottom = newFriendLine.Bounds.Y + newFriendLine.Bounds.Height;
            var nextHeader = snap.Value.Ocr.Lines
                .Where(l => l.Bounds.Y > nfBottom + 4 && IsNextSectionHeader(l.Text))
                .OrderBy(l => l.Bounds.Y)
                .FirstOrDefault();

            bool hasRowsUnderNewFriends = snap.Value.Ocr.Lines.Any(l =>
                l.Bounds.Y > nfBottom + 6 &&
                (nextHeader is null || l.Bounds.Y < nextHeader.Bounds.Y - 4) &&
                (l.Text.Contains("接受", StringComparison.Ordinal) ||
                 l.Text.Contains("已添加", StringComparison.Ordinal) ||
                 l.Text.Contains("已过期", StringComparison.Ordinal) ||
                 l.Text.Contains("等待验证", StringComparison.Ordinal) ||
                 l.Text.Contains("等待验", StringComparison.Ordinal) ||
                 l.Text.Contains("待验证", StringComparison.Ordinal) ||
                 l.Text.Contains("通过验证", StringComparison.Ordinal) ||
                 l.Text.Contains("前往验证", StringComparison.Ordinal) ||
                 l.Text.Contains("添加到通讯录", StringComparison.Ordinal) ||
                 l.Text.Contains("查看", StringComparison.Ordinal)));

            if (!hasRowsUnderNewFriends)
            {
                var (nfx, nfy) = ImageCenterToScreen(snap.Value.CropRect, snap.Value.Ocr, newFriendLine.Bounds);
                Win32WindowHelper.LeftClickAt(nfx, nfy, hwnd, "展开「新的朋友」列表");
                await Task.Delay(340, ct);
                snap = await CaptureCropAndOcrAsync(hwnd, rawRect, 0.05, 0.04, 0.40, 0.94, "展开后扫描新的朋友", ct);
            }

            return snap;
        }

        private static bool IsNextSectionHeader(string raw)
        {
            string clean = (raw ?? string.Empty).Trim().TrimStart('>', '<', 'v', 'V', '∨', '›', '»', '·', ' ');
            return NextSectionHeaders.Any(h => clean.StartsWith(h, StringComparison.Ordinal));
        }

        private static OcrLineResult? FindNewFriendsHeaderLine(OcrRecognitionResult ocr) =>
            ocr.Lines
                .Where(l => l.Text.Contains("新的朋友", StringComparison.Ordinal))
                .OrderBy(l => l.Bounds.Y)
                .FirstOrDefault();

        private sealed record FriendRequestCandidate(
            string Signature,
            string RequesterName,
            string VerifyPreview,
            string ButtonLabel,
            bool IsDirectAcceptButton,
            bool IsExpiredRow,
            int ButtonScreenX,
            int ButtonScreenY,
            int RowSelectScreenX,
            int RowSelectScreenY);

        private static List<FriendRequestCandidate> FindActionableFriendRequests(
            OcrRecognitionResult ocr,
            Win32WindowHelper.RECT cropRect,
            double scale,
            bool includeExpired)
        {
            var results = new List<FriendRequestCandidate>();
            var nfHeader = FindNewFriendsHeaderLine(ocr);
            double bandTop = nfHeader is not null ? nfHeader.Bounds.Y + nfHeader.Bounds.Height + 4 : ocr.ImageHeight * 0.14;

            var nextHeader = ocr.Lines
                .Where(l => l.Bounds.Y > bandTop + 12 && IsNextSectionHeader(l.Text))
                .OrderBy(l => l.Bounds.Y)
                .FirstOrDefault();
            double bandBottom = nextHeader is not null ? nextHeader.Bounds.Y - 4 : ocr.ImageHeight * 0.96;

            var bandLines = ocr.Lines
                .Where(l => l.Bounds.Y >= bandTop && l.Bounds.Y <= bandBottom)
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            double rightMinX = ocr.ImageWidth * 0.48;

            var statusLines = bandLines
                .Where(l => l.Bounds.X >= rightMinX)
                .OrderBy(l => l.Bounds.Y)
                .ToList();

            foreach (var st in statusLines)
            {
                string label = st.Text.Trim();
                bool isDirectAccept = DirectAcceptListButtons.Any(p => label.Equals(p, StringComparison.Ordinal) || label.Contains(p, StringComparison.Ordinal));
                bool isRowPending = !isDirectAccept && RowSelectPendingLabels.Any(p => label.Equals(p, StringComparison.Ordinal) || label.Contains(p, StringComparison.Ordinal));
                bool isExpired = label.Equals("已过期", StringComparison.Ordinal) || label.Contains("已过期", StringComparison.Ordinal);

                if (!isDirectAccept && !isRowPending && !(includeExpired && isExpired)) continue;

                double btnCy = st.Bounds.Y + st.Bounds.Height * 0.5;
                double rowHalfH = Math.Max(36, 36 * scale);

                // Gather requester name & verification preview on the left side of the same row
                var leftRowLines = bandLines
                    .Where(l =>
                        l.Bounds.X < rightMinX &&
                        Math.Abs((l.Bounds.Y + l.Bounds.Height * 0.5) - btnCy) <= rowHalfH)
                    .OrderBy(l => l.Bounds.Y)
                    .ToList();

                string name = leftRowLines.Count > 0 ? leftRowLines[0].Text.Trim() : "微信新好友";
                string preview = leftRowLines.Count > 1
                    ? string.Join(" ", leftRowLines.Skip(1).Select(x => x.Text.Trim()))
                    : string.Empty;

                var (btnSx, btnSy) = ImageCenterToScreen(cropRect, ocr, st.Bounds);
                int rowSelectX = cropRect.Left + (int)Math.Round(cropRect.Width * 0.36);
                int rowSelectY = btnSy;

                string sig = $"{name}|{preview}|{label}";
                results.Add(new FriendRequestCandidate(
                    sig, name, preview, label, isDirectAccept, isExpired, btnSx, btnSy, rowSelectX, rowSelectY));
            }

            return results;
        }

        private async Task<(bool Handled, bool Accepted, bool Skipped, bool TouchedClipboard)> TryHandleAlreadySelectedDetailPaneAsync(
            nint mainHwnd,
            int mainPid,
            Win32WindowHelper.RECT rawRect,
            double scale,
            AppSettingsData cfg,
            List<string> keywords,
            HashSet<string> processedThisPass,
            OcrRecognitionResult leftOcr,
            CancellationToken ct)
        {
            var midSnap = await CaptureCropAndOcrAsync(mainHwnd, rawRect, 0.35, 0.10, 0.64, 0.80, "兜底检测右侧当前详情页", ct);
            if (midSnap is null) return (false, false, false, false);

            // If an「朋友请求已过期，你可以主动添加对方」modal is already blocking the detail pane, click「取消」and exit!
            if (await TryDismissExpiredRequestDialogInOcrAsync(mainHwnd, midSnap.Value.CropRect, midSnap.Value.Ocr, ct))
            {
                return (false, false, false, false);
            }

            var actionBtn = LocateMiddlePaneActionButton(midSnap.Value.Ocr);
            if (actionBtn is null) return (false, false, false, false);

            var lines = midSnap.Value.Ocr.Lines.OrderBy(l => l.Bounds.Y).ToList();
            string requesterName = lines
                .Where(l => l.Bounds.Y < actionBtn.Bounds.Y - 30 && !l.Text.Contains("来源", StringComparison.Ordinal) && !l.Text.Contains("回复", StringComparison.Ordinal))
                .Select(l => l.Text.Trim())
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "当前选中申请";

            // CRITICAL GUARD: Cross-check the left「新的朋友」OCR!
            // In WeChat 4.x, even an「已过期」row still renders a「前往验证」button on the right detail pane!
            // If the left list already identified this requester as「已过期」(and IncludeExpired=false) or「已添加」,
            // NEVER click「前往验证」!
            if (IsRequesterMarkedExpiredOrAddedInLeftList(leftOcr, requesterName, scale, cfg.AutoAcceptIncludeExpired))
            {
                AppServices.Logs.Info("FRIEND", $"右侧详情页「{requesterName}」在左侧列表状态为已过期/已添加，跳过兜底点击。");
                return (false, false, false, false);
            }

            string fullMidText = string.Join(" ", lines.Select(l => l.Text.Trim()));
            string sig = $"DETAIL|{requesterName}|{actionBtn.Text.Trim()}";
            if (processedThisPass.Contains(sig) || IsRecentlyAttempted(sig))
            {
                return (false, false, false, false);
            }

            processedThisPass.Add(sig);
            MarkAttempted(sig);

            var sw = Stopwatch.StartNew();
            if (keywords.Count > 0 && !MatchesAnyKeyword(fullMidText, keywords))
            {
                sw.Stop();
                RecordEntry(new FriendAutoAcceptRecord
                {
                    RequesterName = requesterName,
                    VerifyMessage = fullMidText,
                    Skipped = true,
                    ActionSummary = $"详情页验证语未命中关键词（{cfg.AutoAcceptKeywordFilter}）",
                    ElapsedMs = sw.ElapsedMilliseconds
                });
                return (true, false, true, false);
            }

            string btnText = actionBtn.Text.Trim();
            var (vx, vy) = ImageCenterToScreen(midSnap.Value.CropRect, midSnap.Value.Ocr, actionBtn.Bounds);
            Win32WindowHelper.LeftClickAt(vx, vy, mainHwnd, $"点击右侧详情页「{btnText}」");
            await Task.Delay(520, ct);

            var popup = await WaitForVerifyPopupAsync(
                mainHwnd, mainPid, rawRect, timeoutMs: 1800, allowProactiveAdd: cfg.AutoAcceptIncludeExpired, ct);
            if (popup is null)
            {
                var afterMid = await CaptureCropAndOcrAsync(mainHwnd, rawRect, 0.35, 0.10, 0.64, 0.80, "核验详情页是否已通过", ct);
                if (afterMid is not null)
                {
                    if (await TryDismissExpiredRequestDialogInOcrAsync(mainHwnd, afterMid.Value.CropRect, afterMid.Value.Ocr, ct))
                    {
                        sw.Stop();
                        return (false, false, true, false);
                    }
                    if (afterMid.Value.Ocr.Lines.Any(l => l.Text.Contains("发消息", StringComparison.Ordinal)))
                    {
                        sw.Stop();
                        cfg.AutoAcceptTotalAcceptedCount++;
                        AppServices.Settings.Save();
                        RecordEntry(new FriendAutoAcceptRecord
                        {
                            RequesterName = requesterName,
                            VerifyMessage = fullMidText,
                            Succeeded = true,
                            ActionSummary = $"已点击「{btnText}」并直接成为好友",
                            ElapsedMs = sw.ElapsedMilliseconds
                        });
                        return (true, true, false, false);
                    }
                }

                sw.Stop();
                RecordEntry(new FriendAutoAcceptRecord
                {
                    RequesterName = requesterName,
                    VerifyMessage = fullMidText,
                    Succeeded = false,
                    ActionSummary = $"点击「{btnText}」后未检测到「通过朋友验证」弹窗",
                    ElapsedMs = sw.ElapsedMilliseconds
                });
                return (true, false, false, false);
            }

            var (confirmed, note, touchedClip) = await CompleteVerifyPopupAsync(
                popup.Value.PopupHwnd, popup.Value.PopupRect, popup.Value.PopupOcr, mainHwnd, scale, cfg, ct);
            sw.Stop();
            if (confirmed)
            {
                cfg.AutoAcceptTotalAcceptedCount++;
                AppServices.Settings.Save();
                RecordEntry(new FriendAutoAcceptRecord
                {
                    RequesterName = requesterName,
                    VerifyMessage = fullMidText,
                    Succeeded = true,
                    ActionSummary = string.IsNullOrWhiteSpace(note) ? "已点击确定通过验证" : note,
                    ElapsedMs = sw.ElapsedMilliseconds
                });
                return (true, true, false, touchedClip);
            }

            RecordEntry(new FriendAutoAcceptRecord
            {
                RequesterName = requesterName,
                VerifyMessage = fullMidText,
                Succeeded = false,
                ActionSummary = note,
                ElapsedMs = sw.ElapsedMilliseconds
            });
            Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
            return (true, false, false, touchedClip);
        }

        private static string CompactText(string? raw) =>
            (raw ?? string.Empty).Replace(" ", string.Empty).Replace("\u3000", string.Empty).Trim();

        private static OcrLineResult? LocateMiddlePaneActionButton(OcrRecognitionResult midOcr)
        {
            foreach (string target in MiddlePaneActionButtons)
            {
                var hit = midOcr.Lines
                    .Where(l =>
                    {
                        string t = CompactText(l.Text);
                        if (t.Contains("管理", StringComparison.Ordinal) || t.Contains("回复", StringComparison.Ordinal)) return false;
                        return t.Equals(target, StringComparison.Ordinal) || t.Contains(target, StringComparison.Ordinal);
                    })
                    .OrderByDescending(l => l.Bounds.Y)
                    .FirstOrDefault();
                if (hit is not null) return hit;
            }
            return null;
        }

        private static bool IsRequesterMarkedExpiredOrAddedInLeftList(
            OcrRecognitionResult leftOcr,
            string requesterName,
            double scale,
            bool includeExpired)
        {
            string cleanName = CompactText(requesterName);
            if (string.IsNullOrWhiteSpace(cleanName)) return false;

            double rightMinX = leftOcr.ImageWidth * 0.48;
            double rowHalfH = Math.Max(36, 36 * scale);

            var nameHits = leftOcr.Lines
                .Where(l =>
                {
                    if (l.Bounds.X >= rightMinX) return false;
                    string t = CompactText(l.Text);
                    if (string.IsNullOrEmpty(t)) return false;
                    return t.Equals(cleanName, StringComparison.OrdinalIgnoreCase) ||
                           cleanName.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                           t.Contains(cleanName, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            foreach (var hit in nameHits)
            {
                double cy = hit.Bounds.Y + hit.Bounds.Height * 0.5;
                var rightStatus = leftOcr.Lines
                    .Where(l => l.Bounds.X >= rightMinX && Math.Abs((l.Bounds.Y + l.Bounds.Height * 0.5) - cy) <= rowHalfH)
                    .Select(l => CompactText(l.Text))
                    .ToList();

                if (rightStatus.Any(s => s.Contains("已添加", StringComparison.Ordinal)))
                {
                    return true;
                }
                if (!includeExpired && rightStatus.Any(s => s.Contains("已过期", StringComparison.Ordinal) || s.Contains("过期", StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            // Secondary guard: if the very first row under「新的朋友」is visibly labeled「已过期」/「已添加」
            // and NO row in the left list has a pending status label, do NOT click「前往验证」on the default-selected first row!
            if (!includeExpired)
            {
                bool hasAnyPending = leftOcr.Lines.Any(l =>
                    l.Bounds.X >= rightMinX &&
                    (DirectAcceptListButtons.Any(p => l.Text.Contains(p, StringComparison.Ordinal)) ||
                     RowSelectPendingLabels.Any(p => l.Text.Contains(p, StringComparison.Ordinal))));
                bool hasExpiredOrAdded = leftOcr.Lines.Any(l =>
                    l.Bounds.X >= rightMinX &&
                    (l.Text.Contains("已过期", StringComparison.Ordinal) || l.Text.Contains("已添加", StringComparison.Ordinal)));
                if (!hasAnyPending && hasExpiredOrAdded)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool LooksLikeExpiredRequestDialog(OcrRecognitionResult ocr)
        {
            bool hasExpiredHint = ocr.Lines.Any(l =>
            {
                string t = CompactText(l.Text);
                return t.Contains("朋友请求已过期", StringComparison.Ordinal) ||
                       t.Contains("请求已过期", StringComparison.Ordinal) ||
                       t.Contains("主动添加对方", StringComparison.Ordinal) ||
                       t.Contains("可以主动添加", StringComparison.Ordinal);
            });
            bool hasCancel = ocr.Lines.Any(l => CompactText(l.Text).Equals("取消", StringComparison.Ordinal));
            return hasExpiredHint && hasCancel;
        }

        private static async Task<bool> TryDismissExpiredRequestDialogInOcrAsync(
            nint targetHwnd,
            Win32WindowHelper.RECT cropRect,
            OcrRecognitionResult ocr,
            CancellationToken ct)
        {
            if (!LooksLikeExpiredRequestDialog(ocr)) return false;

            var cancelBtn = ocr.Lines
                .Where(l => CompactText(l.Text).Equals("取消", StringComparison.Ordinal))
                .OrderByDescending(l => l.Bounds.Y)
                .FirstOrDefault();
            if (cancelBtn is null) return false;

            var (cx, cy) = ImageCenterToScreen(cropRect, ocr, cancelBtn.Bounds);
            AppServices.Logs.Info("FRIEND", $"检测到「朋友请求已过期」弹窗，自动点击「取消」({cx},{cy})。");
            Win32WindowHelper.LeftClickAt(cx, cy, targetHwnd, "点击「朋友请求已过期 -> 取消」", skipReactivate: true);
            await Task.Delay(260, ct);
            return true;
        }

        private static async Task<bool> TryDismissExpiredRequestDialogOnWindowAsync(
            nint mainHwnd,
            Win32WindowHelper.RECT mainRect,
            CancellationToken ct)
        {
            var snap = await CaptureCropAndOcrAsync(mainHwnd, mainRect, 0.24, 0.24, 0.56, 0.56, "检查过期提示弹窗", ct);
            if (snap is null) return false;
            return await TryDismissExpiredRequestDialogInOcrAsync(mainHwnd, snap.Value.CropRect, snap.Value.Ocr, ct);
        }

        private async Task<(nint PopupHwnd, Win32WindowHelper.RECT PopupRect, OcrRecognitionResult PopupOcr)?> WaitForVerifyPopupAsync(
            nint mainHwnd,
            int mainPid,
            Win32WindowHelper.RECT mainRect,
            int timeoutMs,
            bool allowProactiveAdd,
            CancellationToken ct)
        {
            var wechatPids = new HashSet<int> { mainPid };
            foreach (var p in WeChat4Paths.FindWeixinProcesses()) wechatPids.Add(p.Pid);
            try
            {
                foreach (var p in Process.GetProcessesByName("WeChat"))
                {
                    using (p) wechatPids.Add(p.Id);
                }
            }
            catch { }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (Win32WindowHelper.IsEscapePressed()) return null;

                // 1. Check separate floating top-level popup windows across all Weixin/WeChat PIDs + foreground window
                var seenHwnds = new HashSet<nint>();
                var candidates = new List<Win32WindowHelper.TopLevelWindowRect>();

                nint fg = Win32WindowHelper.GetForegroundWindow();
                if (fg != nint.Zero && fg != mainHwnd && Win32WindowHelper.IsWindowVisible(fg) &&
                    Win32WindowHelper.GetWindowRect(fg, out var fgRect) && fgRect.Width >= 200 && fgRect.Height >= 140)
                {
                    seenHwnds.Add(fg);
                    candidates.Add(new Win32WindowHelper.TopLevelWindowRect(
                        fg, fgRect, Win32WindowHelper.GetWindowTitleText(fg), Win32WindowHelper.GetWindowClassName(fg), true));
                }

                foreach (int pid in wechatPids)
                {
                    foreach (var w in Win32WindowHelper.EnumVisibleTopLevelWindowsForPid(pid, excludeHwnd: mainHwnd))
                    {
                        if (seenHwnds.Add(w.Hwnd)) candidates.Add(w);
                    }
                }

                foreach (var p in candidates)
                {
                    if (p.Rect.Width < 200 || p.Rect.Height < 140) continue;
                    try
                    {
                        using var bmp = await Task.Run(() =>
                            Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(p.Rect.Left, p.Rect.Top, p.Rect.Width, p.Rect.Height), ct);
                        if (bmp is null) continue;
                        var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);

                        // Auto-dismiss「朋友请求已过期，你可以主动添加对方」modal by clicking「取消」when expired is disabled
                        if (!allowProactiveAdd && await TryDismissExpiredRequestDialogInOcrAsync(p.Hwnd != nint.Zero ? p.Hwnd : mainHwnd, p.Rect, ocr, ct))
                        {
                            return null;
                        }

                        if (p.Rect.Height >= 240 && LooksLikeVerifyFriendPopup(ocr, allowProactiveAdd))
                        {
                            OcrVisualOverlay.ShowOcrResult(p.Rect, ocr, "识别好友验证弹窗", "✓ 命中「通过朋友验证」弹窗", OcrVisualTone.Success);
                            return (p.Hwnd, p.Rect, ocr);
                        }
                    }
                    catch { }
                }

                // 2. Fallback: capture expanded area around main window (including in-window modal overlays)
                var desktop = Win32WindowHelper.GetVirtualDesktopRect();
                int left = Math.Max(desktop.Left, mainRect.Left + (int)(mainRect.Width * 0.20));
                int top = Math.Max(desktop.Top, mainRect.Top - 60);
                int right = Math.Min(desktop.Right, mainRect.Right + 500);
                int bottom = Math.Min(desktop.Bottom, mainRect.Bottom + 100);
                if (right - left >= 240 && bottom - top >= 260)
                {
                    var expandedRect = new Win32WindowHelper.RECT { Left = left, Top = top, Right = right, Bottom = bottom };
                    try
                    {
                        using var bmp = await Task.Run(() =>
                            Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(left, top, right - left, bottom - top), ct);
                        if (bmp is not null)
                        {
                            var ocr = await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);

                            if (!allowProactiveAdd && await TryDismissExpiredRequestDialogInOcrAsync(mainHwnd, expandedRect, ocr, ct))
                            {
                                return null;
                            }

                            if (LooksLikeVerifyFriendPopup(ocr, allowProactiveAdd))
                            {
                                OcrVisualOverlay.ShowOcrResult(expandedRect, ocr, "识别好友验证弹窗", "✓ 命中验证弹窗", OcrVisualTone.Success);
                                return (nint.Zero, expandedRect, ocr);
                            }
                        }
                    }
                    catch { }
                }

                await Task.Delay(220, ct);
            }

            return null;
        }

        private static bool LooksLikeVerifyFriendPopup(OcrRecognitionResult ocr, bool allowProactiveAdd)
        {
            if (LooksLikeExpiredRequestDialog(ocr)) return false;

            bool hasTitle = ocr.Lines.Any(l =>
            {
                string t = CompactText(l.Text);
                return t.Contains("通过朋友验证", StringComparison.Ordinal) ||
                       t.Contains("朋友权限", StringComparison.Ordinal) ||
                       (allowProactiveAdd && t.Contains("申请添加朋友", StringComparison.Ordinal));
            });
            bool hasConfirm = ocr.Lines.Any(l =>
            {
                string t = CompactText(l.Text);
                return t.Equals("确定", StringComparison.Ordinal) ||
                       (allowProactiveAdd && t.Equals("发送", StringComparison.Ordinal));
            });
            bool hasCancel = ocr.Lines.Any(l => CompactText(l.Text).Equals("取消", StringComparison.Ordinal));
            return (hasTitle && hasConfirm) ||
                   (hasConfirm && hasCancel && ocr.Lines.Any(l => CompactText(l.Text).Contains("备注", StringComparison.Ordinal)) &&
                    (allowProactiveAdd || !ocr.Lines.Any(l => CompactText(l.Text).Contains("申请添加朋友", StringComparison.Ordinal))));
        }

        private async Task<(bool Confirmed, string Note, bool TouchedClipboard)> CompleteVerifyPopupAsync(
            nint popupHwnd,
            Win32WindowHelper.RECT popupRect,
            OcrRecognitionResult popupOcr,
            nint mainHwnd,
            double scale,
            AppSettingsData cfg,
            CancellationToken ct)
        {
            bool touchedClipboard = false;
            var actions = new List<string>(4);
            nint clickTargetHwnd = popupHwnd != nint.Zero ? popupHwnd : mainHwnd;

            // Optional 1: Prepend Remark prefix into「备注」textbox
            if (!string.IsNullOrWhiteSpace(cfg.AutoAcceptRemarkPrefix))
            {
                var remarkLabel = popupOcr.Lines
                    .Where(l => l.Text.Trim().Equals("备注", StringComparison.Ordinal) && l.Bounds.Y < popupOcr.ImageHeight * 0.40)
                    .OrderBy(l => l.Bounds.Y)
                    .FirstOrDefault();

                if (remarkLabel is not null)
                {
                    var (_, labelBottomY) = ImageToScreen(popupRect, popupOcr, remarkLabel.Bounds.X, remarkLabel.Bounds.Y + remarkLabel.Bounds.Height);
                    int inputX = popupRect.Left + (int)Math.Round(popupRect.Width * 0.42);
                    int inputY = labelBottomY + (int)Math.Round(24 * scale);

                    Win32WindowHelper.LeftClickAt(inputX, inputY, clickTargetHwnd, "点击「通过朋友验证」备注框", skipReactivate: true);
                    await Task.Delay(110, ct);
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_HOME);
                    await Task.Delay(60, ct);
                    if (Win32WindowHelper.SetClipboardUnicodeText(cfg.AutoAcceptRemarkPrefix))
                    {
                        touchedClipboard = true;
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                        await Task.Delay(130, ct);
                        actions.Add($"备注前缀「{cfg.AutoAcceptRemarkPrefix}」");
                    }
                }
            }

            // Optional 2: Add Tag into「标签」(搜索或创建标签...)
            if (!string.IsNullOrWhiteSpace(cfg.AutoAcceptAutoTag))
            {
                var tagPlaceholder = popupOcr.Lines
                    .FirstOrDefault(l => l.Text.Contains("搜索或创建标签", StringComparison.Ordinal));
                int tagX = 0, tagY = 0;
                if (tagPlaceholder is not null)
                {
                    (tagX, tagY) = ImageCenterToScreen(popupRect, popupOcr, tagPlaceholder.Bounds);
                }
                else
                {
                    var tagLabel = popupOcr.Lines
                        .Where(l => l.Text.Trim().Equals("标签", StringComparison.Ordinal) && l.Bounds.Y < popupOcr.ImageHeight * 0.55)
                        .OrderBy(l => l.Bounds.Y)
                        .FirstOrDefault();
                    if (tagLabel is not null)
                    {
                        var (_, bottomY) = ImageToScreen(popupRect, popupOcr, tagLabel.Bounds.X, tagLabel.Bounds.Y + tagLabel.Bounds.Height);
                        tagX = popupRect.Left + (int)Math.Round(popupRect.Width * 0.42);
                        tagY = bottomY + (int)Math.Round(24 * scale);
                    }
                }

                if (tagX > 0 && tagY > 0)
                {
                    Win32WindowHelper.LeftClickAt(tagX, tagY, clickTargetHwnd, "点击「通过朋友验证」标签框", skipReactivate: true);
                    await Task.Delay(130, ct);
                    if (Win32WindowHelper.SetClipboardUnicodeText(cfg.AutoAcceptAutoTag.Trim()))
                    {
                        touchedClipboard = true;
                        Win32WindowHelper.SendKeyCombo(Win32WindowHelper.VK_CONTROL, Win32WindowHelper.VK_V);
                        await Task.Delay(220, ct);
                        Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_RETURN);
                        await Task.Delay(180, ct);
                        actions.Add($"标签「{cfg.AutoAcceptAutoTag.Trim()}」");
                    }
                }
            }

            // Optional 3: Set friend permission to「仅聊天」
            if (cfg.AutoAcceptChatOnlyPermission)
            {
                var chatOnlyLine = popupOcr.Lines
                    .FirstOrDefault(l => l.Text.Trim().Equals("仅聊天", StringComparison.Ordinal) && l.Bounds.Y >= popupOcr.ImageHeight * 0.35);
                if (chatOnlyLine is not null)
                {
                    var (cx, cy) = ImageCenterToScreen(popupRect, popupOcr, chatOnlyLine.Bounds);
                    Win32WindowHelper.LeftClickAt(cx, cy, clickTargetHwnd, "选择权限「仅聊天」", skipReactivate: true);
                    await Task.Delay(140, ct);
                    actions.Add("权限:仅聊天");
                }
            }

            if (Win32WindowHelper.IsEscapePressed())
            {
                return (false, "按 ESC 中止确认", touchedClipboard);
            }

            // Locate green「确定」/「发送」button in lower band of popup
            var cancelBtn = popupOcr.Lines
                .Where(l => CompactText(l.Text).Equals("取消", StringComparison.Ordinal) && l.Bounds.Y >= popupOcr.ImageHeight * 0.65)
                .OrderByDescending(l => l.Bounds.Y)
                .FirstOrDefault();

            var confirmCandidates = popupOcr.Lines
                .Where(l =>
                {
                    string t = CompactText(l.Text);
                    return (t.Equals("确定", StringComparison.Ordinal) || t.Equals("发送", StringComparison.Ordinal)) &&
                           l.Bounds.Y >= popupOcr.ImageHeight * 0.65;
                })
                .ToList();

            OcrLineResult? confirmBtn = cancelBtn is not null
                ? confirmCandidates
                    .OrderBy(l => Math.Abs((l.Bounds.Y + l.Bounds.Height * 0.5) - (cancelBtn.Bounds.Y + cancelBtn.Bounds.Height * 0.5)))
                    .ThenBy(l => l.Bounds.X)
                    .FirstOrDefault()
                : confirmCandidates
                    .OrderByDescending(l => l.Bounds.Y)
                    .FirstOrDefault();

            if (confirmBtn is null)
            {
                string seenPopup = string.Join(" | ", popupOcr.Lines.Take(12).Select(l => l.Text.Trim()));
                AppServices.Logs.Warn("FRIEND", $"未在验证弹窗底部识别到「确定/发送」，OCR内容：{seenPopup}");
                return (false, "未在「通过朋友验证」弹窗底部识别到「确定」按钮", touchedClipboard);
            }

            var (okX, okY) = ImageCenterToScreen(popupRect, popupOcr, confirmBtn.Bounds);
            string okLabel = CompactText(confirmBtn.Text);

            Win32WindowHelper.LeftClickAt(okX, okY, clickTargetHwnd, $"点击「通过朋友验证 -> {okLabel}」", skipReactivate: true);
            await Task.Delay(520, ct);

            // Verify popup actually closed; if still open, retry click once
            bool stillOpen = popupHwnd != nint.Zero && Win32WindowHelper.IsWindow(popupHwnd) && Win32WindowHelper.IsWindowVisible(popupHwnd);
            if (stillOpen)
            {
                Win32WindowHelper.LeftClickAt(okX + (int)Math.Round(6 * scale), okY, clickTargetHwnd, "二次点击「通过朋友验证 -> 确定」", skipReactivate: true);
                await Task.Delay(520, ct);
                stillOpen = popupHwnd != nint.Zero && Win32WindowHelper.IsWindow(popupHwnd) && Win32WindowHelper.IsWindowVisible(popupHwnd);
            }

            if (stillOpen)
            {
                return (false, "点击「确定」后验证弹窗未关闭，已安全跳过", touchedClipboard);
            }

            actions.Add("已点击确定");
            return (true, string.Join(" · ", actions), touchedClipboard);
        }

        private static Task<(OcrRecognitionResult Ocr, Win32WindowHelper.RECT CropRect)?> CaptureCropAndOcrAsync(
            nint hwnd,
            Win32WindowHelper.RECT rawRect,
            double fracX,
            double fracY,
            double fracW,
            double fracH,
            string stageLabel,
            CancellationToken ct) =>
            OcrRpaHelper.CaptureWindowCropAndOcrAsync(hwnd, rawRect, fracX, fracY, fracW, fracH, stageLabel, ct, settleDelayMs: 40);

        private static (int ScreenX, int ScreenY) ImageToScreen(
            Win32WindowHelper.RECT cropRect, OcrRecognitionResult ocr, double imgX, double imgY) =>
            OcrRpaHelper.ImageToScreen(cropRect, ocr, imgX, imgY);

        private static (int ScreenX, int ScreenY) ImageCenterToScreen(
            Win32WindowHelper.RECT cropRect, OcrRecognitionResult ocr, PixelRect bounds) =>
            OcrRpaHelper.ImageCenterToScreen(cropRect, ocr, bounds);

        private static List<string> ParseKeywords(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return [];
            return raw.Split(KeywordSeparators, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool MatchesAnyKeyword(string haystack, List<string> keywords)
        {
            if (keywords.Count == 0) return true;
            if (string.IsNullOrWhiteSpace(haystack)) return false;
            return keywords.Any(k => haystack.Contains(k, StringComparison.OrdinalIgnoreCase));
        }

        private bool IsRecentlyAttempted(string sig)
        {
            lock (_stateLock)
            {
                if (_recentAttemptedKeys.TryGetValue(sig, out var at))
                {
                    if ((DateTimeOffset.UtcNow - at).TotalMinutes < 10) return true;
                    _recentAttemptedKeys.Remove(sig);
                }
                return false;
            }
        }

        private void MarkAttempted(string sig)
        {
            lock (_stateLock)
            {
                _recentAttemptedKeys[sig] = DateTimeOffset.UtcNow;
                if (_recentAttemptedKeys.Count > 200)
                {
                    var cutoff = DateTimeOffset.UtcNow.AddMinutes(-15);
                    foreach (var old in _recentAttemptedKeys.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                    {
                        _recentAttemptedKeys.Remove(old);
                    }
                }
            }
        }

        private static string FetchContactWriteFingerprint()
        {
            try
            {
                string accountDir = AppServices.WeChat4Sync.WatchedAccountPath;
                if (string.IsNullOrWhiteSpace(accountDir) || !Directory.Exists(accountDir))
                {
                    var acc = WeChat4Paths.ListAccountDirs(AppServices.Settings.Current.WeChatSyncAccountDir).FirstOrDefault();
                    accountDir = acc?.AccountPath ?? string.Empty;
                }
                if (string.IsNullOrWhiteSpace(accountDir) || !Directory.Exists(accountDir))
                {
                    return string.Empty;
                }

                var resp = OcrFrameRuntimeBridge.Wx4CheckDelta(new Wx4CheckDeltaReq
                {
                    AccountDir = accountDir,
                    OnlyMessageShards = false,
                    IncludeWriteFingerprints = true,
                });
                if (!resp.Ok)
                {
                    return string.Empty;
                }

                return resp.ContactWriteFingerprint ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static FmessageDbSnapshot ReadFmessageDbSnapshot(WeChat4Reader reader, CancellationToken ct)
        {
            try
            {
                reader.SessionStates.TryGetValue("fmessage", out var fmsgSession);
                var recentFmessages = reader.ReadMessages("fmessage", maxCount: 5, skipSystem: false, ct: ct);
                return FriendAutoAcceptDbTriggerState.BuildFmessageSnapshot(fmsgSession, recentFmessages);
            }
            catch
            {
                return default;
            }
        }

        private void RecordEntry(FriendAutoAcceptRecord rec)
        {
            lock (_stateLock)
            {
                _records.AddFirst(rec);
                while (_records.Count > 60) _records.RemoveLast();
            }
            AppServices.Logs.Info("FRIEND", rec.FormattedLine);
            RecordAdded?.Invoke(rec);
            StateChanged?.Invoke();
        }

        private void UpdateStatus(string status)
        {
            StatusText = status;
            StateChanged?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopWatching();
            Task? loopTask;
            lock (_stateLock)
            {
                loopTask = _loopTask;
            }
            if (loopTask is not null)
            {
                try { loopTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            }
            bool acquired = false;
            try { acquired = _execGate.Wait(TimeSpan.FromSeconds(1)); } catch { }
            if (acquired)
            {
                try { _execGate.Release(); } catch { }
            }
            try { _execGate.Dispose(); } catch { }
        }
    }
}
