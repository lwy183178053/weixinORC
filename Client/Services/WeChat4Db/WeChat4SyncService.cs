using System.Collections.Concurrent;
using System.Diagnostics;
using Client.Models;
using Microsoft.Data.Sqlite;

namespace Client.Services.WeChat4Db
{
    /// <summary>
    /// Automatic WeChat 4.x local database sync &amp; file-change watcher service:
    /// - Popup-driven explicit import for selected friends (by tag or individual) and selected groups
    /// - Real-time file-change detection on WeChat db_storage (*.db / *.db-wal) + lightweight patrol
    /// - Targeted auto-sync: ONLY synchronizes chat messages, profiles, and avatars for friends &amp; groups
    ///   that have already been imported into the workbench
    /// - Syncs customer avatars, group avatars, group member avatars, and local .dat chat images
    /// </summary>
    public sealed class WeChat4SyncService : IDisposable
    {
        private readonly SemaphoreSlim _syncGate = new(1, 1);
        private readonly object _watcherLock = new();
        private readonly object _dbSignalLock = new();
        private readonly object _logLock = new();
        private readonly LinkedList<string> _recentActivityLogs = new();

        private long _messageDbChangeGen;
        private TaskCompletionSource<long> _messageDbChangedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _anyDbChangeGen;
        private TaskCompletionSource<long> _anyDbChangedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // In-memory cache of verified DB keys (eliminates repeated JSON reads & Page-1 HMAC-SHA512 every tick)
        private string _memKeyStoragePath = string.Empty;
        private Dictionary<string, string>? _memKeysByRelPath;

        private WeChat4Reader? _activeReader;
        private string? _activeDecryptedDir;
        private WeChat4AccountDir? _activeAccount;
        private readonly Dictionary<string, long> _lastSyncedSessionTime = new(StringComparer.OrdinalIgnoreCase);

        private FileSystemWatcher? _dbWatcher;
        private CancellationTokenSource? _watcherCts;
        private CancellationTokenSource? _debounceCts;
        private DateTimeOffset _debounceBurstStartedUtc = DateTimeOffset.MinValue;
        private Task? _patrolTask;
        private string _watchedDbDir = string.Empty;
        private string _lastDbFingerprint = string.Empty;
        private DateTimeOffset _activeAccountLastModified = DateTimeOffset.MinValue;
        private DateTimeOffset _lastSelfProfileSyncUtc = DateTimeOffset.MinValue;
        private string _lastSelfProfileSyncWxid = string.Empty;
        private long _syncRevision;
        private int _resyncPendingAfterCurrent;
        private volatile bool _disposed;
        private readonly HashSet<string> _uploadedSelfAvatarWxids = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, WeChatSessionState> _liveSessionStates = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CachedWeChatGroupTarget> _groupTargetCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CachedWeChatContactTarget> _contactTargetCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, IReadOnlyList<WeChat4Reader.WeChat4OutgoingMatch>> _lastVerifiedOutgoingRows = new(StringComparer.OrdinalIgnoreCase);
        private string _targetCacheOwnerWxid = string.Empty;
        private List<WeChatAccountDto> _knownAccounts = [];

        public WeChat4Reader? ActiveReader => _activeReader;
        public WeChat4AccountDir? ActiveAccount => _activeAccount;
        public WeChatAccountDto? CurrentOnlineAccount =>
            (_activeAccount is not null
                ? _knownAccounts.FirstOrDefault(a => string.Equals(a.WechatId, _activeAccount.Wxid, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? _knownAccounts.FirstOrDefault(a => a.IsOnline)
            ?? _knownAccounts.FirstOrDefault();

        /// <summary>
        /// The wxid of the currently logged-in / active WeChat account on this PC (empty if none detected yet).
        /// </summary>
        public string ActiveOwnerWxid =>
            !string.IsNullOrWhiteSpace(_activeReader?.SelfWxid) ? _activeReader.SelfWxid :
            !string.IsNullOrWhiteSpace(_activeAccount?.Wxid) ? _activeAccount.Wxid :
            CurrentOnlineAccount?.WechatId ?? string.Empty;
        public bool HasLoadedSnapshot => _activeReader is not null;
        public bool IsFileWatcherRunning
        {
            get
            {
                lock (_watcherLock)
                {
                    return _watcherCts is not null && !_watcherCts.IsCancellationRequested;
                }
            }
        }

        public (WeChat4Reader? Reader, IReadOnlyList<WeChat4Contact> Friends, IReadOnlyList<WeChat4Group> Groups) GetActiveSnapshot()
        {
            var reader = _activeReader;
            if (reader is null)
            {
                return (null, Array.Empty<WeChat4Contact>(), Array.Empty<WeChat4Group>());
            }
            return (reader, reader.GetFriendsSnapshot(), reader.GetGroupsSnapshot());
        }
        public string WatchedDbStoragePath => _watchedDbDir;
        public long SyncRevision => Volatile.Read(ref _syncRevision);
        public int MonitoredCustomersCount { get; private set; }
        public int MonitoredGroupsCount { get; private set; }
        public DateTimeOffset? LastSyncAt { get; private set; }
        public DateTimeOffset? LastFileChangeAt { get; private set; }
        public WeChat4SyncReport? LastReport { get; private set; }
        public bool LastSyncNeedsAdmin { get; private set; }
        public string WatchStatusText { get; private set; } = "微信自动监听：未启动";

        public event Action<WeChat4SyncReport>? SyncCompleted;
        public event Action<string>? AutoSyncStatusChanged;
        public event Action<string>? ActivityLogged;
        public event Action? AccountsUpdated;
        public event Action? SessionStatesUpdated;
        public event Action<WeChat4GroupNewMessagesEvent>? GroupNewMessagesSynced;

        /// <summary>
        /// Gets the latest real-time WeChat SessionTable state (unread_count, pinned, hidden, draft) for a customer or group.
        /// Automatically clears to 0 within ~1.2s when the user reads the conversation in WeChat.
        /// </summary>
        public WeChatSessionState? GetSessionState(string? ownerWxid, string? sessionKey)
        {
            if (string.IsNullOrWhiteSpace(sessionKey)) return null;
            string key = sessionKey.Trim();
            string owner = !string.IsNullOrWhiteSpace(ownerWxid) ? ownerWxid.Trim() : ActiveOwnerWxid;
            if (!string.IsNullOrWhiteSpace(owner) && _liveSessionStates.TryGetValue($"{owner}|{key}", out var scoped))
            {
                return scoped;
            }
            return _liveSessionStates.TryGetValue(key, out var fallback) ? fallback : null;
        }

        public string GetSessionDraft(string? ownerWxid, string? sessionKey) =>
            GetSessionState(ownerWxid, sessionKey)?.Draft ?? string.Empty;

        public bool IsSessionInTopVisibleList(string? sessionKey, string? expectedTitle, bool isGroup, int topN = 7) =>
            _activeReader?.IsSessionInTopVisibleList(sessionKey, expectedTitle, isGroup, topN) ?? false;

        public bool TryGetCachedGroupTarget(string? username, out CachedWeChatGroupTarget? target)
        {
            target = null;
            if (string.IsNullOrWhiteSpace(username)) return false;
            return _groupTargetCache.TryGetValue(username.Trim(), out target);
        }

        public bool TryGetCachedContactTarget(string? username, out CachedWeChatContactTarget? target)
        {
            target = null;
            if (string.IsNullOrWhiteSpace(username)) return false;
            return _contactTargetCache.TryGetValue(username.Trim(), out target);
        }

        private void PublishDirectoryTargetCache(WeChat4Reader reader)
        {
            string owner = reader.SelfWxid ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(owner) &&
                !string.IsNullOrWhiteSpace(_targetCacheOwnerWxid) &&
                !string.Equals(owner, _targetCacheOwnerWxid, StringComparison.OrdinalIgnoreCase))
            {
                _groupTargetCache.Clear();
                _contactTargetCache.Clear();
            }
            if (!string.IsNullOrWhiteSpace(owner))
            {
                _targetCacheOwnerWxid = owner;
            }

            static bool IsRawWeChatId(string? s)
            {
                if (string.IsNullOrWhiteSpace(s)) return true;
                string t = s.Trim();
                return t.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase) ||
                       t.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) ||
                       t.EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase) ||
                       t.EndsWith("@stranger", StringComparison.OrdinalIgnoreCase);
            }

            foreach (var g in reader.Groups)
            {
                if (string.IsNullOrWhiteSpace(g.Username)) continue;
                var memberMentionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in g.Members)
                {
                    if (string.IsNullOrWhiteSpace(m.Username)) continue;

                    string mentionName = m.PublicMentionName;
                    if (!string.IsNullOrWhiteSpace(mentionName) && !IsRawWeChatId(mentionName))
                    {
                        memberMentionMap[m.Username] = mentionName;
                    }

                    // Also seed contact cache from group members so newly-added friends from a group resolve immediately
                    string mName = !IsRawWeChatId(m.DisplayName) ? m.DisplayName.Trim() : string.Empty;
                    string mNick = !IsRawWeChatId(m.NickName) ? m.NickName.Trim() : string.Empty;
                    string mAlias = !IsRawWeChatId(m.Alias) ? m.Alias.Trim() : string.Empty;
                    if (!string.IsNullOrWhiteSpace(mName) || !string.IsNullOrWhiteSpace(mNick) || !string.IsNullOrWhiteSpace(mAlias))
                    {
                        _contactTargetCache.AddOrUpdate(
                            m.Username,
                            _ => new CachedWeChatContactTarget(m.Username, mName, mAlias, mNick),
                            (_, prev) => new CachedWeChatContactTarget(
                                m.Username,
                                !string.IsNullOrWhiteSpace(prev.DisplayName) ? prev.DisplayName : mName,
                                !string.IsNullOrWhiteSpace(prev.Alias) ? prev.Alias : mAlias,
                                !string.IsNullOrWhiteSpace(prev.NickName) ? prev.NickName : mNick));
                    }
                }
                string gName = !string.IsNullOrWhiteSpace(g.GroupName) && !IsRawWeChatId(g.GroupName)
                    ? g.GroupName.Trim()
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(gName))
                {
                    _groupTargetCache[g.Username] = new CachedWeChatGroupTarget(g.Username, gName, memberMentionMap);
                }
                else if (_groupTargetCache.TryGetValue(g.Username, out var existing) && memberMentionMap.Count > 0)
                {
                    _groupTargetCache[g.Username] = existing with { MemberMentionNames = memberMentionMap };
                }
            }

            // Cache ALL contacts (friends + group members + newly added contacts), never storing raw wxid_ as name/alias
            foreach (var f in reader.AllContacts)
            {
                if (string.IsNullOrWhiteSpace(f.Username) || f.IsGroup) continue;
                string name = !IsRawWeChatId(f.DisplayName) ? f.DisplayName.Trim() : string.Empty;
                string nick = !IsRawWeChatId(f.NickName) ? f.NickName.Trim() : string.Empty;
                string alias = !IsRawWeChatId(f.Alias) ? f.Alias.Trim() : string.Empty;
                if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(nick) || !string.IsNullOrWhiteSpace(alias))
                {
                    _contactTargetCache.AddOrUpdate(
                        f.Username,
                        _ => new CachedWeChatContactTarget(f.Username, name, alias, nick),
                        (_, prev) => new CachedWeChatContactTarget(
                            f.Username,
                            !string.IsNullOrWhiteSpace(name) ? name : prev.DisplayName,
                            !string.IsNullOrWhiteSpace(alias) ? alias : prev.Alias,
                            !string.IsNullOrWhiteSpace(nick) ? nick : prev.NickName));
                }
            }
        }

        private void PublishLiveSessionStates(WeChat4Reader reader)
        {
            string owner = reader.SelfWxid ?? string.Empty;
            var currentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in reader.SessionStates)
            {
                if (!string.IsNullOrWhiteSpace(owner))
                {
                    string scopedKey = $"{owner}|{kv.Key}";
                    _liveSessionStates[scopedKey] = kv.Value;
                    currentKeys.Add(scopedKey);
                }
                _liveSessionStates[kv.Key] = kv.Value;
                currentKeys.Add(kv.Key);
            }

            // Clear stale unread badges for sessions belonging to this owner that disappeared from SessionTable
            if (!string.IsNullOrWhiteSpace(owner))
            {
                string prefix = owner + "|";
                foreach (var existingKey in _liveSessionStates.Keys)
                {
                    if (existingKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !currentKeys.Contains(existingKey))
                    {
                        _liveSessionStates.TryRemove(existingKey, out _);
                    }
                }
            }
            SessionStatesUpdated?.Invoke();
        }

        /// <summary>
        /// Reads a lightweight fingerprint of WeChat 4.x friend verification tickets (ticket_info &amp; stranger_ticket_info)
        /// from decrypted contact.db so background friend auto-accept ONLY wakes WeChat when a genuine new friend
        /// request arrives — never on ordinary chat messages or contact/group metadata syncs.
        /// Returns null if WeChat DB keys are not available.
        /// </summary>
        public async Task<string?> TryGetFriendTicketFingerprintAsync(
            bool refreshIfChanged = true,
            CancellationToken ct = default)
        {
            if (_disposed) return null;
            bool acquired = false;
            try
            {
                acquired = await _syncGate.WaitAsync(TimeSpan.FromSeconds(6), ct);
                if (!acquired) return null;

                if (!refreshIfChanged && !string.IsNullOrWhiteSpace(_activeDecryptedDir))
                {
                    string existingContactDb = Path.Combine(_activeDecryptedDir, "contact", "contact.db");
                    if (File.Exists(existingContactDb))
                    {
                        string? fastFp = await Task.Run(() => ReadFriendTicketFingerprintFromContactDb(existingContactDb), ct);
                        if (!string.IsNullOrEmpty(fastFp)) return fastFp;
                    }
                }

                var account = ResolveTargetAccount(AppServices.Settings.Current.WeChatSyncAccountDir);
                if (account is null) return null;

                if (refreshIfChanged || string.IsNullOrWhiteSpace(_activeDecryptedDir))
                {
                    var loaded = await LoadSnapshotUnlockedAsync(account, null, null, ct);
                    if (!loaded.Success) return null;
                }

                string? decDir = _activeDecryptedDir;
                if (string.IsNullOrWhiteSpace(decDir)) return null;

                string contactDb = Path.Combine(decDir, "contact", "contact.db");
                if (!File.Exists(contactDb)) return null;

                return await Task.Run(() => ReadFriendTicketFingerprintFromContactDb(contactDb), ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (acquired) _syncGate.Release();
            }
        }

        private static string? ReadFriendTicketFingerprintFromContactDb(string contactDbPath)
        {
            try
            {
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = contactDbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                };
                using var conn = new SqliteConnection(csb.ToString());
                conn.Open();

                var parts = new List<string>(5);
                foreach (string table in new[] { "ticket_info", "stranger_ticket_info" })
                {
                    using var chk = conn.CreateCommand();
                    chk.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$t LIMIT 1";
                    chk.Parameters.AddWithValue("$t", table);
                    if (chk.ExecuteScalar() is null) continue;

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT COUNT(*), COALESCE(MAX(rowid), 0), COALESCE(SUM(LENGTH(ticket)), 0) FROM \"{table}\"";
                    using var r = cmd.ExecuteReader();
                    long cnt = 0, maxRow = 0, totalLen = 0;
                    if (r.Read())
                    {
                        cnt = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                        maxRow = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                        totalLen = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                    }

                    // Hash latest 8 rows so re-sent requests updating recent tickets are caught too
                    long tailHash = 17;
                    using var cmdTail = conn.CreateCommand();
                    cmdTail.CommandText = $"SELECT id, ticket FROM \"{table}\" ORDER BY rowid DESC LIMIT 8";
                    using var rt = cmdTail.ExecuteReader();
                    while (rt.Read())
                    {
                        long idVal = rt.IsDBNull(0) ? 0 : rt.GetInt64(0);
                        string tk = rt.IsDBNull(1) ? string.Empty : rt.GetString(1);
                        unchecked
                        {
                            tailHash = tailHash * 31 + idVal;
                            tailHash = tailHash * 31 + StringComparer.Ordinal.GetHashCode(tk);
                        }
                    }

                    parts.Add($"{table}:{cnt}:{maxRow}:{totalLen}:{tailHash}");
                }

                // Also track stranger & encrypt_name2id tables (WeChat 4.x inserts stranger records on incoming requests)
                foreach (string table in new[] { "stranger", "encrypt_name2id" })
                {
                    using var chk = conn.CreateCommand();
                    chk.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$t LIMIT 1";
                    chk.Parameters.AddWithValue("$t", table);
                    if (chk.ExecuteScalar() is null) continue;

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT COUNT(*), COALESCE(MAX(rowid), 0) FROM \"{table}\"";
                    using var r = cmd.ExecuteReader();
                    long cnt = 0, maxRow = 0;
                    if (r.Read())
                    {
                        cnt = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                        maxRow = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                    }

                    long tailHash = 19;
                    try
                    {
                        using var cmdTail = conn.CreateCommand();
                        cmdTail.CommandText = $"SELECT rowid, username FROM \"{table}\" ORDER BY rowid DESC LIMIT 8";
                        using var rt = cmdTail.ExecuteReader();
                        while (rt.Read())
                        {
                            long rid = rt.IsDBNull(0) ? 0 : rt.GetInt64(0);
                            string uname = rt.IsDBNull(1) ? string.Empty : rt.GetString(1);
                            unchecked
                            {
                                tailHash = tailHash * 31 + rid;
                                tailHash = tailHash * 31 + StringComparer.Ordinal.GetHashCode(uname);
                            }
                        }
                    }
                    catch { }

                    parts.Add($"{table}:{cnt}:{maxRow}:{tailHash}");
                }

                return parts.Count > 0 ? string.Join("|", parts) : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Post-send WAL verification: polls WeChat's local message shards for up to ~3 seconds to confirm
        /// that an outgoing text reply actually persisted into the target session's Msg_&lt;md5&gt; table.
        /// </summary>
        public long CurrentMessageDbChangeGen => Interlocked.Read(ref _messageDbChangeGen);
        public long CurrentAnyDbChangeGen => Interlocked.Read(ref _anyDbChangeGen);

        private void SignalMessageDbChanged()
        {
            long nextGen = Interlocked.Increment(ref _messageDbChangeGen);
            TaskCompletionSource<long> prev;
            lock (_dbSignalLock)
            {
                prev = _messageDbChangedTcs;
                _messageDbChangedTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            prev.TrySetResult(nextGen);
        }

        private void SignalAnyDbChanged()
        {
            long nextGen = Interlocked.Increment(ref _anyDbChangeGen);
            TaskCompletionSource<long> prev;
            lock (_dbSignalLock)
            {
                prev = _anyDbChangedTcs;
                _anyDbChangedTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            prev.TrySetResult(nextGen);
        }

        /// <summary>
        /// Event-driven wait for any relevant WeChat DB file write (message/session/contact .db or -wal),
        /// used by the IM connector uplink watcher instead of a blind 3-second polling timer.
        /// </summary>
        public async Task<bool> WaitForAnyDbChangeAsync(long seenGen, int maxWaitMs, CancellationToken ct)
        {
            Task<long> waitTask;
            lock (_dbSignalLock)
            {
                if (Interlocked.Read(ref _anyDbChangeGen) > seenGen)
                {
                    return true;
                }
                waitTask = _anyDbChangedTcs.Task;
            }

            if (maxWaitMs <= 0) return false;
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(maxWaitMs, delayCts.Token);
            var winner = await Task.WhenAny(waitTask, delayTask);
            if (winner == waitTask)
            {
                delayCts.Cancel();
                return true;
            }
            ct.ThrowIfCancellationRequested();
            return Interlocked.Read(ref _anyDbChangeGen) > seenGen;
        }

        private async Task<bool> WaitForMessageDbChangeAsync(long seenGen, int maxWaitMs, CancellationToken ct)
        {
            Task<long> waitTask;
            lock (_dbSignalLock)
            {
                if (Interlocked.Read(ref _messageDbChangeGen) > seenGen)
                {
                    return true;
                }
                waitTask = _messageDbChangedTcs.Task;
            }

            if (maxWaitMs <= 0) return false;
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(maxWaitMs, delayCts.Token);
            var winner = await Task.WhenAny(waitTask, delayTask);
            if (winner == waitTask)
            {
                delayCts.Cancel();
                return true;
            }
            ct.ThrowIfCancellationRequested();
            return Interlocked.Read(ref _messageDbChangeGen) > seenGen;
        }

        /// <summary>
        /// Ensures the unified FileSystemWatcher is active and captures the target session's pre-send DB watermark
        /// (<c>ShardIndex</c>, <c>sort_seq</c>, <c>local_id</c>) + current DB file-change generation right before sending.
        /// </summary>
        public async Task<(WeChat4Reader.WeChat4DeliveryWatermark Watermark, long DbChangeGen)> CaptureDeliveryWatermarkAsync(
            string sessionKey,
            CancellationToken ct = default)
        {
            EnsureFileWatcherForSignals();
            long gen = CurrentMessageDbChangeGen;
            if (string.IsNullOrWhiteSpace(sessionKey))
            {
                return (new WeChat4Reader.WeChat4DeliveryWatermark(false, -1, 0, 0), gen);
            }

            bool acquired = false;
            try
            {
                acquired = await _syncGate.WaitAsync(TimeSpan.FromSeconds(3), ct);
                if (!acquired)
                {
                    return (new WeChat4Reader.WeChat4DeliveryWatermark(false, -1, 0, 0), CurrentMessageDbChangeGen);
                }

                var account = ResolveTargetAccount(AppServices.Settings.Current.WeChatSyncAccountDir);
                if (account is null)
                {
                    return (new WeChat4Reader.WeChat4DeliveryWatermark(false, -1, 0, 0), CurrentMessageDbChangeGen);
                }

                var loaded = await LoadSnapshotUnlockedAsync(account, null, null, ct);
                if (!loaded.Success || _activeReader is null)
                {
                    return (new WeChat4Reader.WeChat4DeliveryWatermark(false, -1, 0, 0), CurrentMessageDbChangeGen);
                }

                var wm = _activeReader.GetSessionDeliveryWatermark(sessionKey);
                return (wm, CurrentMessageDbChangeGen);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return (new WeChat4Reader.WeChat4DeliveryWatermark(false, -1, 0, 0), CurrentMessageDbChangeGen);
            }
            finally
            {
                if (acquired) _syncGate.Release();
            }
        }

        /// <summary>
        /// Unified event-driven post-send DB/WAL confirmation for WeChat 4.x text, image (3), native voice (34), video (43), and file (49).
        /// Shares the exact same <see cref="FileSystemWatcher"/> pipeline as chat sync: wakes immediately when WeChat writes
        /// <c>message_*.db-wal</c> (typically 80~220ms instead of blind 650ms+ sleeps), verifies strictly against
        /// <paramref name="watermark"/>, invokes optional <paramref name="tryResendIfStuckAsync"/> once if unsent text remains
        /// in the input box after ~700ms, and enforces a hard timeout so unpersisted sends never report fake success.
        /// </summary>
        public async Task<(bool Confirmed, bool DbReadable, string Detail)> VerifyOutgoingMessageDeliveredAsync(
            string sessionKey,
            string? expectedReplyText,
            int expectedMediaBaseType,
            DateTimeOffset sentWindowStartUtc,
            WeChat4Reader.WeChat4DeliveryWatermark? watermark = null,
            long initialDbChangeGen = 0,
            Func<Task<bool>>? tryResendIfStuckAsync = null,
            int maxWaitMs = 5000,
            CancellationToken ct = default)
        {
            bool hasText = !string.IsNullOrWhiteSpace(expectedReplyText);
            if (string.IsNullOrWhiteSpace(sessionKey) || (!hasText && expectedMediaBaseType == 0))
            {
                return (false, false, "缺少会话标识或核验依据，无法进行本地聊天记录确权");
            }

            _lastVerifiedOutgoingRows.TryRemove(sessionKey, out _);
            EnsureFileWatcherForSignals();
            long minUnix = Math.Max(0, sentWindowStartUtc.ToUnixTimeSeconds() - (watermark is { DbReady: true, ShardIndex: >= 0 } ? 3 : 5));
            var sw = Stopwatch.StartNew();
            long seenGen = initialDbChangeGen > 0 ? initialDbChangeGen : CurrentMessageDbChangeGen;
            bool triedResend = false;
            bool everReadable = watermark is { DbReady: true };
            int deadlineMs = Math.Max(2000, maxWaitMs);
            int checkIndex = 0;

            while (sw.ElapsedMilliseconds < deadlineMs)
            {
                int remaining = deadlineMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 40) break;

                // Wait for FileSystemWatcher immediate DB-change edge (zero debounce!) with a lightweight fallback cap
                int waitCap = Math.Min(remaining, checkIndex < 2 ? 600 : 900);
                bool wokeByFsw;
                try
                {
                    wokeByFsw = await WaitForMessageDbChangeAsync(seenGen, waitCap, ct);
                }
                catch (OperationCanceledException)
                {
                    return (false, everReadable, "本地聊天记录确权已取消");
                }

                if (wokeByFsw)
                {
                    // Tiny 65ms settle so SQLite finishes flushing the committed WAL frame before we copy/decrypt it
                    try { await Task.Delay(65, ct); }
                    catch (OperationCanceledException) { return (false, everReadable, "本地聊天记录确权已取消"); }
                }

                seenGen = CurrentMessageDbChangeGen;
                checkIndex++;

                bool acquired = false;
                try
                {
                    acquired = await _syncGate.WaitAsync(TimeSpan.FromSeconds(3), ct);
                    if (acquired)
                    {
                        var account = ResolveTargetAccount(AppServices.Settings.Current.WeChatSyncAccountDir);
                        if (account is not null)
                        {
                            // Single-shard fast-path: when watermark already pinpoints the exact message_N.db shard,
                            // WAL-patch ONLY that 1 shard (~1-3ms) without touching session.db/contact.db/head_image.db!
                            bool refreshed = false;
                            if (watermark is { DbReady: true, ShardIndex: >= 0 } wm &&
                                _activeReader is not null &&
                                _activeReader.GetMessageShardRelPath(wm.ShardIndex) is { Length: > 0 } targetShardRel)
                            {
                                refreshed = await Task.Run(
                                    () => TryRefreshSingleMessageShardUnlocked(account, wm.ShardIndex, targetShardRel, ct),
                                    ct);
                            }

                            if (!refreshed)
                            {
                                var loaded = await LoadSnapshotUnlockedAsync(account, null, null, ct);
                                refreshed = loaded.Success;
                            }

                            if (refreshed && _activeReader is not null)
                            {
                                everReadable = true;
                                var matches = _activeReader.TryFindRecentOutgoingMessageMatches(
                                    sessionKey, expectedReplyText, minUnix, expectedMediaBaseType, watermark);
                                if (matches.Count > 0)
                                {
                                    _lastVerifiedOutgoingRows[sessionKey] = matches;
                                    string triggerSrc = wokeByFsw ? "文件监听即时唤醒" : "兜底复检";
                                    return (true, true, $"已通过微信本地聊天记录 DB 确权（{triggerSrc}，第 {checkIndex} 次，耗时 {sw.ElapsedMilliseconds} ms）");
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return (false, everReadable, "本地聊天记录确权已取消");
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("AUTO", $"发送落库确权第 {checkIndex} 次检查异常：{ex.Message}");
                }
                finally
                {
                    if (acquired) _syncGate.Release();
                }

                // DB-driven recovery: only after >=2 DB reads and ~1.15s confirm the message never landed in local WAL,
                // let the executor re-focus, Ctrl+A overwrite-paste, and Send ONCE (100% DB-triggered, zero OCR guesswork!).
                if (!triedResend && tryResendIfStuckAsync is not null && checkIndex >= 2 && sw.ElapsedMilliseconds >= 1150)
                {
                    triedResend = true;
                    try
                    {
                        bool resent = await tryResendIfStuckAsync();
                        if (resent)
                        {
                            seenGen = CurrentMessageDbChangeGen;
                            // Guarantee at least 3.2s remaining after the recovery Send click for WAL flush
                            deadlineMs = Math.Max(deadlineMs, (int)sw.ElapsedMilliseconds + 3200);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return (false, everReadable, "本地聊天记录确权已取消");
                    }
                    catch (Exception ex)
                    {
                        AppServices.Logs.Warn("AUTO", $"补点发送检测异常：{ex.Message}");
                    }
                }
            }

            return everReadable
                ? (false, true, $"{sw.ElapsedMilliseconds} ms 内未在微信本地聊天记录 DB 中检测到本次发出的新消息（已判定发送失败，拒绝虚报成功）")
                : (false, false, "当前无法读取微信本地聊天记录数据库，未能完成发送落库确权");
        }

        public IReadOnlyList<WeChat4Reader.WeChat4OutgoingMatch> ConsumeLastVerifiedOutgoingRows(string? sessionKey)
        {
            if (string.IsNullOrWhiteSpace(sessionKey)) return [];
            return _lastVerifiedOutgoingRows.TryRemove(sessionKey, out var rows) ? rows : [];
        }

        public string ResolveAccountDisplayName(string? ownerWxid)
        {
            if (string.IsNullOrWhiteSpace(ownerWxid)) return string.Empty;
            var acc = _knownAccounts.FirstOrDefault(a => string.Equals(a.WechatId, ownerWxid, StringComparison.OrdinalIgnoreCase));
            if (acc is not null)
            {
                return !string.IsNullOrWhiteSpace(acc.Nickname) && !acc.Nickname.Equals(acc.DisplayAccountId, StringComparison.OrdinalIgnoreCase)
                    ? $"{acc.Nickname} ({acc.DisplayAccountId})"
                    : acc.DisplayName;
            }
            if (_activeReader is not null && string.Equals(_activeReader.SelfWxid, ownerWxid, StringComparison.OrdinalIgnoreCase))
            {
                return _activeReader.SelfContact?.DisplayName ?? ownerWxid;
            }
            return ownerWxid;
        }

        public void ResetAccountCachesForLogout()
        {
            StopAutoSyncTimer();
            _knownAccounts = [];
            _uploadedSelfAvatarWxids.Clear();
            _liveSessionStates.Clear();
            _lastSyncedSessionTime.Clear();
            _lastSelfProfileSyncUtc = DateTimeOffset.MinValue;
            _lastSelfProfileSyncWxid = string.Empty;
            _debounceBurstStartedUtc = DateTimeOffset.MinValue;
            _memKeyStoragePath = string.Empty;
            _memKeysByRelPath = null;
            AccountsUpdated?.Invoke();
        }

        public IReadOnlyList<string> GetRecentActivityLogs()
        {
            lock (_logLock)
            {
                return _recentActivityLogs.ToList();
            }
        }

        private void RecordActivity(string message)
        {
            string stamped = $"[{DateTime.Now:HH:mm:ss}] {message}";
            lock (_logLock)
            {
                _recentActivityLogs.AddFirst(stamped);
                while (_recentActivityLogs.Count > 80) _recentActivityLogs.RemoveLast();
            }
            AppServices.Logs.Info("WX4", message);
            ActivityLogged?.Invoke(stamped);
        }

        private void UpdateWatchStatus(string status)
        {
            WatchStatusText = status;
            AutoSyncStatusChanged?.Invoke(status);
        }

        public sealed class LoadSnapshotResult
        {
            public bool Success { get; init; }
            public bool NeedsAdminPrivilege { get; init; }
            public string ErrorMessage { get; init; } = string.Empty;
            public WeChat4AccountDir? Account { get; init; }
            public int FriendsCount { get; init; }
            public int GroupsCount { get; init; }
            public int GroupsWithMessagesCount { get; init; }
            public int TagsCount { get; init; }
            public int DecryptedDbCount { get; init; }
        }

        public async Task<LoadSnapshotResult> EnsureSnapshotReadyAsync(
            bool forceReload = false,
            Action<WeChat4SyncProgress>? onProgress = null,
            CancellationToken ct = default)
        {
            await _syncGate.WaitAsync(ct);
            try
            {
                if (!forceReload && _activeReader is not null && _activeAccount is not null)
                {
                    return new LoadSnapshotResult
                    {
                        Success = true,
                        Account = _activeAccount,
                        FriendsCount = _activeReader.Friends.Count,
                        GroupsCount = _activeReader.Groups.Count,
                        GroupsWithMessagesCount = _activeReader.Groups.Count(g => g.HasMessages),
                        TagsCount = _activeReader.LabelNames.Count
                    };
                }

                var account = ResolveTargetAccount(AppServices.Settings.Current.WeChatSyncAccountDir);
                if (account is null)
                {
                    return new LoadSnapshotResult
                    {
                        Success = false,
                        ErrorMessage = "未检测到本机微信数据目录，请确认电脑版微信已登录并正常运行。"
                    };
                }

                return await LoadSnapshotUnlockedAsync(account, null, onProgress, ct);
            }
            finally
            {
                _syncGate.Release();
                if (Interlocked.Exchange(ref _resyncPendingAfterCurrent, 0) == 1 && IsFileWatcherRunning)
                {
                    ScheduleDebouncedTargetedSync("补同步期间到达的新消息");
                }
            }
        }

        public async Task<LoadSnapshotResult> LoadWeChatSnapshotAsync(
            WeChat4AccountDir account,
            string? manualPassphraseHex = null,
            Action<WeChat4SyncProgress>? onProgress = null,
            CancellationToken ct = default)
        {
            await _syncGate.WaitAsync(ct);
            try
            {
                return await LoadSnapshotUnlockedAsync(account, manualPassphraseHex, onProgress, ct);
            }
            finally
            {
                _syncGate.Release();
                if (Interlocked.Exchange(ref _resyncPendingAfterCurrent, 0) == 1 && IsFileWatcherRunning)
                {
                    ScheduleDebouncedTargetedSync("补同步期间到达的新消息");
                }
            }
        }

        private Dictionary<string, string>? TryGetMemoryCachedKeys(string dbStoragePath, string? manualPassphraseHex)
        {
            if (!string.IsNullOrWhiteSpace(manualPassphraseHex)) return null;
            if (_memKeysByRelPath is null || _memKeysByRelPath.Count == 0) return null;
            if (!string.Equals(_memKeyStoragePath, dbStoragePath, StringComparison.OrdinalIgnoreCase)) return null;

            try
            {
                foreach (string file in Directory.EnumerateFiles(dbStoragePath, "*.db", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(dbStoragePath, file);
                    if (!WeChat4Decryptor.IsCoreSyncDatabase(rel)) continue;
                    if (!_memKeysByRelPath.ContainsKey(rel))
                    {
                        // A brand-new core DB shard appeared (e.g. message_1.db) -> re-extract keys
                        return null;
                    }
                }
                return _memKeysByRelPath;
            }
            catch
            {
                return null;
            }
        }

        internal static int CountMessageShardsOnDisk(string dbStoragePath)
        {
            if (string.IsNullOrWhiteSpace(dbStoragePath) || !Directory.Exists(dbStoragePath)) return 0;
            int count = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dbStoragePath, "*.db", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(dbStoragePath, file);
                    if (WeChat4Decryptor.IsMessageDatabase(rel))
                    {
                        count++;
                    }
                }
            }
            catch
            {
                return -1;
            }
            return count;
        }

        internal static bool CanUseSingleShardFastPath(
            WeChat4Reader? activeReader,
            string dbStoragePath,
            string cacheDir,
            int watermarkShardIndex,
            string targetShardRel,
            Dictionary<string, string>? keys)
        {
            if (activeReader is null || keys is null || string.IsNullOrWhiteSpace(targetShardRel)) return false;
            if (!keys.ContainsKey(targetShardRel)) return false;
            if (watermarkShardIndex < 0 || watermarkShardIndex >= activeReader.MessageShardCount) return false;

            int diskShardCount = CountMessageShardsOnDisk(dbStoragePath);
            if (diskShardCount <= 0 || diskShardCount != activeReader.MessageShardCount) return false;
            if (watermarkShardIndex != activeReader.MessageShardCount - 1) return false;

            // Also verify no other message shard changed on disk (guards against out-of-order shard names like message_10.db).
            if (activeReader.MessageShardCount > 1)
            {
                var msgKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in keys)
                {
                    if (WeChat4Decryptor.IsMessageDatabase(kv.Key))
                    {
                        msgKeys[kv.Key] = kv.Value;
                    }
                }
                var changedMsgShards = WeChat4Decryptor.GetChangedDatabases(dbStoragePath, msgKeys, cacheDir);
                foreach (string changed in changedMsgShards)
                {
                    if (!string.Equals(changed, targetShardRel, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private bool TryRefreshSingleMessageShardUnlocked(
            WeChat4AccountDir account,
            int watermarkShardIndex,
            string targetShardRel,
            CancellationToken ct)
        {
            if (_activeReader is null) return false;
            string cacheDir = WeChat4Decryptor.GetPersistentCacheDir(account.AccountPath);
            if (!string.Equals(_activeDecryptedDir, cacheDir, StringComparison.OrdinalIgnoreCase)) return false;

            var keys = TryGetMemoryCachedKeys(account.DbStoragePath, manualPassphraseHex: null);
            if (!CanUseSingleShardFastPath(_activeReader, account.DbStoragePath, cacheDir, watermarkShardIndex, targetShardRel, keys))
            {
                return false;
            }

            var onlySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetShardRel };
            var singleKeyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [targetShardRel] = keys![targetShardRel]
            };
            if (!WeChat4Decryptor.HasAnyDatabaseChanged(account.DbStoragePath, singleKeyMap, cacheDir))
            {
                return true;
            }

            _activeReader.CloseShardsForUpdate(onlySet);
            try
            {
                var dec = WeChat4Decryptor.DecryptIncremental(
                    account.DbStoragePath,
                    keys!,
                    cacheDir,
                    progress: null,
                    retries: 2,
                    ct: ct,
                    onlyRelPaths: onlySet);
                if (dec.Failed.Count > 0)
                {
                    _memKeysByRelPath = null;
                }
                return dec.TotalAvailable > 0;
            }
            finally
            {
                _activeReader.ReopenShardsAfterUpdate(onlySet);
            }
        }

        private Task<LoadSnapshotResult> LoadSnapshotUnlockedAsync(
            WeChat4AccountDir account,
            string? manualPassphraseHex,
            Action<WeChat4SyncProgress>? onProgress,
            CancellationToken ct)
        {
            return Task.Run(() =>
            {
                try
                {
                    var keys = TryGetMemoryCachedKeys(account.DbStoragePath, manualPassphraseHex);
                    if (keys is null)
                    {
                        onProgress?.Invoke(new WeChat4SyncProgress
                        {
                            Stage = "key",
                            Message = $"正在连接微信账号 {account.Wxid}...",
                            Percent = 12
                        });

                        var extractor = new WeChat4KeyExtractor(
                            account.DbStoragePath,
                            msg => onProgress?.Invoke(new WeChat4SyncProgress { Stage = "key", Message = msg, Percent = 25 }));

                        keys = extractor.Extract(manualPassphraseHex, useCache: true, ct: ct);
                        if (keys.Count == 0)
                        {
                            LastSyncNeedsAdmin = extractor.EncounteredAccessDenied;
                            string reason = extractor.EncounteredAccessDenied
                                ? "读取运行中的微信进程权限不足，请点击「以管理员身份重启」后再试。"
                                : "未能自动连接运行中的电脑微信。请确认电脑版微信已登录，必要时请以管理员身份运行本程序。";
                            return new LoadSnapshotResult
                            {
                                Success = false,
                                NeedsAdminPrivilege = extractor.EncounteredAccessDenied,
                                ErrorMessage = reason
                            };
                        }

                        _memKeyStoragePath = account.DbStoragePath;
                        _memKeysByRelPath = keys;
                    }

                    LastSyncNeedsAdmin = false;
                    string cacheDir = WeChat4Decryptor.GetPersistentCacheDir(account.AccountPath);

                    // Fast path 1: zero DB files changed -> 0ms reuse!
                    var changedRelPaths = WeChat4Decryptor.GetChangedDatabases(account.DbStoragePath, keys, cacheDir);
                    if (_activeReader is not null &&
                        string.Equals(_activeDecryptedDir, cacheDir, StringComparison.OrdinalIgnoreCase) &&
                        changedRelPaths.Count == 0)
                    {
                        onProgress?.Invoke(new WeChat4SyncProgress
                        {
                            Stage = "ready",
                            Message = $"本地数据无变化，秒速复用缓存（{_activeReader.Friends.Count} 位好友 · {_activeReader.Groups.Count} 个群聊）。",
                            Percent = 100
                        });
                        return new LoadSnapshotResult
                        {
                            Success = true,
                            Account = account,
                            FriendsCount = _activeReader.Friends.Count,
                            GroupsCount = _activeReader.Groups.Count,
                            GroupsWithMessagesCount = _activeReader.Groups.Count(g => g.HasMessages),
                            TagsCount = _activeReader.LabelNames.Count,
                            DecryptedDbCount = keys.Count
                        };
                    }

                    // Fast path 2 (Selective Shard Hot-Reload + WAL-Only Patch):
                    // When contact.db did NOT change (99%+ of live messages!), keep existing WeChat4Reader,
                    // contacts, groups, members, and media file index alive — patch & reopen ONLY the 1-2 changed shards!
                    if (_activeReader is not null &&
                        string.Equals(_activeDecryptedDir, cacheDir, StringComparison.OrdinalIgnoreCase) &&
                        WeChat4Reader.CanHotReloadRelPaths(changedRelPaths))
                    {
                        var changedSet = new HashSet<string>(changedRelPaths, StringComparer.OrdinalIgnoreCase);
                        _activeReader.CloseShardsForUpdate(changedSet);
                        WeChat4Decryptor.DecryptBatchResult hotDec;
                        try
                        {
                            hotDec = WeChat4Decryptor.DecryptIncremental(
                                account.DbStoragePath,
                                keys,
                                cacheDir,
                                msg => onProgress?.Invoke(new WeChat4SyncProgress { Stage = "decrypt", Message = msg, Percent = 68 }),
                                retries: 3,
                                ct: ct,
                                onlyRelPaths: changedSet);
                            if (hotDec.Failed.Count > 0)
                            {
                                _memKeysByRelPath = null;
                            }
                        }
                        finally
                        {
                            _activeReader.ReopenShardsAfterUpdate(changedSet);
                        }

                        if (changedSet.Any(r => Path.GetFileName(r).Equals("session.db", StringComparison.OrdinalIgnoreCase)))
                        {
                            PublishLiveSessionStates(_activeReader);
                        }
                        Interlocked.Increment(ref _syncRevision);

                        return new LoadSnapshotResult
                        {
                            Success = true,
                            Account = account,
                            FriendsCount = _activeReader.Friends.Count,
                            GroupsCount = _activeReader.Groups.Count,
                            GroupsWithMessagesCount = _activeReader.Groups.Count(g => g.HasMessages),
                            TagsCount = _activeReader.LabelNames.Count,
                            DecryptedDbCount = keys.Count
                        };
                    }

                    // Full rebuild path (initial load or contact.db changed)
                    if (_activeReader is not null &&
                        string.Equals(_activeDecryptedDir, cacheDir, StringComparison.OrdinalIgnoreCase))
                    {
                        var staleReader = _activeReader;
                        _activeReader = null;
                        staleReader.Dispose();
                    }

                    onProgress?.Invoke(new WeChat4SyncProgress
                    {
                        Stage = "decrypt",
                        Message = $"正在增量读取最新微信数据（共 {keys.Count} 个数据分片）...",
                        Percent = 48
                    });

                    var decResult = WeChat4Decryptor.DecryptIncremental(
                        account.DbStoragePath,
                        keys,
                        cacheDir,
                        msg => onProgress?.Invoke(new WeChat4SyncProgress { Stage = "decrypt", Message = msg, Percent = 68 }),
                        retries: 3,
                        ct: ct);
                    if (decResult.Failed.Count > 0)
                    {
                        _memKeysByRelPath = null;
                    }

                    if (decResult.TotalAvailable == 0)
                    {
                        return new LoadSnapshotResult
                        {
                            Success = false,
                            ErrorMessage = "读取微信数据失败，请稍后重试或重新登录微信后再试。"
                        };
                    }

                    onProgress?.Invoke(new WeChat4SyncProgress
                    {
                        Stage = "parse",
                        Message = $"正在整理好友标签、群聊与消息索引（更新 {decResult.Succeeded.Count} / 复用 {decResult.Reused.Count}）...",
                        Percent = 85
                    });

                    var reader = new WeChat4Reader(
                        cacheDir,
                        account.Wxid,
                        account.AccountPath,
                        msg => onProgress?.Invoke(new WeChat4SyncProgress { Stage = "parse", Message = msg, Percent = 92 }));

                    ReplaceActiveSnapshot(reader, cacheDir, account);

                    onProgress?.Invoke(new WeChat4SyncProgress
                    {
                        Stage = "ready",
                        Message = $"已就绪：{reader.Friends.Count} 位好友 · {reader.LabelNames.Count} 个标签 · {reader.Groups.Count} 个群聊。",
                        Percent = 100
                    });

                    return new LoadSnapshotResult
                    {
                        Success = true,
                        Account = account,
                        FriendsCount = reader.Friends.Count,
                        GroupsCount = reader.Groups.Count,
                        GroupsWithMessagesCount = reader.Groups.Count(g => g.HasMessages),
                        TagsCount = reader.LabelNames.Count,
                        DecryptedDbCount = decResult.TotalAvailable
                    };
                }
                catch (OperationCanceledException)
                {
                    return new LoadSnapshotResult { Success = false, ErrorMessage = "已取消读取。" };
                }
                catch (Exception ex)
                {
                    return new LoadSnapshotResult { Success = false, ErrorMessage = ex.Message };
                }
            }, ct);
        }

        /// <summary>
        /// Imports user-selected WeChat friends (plus their chat history &amp; avatars) from the active snapshot.
        /// </summary>
        public async Task<WeChat4SyncReport> ImportSelectedFriendsAsync(
            ISet<string> selectedUsernames,
            Action<WeChat4SyncProgress>? onProgress = null,
            CancellationToken ct = default)
        {
            var cfg = AppServices.Settings.Current;
            var opts = new WeChat4SyncOptions
            {
                ImportCustomers = true,
                ImportCustomerMessages = true,
                ImportGroups = false,
                ImportGroupMessages = false,
                SyncChatImages = cfg.WeChatSyncIncludeImages,
                SyncLocalAvatars = cfg.WeChatSyncIncludeAvatars,
                SkipSystemMessages = true,
                MaxMessagesPerSession = cfg.WeChatSyncMaxMessagesPerSession,
                SelectedCustomerUsernames = new HashSet<string>(selectedUsernames, StringComparer.OrdinalIgnoreCase)
            };

            var report = await SyncToBackendAsync(opts, "导入所选微信好友", isBackgroundAuto: false, onProgress, ct);
            RecordActivity($"已导入所选好友：新增 {report.CustomersCreated} 位 / 更新 {report.CustomersUpdated} 位，聊天消息 +{report.CustomerMessagesInserted} 条，图片 {report.ChatImagesUploaded} 张。");
            _ = RefreshMonitoredCountsAsync();
            StartAutoSyncIfConfigured();
            return report;
        }

        /// <summary>
        /// Imports user-selected WeChat groups (plus group avatars, members &amp; chat history) from the active snapshot.
        /// </summary>
        public async Task<WeChat4SyncReport> ImportSelectedGroupsAsync(
            ISet<string> selectedGroupUsernames,
            Action<WeChat4SyncProgress>? onProgress = null,
            CancellationToken ct = default)
        {
            var cfg = AppServices.Settings.Current;
            var opts = new WeChat4SyncOptions
            {
                ImportCustomers = false,
                ImportCustomerMessages = false,
                ImportGroups = true,
                ImportGroupMessages = true,
                SyncChatImages = cfg.WeChatSyncIncludeImages,
                SyncLocalAvatars = cfg.WeChatSyncIncludeAvatars,
                SkipSystemMessages = true,
                MaxMessagesPerSession = cfg.WeChatSyncMaxMessagesPerSession,
                SelectedGroupUsernames = new HashSet<string>(selectedGroupUsernames, StringComparer.OrdinalIgnoreCase)
            };

            var report = await SyncToBackendAsync(opts, "导入所选微信群聊", isBackgroundAuto: false, onProgress, ct);
            RecordActivity($"已导入所选群聊：新增 {report.GroupsCreated} 个 / 更新 {report.GroupsUpdated} 个，群成员 {report.GroupMembersSynced} 人，群消息 +{report.GroupMessagesInserted} 条，头像 {report.AvatarsUploaded} 个。");
            _ = RefreshMonitoredCountsAsync();
            StartAutoSyncIfConfigured();
            return report;
        }

        public async Task<WeChat4SyncReport> SyncToBackendAsync(
            WeChat4SyncOptions options,
            string scopeLabel = "同步",
            bool isBackgroundAuto = false,
            Action<WeChat4SyncProgress>? onProgress = null,
            CancellationToken ct = default)
        {
            await _syncGate.WaitAsync(ct);
            try
            {
                return await SyncToBackendUnlockedAsync(options, scopeLabel, isBackgroundAuto, onProgress, ct);
            }
            finally
            {
                _syncGate.Release();
                if (Interlocked.Exchange(ref _resyncPendingAfterCurrent, 0) == 1 && IsFileWatcherRunning)
                {
                    ScheduleDebouncedTargetedSync("补同步期间到达的新消息");
                }
            }
        }

        /// <summary>
        /// Targeted incremental sync: ONLY syncs the specific customers and/or groups that the user has ALREADY
        /// imported into the workbench! Never blindly imports unrequested contacts or groups.
        /// </summary>
        public async Task<(bool Success, string Message, WeChat4SyncReport? Report)> SyncImportedTargetsAsync(
            bool syncCustomers = true,
            bool syncGroups = true,
            bool isBackgroundAuto = false,
            Action<WeChat4SyncProgress>? onProgress = null,
            CancellationToken ct = default)
        {
            if (!AppServices.Backend.IsAuthenticated)
            {
                return (false, "尚未登录工作台账号，跳过同步。", null);
            }

            if (!await _syncGate.WaitAsync(TimeSpan.FromSeconds(1), ct))
            {
                if (isBackgroundAuto)
                {
                    Interlocked.Exchange(ref _resyncPendingAfterCurrent, 1);
                }
                return (false, "已有同步任务正在执行中。", null);
            }

            try
            {
                var importedCustomers = syncCustomers
                    ? await AppServices.Backend.ListAllCustomersAsync(2000, ct)
                    : [];
                var importedGroups = syncGroups
                    ? await AppServices.Backend.ListAllGroupsAsync(1000, ct)
                    : [];

                if (syncCustomers) MonitoredCustomersCount = importedCustomers.Count;
                if (syncGroups)
                {
                    MonitoredGroupsCount = importedGroups.Count;
                }

                if (importedCustomers.Count == 0 && importedGroups.Count == 0)
                {
                    string emptyMsg = (syncCustomers, syncGroups) switch
                    {
                        (true, false) => "当前还没有已导入的客户，请点击左上角「+」选择要导入的微信好友。",
                        (false, true) => "当前还没有已导入的群聊，请点击左上角「+」选择要导入的微信群。",
                        _ => "当前还没有已导入的客户或群聊，导入后将自动监听消息变化。"
                    };
                    return (true, emptyMsg, null);
                }

                var settings = AppServices.Settings.Current;
                var account = ResolveTargetAccount(settings.WeChatSyncAccountDir);
                if (account is null)
                {
                    return (false, "未检测到本机微信数据目录。", null);
                }

                var loaded = await LoadSnapshotUnlockedAsync(account, null, onProgress, ct);
                if (!loaded.Success || _activeReader is null)
                {
                    return (false, loaded.ErrorMessage, null);
                }

                // Always keep current WeChat self-profile (nickname, alias, avatar, online status) synced
                await SyncSelfWeChatAccountUnlockedAsync(_activeReader, ct);

                string currentWxid = _activeReader.SelfWxid;

                // Match ONLY already-imported customers belonging to THIS WeChat account (or unassigned legacy rows)
                var scopedCustomers = importedCustomers
                    .Where(c => string.IsNullOrWhiteSpace(c.OwnerWxid) ||
                                string.Equals(c.OwnerWxid, currentWxid, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var targetCustomerWxids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (syncCustomers && scopedCustomers.Count > 0)
                {
                    var nativeIds = scopedCustomers
                        .Select(c => c.NativeId?.Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var accounts = scopedCustomers
                        .Select(c => c.WechatAccount?.Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var f in _activeReader.Friends)
                    {
                        if (nativeIds.Contains(f.Username) ||
                            (!string.IsNullOrWhiteSpace(f.Alias) && accounts.Contains(f.Alias)))
                        {
                            targetCustomerWxids.Add(f.Username);
                        }
                    }
                }

                // Match ONLY already-imported groups belonging to THIS WeChat account (or unassigned legacy rows)
                var scopedGroups = importedGroups
                    .Where(g => string.IsNullOrWhiteSpace(g.OwnerWxid) ||
                                string.Equals(g.OwnerWxid, currentWxid, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var targetGroupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (syncGroups && scopedGroups.Count > 0)
                {
                    var groupKeys = scopedGroups
                        .Select(g => g.GroupKey?.Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var groupNames = scopedGroups
                        .Where(g => string.IsNullOrWhiteSpace(g.GroupKey))
                        .Select(g => g.GroupName?.Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var g in _activeReader.Groups)
                    {
                        if (groupKeys.Contains(g.Username) ||
                            (groupNames.Count > 0 && groupNames.Contains(g.GroupName)))
                        {
                            targetGroupKeys.Add(g.Username);
                        }
                    }
                }

                if (targetCustomerWxids.Count == 0 && targetGroupKeys.Count == 0)
                {
                    await RefreshKnownAccountsInternalAsync(ct);
                    return (true, $"当前微信（{ResolveAccountDisplayName(currentWxid)}）暂无已导入的匹配客户或群聊，可点左上角「+」导入。", null);
                }

                var opts = new WeChat4SyncOptions
                {
                    ImportCustomers = targetCustomerWxids.Count > 0,
                    ImportCustomerMessages = targetCustomerWxids.Count > 0,
                    ImportGroups = targetGroupKeys.Count > 0,
                    ImportGroupMessages = targetGroupKeys.Count > 0,
                    SyncChatImages = settings.WeChatSyncIncludeImages,
                    SyncLocalAvatars = settings.WeChatSyncIncludeAvatars,
                    SkipSystemMessages = true,
                    MaxMessagesPerSession = settings.WeChatSyncMaxMessagesPerSession,
                    SelectedCustomerUsernames = targetCustomerWxids,
                    SelectedGroupUsernames = targetGroupKeys
                };

                string scope = (syncCustomers, syncGroups) switch
                {
                    (true, true) => isBackgroundAuto ? "自动监听同步" : "同步已导入客户与群",
                    (true, false) => "同步已导入客户",
                    (false, true) => "同步已导入群聊",
                    _ => "同步"
                };

                var report = await SyncToBackendUnlockedAsync(opts, scope, isBackgroundAuto, onProgress, ct);
                int totalNewMsgs = report.CustomerMessagesInserted + report.GroupMessagesInserted;
                string summary = totalNewMsgs > 0
                    ? $"{scope}完成：新增私聊 {report.CustomerMessagesInserted} 条、群聊 {report.GroupMessagesInserted} 条，图片 {report.ChatImagesUploaded} 张。"
                    : $"{scope}完成：已核对 {targetCustomerWxids.Count} 位客户、{targetGroupKeys.Count} 个群聊，暂无新消息。";

                if (!isBackgroundAuto || totalNewMsgs > 0 || report.AvatarsUploaded > 0)
                {
                    RecordActivity(summary);
                }
                return (true, summary, report);
            }
            catch (OperationCanceledException)
            {
                return (false, "同步已取消。", null);
            }
            catch (Exception ex)
            {
                RecordActivity($"同步失败：{ex.Message}");
                return (false, $"同步失败：{ex.Message}", null);
            }
            finally
            {
                _syncGate.Release();
                if (Interlocked.Exchange(ref _resyncPendingAfterCurrent, 0) == 1 && IsFileWatcherRunning)
                {
                    ScheduleDebouncedTargetedSync("补同步期间到达的新消息");
                }
            }
        }

        private async Task<WeChat4SyncReport> SyncToBackendUnlockedAsync(
            WeChat4SyncOptions options,
            string scopeLabel,
            bool isBackgroundAuto,
            Action<WeChat4SyncProgress>? onProgress,
            CancellationToken ct)
        {
            var reader = _activeReader ?? throw new InvalidOperationException("请先连接微信数据。");
            var sw = Stopwatch.StartNew();
            var report = new WeChat4SyncReport
            {
                ScopeLabel = scopeLabel,
                IsBackgroundAuto = isBackgroundAuto
            };

            await SyncSelfWeChatAccountUnlockedAsync(reader, ct);
            string ownerWxid = reader.SelfWxid ?? string.Empty;

            // 1. Sync selected customers
            var customerIdByWxid = new Dictionary<string, (long Id, string AvatarUrl)>(StringComparer.OrdinalIgnoreCase);
            var selectedFriends = options.ImportCustomers
                ? reader.Friends.Where(f => options.SelectedCustomerUsernames is null || options.SelectedCustomerUsernames.Contains(f.Username)).ToList()
                : [];

            if (selectedFriends.Count > 0)
            {
                const int batchSize = 200;
                for (int i = 0; i < selectedFriends.Count; i += batchSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = selectedFriends.Skip(i).Take(batchSize).ToList();
                    onProgress?.Invoke(new WeChat4SyncProgress
                    {
                        Stage = "customers",
                        Message = $"同步客户资料 ({Math.Min(i + chunk.Count, selectedFriends.Count)}/{selectedFriends.Count})...",
                        Percent = 10 + (int)(18.0 * (i + chunk.Count) / selectedFriends.Count)
                    });

                    var payload = chunk.Select(f => new WeChatSyncCustomerPayload
                    {
                        OwnerWxid = ownerWxid,
                        NativeId = f.Username,
                        LocalKey = f.Username,
                        WechatRemark = f.Remark,
                        WechatName = f.NickName,
                        WechatAccount = f.Alias,
                        Gender = f.Gender,
                        Description = f.Description,
                        Tags = f.Tags,
                        Region = f.Region,
                        Phone = f.Phone,
                        Signature = f.Signature,
                        Source = f.Source,
                        AddedDate = f.AddedDate
                    }).ToList();

                    var res = await AppServices.Backend.SyncWeChatCustomersAsync(payload, ownerWxid, ct);
                    if (!res.IsSuccess || res.Data is null)
                    {
                        throw new InvalidOperationException($"同步客户失败：{res.ErrorMessage}");
                    }

                    report.CustomersCreated += res.Data.Created;
                    report.CustomersUpdated += res.Data.Updated;
                    foreach (var item in res.Data.Items)
                    {
                        customerIdByWxid[item.NativeId] = (item.Id, item.AvatarUrl);
                    }
                }
            }

            // 2. Sync selected groups & members
            var groupIdByKey = new Dictionary<string, (long Id, string AvatarUrl, List<WeChatSyncGroupMemberResultDto> Members)>(StringComparer.OrdinalIgnoreCase);
            var selectedGroups = options.ImportGroups
                ? reader.Groups.Where(g => options.SelectedGroupUsernames is null || options.SelectedGroupUsernames.Contains(g.Username)).ToList()
                : [];

            if (selectedGroups.Count > 0)
            {
                const int batchSize = 30;
                for (int i = 0; i < selectedGroups.Count; i += batchSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = selectedGroups.Skip(i).Take(batchSize).ToList();
                    onProgress?.Invoke(new WeChat4SyncProgress
                    {
                        Stage = "groups",
                        Message = $"同步群聊与群成员 ({Math.Min(i + chunk.Count, selectedGroups.Count)}/{selectedGroups.Count})...",
                        Percent = 28 + (int)(18.0 * (i + chunk.Count) / selectedGroups.Count)
                    });

                    var payload = chunk.Select(g => new WeChatSyncGroupPayload
                    {
                        OwnerWxid = ownerWxid,
                        GroupKey = g.Username,
                        GroupName = g.GroupName,
                        MyNickname = g.MyNickname,
                        MemberCount = g.MemberCount,
                        MembersText = string.Join("、", g.Members.Take(60).Select(m => m.DisplayName).Where(n => !string.IsNullOrWhiteSpace(n))),
                        Announcement = g.Announcement,
                        Members = g.Members.Select(m => new WeChatSyncGroupMemberPayload
                        {
                            NativeId = m.Username,
                            LocalKey = m.Username,
                            GroupNickname = m.GroupNickname,
                            WechatName = m.NickName,
                            WechatRemark = m.Remark,
                            WechatAccount = m.Alias,
                            Gender = m.Gender,
                            Region = m.Region,
                            Signature = m.Signature,
                            Role = m.Role
                        }).ToList()
                    }).ToList();

                    var res = await AppServices.Backend.SyncWeChatGroupsAsync(payload, ownerWxid, ct);
                    if (!res.IsSuccess || res.Data is null)
                    {
                        throw new InvalidOperationException($"同步群聊失败：{res.ErrorMessage}");
                    }

                    report.GroupsCreated += res.Data.Created;
                    report.GroupsUpdated += res.Data.Updated;
                    foreach (var item in res.Data.Items)
                    {
                        groupIdByKey[item.GroupKey] = (item.Id, item.AvatarUrl ?? string.Empty, item.Members);
                        report.GroupMembersSynced += item.Members.Count;
                    }
                }
            }

            // 3. Sync group chat messages FIRST during background auto-sync so group @mention auto-reply
            //    fires immediately without waiting behind unrelated private chat uploads.
            if (options.ImportGroupMessages && groupIdByKey.Count > 0)
            {
                var groupsWithMsgs = selectedGroups
                    .Where(g => (g.HasMessages || selectedGroups.Count <= 25) && groupIdByKey.ContainsKey(g.Username))
                    .Where(g => !isBackgroundAuto ||
                                g.LastMessageTime <= 0 ||
                                !_lastSyncedSessionTime.TryGetValue($"{ownerWxid}|{g.Username}", out long prevTs) ||
                                g.LastMessageTime > prevTs)
                    .ToList();
                for (int i = 0; i < groupsWithMsgs.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var g = groupsWithMsgs[i];
                    var (groupId, _, _) = groupIdByKey[g.Username];

                    onProgress?.Invoke(new WeChat4SyncProgress
                    {
                        Stage = "group_messages",
                        Message = $"同步群聊记录：{g.GroupName} ({i + 1}/{groupsWithMsgs.Count})...",
                        Percent = 46 + (int)(20.0 * (i + 1) / Math.Max(1, groupsWithMsgs.Count))
                    });

                    var msgs = await Task.Run(
                        () => reader.ReadMessages(g.Username, options.MaxMessagesPerSession, options.SkipSystemMessages, ct),
                        ct);

                    var newlyUploaded = await UploadAndSyncMessagesBatchAsync(
                        reader, g.Username, msgs, isGroup: true, targetId: groupId,
                        syncImages: options.SyncChatImages, report: report, ct: ct);

                    if (isBackgroundAuto && newlyUploaded.Count > 0)
                    {
                        try
                        {
                            GroupNewMessagesSynced?.Invoke(new WeChat4GroupNewMessagesEvent
                            {
                                GroupId = groupId,
                                OwnerWxid = ownerWxid,
                                GroupKey = g.Username,
                                GroupName = g.GroupName,
                                MyNickname = g.MyNickname,
                                GroupAnnouncement = g.Announcement,
                                SessionDraft = g.Draft,
                                SelfNickname = reader.SelfContact?.NickName ?? string.Empty,
                                SelfAlias = reader.SelfContact?.Alias ?? string.Empty,
                                IsBackgroundAuto = isBackgroundAuto,
                                NewMessages = newlyUploaded,
                                AllRecentSessionMessages = msgs
                            });
                        }
                        catch (Exception ex)
                        {
                            AppServices.Logs.Warn("REPLY", $"分发群新消息自动回复事件异常：{ex.Message}");
                        }
                    }

                    if (g.LastMessageTime > 0)
                    {
                        _lastSyncedSessionTime[$"{ownerWxid}|{g.Username}"] = g.LastMessageTime;
                    }
                }
            }

            // 4. Sync customer chat messages (skip unchanged sessions during background auto-sync via SessionTable timestamp)
            if (options.ImportCustomerMessages && customerIdByWxid.Count > 0)
            {
                var friendsWithMsgs = selectedFriends
                    .Where(f => (f.HasMessages || selectedFriends.Count <= 25) && customerIdByWxid.ContainsKey(f.Username))
                    .Where(f => !isBackgroundAuto ||
                                f.LastMessageTime <= 0 ||
                                !_lastSyncedSessionTime.TryGetValue($"{ownerWxid}|{f.Username}", out long prevTs) ||
                                f.LastMessageTime > prevTs)
                    .ToList();
                for (int i = 0; i < friendsWithMsgs.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var f = friendsWithMsgs[i];
                    var (custId, _) = customerIdByWxid[f.Username];

                    onProgress?.Invoke(new WeChat4SyncProgress
                    {
                        Stage = "customer_messages",
                        Message = $"同步私聊记录：{f.DisplayName} ({i + 1}/{friendsWithMsgs.Count})...",
                        Percent = 66 + (int)(18.0 * (i + 1) / Math.Max(1, friendsWithMsgs.Count))
                    });

                    var msgs = await Task.Run(
                        () => reader.ReadMessages(f.Username, options.MaxMessagesPerSession, options.SkipSystemMessages, ct),
                        ct);

                    await UploadAndSyncMessagesBatchAsync(
                        reader, f.Username, msgs, isGroup: false, targetId: custId,
                        syncImages: options.SyncChatImages, report: report, ct: ct);

                    // Backfill customer AddedDate / Source from friend_added or friend_request events when missing
                    if (string.IsNullOrWhiteSpace(f.AddedDate) || string.IsNullOrWhiteSpace(f.Source))
                    {
                        var addedEvent = msgs.FirstOrDefault(m => m.Kind is "friend_added" or "friend_request");
                        if (addedEvent is not null)
                        {
                            string detectedDate = addedEvent.CreateTime > 0
                                ? addedEvent.SentAtUtc.ToLocalTime().ToString("yyyy-MM-dd")
                                : string.Empty;
                            string detectedSource = string.Empty;
                            int srcIdx = addedEvent.Content.IndexOf("来源:", StringComparison.Ordinal);
                            if (srcIdx >= 0)
                            {
                                string tail = addedEvent.Content[(srcIdx + 3)..];
                                int dot = tail.IndexOf(" · ", StringComparison.Ordinal);
                                detectedSource = (dot > 0 ? tail[..dot] : tail).Trim();
                            }
                            if ((!string.IsNullOrWhiteSpace(detectedDate) && string.IsNullOrWhiteSpace(f.AddedDate)) ||
                                (!string.IsNullOrWhiteSpace(detectedSource) && string.IsNullOrWhiteSpace(f.Source)))
                            {
                                if (string.IsNullOrWhiteSpace(f.AddedDate)) f.AddedDate = detectedDate;
                                if (string.IsNullOrWhiteSpace(f.Source)) f.Source = detectedSource;
                                _ = AppServices.Backend.SyncWeChatCustomersAsync([
                                    new WeChatSyncCustomerPayload
                                    {
                                        OwnerWxid = ownerWxid,
                                        NativeId = f.Username,
                                        LocalKey = f.Username,
                                        WechatRemark = f.Remark,
                                        WechatName = f.NickName,
                                        WechatAccount = f.Alias,
                                        Source = f.Source,
                                        AddedDate = f.AddedDate
                                    }
                                ], ownerWxid, ct);
                            }
                        }
                    }

                    if (f.LastMessageTime > 0)
                    {
                        _lastSyncedSessionTime[$"{ownerWxid}|{f.Username}"] = f.LastMessageTime;
                    }
                }
            }

            // 5. Upload missing avatars for customers, groups, and group members
            if (options.SyncLocalAvatars)
            {
                var missingCustomers = customerIdByWxid
                    .Where(kv => string.IsNullOrWhiteSpace(kv.Value.AvatarUrl))
                    .ToList();

                for (int i = 0; i < missingCustomers.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (wxid, (custId, _)) = missingCustomers[i];
                    if (i % 8 == 0)
                    {
                        onProgress?.Invoke(new WeChat4SyncProgress
                        {
                            Stage = "avatars",
                            Message = $"同步客户头像 ({i + 1}/{missingCustomers.Count})...",
                            Percent = 84 + (int)(6.0 * (i + 1) / Math.Max(1, missingCustomers.Count))
                        });
                    }
                    byte[]? bytes = await reader.TryGetAvatarBytesAsync(wxid, ct);
                    if (bytes is { Length: > 0 })
                    {
                        var up = await AppServices.Backend.UploadCustomerAvatarAsync(custId, bytes, ct);
                        if (up.IsSuccess) report.AvatarsUploaded++;
                    }
                }

                // Group avatars (direct head_image.db / head URL first, then 9-grid member collage fallback!)
                var missingGroups = groupIdByKey
                    .Where(kv => string.IsNullOrWhiteSpace(kv.Value.AvatarUrl))
                    .ToList();

                for (int i = 0; i < missingGroups.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (groupKey, (groupId, _, _)) = missingGroups[i];
                    onProgress?.Invoke(new WeChat4SyncProgress
                    {
                        Stage = "avatars",
                        Message = $"同步群头像 ({i + 1}/{missingGroups.Count})...",
                        Percent = 90 + (int)(4.0 * (i + 1) / Math.Max(1, missingGroups.Count))
                    });
                    byte[]? bytes = await reader.TryGetGroupAvatarOrCollageBytesAsync(groupKey, ct);
                    if (bytes is { Length: > 0 })
                    {
                        var up = await AppServices.Backend.UploadGroupAvatarAsync(groupId, bytes, ct);
                        if (up.IsSuccess)
                        {
                            report.AvatarsUploaded++;
                        }
                        else
                        {
                            AppServices.Logs.Warn("WX4", $"上传群头像失败 (groupId={groupId})：{up.ErrorMessage}");
                        }
                    }
                }

                // Group member avatars (budget-capped per run)
                int memberAvatarBudget = 80;
                foreach (var (_, (groupId, _, members)) in groupIdByKey)
                {
                    if (memberAvatarBudget <= 0) break;
                    foreach (var m in members)
                    {
                        if (memberAvatarBudget <= 0) break;
                        if (!string.IsNullOrWhiteSpace(m.AvatarURLSafe())) continue;
                        ct.ThrowIfCancellationRequested();
                        byte[]? bytes = await reader.TryGetAvatarBytesAsync(m.NativeId, ct);
                        if (bytes is { Length: > 0 })
                        {
                            var up = await AppServices.Backend.UploadGroupMemberAvatarAsync(groupId, m.Id, bytes, ct);
                            if (up.IsSuccess)
                            {
                                report.AvatarsUploaded++;
                                memberAvatarBudget--;
                            }
                        }
                    }
                }
            }

            sw.Stop();
            report.Elapsed = sw.Elapsed;
            report.FinishedAt = DateTimeOffset.Now;
            LastSyncAt = report.FinishedAt;
            LastReport = report;
            if (report.CustomersCreated > 0 || report.CustomersUpdated > 0 ||
                report.GroupsCreated > 0 || report.GroupsUpdated > 0 ||
                report.CustomerMessagesInserted > 0 || report.GroupMessagesInserted > 0 ||
                report.AvatarsUploaded > 0)
            {
                Interlocked.Increment(ref _syncRevision);
            }

            onProgress?.Invoke(new WeChat4SyncProgress
            {
                Stage = "done",
                Message = $"{scopeLabel}完成（{sw.Elapsed.TotalSeconds:F1}s）",
                Percent = 100
            });

            await RefreshKnownAccountsInternalAsync(ct);
            SyncCompleted?.Invoke(report);
            return report;
        }

        /// <summary>
        /// Explicitly detects the currently running/most-recently-active local WeChat account,
        /// extracts its self profile (nickname, alias, wxid, region, signature, avatar),
        /// upserts it to backend as online, and refreshes all linked WeChat accounts of this employee.
        /// </summary>
        public async Task<(bool Ok, string Message, WeChatAccountDto? ActiveAccount)> DetectAndSyncCurrentWeChatAccountAsync(
            bool forceReload = true,
            CancellationToken ct = default)
        {
            if (!AppServices.Backend.IsAuthenticated)
            {
                return (false, "请先登录员工账号。", null);
            }

            await _syncGate.WaitAsync(ct);
            try
            {
                var account = ResolveTargetAccount(AppServices.Settings.Current.WeChatSyncAccountDir, preferMostRecentLocal: true);
                if (account is null)
                {
                    await RefreshKnownAccountsInternalAsync(ct);
                    return (false, "未检测到本机微信数据目录，请确认电脑已登录微信。", CurrentOnlineAccount);
                }

                bool switched = _activeAccount is not null &&
                                !string.Equals(_activeAccount.AccountPath, account.AccountPath, StringComparison.OrdinalIgnoreCase);

                var loaded = await LoadSnapshotUnlockedAsync(account, null, null, ct);
                if (!loaded.Success || _activeReader is null)
                {
                    await RefreshKnownAccountsInternalAsync(ct);
                    return (false, loaded.ErrorMessage, CurrentOnlineAccount);
                }

                var synced = await SyncSelfWeChatAccountUnlockedAsync(_activeReader, ct, force: true);
                await RefreshKnownAccountsInternalAsync(ct);

                if (switched)
                {
                    RestartFileWatcher();
                }

                string label = synced?.DisplayName ?? _activeReader.SelfContact?.DisplayName ?? _activeReader.SelfWxid;
                RecordActivity(switched
                    ? $"检测到微信切换登录账号，已自动同步当前账号：{label}（{_activeReader.SelfWxid}）"
                    : $"已识别当前登录微信：{label}（{_activeReader.SelfWxid}）");
                return (true, $"已识别当前登录微信：{label}", synced ?? CurrentOnlineAccount);
            }
            catch (OperationCanceledException)
            {
                return (false, "识别已取消。", CurrentOnlineAccount);
            }
            catch (Exception ex)
            {
                return (false, $"识别当前微信账号失败：{ex.Message}", CurrentOnlineAccount);
            }
            finally
            {
                _syncGate.Release();
                if (Interlocked.Exchange(ref _resyncPendingAfterCurrent, 0) == 1 && IsFileWatcherRunning)
                {
                    ScheduleDebouncedTargetedSync("补同步期间到达的新消息");
                }
            }
        }

        private async Task<WeChatAccountDto?> SyncSelfWeChatAccountUnlockedAsync(WeChat4Reader reader, CancellationToken ct, bool force = false)
        {
            if (string.IsNullOrWhiteSpace(reader.SelfWxid) || !AppServices.Backend.IsAuthenticated)
            {
                return null;
            }

            if (!force &&
                string.Equals(_lastSelfProfileSyncWxid, reader.SelfWxid, StringComparison.OrdinalIgnoreCase) &&
                (DateTimeOffset.UtcNow - _lastSelfProfileSyncUtc).TotalSeconds < 60 &&
                _uploadedSelfAvatarWxids.Contains(reader.SelfWxid))
            {
                return CurrentOnlineAccount;
            }

            try
            {
                var me = reader.SelfContact;
                string nick = me?.NickName ?? string.Empty;
                if (string.IsNullOrWhiteSpace(nick)) nick = me?.DisplayName ?? reader.SelfWxid;
                string alias = me?.Alias ?? string.Empty;
                string region = me?.Region ?? string.Empty;
                string signature = me?.Signature ?? string.Empty;

                var upRes = await AppServices.Backend.UpsertWeChatAccountAsync(
                    accountType: "personal",
                    wechatId: reader.SelfWxid,
                    nickname: nick,
                    status: "online",
                    alias: alias,
                    region: region,
                    signature: signature,
                    ct: ct);

                if (!upRes.IsSuccess || upRes.Data is null) return null;
                var acc = upRes.Data;
                _lastSelfProfileSyncWxid = reader.SelfWxid;
                _lastSelfProfileSyncUtc = DateTimeOffset.UtcNow;

                // Upload self avatar when missing or on first detection in this app session
                if (string.IsNullOrWhiteSpace(acc.AvatarUrl) || !_uploadedSelfAvatarWxids.Contains(reader.SelfWxid))
                {
                    byte[]? avatarBytes = await reader.TryGetAvatarBytesAsync(reader.SelfWxid, ct);
                    if (avatarBytes is { Length: > 0 })
                    {
                        var avRes = await AppServices.Backend.UploadWeChatAccountAvatarAsync(acc.Id, avatarBytes, ct);
                        if (avRes.IsSuccess && avRes.Data is not null)
                        {
                            acc = avRes.Data;
                            _uploadedSelfAvatarWxids.Add(reader.SelfWxid);
                        }
                    }
                }
                return acc;
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("WX4", $"同步本人微信资料失败：{ex.Message}");
                return null;
            }
        }

        private async Task RefreshKnownAccountsInternalAsync(CancellationToken ct = default)
        {
            if (!AppServices.Backend.IsAuthenticated) return;
            try
            {
                var list = await AppServices.Backend.ListWeChatAccountsAsync(ct);
                _knownAccounts = list;
                AccountsUpdated?.Invoke();
            }
            catch { }
        }

        private static async Task<List<WeChat4Message>> UploadAndSyncMessagesBatchAsync(
            WeChat4Reader reader,
            string sessionUsername,
            List<WeChat4Message> msgs,
            bool isGroup,
            long targetId,
            bool syncImages,
            WeChat4SyncReport report,
            CancellationToken ct)
        {
            if (msgs.Count == 0) return [];

            var existingIds = new HashSet<string>(StringComparer.Ordinal);
            var allExtIds = msgs.Select(m => m.ExternalId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
            if (allExtIds.Count > 0)
            {
                string scope = isGroup ? "group" : "customer";
                var checkRes = await AppServices.Backend.CheckExistingMessageIdsAsync(scope, targetId, allExtIds, ct);
                if (checkRes.IsSuccess && checkRes.Data is not null)
                {
                    foreach (var id in checkRes.Data.ExistingIds) existingIds.Add(id);
                }
            }

            var newMsgs = existingIds.Count > 0
                ? msgs.Where(m => !existingIds.Contains(m.ExternalId)).ToList()
                : msgs;

            int preSkipped = msgs.Count - newMsgs.Count;
            if (isGroup) report.GroupMessagesSkipped += preSkipped;
            else report.CustomerMessagesSkipped += preSkipped;

            if (newMsgs.Count == 0) return [];

            var imageUrlByExtId = new Dictionary<string, string>(StringComparer.Ordinal);
            var audioUrlByExtId = new Dictionary<string, string>(StringComparer.Ordinal);

            if (syncImages)
            {
                int imageBudget = 80;
                for (int idx = newMsgs.Count - 1; idx >= 0 && imageBudget > 0; idx--)
                {
                    var m = newMsgs[idx];
                    if (m.Kind is not ("image" or "emoji") || m.MediaHints.Count == 0) continue;
                    ct.ThrowIfCancellationRequested();
                    byte[]? imgBytes = await reader.TryResolveMessageImageBytesAsync(sessionUsername, m, ct);
                    if (imgBytes is null) continue;

                    imgBytes = await ChatImageHelper.CompressForStorageAsync(imgBytes);
                    var upload = await AppServices.Backend.UploadChatImageAsync(imgBytes, ct);
                    if (upload.IsSuccess && !string.IsNullOrWhiteSpace(upload.Data?.ImageUrl))
                    {
                        imageUrlByExtId[m.ExternalId] = upload.Data.ImageUrl;
                        report.ChatImagesUploaded++;
                        imageBudget--;
                    }
                }

                // Videos: save ONLY the lightweight compressed first-frame cover thumbnail + video marker (never upload bulky MP4 files)
                int videoBudget = 40;
                for (int idx = newMsgs.Count - 1; idx >= 0 && videoBudget > 0; idx--)
                {
                    var m = newMsgs[idx];
                    if (m.Kind != "video" || m.MediaHints.Count == 0) continue;
                    ct.ThrowIfCancellationRequested();
                    var (coverBytes, _) = await Task.Run(() => reader.TryResolveVideoAssets(m), ct);
                    if (coverBytes is not { Length: > 0 }) continue;

                    coverBytes = await ChatImageHelper.CompressForStorageAsync(coverBytes, maxEdge: 720, jpegQuality: 0.70f);
                    var upCover = await AppServices.Backend.UploadChatImageAsync(coverBytes, ct);
                    if (upCover.IsSuccess && !string.IsNullOrWhiteSpace(upCover.Data?.ImageUrl))
                    {
                        imageUrlByExtId[m.ExternalId] = upCover.Data.ImageUrl;
                        report.ChatImagesUploaded++;
                        videoBudget--;
                    }
                }
            }

            // Decode & upload playable WAV audio for voice messages (capped at 60 per session per sync)
            int voiceBudget = 60;
            for (int idx = newMsgs.Count - 1; idx >= 0 && voiceBudget > 0; idx--)
            {
                var m = newMsgs[idx];
                if (m.Kind != "voice") continue;
                ct.ThrowIfCancellationRequested();
                byte[]? wavBytes = await Task.Run(() => reader.TryResolveVoiceWavBytes(sessionUsername, m), ct);
                if (wavBytes is null) continue;

                var upload = await AppServices.Backend.UploadChatAudioAsync(wavBytes, ct);
                if (upload.IsSuccess && !string.IsNullOrWhiteSpace(upload.Data?.AudioUrl))
                {
                    audioUrlByExtId[m.ExternalId] = upload.Data.AudioUrl;
                    voiceBudget--;
                }
            }

            const int msgBatch = 800;
            for (int m = 0; m < newMsgs.Count; m += msgBatch)
            {
                var slice = newMsgs.Skip(m).Take(msgBatch).Select(x =>
                {
                    imageUrlByExtId.TryGetValue(x.ExternalId, out string? imgUrl);
                    audioUrlByExtId.TryGetValue(x.ExternalId, out string? audUrl);
                    return new WeChatSyncMessagePayload
                    {
                        ExternalId = x.ExternalId,
                        SenderName = isGroup ? x.SenderName : null,
                        Direction = x.IsOutgoing ? "outgoing" : "incoming",
                        Content = string.IsNullOrWhiteSpace(imgUrl) ? x.Content : (x.Kind is "image" or "emoji" ? "" : x.Content),
                        ImageUrl = imgUrl ?? string.Empty,
                        AudioUrl = audUrl ?? string.Empty,
                        VideoUrl = string.Empty,
                        SentAt = x.SentAtUtc.ToString("O")
                    };
                }).ToList();

                var res = isGroup
                    ? await AppServices.Backend.SyncGroupMessagesAsync(targetId, slice, ct)
                    : await AppServices.Backend.SyncCustomerMessagesAsync(targetId, slice, ct);

                if (res.IsSuccess && res.Data is not null)
                {
                    if (isGroup)
                    {
                        report.GroupMessagesInserted += res.Data.Inserted;
                        report.GroupMessagesSkipped += res.Data.Skipped;
                    }
                    else
                    {
                        report.CustomerMessagesInserted += res.Data.Inserted;
                        report.CustomerMessagesSkipped += res.Data.Skipped;
                    }
                }
                else
                {
                    string kindLabel = isGroup ? "群聊消息" : "私聊消息";
                    string errMsg = $"同步{kindLabel}失败 (targetId={targetId})：{res.ErrorMessage}";
                    AppServices.Logs.Warn("WX4", errMsg);
                    throw new InvalidOperationException($"{errMsg}（若刚刚更新过服务端，请重启后端服务后重试）");
                }
            }
            return newMsgs;
        }

        // ---- File-Change-Driven Targeted Auto Watcher ----

        public void StartAutoSyncIfConfigured()
        {
            if (_disposed || !AppServices.Settings.Current.WeChatAutoSyncEnabled)
            {
                return;
            }

            if (!IsFileWatcherRunning)
            {
                RestartFileWatcher();
            }
        }

        internal void EnsureFileWatcherForSignals()
        {
            if (_disposed) return;
            if (!IsFileWatcherRunning)
            {
                RestartFileWatcher();
            }
        }

        public async Task RefreshMonitoredCountsAsync()
        {
            if (!AppServices.Backend.IsAuthenticated) return;
            try
            {
                var cTask = AppServices.Backend.ListAllCustomersAsync(2000);
                var gTask = AppServices.Backend.ListAllGroupsAsync(1000);
                var aTask = AppServices.Backend.ListWeChatAccountsAsync();
                await Task.WhenAll(cTask, gTask, aTask);
                _knownAccounts = aTask.Result;
                string activeWxid = ActiveOwnerWxid;
                MonitoredCustomersCount = string.IsNullOrWhiteSpace(activeWxid)
                    ? cTask.Result.Count
                    : cTask.Result.Count(c => string.IsNullOrWhiteSpace(c.OwnerWxid) ||
                                              string.Equals(c.OwnerWxid, activeWxid, StringComparison.OrdinalIgnoreCase));
                MonitoredGroupsCount = string.IsNullOrWhiteSpace(activeWxid)
                    ? gTask.Result.Count
                    : gTask.Result.Count(g => string.IsNullOrWhiteSpace(g.OwnerWxid) ||
                                              string.Equals(g.OwnerWxid, activeWxid, StringComparison.OrdinalIgnoreCase));
                AccountsUpdated?.Invoke();
                if (IsFileWatcherRunning)
                {
                    UpdateWatchStatus(BuildIdleWatchStatusText());
                }
            }
            catch { }
        }

        private void RestartFileWatcher()
        {
            WeChat4AccountDir? account;
            lock (_watcherLock)
            {
                if (_disposed) return;
                StopAutoSyncTimer();

                account = ResolveTargetAccount(AppServices.Settings.Current.WeChatSyncAccountDir, preferMostRecentLocal: true);
                if (account is null || !Directory.Exists(account.DbStoragePath))
                {
                    UpdateWatchStatus("微信自动监听：等待检测到电脑微信");
                    var waitCts = new CancellationTokenSource();
                    CancellationToken waitToken = waitCts.Token;
                    _watcherCts = waitCts;
                    _patrolTask = Task.Run(async () =>
                    {
                        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                        while (!waitToken.IsCancellationRequested)
                        {
                            try
                            {
                                if (!await timer.WaitForNextTickAsync(waitToken)) break;
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }

                            try
                            {
                                var found = ResolveTargetAccount(AppServices.Settings.Current.WeChatSyncAccountDir, preferMostRecentLocal: true);
                                if (found is not null && Directory.Exists(found.DbStoragePath))
                                {
                                    RestartFileWatcher();
                                    return;
                                }
                            }
                            catch (OperationCanceledException) when (waitToken.IsCancellationRequested)
                            {
                                break;
                            }
                            catch (Exception ex)
                            {
                                AppServices.Logs.Warn("WX4-WATCH", $"等待微信目录巡检异常：{ex.Message}");
                            }
                        }
                    }, waitToken);
                    return;
                }

                _activeAccount = account;
                _activeAccountLastModified = account.LastModified;
                _watchedDbDir = account.DbStoragePath;
                _lastDbFingerprint = ComputeDbStorageFingerprint(_watchedDbDir);

                var cts = new CancellationTokenSource();
                CancellationToken token = cts.Token;
                _watcherCts = cts;

                try
                {
                    var fsw = new FileSystemWatcher(_watchedDbDir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                        Filter = "*.*",
                        EnableRaisingEvents = true
                    };
                    fsw.Changed += OnDbFileEvent;
                    fsw.Created += OnDbFileEvent;
                    fsw.Renamed += OnDbFileEvent;
                    _dbWatcher = fsw;
                }
                catch (Exception ex)
                {
                    RecordActivity($"文件系统事件监听降级为轻量巡检：{ex.Message}");
                }

                // Lightweight 15-second patrol: detects both WAL writes AND multi-WeChat account switches on the PC!
                _patrolTask = Task.Run(async () =>
                {
                    try
                    {
                        await RefreshMonitoredCountsAsync();
                        // Auto-identify current WeChat self profile & sync imported targets once on startup
                        if (AppServices.Settings.Current.WeChatAutoSyncEnabled &&
                            WeChat4Paths.FindWeixinProcesses().Count > 0)
                        {
                            var (detected, _, _) = await DetectAndSyncCurrentWeChatAccountAsync(forceReload: false, ct: token);
                            if (detected && AppServices.Backend.IsAuthenticated)
                            {
                                await SyncImportedTargetsAsync(syncCustomers: true, syncGroups: true, isBackgroundAuto: true, ct: token);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        AppServices.Logs.Warn("WX4-WATCH", $"微信监听启动初始化异常：{ex.Message}");
                    }

                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            if (!await timer.WaitForNextTickAsync(token)) break;
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }

                        try
                        {
                            if (AppServices.Settings.Current.WeChatAutoSyncEnabled &&
                                AppServices.Backend.IsAuthenticated &&
                                _activeReader is null &&
                                WeChat4Paths.FindWeixinProcesses().Count > 0)
                            {
                                var (detected, _, _) = await DetectAndSyncCurrentWeChatAccountAsync(forceReload: false, ct: token);
                                if (detected)
                                {
                                    await SyncImportedTargetsAsync(syncCustomers: true, syncGroups: true, isBackgroundAuto: true, ct: token);
                                }
                            }

                            // Check whether the user switched to another WeChat account on this PC
                            var newestLocal = WeChat4Paths.ListAccountDirs().FirstOrDefault();
                            if (newestLocal is not null &&
                                !string.Equals(newestLocal.AccountPath, _activeAccount?.AccountPath, StringComparison.OrdinalIgnoreCase) &&
                                newestLocal.LastModified > _activeAccountLastModified.AddSeconds(2) &&
                                WeChat4Paths.FindWeixinProcesses().Count > 0)
                            {
                                string oldWxid = _activeAccount?.Wxid ?? "-";
                                RecordActivity($"检测到微信切换账号：{oldWxid} → {newestLocal.Wxid}，正在切换监听上下文...");
                                _activeAccount = newestLocal;
                                _activeAccountLastModified = newestLocal.LastModified;
                                AppServices.Settings.Current.WeChatSyncAccountDir = newestLocal.AccountPath;
                                AppServices.Settings.Save();
                                if (AppServices.Settings.Current.WeChatAutoSyncEnabled)
                                {
                                    _ = Task.Run(async () =>
                                    {
                                        try
                                        {
                                            await DetectAndSyncCurrentWeChatAccountAsync(forceReload: true);
                                            await SyncImportedTargetsAsync(syncCustomers: true, syncGroups: true, isBackgroundAuto: true);
                                        }
                                        catch (Exception ex)
                                        {
                                            AppServices.Logs.Warn("WX4-WATCH", $"切号后同步异常：{ex.Message}");
                                        }
                                    });
                                }
                                RestartFileWatcher();
                                return;
                            }

                            if (AppServices.Settings.Current.WeChatAutoSyncEnabled && AppServices.Backend.IsAuthenticated)
                            {
                                string fp = ComputeDbStorageFingerprint(_watchedDbDir);
                                if (!string.Equals(fp, _lastDbFingerprint, StringComparison.Ordinal))
                                {
                                    _lastDbFingerprint = fp;
                                    _activeAccountLastModified = DateTimeOffset.UtcNow;
                                    LastFileChangeAt = DateTimeOffset.Now;
                                    ScheduleDebouncedTargetedSync("检测到微信消息文件变化");
                                }
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            AppServices.Logs.Warn("WX4-WATCH", $"微信 15s 巡检异常（将继续下次巡检）：{ex.Message}");
                        }
                    }
                }, token);
            }

            UpdateWatchStatus(BuildIdleWatchStatusText());
            RecordActivity($"已启动自动监听（账号 {account.Wxid}），仅自动同步该账号下已导入的客户与群聊。");
        }

        private void OnDbFileEvent(object sender, FileSystemEventArgs e)
        {
            string name = e.Name ?? string.Empty;
            if (!IsRelevantWeChatDbFile(name)) return;
            LastFileChangeAt = DateTimeOffset.Now;

            // Unified signals:
            // - SignalMessageDbChanged wakes outbound delivery confirmation on message*.db / .db-wal writes (zero debounce)
            // - SignalAnyDbChanged wakes the IM uplink delta watcher immediately on message / session / contact writes
            string fileName = Path.GetFileName(name);
            if (fileName.StartsWith("message", StringComparison.OrdinalIgnoreCase))
            {
                SignalMessageDbChanged();
            }
            SignalAnyDbChanged();

            ScheduleDebouncedTargetedSync($"检测到 {fileName} 更新");
        }

        private static bool IsRelevantWeChatDbFile(string relativeOrFileName)
        {
            string lower = relativeOrFileName.ToLowerInvariant();
            if (!lower.EndsWith(".db", StringComparison.Ordinal) &&
                !lower.EndsWith(".db-wal", StringComparison.Ordinal))
            {
                return false;
            }
            string file = Path.GetFileName(lower);
            return file.StartsWith("message", StringComparison.Ordinal) ||
                   file.StartsWith("session", StringComparison.Ordinal) ||
                   file.StartsWith("contact", StringComparison.Ordinal) ||
                   file.StartsWith("head_image", StringComparison.Ordinal);
        }

        private static string ComputeDbStorageFingerprint(string dbStorageDir)
        {
            if (string.IsNullOrWhiteSpace(dbStorageDir) || !Directory.Exists(dbStorageDir))
                return string.Empty;
            try
            {
                long totalBytes = 0;
                long maxTicks = 0;
                int count = 0;
                foreach (string file in Directory.EnumerateFiles(dbStorageDir, "*.db*", SearchOption.AllDirectories))
                {
                    if (!IsRelevantWeChatDbFile(file)) continue;
                    var fi = new FileInfo(file);
                    totalBytes += fi.Length;
                    long t = fi.LastWriteTimeUtc.Ticks;
                    if (t > maxTicks) maxTicks = t;
                    count++;
                }
                return $"{count}:{totalBytes}:{maxTicks}";
            }
            catch
            {
                return string.Empty;
            }
        }

        private void ScheduleDebouncedTargetedSync(string reason)
        {
            if (_disposed || !AppServices.Settings.Current.WeChatAutoSyncEnabled) return;
            CancellationToken rootToken;
            CancellationToken debounceToken;
            TimeSpan delay;
            lock (_watcherLock)
            {
                if (_watcherCts is null || _watcherCts.IsCancellationRequested) return;
                rootToken = _watcherCts.Token;

                var now = DateTimeOffset.UtcNow;
                if (_debounceBurstStartedUtc == DateTimeOffset.MinValue)
                {
                    _debounceBurstStartedUtc = now;
                }

                // Short 1.2s quiet debounce + 2.8s max-wait cap so busy chats never starve auto-reply detection
                double elapsedMs = (now - _debounceBurstStartedUtc).TotalMilliseconds;
                double remainingCapMs = Math.Max(150, 2800 - elapsedMs);
                delay = TimeSpan.FromMilliseconds(Math.Min(1200, remainingCapMs));

                if (_debounceCts is not null)
                {
                    try { _debounceCts.Cancel(); } catch { }
                    try { _debounceCts.Dispose(); } catch { }
                }
                var debounceCts = CancellationTokenSource.CreateLinkedTokenSource(rootToken);
                _debounceCts = debounceCts;
                debounceToken = debounceCts.Token;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, debounceToken);
                    lock (_watcherLock)
                    {
                        _debounceBurstStartedUtc = DateTimeOffset.MinValue;
                    }
                    if (!AppServices.Backend.IsAuthenticated || !AppServices.Settings.Current.WeChatAutoSyncEnabled) return;

                    _lastDbFingerprint = ComputeDbStorageFingerprint(_watchedDbDir);
                    UpdateWatchStatus($"监听中：{reason}，正在自动同步已导入客户与群...");

                    var (ok, msg, report) = await SyncImportedTargetsAsync(
                        syncCustomers: true,
                        syncGroups: true,
                        isBackgroundAuto: true,
                        ct: debounceToken);

                    if (ok && report is not null)
                    {
                        int totalNew = report.CustomerMessagesInserted + report.GroupMessagesInserted;
                        UpdateWatchStatus(totalNew > 0
                            ? $"监听中 · 上次自动同步 {DateTime.Now:HH:mm}（+{totalNew} 条新消息）"
                            : BuildIdleWatchStatusText());
                    }
                    else
                    {
                        UpdateWatchStatus(BuildIdleWatchStatusText());
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("WX4-WATCH", $"自动监听同步异常：{ex.Message}");
                    UpdateWatchStatus(BuildIdleWatchStatusText());
                }
            }, debounceToken);
        }

        private string BuildIdleWatchStatusText()
        {
            string last = LastSyncAt.HasValue ? $" · 上次同步 {LastSyncAt.Value:HH:mm}" : string.Empty;
            return $"自动监听中 · 已托管 {MonitoredCustomersCount} 位客户 / {MonitoredGroupsCount} 个群{last}";
        }

        public void StopAutoSyncTimer()
        {
            lock (_watcherLock)
            {
                if (_debounceCts is not null)
                {
                    try { _debounceCts.Cancel(); } catch { }
                    _debounceCts.Dispose();
                    _debounceCts = null;
                }
                if (_dbWatcher is not null)
                {
                    try
                    {
                        _dbWatcher.EnableRaisingEvents = false;
                        _dbWatcher.Changed -= OnDbFileEvent;
                        _dbWatcher.Created -= OnDbFileEvent;
                        _dbWatcher.Renamed -= OnDbFileEvent;
                        _dbWatcher.Dispose();
                    }
                    catch { }
                    _dbWatcher = null;
                }
                if (_watcherCts is not null)
                {
                    try { _watcherCts.Cancel(); } catch { }
                    _watcherCts.Dispose();
                    _watcherCts = null;
                }
                _patrolTask = null;
            }
        }

        private WeChat4AccountDir? ResolveTargetAccount(string savedDir, bool preferMostRecentLocal = false)
        {
            var detected = WeChat4Paths.ListAccountDirs();
            if (preferMostRecentLocal && detected.Count > 1 && WeChat4Paths.FindWeixinProcesses().Count > 0)
            {
                var newest = detected[0];
                if (_activeAccount is null || newest.LastModified > _activeAccount.LastModified.AddSeconds(2))
                {
                    return newest;
                }
            }
            if (_activeAccount is not null && Directory.Exists(_activeAccount.DbStoragePath))
            {
                return _activeAccount;
            }
            if (!string.IsNullOrWhiteSpace(savedDir) && Directory.Exists(savedDir))
            {
                try
                {
                    var found = WeChat4Paths.ResolveSelectedDirs(savedDir);
                    if (found.Count > 0) return found[0];
                }
                catch { }
            }
            return detected.FirstOrDefault();
        }

        private void ReplaceActiveSnapshot(WeChat4Reader newReader, string newDir, WeChat4AccountDir account)
        {
            var oldReader = _activeReader;
            var oldDir = _activeDecryptedDir;

            _activeReader = newReader;
            _activeDecryptedDir = newDir;
            _activeAccount = account;

            PublishDirectoryTargetCache(newReader);
            PublishLiveSessionStates(newReader);
            StandaloneChatWindowPool.SyncLiveWindows(ImPlatform.WeChat, enforceCap: true);

            AppServices.Settings.Current.WeChatSyncAccountDir = account.AccountPath;
            AppServices.Settings.Save();

            oldReader?.Dispose();
            // Never delete the persistent cache directory; only clean up legacy temp directories if switching away
            if (oldDir is not null &&
                !string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase) &&
                oldDir.Contains("weixinORC_wx4_", StringComparison.OrdinalIgnoreCase))
            {
                TryCleanupDir(oldDir);
            }
        }

        private static void TryCleanupDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopAutoSyncTimer();
            bool acquired = false;
            try { acquired = _syncGate.Wait(TimeSpan.FromSeconds(2)); } catch { }
            try
            {
                var reader = _activeReader;
                _activeReader = null;
                _activeDecryptedDir = null;
                reader?.Dispose();
            }
            finally
            {
                if (acquired)
                {
                    try { _syncGate.Release(); } catch { }
                }
            }
            try { _syncGate.Dispose(); } catch { }
        }
    }

    public sealed record CachedWeChatGroupTarget(
        string Username,
        string GroupName,
        IReadOnlyDictionary<string, string> MemberMentionNames);

    public sealed record CachedWeChatContactTarget(
        string Username,
        string DisplayName,
        string Alias,
        string NickName = "");

    internal static class WeChatSyncDtoHelpers
    {
        public static string AvatarURLSafe(this WeChatSyncGroupMemberResultDto dto) => dto.AvatarUrl ?? string.Empty;
    }
}
