using System.Collections.Concurrent;
using System.Text;

namespace Client.Services.WeComDb
{
    /// <summary>
    /// Live read-only watcher &amp; snapshot service for Windows WeCom.
    /// Monitors Data directory changes, incrementally syncs via runtime bridge, detects new messages
    /// and group metadata diffs (name change, member join/leave), and supports post-send confirmation.
    /// </summary>
    public sealed class WeComSyncService : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _watchLock = new();
        private readonly object _dbSignalLock = new();
        private long _messageDbChangeGen;
        private TaskCompletionSource<long> _messageDbChangedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private WeComAccountDir? _activeAccount;
        private WeComReader? _activeReader;
        private bool _activeAccountReady;
        private readonly Dictionary<string, WeComAccountSnapshot> _loadedSnapshots = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _lastObservedMessageIdByAccount = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, (string Name, HashSet<string> Members)>> _lastGroupSnapshotsByAccount = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (long MessageId, long ServerId)> _lastVerifiedOutgoingByConv = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _liveProcessAccountIds = new(StringComparer.OrdinalIgnoreCase);
        private int _lastLiveScanPid;

        private readonly Dictionary<string, FileSystemWatcher> _watchersByAccount = new(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource? _watchCts;
        private CancellationTokenSource? _debounceCts;
        private DateTimeOffset _debounceBurstStartedUtc = DateTimeOffset.MinValue;
        private bool _wasProcessRunning;
        private volatile bool _disposed;

        internal static bool CanHotReloadUpdatedFiles(IReadOnlyCollection<string>? updatedFiles)
        {
            if (updatedFiles is null || updatedFiles.Count == 0) return true;
            foreach (string raw in updatedFiles)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string name = Path.GetFileName(raw.Trim());
                if (name.StartsWith("user", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("session", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("company", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("contact", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("group", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        public WeComAccountDir? ActiveAccount => _activeAccount;
        public WeComReader? ActiveReader => _activeReader;
        public IReadOnlyList<WeComAccountSnapshot> LoadedAccounts
        {
            get
            {
                lock (_watchLock)
                {
                    return _loadedSnapshots.Values
                        .OrderByDescending(a => a.IsPrimary)
                        .ThenByDescending(a => a.LastModified)
                        .ToList();
                }
            }
        }

        /// <summary>
        /// Returns ONLY enterprises genuinely active in the currently running WeCom session,
        /// excluding stale historical folders from previously logged-out users.
        /// </summary>
        public IReadOnlyList<WeComAccountSnapshot> LiveLoggedInAccounts
        {
            get
            {
                if (WeComPaths.GetPrimaryWXWorkPid() <= 0) return Array.Empty<WeComAccountSnapshot>();
                lock (_watchLock)
                {
                    var ordered = _loadedSnapshots.Values
                        .OrderByDescending(a => a.IsPrimary)
                        .ThenByDescending(a => a.LastModified)
                        .ToList();
                    if (_liveProcessAccountIds.Count > 0)
                    {
                        var liveOnly = ordered.Where(a => _liveProcessAccountIds.Contains(a.AccountId)).ToList();
                        if (liveOnly.Count > 0) return liveOnly;
                    }
                    return ordered;
                }
            }
        }
        public bool IsWatcherRunning
        {
            get
            {
                lock (_watchLock)
                {
                    return _watchCts is not null && !_watchCts.IsCancellationRequested;
                }
            }
        }
        public string StatusText { get; private set; } = "企业微信监听：未启动";

        public event Action<WeComEvent>? EventDetected;
        public event Action<string>? StatusChanged;
        public event Action? AccountsUpdated;
        public event Action? ImportedSelectionChanged;

        public static string MakeContactKey(string? accountId, string? userId) =>
            $"{(accountId ?? string.Empty).Trim()}|{(userId ?? string.Empty).Trim()}";

        public static string MakeGroupKey(string? accountId, string? conversationId) =>
            $"{(accountId ?? string.Empty).Trim()}|{(conversationId ?? string.Empty).Trim()}";

        public HashSet<string> GetImportedContactKeys()
        {
            lock (_watchLock)
            {
                return new HashSet<string>(
                    AppServices.Settings.Current.ImportedWeComContactKeys.Where(k => !string.IsNullOrWhiteSpace(k)),
                    StringComparer.OrdinalIgnoreCase);
            }
        }

        public HashSet<string> GetImportedGroupKeys()
        {
            lock (_watchLock)
            {
                return new HashSet<string>(
                    AppServices.Settings.Current.ImportedWeComGroupKeys.Where(k => !string.IsNullOrWhiteSpace(k)),
                    StringComparer.OrdinalIgnoreCase);
            }
        }

        public int AddImportedContactKeys(IEnumerable<string> keys)
        {
            int added = 0;
            lock (_watchLock)
            {
                var set = new HashSet<string>(AppServices.Settings.Current.ImportedWeComContactKeys, StringComparer.OrdinalIgnoreCase);
                foreach (var k in keys)
                {
                    if (!string.IsNullOrWhiteSpace(k) && set.Add(k.Trim())) added++;
                }
                if (added > 0)
                {
                    AppServices.Settings.Current.ImportedWeComContactKeys = set.ToList();
                    AppServices.Settings.Save();
                }
            }
            if (added > 0) ImportedSelectionChanged?.Invoke();
            return added;
        }

        public int RemoveImportedContactKeys(IEnumerable<string> keys)
        {
            int removed = 0;
            lock (_watchLock)
            {
                var set = new HashSet<string>(AppServices.Settings.Current.ImportedWeComContactKeys, StringComparer.OrdinalIgnoreCase);
                foreach (var k in keys)
                {
                    if (!string.IsNullOrWhiteSpace(k) && set.Remove(k.Trim())) removed++;
                }
                if (removed > 0)
                {
                    AppServices.Settings.Current.ImportedWeComContactKeys = set.ToList();
                    AppServices.Settings.Save();
                }
            }
            if (removed > 0) ImportedSelectionChanged?.Invoke();
            return removed;
        }

        public int AddImportedGroupKeys(IEnumerable<string> keys)
        {
            int added = 0;
            lock (_watchLock)
            {
                var set = new HashSet<string>(AppServices.Settings.Current.ImportedWeComGroupKeys, StringComparer.OrdinalIgnoreCase);
                foreach (var k in keys)
                {
                    if (!string.IsNullOrWhiteSpace(k) && set.Add(k.Trim())) added++;
                }
                if (added > 0)
                {
                    AppServices.Settings.Current.ImportedWeComGroupKeys = set.ToList();
                    AppServices.Settings.Save();
                }
            }
            if (added > 0) ImportedSelectionChanged?.Invoke();
            return added;
        }

        public int RemoveImportedGroupKeys(IEnumerable<string> keys)
        {
            var removedKeys = new List<string>();
            lock (_watchLock)
            {
                var set = new HashSet<string>(AppServices.Settings.Current.ImportedWeComGroupKeys, StringComparer.OrdinalIgnoreCase);
                foreach (var k in keys)
                {
                    string trimmed = k?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(trimmed) && set.Remove(trimmed))
                    {
                        removedKeys.Add(trimmed);
                    }
                }
                if (removedKeys.Count > 0)
                {
                    AppServices.Settings.Current.ImportedWeComGroupKeys = set.ToList();
                    AppServices.Settings.Save();
                }
            }
            if (removedKeys.Count > 0)
            {
                ImportedSelectionChanged?.Invoke();
            }
            return removedKeys.Count;
        }

        public WeComReader? GetReaderForAccount(string? accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return _activeReader;
            lock (_watchLock)
            {
                if (_loadedSnapshots.TryGetValue(accountId.Trim(), out var snap)) return snap.Reader;
            }
            return _activeReader;
        }

        public WeComReader? GetExactReaderForAccount(string? accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return null;
            lock (_watchLock)
            {
                return _loadedSnapshots.TryGetValue(accountId.Trim(), out var snap) ? snap.Reader : null;
            }
        }

        public bool IsSameLoggedInPersonAs(string? accountIdA, string? accountIdB)
        {
            if (string.IsNullOrWhiteSpace(accountIdA) || string.IsNullOrWhiteSpace(accountIdB)) return false;
            if (string.Equals(accountIdA.Trim(), accountIdB.Trim(), StringComparison.OrdinalIgnoreCase)) return true;

            WeComAccountSnapshot? snapA, snapB;
            lock (_watchLock)
            {
                _loadedSnapshots.TryGetValue(accountIdA.Trim(), out snapA);
                _loadedSnapshots.TryGetValue(accountIdB.Trim(), out snapB);
            }
            if (snapA is null || snapB is null) return false;

            static string NormPhone(string? s)
            {
                if (string.IsNullOrWhiteSpace(s)) return string.Empty;
                var digits = new string(s.Where(char.IsDigit).ToArray());
                return digits.Length >= 11 ? digits[^11..] : digits;
            }

            string phoneA = NormPhone(!string.IsNullOrWhiteSpace(snapA.SelfUser.Phone) ? snapA.SelfUser.Phone : snapA.SelfUser.Mobile);
            string phoneB = NormPhone(!string.IsNullOrWhiteSpace(snapB.SelfUser.Phone) ? snapB.SelfUser.Phone : snapB.SelfUser.Mobile);
            if (!string.IsNullOrEmpty(phoneA) && phoneA == phoneB) return true;

            if (!string.IsNullOrWhiteSpace(snapA.SelfUser.UnionId) &&
                string.Equals(snapA.SelfUser.UnionId, snapB.SelfUser.UnionId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string nameA = !string.IsNullOrWhiteSpace(snapA.SelfUser.RealName) ? snapA.SelfUser.RealName.Trim() : snapA.SelfUser.Name.Trim();
            string nameB = !string.IsNullOrWhiteSpace(snapB.SelfUser.RealName) ? snapB.SelfUser.RealName.Trim() : snapB.SelfUser.Name.Trim();
            if (!string.IsNullOrWhiteSpace(nameA) &&
                !string.Equals(nameA, snapA.AccountId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(nameA, nameB, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public IReadOnlyList<WeComReader> GetReadersForPerson(string? anchorAccountId)
        {
            var all = LoadedAccounts;
            if (all.Count == 0)
            {
                return _activeReader is not null ? new List<WeComReader> { _activeReader } : Array.Empty<WeComReader>();
            }

            if (string.IsNullOrWhiteSpace(anchorAccountId))
            {
                return all.Select(a => a.Reader).ToList();
            }

            var matched = all
                .Where(a => string.Equals(a.AccountId, anchorAccountId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(a.SelfUser.UserId, anchorAccountId, StringComparison.OrdinalIgnoreCase) ||
                            IsSameLoggedInPersonAs(a.AccountId, anchorAccountId))
                .Select(a => a.Reader)
                .ToList();

            if (matched.Count == 0 && _activeReader is not null)
            {
                matched.Add(_activeReader);
            }
            return matched;
        }

        public (WeComReader? Reader, WeComGroup? Group) FindGroupAcrossAccounts(string? targetId, string? preferredAccountId = null)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return (null, null);
            var readers = GetReadersForPerson(preferredAccountId);
            foreach (var r in readers)
            {
                var g = r.FindGroup(targetId);
                if (g is not null) return (r, g);
            }
            foreach (var snap in LoadedAccounts)
            {
                var g = snap.Reader.FindGroup(targetId);
                if (g is not null) return (snap.Reader, g);
            }
            return (GetReaderForAccount(preferredAccountId), null);
        }

        public (WeComReader? Reader, WeComUser? User) FindUserAcrossAccounts(string? targetId, string? preferredAccountId = null)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return (null, null);
            var readers = GetReadersForPerson(preferredAccountId);
            foreach (var r in readers)
            {
                var u = r.FindUser(targetId);
                if (u is not null) return (r, u);
            }
            foreach (var snap in LoadedAccounts)
            {
                var u = snap.Reader.FindUser(targetId);
                if (u is not null) return (snap.Reader, u);
            }
            return (GetReaderForAccount(preferredAccountId), null);
        }

        public async Task<(bool Ok, string Message)> SwitchPrimaryAccountAsync(string accountId, CancellationToken ct = default)
        {
            var dirs = WeComPaths.ListAccountDirs();
            var match = dirs.FirstOrDefault(d => string.Equals(d.AccountId, accountId, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return (false, $"未找到企业微信账号目录：{accountId}");
            }
            AppServices.Settings.Current.WeComAccountDir = match.AccountPath;
            AppServices.Settings.Save();
            var res = await EnsureAllAccountsReadyAsync(forceRefresh: true, ct);
            AttachFileWatcher();
            return res;
        }

        public async Task<(bool Ok, string Message)> EnsureAllAccountsReadyAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct);
            try
            {
                int prevCount;
                lock (_watchLock) prevCount = _loadedSnapshots.Count;
                var primaryRes = await RefreshUnlockedAsync(forceRefresh, emitEvents: false, ct);
                bool anyExtraChanged = await LoadAllAccessibleAccountsUnlockedAsync(forceRefresh, emitEvents: false, ct);
                int newCount;
                lock (_watchLock) newCount = _loadedSnapshots.Count;
                if (forceRefresh || anyExtraChanged || newCount != prevCount)
                {
                    AccountsUpdated?.Invoke();
                }
                return primaryRes;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<(bool Ok, string Message)> EnsureReadyAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct);
            try
            {
                return await RefreshUnlockedAsync(forceRefresh, emitEvents: false, ct);
            }
            finally
            {
                _gate.Release();
            }
        }

        public long CurrentMessageDbChangeGen => Interlocked.Read(ref _messageDbChangeGen);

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

        private async Task<bool> WaitForMessageDbChangeAsync(long seenGen, int maxWaitMs, CancellationToken ct)
        {
            Task<long> waitTask;
            lock (_dbSignalLock)
            {
                if (Interlocked.Read(ref _messageDbChangeGen) > seenGen) return true;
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
        /// Ensures WeCom FileSystemWatchers are active and captures the pre-send <c>MAX(message_id)</c> watermark
        /// across loaded accounts (or strictly <paramref name="accountId"/> when provided) for <paramref name="conversationId"/>.
        /// </summary>
        public async Task<(bool DbReady, long MaxMessageId, long DbChangeGen)> CaptureDeliveryWatermarkAsync(
            string conversationId,
            CancellationToken ct = default,
            string? accountId = null)
        {
            StartWatching();
            long gen = CurrentMessageDbChangeGen;
            if (string.IsNullOrWhiteSpace(conversationId)) return (false, 0, gen);

            if (!await _gate.WaitAsync(TimeSpan.FromSeconds(3), ct)) return (false, 0, CurrentMessageDbChangeGen);
            try
            {
                await SyncMessagesOnlyForVerificationUnlockedAsync(accountId, ct);
                var (anyReady, maxId) = CaptureWatermarkFromLoadedAccounts(conversationId, accountId);
                return (anyReady, maxId, CurrentMessageDbChangeGen);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return (false, 0, CurrentMessageDbChangeGen);
            }
            finally
            {
                _gate.Release();
            }
        }

        internal IReadOnlyList<WeComAccountSnapshot> GetScopedAccountsForVerification(string? accountId)
        {
            var all = LoadedAccounts;
            if (string.IsNullOrWhiteSpace(accountId)) return all;
            string clean = accountId.Trim();
            return all.Where(a => string.Equals(a.AccountId, clean, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        internal (bool DbReady, long MaxMessageId) CaptureWatermarkFromLoadedAccounts(
            string conversationId,
            string? accountId = null)
        {
            if (string.IsNullOrWhiteSpace(conversationId)) return (false, 0);
            long maxId = 0;
            bool anyReady = false;
            foreach (var snap in GetScopedAccountsForVerification(accountId))
            {
                anyReady = true;
                long id = snap.Reader.GetLatestConversationMessageId(conversationId);
                if (id > maxId) maxId = id;
            }
            return (anyReady, maxId);
        }

        /// <summary>
        /// Unified event-driven post-send confirmation for WeCom: wakes immediately when <c>FileSystemWatcher</c>
        /// detects data-directory modification, verifies strictly against <paramref name="minExclusiveMessageId"/>,
        /// optionally invokes <paramref name="tryResendIfStuckAsync"/> if unsent text remains in the input box,
        /// and enforces a hard timeout so unpersisted sends never report fake success.
        /// </summary>
        public async Task<(bool Confirmed, bool DbReadable, string Detail)> VerifyOutgoingMessageDeliveredAsync(
            string conversationId,
            string expectedText,
            DateTimeOffset sentWindowStartUtc,
            long minExclusiveMessageId = 0,
            long initialDbChangeGen = 0,
            Func<Task<bool>>? tryResendIfStuckAsync = null,
            int maxWaitMs = 5000,
            CancellationToken ct = default,
            string? accountId = null,
            IReadOnlyList<string>? alternateExpectedTexts = null)
        {
            if (string.IsNullOrWhiteSpace(conversationId))
            {
                return (false, false, "缺少企微会话标识，无法进行本地聊天记录确权");
            }

            _lastVerifiedOutgoingByConv.TryRemove(conversationId, out _);
            StartWatching();
            long minUnix = Math.Max(0, sentWindowStartUtc.ToUnixTimeSeconds() - (minExclusiveMessageId > 0 ? 3 : 5));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long seenGen = initialDbChangeGen > 0 ? initialDbChangeGen : CurrentMessageDbChangeGen;
            bool triedResend = false;
            bool everReadable = minExclusiveMessageId > 0 || GetScopedAccountsForVerification(accountId).Count > 0;
            int deadlineMs = Math.Max(2000, maxWaitMs);
            int checkIndex = 0;

            while (sw.ElapsedMilliseconds < deadlineMs)
            {
                int remaining = deadlineMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 40) break;

                int waitCap = Math.Min(remaining, checkIndex < 2 ? 600 : 900);
                bool wokeByFsw;
                try
                {
                    wokeByFsw = await WaitForMessageDbChangeAsync(seenGen, waitCap, ct);
                }
                catch (OperationCanceledException)
                {
                    return (false, everReadable, "企微本地聊天记录确权已取消");
                }

                if (wokeByFsw)
                {
                    try { await Task.Delay(65, ct); }
                    catch (OperationCanceledException) { return (false, everReadable, "企微本地聊天记录确权已取消"); }
                }

                seenGen = CurrentMessageDbChangeGen;
                checkIndex++;

                if (await _gate.WaitAsync(TimeSpan.FromSeconds(3), ct))
                {
                    try
                    {
                        await SyncMessagesOnlyForVerificationUnlockedAsync(accountId, ct);
                        var (matchedNow, hadAccountReader) = TryMatchOutgoingInLoadedAccounts(
                            conversationId, expectedText, minUnix, minExclusiveMessageId, accountId);
                        if (!matchedNow && alternateExpectedTexts is { Count: > 0 })
                        {
                            foreach (string altExpected in alternateExpectedTexts)
                            {
                                if (string.IsNullOrWhiteSpace(altExpected)) continue;
                                var (altMatched, altHadReader) = TryMatchOutgoingInLoadedAccounts(
                                    conversationId, altExpected, minUnix, minExclusiveMessageId, accountId);
                                if (altHadReader) hadAccountReader = true;
                                if (altMatched)
                                {
                                    matchedNow = true;
                                    break;
                                }
                            }
                        }
                        if (hadAccountReader) everReadable = true;
                        if (matchedNow)
                        {
                            string triggerSrc = wokeByFsw ? "文件监听即时唤醒" : "兜底复检";
                            return (true, true, $"已通过企微本地聊天记录确权（{triggerSrc}，第 {checkIndex} 次，耗时 {sw.ElapsedMilliseconds} ms）");
                        }
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }

                // Local-state-driven recovery: only after >=2 checks and ~1.15s confirm the message never landed
                if (!triedResend && tryResendIfStuckAsync is not null && checkIndex >= 2 && sw.ElapsedMilliseconds >= 1150)
                {
                    triedResend = true;
                    try
                    {
                        bool resent = await tryResendIfStuckAsync();
                        if (resent)
                        {
                            seenGen = CurrentMessageDbChangeGen;
                            deadlineMs = Math.Max(deadlineMs, (int)sw.ElapsedMilliseconds + 3200);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return (false, everReadable, "企微本地聊天记录确权已取消");
                    }
                    catch (Exception ex)
                    {
                        AppServices.Logs.Warn("WECOM-RPA", $"企微补点发送检测异常：{ex.Message}");
                    }
                }
            }

            return everReadable
                ? (false, true, $"{sw.ElapsedMilliseconds} ms 内未在企微本地聊天记录中检测到本次发出的新消息（已判定发送失败，拒绝虚报成功）")
                : (false, false, "当前无法读取企微本地聊天记录，未能完成发送落库确权");
        }

        public (long MessageId, long ServerId)? ConsumeLastVerifiedOutgoingRow(string? conversationId)
        {
            if (string.IsNullOrWhiteSpace(conversationId)) return null;
            return _lastVerifiedOutgoingByConv.TryRemove(conversationId, out var row) ? row : null;
        }

        internal (bool Matched, bool HadAccountReader) TryMatchOutgoingInLoadedAccounts(
            string conversationId,
            string expectedText,
            long minUnix,
            long minExclusiveMessageId,
            string? accountId = null)
        {
            bool hadAccountReader = false;
            foreach (var snap in GetScopedAccountsForVerification(accountId))
            {
                hadAccountReader = true;
                if (snap.Reader.HasRecentOutgoingMessageMatching(conversationId, expectedText, minUnix, minExclusiveMessageId))
                {
                    var matched = FindEarliestMatchingWeComOutgoingMessage(
                        snap.Reader, conversationId, expectedText, minUnix, minExclusiveMessageId);
                    if (matched is not null)
                    {
                        _lastVerifiedOutgoingByConv[conversationId] = (matched.MessageId, matched.ServerId);
                    }
                    return (true, true);
                }
            }
            return (false, hadAccountReader);
        }

        private static WeComMessage? FindEarliestMatchingWeComOutgoingMessage(
            WeComReader reader,
            string conversationId,
            string expectedText,
            long minUnix,
            long minExclusiveMessageId)
        {
            string expectedNorm = NormalizeWeComTextForMatch(expectedText);
            string probe = expectedNorm.Length > 24 ? expectedNorm[..24] : expectedNorm;
            var convMsgs = reader.ReadConversationMessages(conversationId, 15);

            foreach (var m in convMsgs)
            {
                if (!m.IsOutgoing) continue;
                if (minExclusiveMessageId > 0)
                {
                    if (m.MessageId <= minExclusiveMessageId) continue;
                }
                else if (m.SendTime > 0 && m.SendTime < minUnix)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(expectedNorm))
                {
                    if (m.Kind is "system" or "unknown") continue;
                    return m;
                }

                string actualNorm = NormalizeWeComTextForMatch(m.Content);
                if (actualNorm.Length == 0) continue;
                if (actualNorm.Equals(expectedNorm, StringComparison.OrdinalIgnoreCase) ||
                    (probe.Length >= 5 && actualNorm.Contains(probe, StringComparison.OrdinalIgnoreCase)) ||
                    (expectedNorm.Length >= 8 && expectedNorm.Contains(actualNorm, StringComparison.OrdinalIgnoreCase) && actualNorm.Length >= Math.Min(12, expectedNorm.Length)))
                {
                    return m;
                }
            }

            return null;
        }

        private static string NormalizeWeComTextForMatch(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (!char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        public void StartWatching()
        {
            CancellationToken token;
            lock (_watchLock)
            {
                if (_disposed || (_watchCts is not null && !_watchCts.IsCancellationRequested)) return;
                var cts = new CancellationTokenSource();
                _watchCts = cts;
                token = cts.Token;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await EnsureAllAccountsReadyAsync(forceRefresh: true, ct: token);
                    AttachFileWatcher();
                    _wasProcessRunning = WeComPaths.FindWXWorkProcesses().Count > 0;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("WECOM", $"企业微信监听初始化异常（将继续周期巡检）：{ex.Message}");
                }

                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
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
                        bool runningNow = WeComPaths.FindWXWorkProcesses().Count > 0;
                        if (_wasProcessRunning && !runningNow)
                        {
                            _wasProcessRunning = false;
                            lock (_watchLock)
                            {
                                _liveProcessAccountIds.Clear();
                                _lastLiveScanPid = 0;
                            }
                            UpdateStatus("企业微信进程已退出（离线缓存可用）");
                            EventDetected?.Invoke(new WeComEvent
                            {
                                EventKind = "logout",
                                AccountId = _activeAccount?.AccountId ?? string.Empty
                            });
                            continue;
                        }
                        bool justRestarted = !_wasProcessRunning && runningNow;
                        _wasProcessRunning = runningNow;

                        if (!runningNow) continue;
                        if (justRestarted)
                        {
                            // Wait briefly for WeCom to finish initializing local storage after restart
                            await Task.Delay(1500, token);
                            _activeAccountReady = false;
                        }

                        await _gate.WaitAsync(token);
                        try
                        {
                            // Detect active account switch or unattached watcher
                            var newest = ResolveTargetAccount();
                            if (newest is not null &&
                                (_activeAccount is null ||
                                 justRestarted ||
                                 (!string.Equals(newest.AccountId, _activeAccount.AccountId, StringComparison.OrdinalIgnoreCase) &&
                                  newest.LastModified > _activeAccount.LastModified.AddSeconds(2))))
                            {
                                _activeAccount = newest;
                                _activeAccountReady = false;
                                AttachFileWatcher();
                            }

                            await RefreshUnlockedAsync(forceRefresh: justRestarted, emitEvents: !justRestarted, token);
                            bool extraUpdated = await LoadAllAccessibleAccountsUnlockedAsync(
                                forceRefresh: justRestarted,
                                emitEvents: !justRestarted,
                                token);
                            if (justRestarted || extraUpdated)
                            {
                                AttachFileWatcher();
                                AccountsUpdated?.Invoke();
                            }
                        }
                        finally
                        {
                            _gate.Release();
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        AppServices.Logs.Warn("WECOM", $"企业微信监听巡检异常（将继续下次巡检）：{ex.Message}");
                    }
                }
            }, token);
        }

        public void StopWatching()
        {
            lock (_watchLock)
            {
                try { _debounceCts?.Cancel(); _debounceCts?.Dispose(); } catch { }
                _debounceCts = null;
                _debounceBurstStartedUtc = DateTimeOffset.MinValue;
                DetachFileWatcher();
                try { _watchCts?.Cancel(); _watchCts?.Dispose(); } catch { }
                _watchCts = null;
            }
            UpdateStatus("企业微信监听：已停止");
        }

        private void AttachFileWatcher()
        {
            lock (_watchLock)
            {
                var desiredPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (_activeAccount is not null && Directory.Exists(_activeAccount.DataPath))
                {
                    desiredPaths[_activeAccount.AccountId] = _activeAccount.DataPath;
                }
                foreach (var snap in _loadedSnapshots.Values)
                {
                    string dataDir = Path.Combine(snap.AccountPath, "Data");
                    if (Directory.Exists(dataDir))
                    {
                        desiredPaths[snap.AccountId] = dataDir;
                    }
                }

                // Remove obsolete watchers
                foreach (string existingKey in _watchersByAccount.Keys.ToList())
                {
                    if (!desiredPaths.ContainsKey(existingKey))
                    {
                        DisposeSingleWatcher(_watchersByAccount[existingKey]);
                        _watchersByAccount.Remove(existingKey);
                    }
                }

                // Add watchers for every loaded enterprise Data dir so bound non-primary enterprises stay real-time!
                foreach (var (accId, dataPath) in desiredPaths)
                {
                    if (_watchersByAccount.ContainsKey(accId)) continue;
                    try
                    {
                        var fsw = new FileSystemWatcher(dataPath)
                        {
                            IncludeSubdirectories = false,
                            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                            Filter = "*.*",
                            EnableRaisingEvents = true
                        };
                        fsw.Changed += OnDataFileChanged;
                        fsw.Created += OnDataFileChanged;
                        fsw.Renamed += OnDataFileChanged;
                        _watchersByAccount[accId] = fsw;
                    }
                    catch { }
                }
            }
        }

        private void DetachFileWatcher()
        {
            foreach (var fsw in _watchersByAccount.Values)
            {
                DisposeSingleWatcher(fsw);
            }
            _watchersByAccount.Clear();
        }

        private void DisposeSingleWatcher(FileSystemWatcher fsw)
        {
            try
            {
                fsw.EnableRaisingEvents = false;
                fsw.Changed -= OnDataFileChanged;
                fsw.Created -= OnDataFileChanged;
                fsw.Renamed -= OnDataFileChanged;
                fsw.Dispose();
            }
            catch { }
        }

        private void OnDataFileChanged(object sender, FileSystemEventArgs e)
        {
            string name = (e.Name ?? string.Empty).ToLowerInvariant();
            string ext = Path.GetExtension(name);
            if (ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".mp4" or ".mov"
                or ".tmp" or ".log" or ".ini" or ".json" or ".txt" or ".lnk")
            {
                return;
            }

            SignalMessageDbChanged();

            CancellationToken token;
            int delayMs;
            var nowUtc = DateTimeOffset.UtcNow;
            lock (_watchLock)
            {
                if (_watchCts is null || _watchCts.IsCancellationRequested) return;
                if (_debounceBurstStartedUtc == DateTimeOffset.MinValue)
                {
                    _debounceBurstStartedUtc = nowUtc;
                }
                double burstElapsedMs = (nowUtc - _debounceBurstStartedUtc).TotalMilliseconds;
                if (burstElapsedMs >= 450)
                {
                    // Cap burst starvation: allow the already-scheduled debounce tick to run immediately
                    return;
                }
                try { _debounceCts?.Cancel(); _debounceCts?.Dispose(); } catch { }
                var linked = CancellationTokenSource.CreateLinkedTokenSource(_watchCts.Token);
                _debounceCts = linked;
                token = linked.Token;
                delayMs = Math.Clamp((int)(450 - burstElapsedMs), 60, 180);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, token);
                    lock (_watchLock)
                    {
                        _debounceBurstStartedUtc = DateTimeOffset.MinValue;
                    }
                    await _gate.WaitAsync(token);
                    try
                    {
                        await RefreshUnlockedAsync(forceRefresh: false, emitEvents: true, token);
                        await LoadAllAccessibleAccountsUnlockedAsync(forceRefresh: false, emitEvents: true, token);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("WECOM", $"企业微信实时变化处理异常：{ex.Message}");
                }
            }, token);
        }

        private WeComAccountDir? ResolveTargetAccount()
        {
            string configured = AppServices.Settings.Current.WeComAccountDir;
            var dirs = WeComPaths.ListAccountDirs(string.IsNullOrWhiteSpace(configured) ? null : configured);
            if (dirs.Count == 0 && !string.IsNullOrWhiteSpace(configured))
            {
                dirs = WeComPaths.ListAccountDirs();
            }
            return dirs.FirstOrDefault();
        }

        /// <summary>
        /// Lightweight scoped sync for outbound delivery watermark capture &amp; WAL confirmation:
        /// syncs ONLY the target account's changed DB files with <c>IncludeSnapshot = false</c>
        /// so post-send confirmation avoids full user/group JSON serialization and unrelated enterprises.
        /// Falls back to full load only if the account has no active reader yet.
        /// </summary>
        private async Task SyncMessagesOnlyForVerificationUnlockedAsync(string? accountId, CancellationToken ct)
        {
            var scoped = GetScopedAccountsForVerification(accountId);
            if (scoped.Count == 0)
            {
                await RefreshUnlockedAsync(forceRefresh: false, emitEvents: false, ct);
                await LoadAllAccessibleAccountsUnlockedAsync(forceRefresh: false, emitEvents: false, ct);
                return;
            }

            var reqAccounts = scoped
                .Select(s => new WeComSyncAcctReq
                {
                    AccountId = s.AccountId,
                    DataDir = s.Reader.DataPath,
                    CacheDir = s.Reader.CachePath,
                })
                .ToList();

            await Task.Run(() =>
            {
                _ = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
                {
                    Accounts = reqAccounts,
                    UseKeyCache = true,
                    ProbeLiveOnly = false,
                    IncludeSnapshot = false,
                    Retries = 2,
                }, ct);
            }, ct);
        }

        private Task<(bool Ok, string Message)> RefreshUnlockedAsync(bool forceRefresh, bool emitEvents, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                var account = ResolveTargetAccount();
                if (account is null)
                {
                    UpdateStatus("企业微信：未检测到本地数据目录");
                    return (false, "未检测到本机企业微信数据目录。");
                }

                bool switchedAccount = _activeAccount is null ||
                                       !string.Equals(_activeAccount.AccountId, account.AccountId, StringComparison.OrdinalIgnoreCase);
                if (switchedAccount)
                {
                    _activeAccount = account;
                    _activeAccountReady = false;
                }

                if (!forceRefresh && !switchedAccount && _activeReader is not null && _activeAccountReady)
                {
                    var chk = OcrFrameRuntimeBridge.WeComCheckDelta(new WeComCheckDeltaReq
                    {
                        AccountId = account.AccountId,
                        DataDir = account.DataPath,
                        CacheDir = account.CachePath,
                        UseKeyCache = true,
                    }, ct);
                    if (!chk.Ok || !chk.KeyFound)
                    {
                        _activeAccountReady = false;
                        string reason = chk.AccessDenied
                            ? "企业微信访问权限不足，请以管理员身份运行。"
                            : "未能连接到运行中的企业微信实例，请确认电脑端企业微信已登录运行。";
                        UpdateStatus($"企业微信：{reason}");
                        return (false, reason);
                    }
                    if (!chk.Changed)
                    {
                        return (true, $"企业微信已就绪（{account.AccountId}）");
                    }

                    // Hot message-only reload fast path: sync changed DBs without serializing full user/group snapshots.
                    // If ONLY message/file DBs changed (no user/session/company metadata change), keep _activeReader alive!
                    var hotSnap = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
                    {
                        Accounts =
                        [
                            new WeComSyncAcctReq
                            {
                                AccountId = account.AccountId,
                                DataDir = account.DataPath,
                                CacheDir = account.CachePath,
                            }
                        ],
                        UseKeyCache = true,
                        ProbeLiveOnly = false,
                        IncludeSnapshot = false,
                        Retries = 2,
                    }, ct);
                    var hotAcc = hotSnap.Results.FirstOrDefault();
                    if (hotSnap.Ok && hotAcc is { KeyFound: true, Ok: true } &&
                        CanHotReloadUpdatedFiles(hotAcc.Updated))
                    {
                        EmitIncrementalChangesForReader(account.AccountId, _activeReader, emitEvents, hotReloadOnly: true);
                        return (true, StatusText);
                    }
                }

                var prevReader = _activeReader;
                _activeReader = null;

                WeComSyncResp snap;
                try
                {
                    snap = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
                    {
                        Accounts =
                        [
                            new WeComSyncAcctReq
                            {
                                AccountId = account.AccountId,
                                DataDir = account.DataPath,
                                CacheDir = account.CachePath,
                            }
                        ],
                        UseKeyCache = true,
                        ProbeLiveOnly = false,
                        IncludeSnapshot = true,
                        Retries = 3,
                    }, ct);
                }
                catch
                {
                    RemoveSnapshotIfReaderMatches(account.AccountId, prevReader);
                    try { prevReader?.Dispose(); } catch { }
                    throw;
                }

                var accRes = snap.Results.FirstOrDefault();
                if (!snap.Ok || accRes is null || !accRes.KeyFound)
                {
                    RemoveSnapshotIfReaderMatches(account.AccountId, prevReader);
                    try { prevReader?.Dispose(); } catch { }
                    _activeAccountReady = false;
                    string reason = snap.AccessDenied
                        ? "企业微信访问权限不足，请以管理员身份运行。"
                        : "未能连接到运行中的企业微信实例，请确认电脑端企业微信已登录运行。";
                    UpdateStatus($"企业微信：{reason}");
                    return (false, reason);
                }

                if (!accRes.Ok)
                {
                    RemoveSnapshotIfReaderMatches(account.AccountId, prevReader);
                    try { prevReader?.Dispose(); } catch { }
                    _activeAccountReady = false;
                    UpdateStatus("企业微信：同步本地数据失败");
                    return (false, "企业微信本地数据同步失败，请稍后重试。");
                }

                _activeAccountReady = true;
                WeComReader reader;
                try
                {
                    reader = new WeComReader(accRes, account.AccountId, account.AccountPath, account.DataPath);
                }
                catch
                {
                    RemoveSnapshotIfReaderMatches(account.AccountId, prevReader);
                    try { prevReader?.Dispose(); } catch { }
                    throw;
                }

                _activeReader = reader;
                if (WeComPaths.GetPrimaryWXWorkPid() > 0)
                {
                    lock (_watchLock) _liveProcessAccountIds.Add(account.AccountId);
                }
                UpsertSnapshot(account, reader, isPrimary: true);
                if (prevReader is not null && !ReferenceEquals(prevReader, reader))
                {
                    try { prevReader.Dispose(); } catch { }
                }
                StandaloneChatWindowPool.SyncLiveWindows(ImPlatform.WeCom, enforceCap: true);

                EmitIncrementalChangesForReader(account.AccountId, reader, emitEvents);

                string label = $"{reader.SelfCorpName} · {reader.SelfUser?.DisplayName ?? account.AccountId}";
                UpdateStatus($"企业微信在线 · {label}（{reader.Users.Count} 联系人 / {reader.Groups.Count} 群）");
                AccountsUpdated?.Invoke();
                return (true, StatusText);
            }, ct);
        }

        internal void EmitIncrementalChangesForReader(
            string accountId,
            WeComReader reader,
            bool emitEvents,
            bool hotReloadOnly = false)
        {
            if (!_lastObservedMessageIdByAccount.TryGetValue(accountId, out long lastMsgId) || lastMsgId <= 0)
            {
                _lastObservedMessageIdByAccount[accountId] = reader.GetLatestMessageId();
                CaptureGroupSnapshots(accountId, reader, emitDiffs: false);
                return;
            }

            if (!emitEvents)
            {
                // Do NOT advance _lastObservedMessageIdByAccount during silent refreshes (health checks / outbound WAL checks),
                // otherwise incoming customer messages arriving in that window would be permanently swallowed!
                return;
            }

            var newMsgs = reader.ReadMessagesAfter(lastMsgId, 200);
            foreach (var m in newMsgs)
            {
                if (m.MessageId > lastMsgId) lastMsgId = m.MessageId;
                EventDetected?.Invoke(new WeComEvent
                {
                    EventKind = "message",
                    AccountId = accountId,
                    Message = m,
                    ConversationId = m.ConversationId,
                    RoomId = m.IsGroup ? m.PeerId : string.Empty
                });
            }
            _lastObservedMessageIdByAccount[accountId] = lastMsgId;
            if (!hotReloadOnly)
            {
                CaptureGroupSnapshots(accountId, reader, emitDiffs: true);
            }
        }

        private Task<bool> LoadAllAccessibleAccountsUnlockedAsync(bool forceRefresh, bool emitEvents, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                bool anyUpdated = false;
                var allDirs = WeComPaths.ListAccountDirs();
                if (allDirs.Count == 0) return false;

                var allSpecs = allDirs
                    .Select(d => new WeComSyncAcctReq
                    {
                        AccountId = d.AccountId,
                        DataDir = d.DataPath,
                        CacheDir = d.CachePath,
                    })
                    .ToList();

                int livePid = WeComPaths.GetPrimaryWXWorkPid();
                if (livePid > 0 && (livePid != _lastLiveScanPid || forceRefresh))
                {
                    // Live session probe to identify active enterprises in running WeCom
                    var liveSnap = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
                    {
                        Accounts = allSpecs,
                        UseKeyCache = false,
                        ProbeLiveOnly = true,
                        IncludeSnapshot = false,
                        Retries = 1,
                    }, ct);
                    var liveIds = liveSnap.Results.Where(a => a.LiveInProcess).Select(a => a.AccountId).ToList();
                    lock (_watchLock)
                    {
                        if (livePid != _lastLiveScanPid || liveIds.Count > 0)
                        {
                            _liveProcessAccountIds.Clear();
                            foreach (string id in liveIds) _liveProcessAccountIds.Add(id);
                        }
                        _lastLiveScanPid = livePid;
                    }
                }
                else if (livePid <= 0)
                {
                    lock (_watchLock)
                    {
                        _liveProcessAccountIds.Clear();
                        _lastLiveScanPid = 0;
                    }
                }

                foreach (var dir in allDirs)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_activeAccount is not null &&
                        string.Equals(dir.AccountId, _activeAccount.AccountId, StringComparison.OrdinalIgnoreCase) &&
                        _activeReader is not null)
                    {
                        UpsertSnapshot(dir, _activeReader, isPrimary: true);
                        continue;
                    }

                    WeComAccountSnapshot? existing;
                    lock (_watchLock) _loadedSnapshots.TryGetValue(dir.AccountId, out existing);

                    if (!forceRefresh && existing is not null)
                    {
                        var chk = OcrFrameRuntimeBridge.WeComCheckDelta(new WeComCheckDeltaReq
                        {
                            AccountId = dir.AccountId,
                            DataDir = dir.DataPath,
                            CacheDir = dir.CachePath,
                            UseKeyCache = true,
                        }, ct);
                        if (!chk.Ok || !chk.KeyFound) continue;
                        if (!chk.Changed)
                        {
                            existing.IsPrimary = false;
                            continue;
                        }

                        // Hot message-only reload for secondary enterprise accounts too
                        var hotSnap = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
                        {
                            Accounts =
                            [
                                new WeComSyncAcctReq
                                {
                                    AccountId = dir.AccountId,
                                    DataDir = dir.DataPath,
                                    CacheDir = dir.CachePath,
                                }
                            ],
                            UseKeyCache = true,
                            ProbeLiveOnly = false,
                            IncludeSnapshot = false,
                            Retries = 2,
                        }, ct);
                        var hotAcc = hotSnap.Results.FirstOrDefault();
                        if (hotSnap.Ok && hotAcc is { KeyFound: true, Ok: true } &&
                            CanHotReloadUpdatedFiles(hotAcc.Updated))
                        {
                            existing.IsPrimary = false;
                            EmitIncrementalChangesForReader(dir.AccountId, existing.Reader, emitEvents, hotReloadOnly: true);
                            continue;
                        }
                    }

                    if (existing is not null)
                    {
                        lock (_watchLock) _loadedSnapshots.Remove(dir.AccountId);
                        try { existing.Reader.Dispose(); } catch { }
                    }

                    var syncSnap = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
                    {
                        Accounts =
                        [
                            new WeComSyncAcctReq
                            {
                                AccountId = dir.AccountId,
                                DataDir = dir.DataPath,
                                CacheDir = dir.CachePath,
                            }
                        ],
                        UseKeyCache = true,
                        ProbeLiveOnly = false,
                        IncludeSnapshot = true,
                        Retries = 2,
                    }, ct);
                    var accRes = syncSnap.Results.FirstOrDefault();
                    if (!syncSnap.Ok || accRes is null || !accRes.KeyFound || !accRes.Ok) continue;

                    var reader = new WeComReader(accRes, dir.AccountId, dir.AccountPath, dir.DataPath);
                    if (livePid > 0 && existing is not null)
                    {
                        lock (_watchLock) _liveProcessAccountIds.Add(dir.AccountId);
                    }
                    UpsertSnapshot(dir, reader, isPrimary: false);
                    EmitIncrementalChangesForReader(dir.AccountId, reader, emitEvents);
                    anyUpdated = true;
                }
                return anyUpdated;
            }, ct);
        }

        internal bool RemoveSnapshotIfReaderMatches(string accountId, WeComReader? expectedReader)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_watchLock)
            {
                if (_loadedSnapshots.TryGetValue(accountId, out var existing) &&
                    (expectedReader is null || ReferenceEquals(existing.Reader, expectedReader)))
                {
                    return _loadedSnapshots.Remove(accountId);
                }
                return false;
            }
        }

        internal void UpsertSnapshot(WeComAccountDir account, WeComReader reader, bool isPrimary)
        {
            lock (_watchLock)
            {
                if (isPrimary)
                {
                    foreach (var s in _loadedSnapshots.Values) s.IsPrimary = false;
                }
                _loadedSnapshots[account.AccountId] = new WeComAccountSnapshot
                {
                    AccountId = account.AccountId,
                    AccountPath = account.AccountPath,
                    CorpId = reader.SelfCorpId,
                    CorpName = reader.SelfCorpName,
                    CorpLogoUrl = reader.SelfCorpLogoUrl,
                    SelfUser = reader.SelfUser ?? new WeComUser { UserId = account.AccountId, Name = account.AccountId },
                    Reader = reader,
                    IsPrimary = isPrimary,
                    LastModified = account.LastModified
                };
            }
        }

        private void CaptureGroupSnapshots(string accountId, WeComReader reader, bool emitDiffs)
        {
            if (!_lastGroupSnapshotsByAccount.TryGetValue(accountId, out var accountSnaps))
            {
                accountSnaps = new Dictionary<string, (string Name, HashSet<string> Members)>(StringComparer.OrdinalIgnoreCase);
                _lastGroupSnapshotsByAccount[accountId] = accountSnaps;
            }

            foreach (var grp in reader.Groups)
            {
                var curMembers = grp.Members.Select(m => m.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                string curName = grp.DisplayName;

                if (accountSnaps.TryGetValue(grp.ConversationId, out var prev))
                {
                    if (emitDiffs)
                    {
                        if (!string.IsNullOrWhiteSpace(prev.Name) &&
                            !string.IsNullOrWhiteSpace(curName) &&
                            !string.Equals(prev.Name, curName, StringComparison.Ordinal))
                        {
                            EventDetected?.Invoke(new WeComEvent
                            {
                                EventKind = "group_name_changed",
                                AccountId = reader.AccountId,
                                ConversationId = grp.ConversationId,
                                RoomId = grp.RoomId,
                                OldGroupName = prev.Name,
                                NewGroupName = curName
                            });
                        }

                        var joined = curMembers.Except(prev.Members, StringComparer.OrdinalIgnoreCase).ToList();
                        if (joined.Count > 0)
                        {
                            EventDetected?.Invoke(new WeComEvent
                            {
                                EventKind = "group_member_joined",
                                AccountId = reader.AccountId,
                                ConversationId = grp.ConversationId,
                                RoomId = grp.RoomId,
                                MemberIds = joined
                            });
                        }

                        var left = prev.Members.Except(curMembers, StringComparer.OrdinalIgnoreCase).ToList();
                        if (left.Count > 0)
                        {
                            EventDetected?.Invoke(new WeComEvent
                            {
                                EventKind = "group_member_left",
                                AccountId = reader.AccountId,
                                ConversationId = grp.ConversationId,
                                RoomId = grp.RoomId,
                                MemberIds = left
                            });
                        }
                    }
                }

                accountSnaps[grp.ConversationId] = (curName, curMembers);
            }
        }

        private void UpdateStatus(string status)
        {
            StatusText = status;
            StatusChanged?.Invoke(status);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopWatching();
            bool acquired = false;
            try { acquired = _gate.Wait(TimeSpan.FromSeconds(2)); } catch { }
            try
            {
                lock (_watchLock)
                {
                    foreach (var snap in _loadedSnapshots.Values)
                    {
                        try { snap.Reader.Dispose(); } catch { }
                    }
                    _loadedSnapshots.Clear();
                }
                _activeReader = null;
            }
            finally
            {
                if (acquired)
                {
                    try { _gate.Release(); } catch { }
                }
            }
            try { _gate.Dispose(); } catch { }
        }
    }
}
