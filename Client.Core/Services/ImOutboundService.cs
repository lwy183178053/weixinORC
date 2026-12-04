using System.Diagnostics;
using Client.Models;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;

namespace Client.Services
{
    public enum ImPlatform
    {
        WeChat,
        WeCom
    }

    public enum ImOutboundPriority
    {
        High = 0,   // IM platform downlink (highest priority, always preempts queued local tasks)
        Normal = 1, // Manual chat sends & local AI group auto-reply
        Low = 2     // Speculative pre-open & background maintenance
    }

    /// <summary>
    /// Cancellation-safe, strictly-prioritized async mutex for the single Windows desktop RPA surface.
    /// Ensures IM downlink commands always run ahead of queued local auto-replies and speculative pre-opens.
    /// </summary>
    internal sealed class PriorityAsyncGate
    {
        private sealed class Waiter
        {
            public TaskCompletionSource<bool> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationTokenRegistration Reg;
            public bool Completed;
        }

        private readonly object _lock = new();
        private readonly LinkedList<Waiter> _high = new();
        private readonly LinkedList<Waiter> _normal = new();
        private readonly LinkedList<Waiter> _low = new();
        private bool _held;

        public bool IsBusy
        {
            get { lock (_lock) return _held; }
        }

        public bool HasPendingHighPriority
        {
            get { lock (_lock) return _high.Count > 0; }
        }

        public bool TryEnterImmediate()
        {
            lock (_lock)
            {
                if (_held || _high.Count > 0 || _normal.Count > 0) return false;
                _held = true;
                return true;
            }
        }

        public Task WaitAsync(ImOutboundPriority priority, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);

            Waiter waiter;
            LinkedList<Waiter> queue;
            LinkedListNode<Waiter> node;
            lock (_lock)
            {
                if (!_held)
                {
                    _held = true;
                    return Task.CompletedTask;
                }

                waiter = new Waiter();
                queue = priority switch
                {
                    ImOutboundPriority.High => _high,
                    ImOutboundPriority.Low => _low,
                    _ => _normal
                };
                node = queue.AddLast(waiter);
            }

            if (ct.CanBeCanceled)
            {
                var reg = ct.Register(() =>
                {
                    bool cancelled = false;
                    lock (_lock)
                    {
                        if (!waiter.Completed)
                        {
                            waiter.Completed = true;
                            if (node.List == queue) queue.Remove(node);
                            cancelled = true;
                        }
                    }
                    if (cancelled) waiter.Tcs.TrySetCanceled(ct);
                });
                bool alreadyDone;
                lock (_lock)
                {
                    waiter.Reg = reg;
                    alreadyDone = waiter.Completed;
                }
                if (alreadyDone)
                {
                    try { reg.Dispose(); } catch { }
                }
            }

            return waiter.Tcs.Task;
        }

        public void Release()
        {
            Waiter? next = null;
            lock (_lock)
            {
                while (true)
                {
                    LinkedList<Waiter>? q = _high.Count > 0 ? _high
                        : (_normal.Count > 0 ? _normal : (_low.Count > 0 ? _low : null));
                    if (q is null)
                    {
                        _held = false;
                        return;
                    }
                    var cand = q.First!.Value;
                    q.RemoveFirst();
                    if (cand.Completed) continue;
                    cand.Completed = true;
                    next = cand;
                    break;
                }
            }

            try { next.Reg.Dispose(); } catch { }
            next.Tcs.TrySetResult(true);
        }
    }

    public sealed class ImOutboundRequest
    {
        public ImPlatform Platform { get; init; } = ImPlatform.WeChat;
        public bool IsGroup { get; init; }

        /// <summary>
        /// Protocol-level target identifier (WeChat wxid / xxx@chatroom, or WeCom user_id / R:room_id).
        /// When provided, ImOutboundService automatically resolves DisplayName, SearchKey, CorpName, and @member names.
        /// </summary>
        public string TargetId { get; init; } = string.Empty;

        public string SearchKey { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string AccountId { get; init; } = string.Empty;
        public string CorpName { get; init; } = string.Empty;

        public string Text { get; init; } = string.Empty;
        public List<string> FilePaths { get; init; } = [];

        /// <summary>
        /// Optional synthesized or downlink voice audio path.
        /// On personal WeChat 4.x with virtual sound card ready, sends as a native green voice bubble;
        /// on WeCom or without virtual sound card, seamlessly sends as an audio file attachment.
        /// </summary>
        public string? VoiceAudioPath { get; init; }

        /// <summary>
        /// Group @mention targets (accepts raw platform user IDs, "notify@all", OR display names).
        /// </summary>
        public List<string> AtTargets { get; init; } = [];

        public bool AutoSend { get; init; } = true;
        public bool VerifyWal { get; init; } = true;
        public ImOutboundPriority Priority { get; init; } = ImOutboundPriority.Normal;
        public PreparedGroupSession? PreparedWeChatSession { get; init; }
        public string CallerTag { get; init; } = "OUTBOUND";
    }

    public readonly record struct ImConfirmedRow(
        int Shard,
        long LocalId,
        long SortSeq,
        string ServerId);

    public sealed class ImOutboundResult
    {
        public bool Success { get; init; }
        public bool WasSent { get; init; }
        public bool VerifiedWal { get; init; }
        public bool UsedNativeVoiceBubble { get; init; }
        public bool WasCancelledByEsc { get; init; }
        public bool WasSkippedByDraft { get; init; }
        public string ResolvedDisplayName { get; init; } = string.Empty;
        public string ResolvedVerifyId { get; init; } = string.Empty;
        public string EffectiveSentText { get; init; } = string.Empty;
        public IReadOnlyList<ImConfirmedRow> ConfirmedRows { get; init; } = [];
        public string Message { get; init; } = string.Empty;
        public long ElapsedMs { get; init; }
        public PreparedGroupSession? UpdatedWeChatSession { get; init; }
    }

    /// <summary>
    /// Single canonical OCR + Win32 RPA outbound/downlink hub for the entire desktop application.
    /// Unifies ALL outbound callers into ONE serialized, collision-free pipeline:
    ///   1. Zhimei IM WebSocket Downlink (ZhimeiImConnectorService)
    ///   2. Workbench Chat &amp; Group Pages (CustomersPage / GroupsPage / WeComContactsPage / WeComGroupsPage)
    ///
    /// Guarantees:
    /// - ONE global desktop RPA semaphore (mouse/keyboard/clipboard flows never collide across callers)
    /// - ONE canonical target / corp / @mention resolver for WeChat 4.x &amp; WeCom 4.x/5.x
    /// - ONE unified delivery path for text, images/files, real @mentions, and native voice bubbles.
    /// </summary>
    public sealed class ImOutboundService
    {
        private readonly PriorityAsyncGate _desktopRpaGate = new();
        private readonly WeChatAutoReplyExecutor _weChatExecutor = new();
        private readonly WeComAutoReplyExecutor _weComExecutor = new();
        private long _weChatUiMutationEpoch;

        public bool IsDesktopRpaBusy => _desktopRpaGate.IsBusy;
        public bool HasPendingHighPriority => _desktopRpaGate.HasPendingHighPriority;
        public long CurrentWeChatUiEpoch => Volatile.Read(ref _weChatUiMutationEpoch);

        /// <summary>
        /// Speculatively pre-warms a personal WeChat chat window while the backend Agent LLM is still thinking.
        /// Skips immediately if RPA is busy, desktop is locked, or target is already ready via RecentActiveSession
        /// or an open standalone pop-out window.
        /// </summary>
        public async Task<bool> TryPreWarmWeChatTargetAsync(string targetId, bool isGroup, CancellationToken ct = default)
        {
            string cleanTargetId = (targetId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanTargetId) || ct.IsCancellationRequested) return false;
            if (_desktopRpaGate.IsBusy || _desktopRpaGate.HasPendingHighPriority) return false;
            if (!WindowsSessionGuard.CheckInteractiveStatus().IsInteractive) return false;

            try
            {
                bool resolvedIsGroup = isGroup || WeChat4Reader.IsGroupUsername(cleanTargetId);
                var reader = AppServices.WeChat4Sync.ActiveReader;
                string displayName = string.Empty;
                string searchKey = string.Empty;
                string? fallbackKey = null;

                if (resolvedIsGroup)
                {
                    var grp = reader?.GetGroupsSnapshot().FirstOrDefault(g =>
                        string.Equals(g.Username, cleanTargetId, StringComparison.OrdinalIgnoreCase));
                    CachedWeChatGroupTarget? cachedGrp = null;
                    if (grp is null) AppServices.WeChat4Sync.TryGetCachedGroupTarget(cleanTargetId, out cachedGrp);
                    displayName = !string.IsNullOrWhiteSpace(grp?.GroupName) ? grp.GroupName
                        : !string.IsNullOrWhiteSpace(cachedGrp?.GroupName) ? cachedGrp.GroupName
                        : (reader?.FindContact(cleanTargetId)?.DisplayName ?? string.Empty);
                    if (string.IsNullOrWhiteSpace(displayName) || WeChat4Reader.IsGroupUsername(displayName))
                    {
                        return false;
                    }
                    searchKey = displayName;
                }
                else
                {
                    var friend = reader?.FindContact(cleanTargetId) ??
                                 reader?.GetFriendsSnapshot().FirstOrDefault(f =>
                                     string.Equals(f.Username, cleanTargetId, StringComparison.OrdinalIgnoreCase));
                    string alias = string.Empty;
                    if (friend is not null)
                    {
                        if (!OcrTextMatcher.IsUnsearchableRawWeChatId(friend.DisplayName)) displayName = friend.DisplayName.Trim();
                        if (!OcrTextMatcher.IsUnsearchableRawWeChatId(friend.Alias)) alias = friend.Alias.Trim();
                    }
                    if ((string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(alias)) &&
                        AppServices.WeChat4Sync.TryGetCachedContactTarget(cleanTargetId, out var cached) &&
                        cached is not null)
                    {
                        if (string.IsNullOrWhiteSpace(displayName) && !OcrTextMatcher.IsUnsearchableRawWeChatId(cached.DisplayName))
                            displayName = cached.DisplayName.Trim();
                        if (string.IsNullOrWhiteSpace(alias) && !OcrTextMatcher.IsUnsearchableRawWeChatId(cached.Alias))
                            alias = cached.Alias.Trim();
                    }
                    if (string.IsNullOrWhiteSpace(displayName) && string.IsNullOrWhiteSpace(alias))
                    {
                        return false;
                    }
                    if (string.IsNullOrWhiteSpace(displayName)) displayName = alias;
                    (searchKey, fallbackKey) = ChooseOptimalPrivateSearchOrder(reader, displayName, alias);
                    if (string.IsNullOrWhiteSpace(searchKey) || OcrTextMatcher.IsUnsearchableRawWeChatId(searchKey))
                    {
                        return false;
                    }
                }

                // Zero-cost check (~0.05ms): if already foreground or popped out as a standalone window, nothing to do!
                if (WeChatAutoReplyExecutor.IsTargetAlreadyReadyZeroCost(displayName, resolvedIsGroup, cleanTargetId))
                {
                    return true;
                }

                if (!_desktopRpaGate.TryEnterImmediate())
                {
                    return false;
                }
                try
                {
                    AppServices.Logs.Info("PREWARM",
                        $"大模型思考并行预热：提前切入个微{(resolvedIsGroup ? "群聊" : "私聊")}「{displayName}」...");
                    bool ok = await _weChatExecutor.PreWarmChatSessionAsync(
                        searchKey, displayName, resolvedIsGroup, cleanTargetId, fallbackKey, ct);
                    Interlocked.Increment(ref _weChatUiMutationEpoch);
                    return ok;
                }
                finally
                {
                    _desktopRpaGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("PREWARM", $"会话并行预热跳过（{cleanTargetId}）：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Non-blocking exclusive desktop RPA entry for background maintenance flows (e.g. Friend Auto-Accept)
        /// so they share the exact same mutex as IM downlink, Group Auto-Reply, and chat-page sends without ever
        /// colliding on mouse/keyboard/focus or blocking higher-priority message deliveries.
        /// </summary>
        public async Task<(bool Acquired, T? Result)> TryRunExclusiveDesktopRpaAsync<T>(
            bool mutatesWeChatUi,
            Func<CancellationToken, Task<T>> action,
            CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested || !_desktopRpaGate.TryEnterImmediate())
            {
                return (false, default);
            }
            try
            {
                if (mutatesWeChatUi)
                {
                    Interlocked.Increment(ref _weChatUiMutationEpoch);
                }
                T result = await action(ct);
                return (true, result);
            }
            finally
            {
                if (mutatesWeChatUi)
                {
                    Interlocked.Increment(ref _weChatUiMutationEpoch);
                }
                _desktopRpaGate.Release();
            }
        }

        internal void MarkWeChatUiMutated() => Interlocked.Increment(ref _weChatUiMutationEpoch);

        internal async Task<T> RunLowPriorityDesktopRpaAsync<T>(
            Func<CancellationToken, Task<T>> action,
            CancellationToken ct = default)
        {
            await _desktopRpaGate.WaitAsync(ImOutboundPriority.Low, ct);
            try
            {
                return await action(ct);
            }
            finally
            {
                _desktopRpaGate.Release();
            }
        }

        public async Task<ImOutboundResult> SendAsync(ImOutboundRequest request, CancellationToken ct = default)
        {
            var totalSw = Stopwatch.StartNew();
            var deskStatus = WindowsSessionGuard.CheckInteractiveStatus();
            if (!deskStatus.IsInteractive)
            {
                return new ImOutboundResult
                {
                    Success = false,
                    Message = deskStatus.Message,
                    ElapsedMs = totalSw.ElapsedMilliseconds
                };
            }

            // If user is currently holding the live microphone record button in chat UI, wait briefly
            // before acquiring the RPA gate for a WeChat native voice send so we never hijack their mic mid-recording.
            if (request.Platform == ImPlatform.WeChat && !string.IsNullOrWhiteSpace(request.VoiceAudioPath))
            {
                int waitedMs = 0;
                while (AppServices.VirtualAudio.IsRecordingMic && waitedMs < 15000 && !ct.IsCancellationRequested)
                {
                    await Task.Delay(300, ct);
                    waitedMs += 300;
                }
            }

            await _desktopRpaGate.WaitAsync(request.Priority, ct);
            try
            {
                if (request.Platform == ImPlatform.WeCom)
                {
                    return await DispatchWeComLockedAsync(request, totalSw, ct);
                }
                return await DispatchWeChatLockedAsync(request, totalSw, ct);
            }
            catch (OperationCanceledException)
            {
                totalSw.Stop();
                return new ImOutboundResult
                {
                    Success = false,
                    WasCancelledByEsc = Win32WindowHelper.IsEscapePressed(),
                    Message = "消息发送已取消。",
                    ElapsedMs = totalSw.ElapsedMilliseconds
                };
            }
            catch (Exception ex)
            {
                totalSw.Stop();
                AppServices.Logs.Error(request.CallerTag, $"统一发送管线异常：{ex.Message}");
                return new ImOutboundResult
                {
                    Success = false,
                    Message = $"统一发送异常：{ex.Message}",
                    ElapsedMs = totalSw.ElapsedMilliseconds
                };
            }
            finally
            {
                _desktopRpaGate.Release();
            }
        }

        public async Task<(bool Success, string Message)> OpenConversationAsync(
            ImPlatform platform,
            string searchKey,
            string expectedDisplayName,
            bool isGroup,
            string? targetCorpName = null,
            CancellationToken ct = default)
        {
            await _desktopRpaGate.WaitAsync(ImOutboundPriority.Normal, ct);
            try
            {
                if (platform == ImPlatform.WeCom)
                {
                    return await _weComExecutor.OpenConversationAsync(searchKey, expectedDisplayName, isGroup, targetCorpName, ct);
                }
                Interlocked.Increment(ref _weChatUiMutationEpoch);
                string primaryKey = searchKey;
                string? fallbackKey = null;
                if (!isGroup && !string.IsNullOrWhiteSpace(expectedDisplayName))
                {
                    var (pKey, fbKey) = ChooseOptimalPrivateSearchOrder(
                        AppServices.WeChat4Sync.ActiveReader, expectedDisplayName, searchKey);
                    primaryKey = pKey;
                    fallbackKey = fbKey;
                }
                return await _weChatExecutor.OpenChatSessionInWeChatAsync(primaryKey, expectedDisplayName, isGroup, fallbackKey, ct);
            }
            finally
            {
                _desktopRpaGate.Release();
            }
        }

        public async Task<(bool Success, string Message)> SwitchWeComEnterpriseAsync(
            string targetCorpName,
            CancellationToken ct = default)
        {
            await _desktopRpaGate.WaitAsync(ImOutboundPriority.Normal, ct);
            try
            {
                return await _weComExecutor.SwitchEnterpriseAsync(targetCorpName, ct);
            }
            finally
            {
                _desktopRpaGate.Release();
            }
        }

        // =========================================================================
        // Canonical WeChat 4.x Target Resolution + Dispatch
        // =========================================================================

        /// <summary>
        /// Chooses personal WeChat search order per user workflow:
        /// - Prefer unique custom WeChat ID (alias) FIRST so WeChat's own search returns the exact contact as #1;
        /// - Keep display name as fallback (or primary when the contact has no custom WeChat ID / only raw wxid_).
        /// </summary>
        private static (string Primary, string? Fallback) ChooseOptimalPrivateSearchOrder(
            WeChat4Reader? reader,
            string displayName,
            string alias)
        {
            _ = reader;
            string cleanName = (displayName ?? string.Empty).Trim();
            string cleanAlias = (alias ?? string.Empty).Trim();
            bool nameSearchable = !OcrTextMatcher.IsUnsearchableRawWeChatId(cleanName);
            bool aliasSearchable = !OcrTextMatcher.IsUnsearchableRawWeChatId(cleanAlias) &&
                                   !string.Equals(cleanAlias, cleanName, StringComparison.OrdinalIgnoreCase);

            if (aliasSearchable)
            {
                return (cleanAlias, nameSearchable ? cleanName : null);
            }
            return (cleanName, null);
        }

        private async Task<ImOutboundResult> DispatchWeChatLockedAsync(
            ImOutboundRequest req,
            Stopwatch totalSw,
            CancellationToken ct)
        {
            var reader = AppServices.WeChat4Sync.ActiveReader;
            bool isGroup = req.IsGroup || WeChat4Reader.IsGroupUsername(req.TargetId);

            string displayName = req.DisplayName.Trim();
            string searchKey = req.SearchKey.Trim();
            string? reqFallbackKey = null;
            string verifyKey = req.TargetId.Trim();
            var resolvedAtNames = new List<string>();
            var resolvedAtSpecs = new List<GroupAtMentionTarget>(req.AtTargets.Count);
            string textForWeChatSend = req.Text ?? string.Empty;

            if (isGroup)
            {
                var grp = !string.IsNullOrWhiteSpace(req.TargetId)
                    ? reader?.GetGroupsSnapshot().FirstOrDefault(g => string.Equals(g.Username, req.TargetId, StringComparison.OrdinalIgnoreCase))
                    : null;
                CachedWeChatGroupTarget? cachedGrp = null;
                if (grp is null && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    AppServices.WeChat4Sync.TryGetCachedGroupTarget(req.TargetId, out cachedGrp);
                }

                // If ActiveReader was momentarily null during incremental DB refresh and cache missed, wait for refresh to finish
                if (grp is null && cachedGrp is null && reader is null && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: false, ct: ct);
                    reader = AppServices.WeChat4Sync.ActiveReader;
                    grp = reader?.GetGroupsSnapshot().FirstOrDefault(g => string.Equals(g.Username, req.TargetId, StringComparison.OrdinalIgnoreCase));
                    if (grp is null)
                    {
                        AppServices.WeChat4Sync.TryGetCachedGroupTarget(req.TargetId, out cachedGrp);
                    }
                }

                string? resolvedGroupName =
                    !string.IsNullOrWhiteSpace(grp?.GroupName) ? grp.GroupName :
                    !string.IsNullOrWhiteSpace(cachedGrp?.GroupName) ? cachedGrp.GroupName :
                    reader?.FindContact(req.TargetId)?.DisplayName;

                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = !string.IsNullOrWhiteSpace(resolvedGroupName) ? resolvedGroupName : req.TargetId;
                }
                if (string.IsNullOrWhiteSpace(searchKey)) searchKey = displayName;

                // Never blindly type a raw @chatroom ID into WeChat's search box; force one fresh lookup first
                if (WeChat4Reader.IsGroupUsername(searchKey))
                {
                    await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true, ct: ct);
                    reader = AppServices.WeChat4Sync.ActiveReader;
                    grp = reader?.GetGroupsSnapshot().FirstOrDefault(g => string.Equals(g.Username, req.TargetId, StringComparison.OrdinalIgnoreCase));
                    AppServices.WeChat4Sync.TryGetCachedGroupTarget(req.TargetId, out cachedGrp);
                    resolvedGroupName =
                        !string.IsNullOrWhiteSpace(grp?.GroupName) ? grp.GroupName :
                        !string.IsNullOrWhiteSpace(cachedGrp?.GroupName) ? cachedGrp.GroupName :
                        reader?.FindContact(req.TargetId)?.DisplayName;
                    if (!string.IsNullOrWhiteSpace(resolvedGroupName) && !WeChat4Reader.IsGroupUsername(resolvedGroupName))
                    {
                        displayName = resolvedGroupName;
                        searchKey = resolvedGroupName;
                    }
                    else
                    {
                        totalSw.Stop();
                        return new ImOutboundResult
                        {
                            Success = false,
                            ResolvedDisplayName = req.TargetId,
                            ResolvedVerifyId = verifyKey,
                            Message = $"未能解析群名称（{req.TargetId}），已中止使用原始群 ID 搜索。",
                            ElapsedMs = totalSw.ElapsedMilliseconds
                        };
                    }
                }

                foreach (string rawAt in req.AtTargets)
                {
                    string a = (rawAt ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(a)) continue;
                    if (a.Equals("notify@all", StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedAtNames.Add("notify@all");
                        resolvedAtSpecs.Add(new GroupAtMentionTarget("所有人", (string[])["所有人"]));
                    }
                    else
                    {
                        var matchedMember = grp?.Members
                            .FirstOrDefault(m => string.Equals(m.Username, a, StringComparison.OrdinalIgnoreCase));
                        // Resolve strictly to public nickname (GroupNickname -> WeChat NickName -> Alias) for public label,
                        // while also recording local popup aliases (e.g. Remark) strictly for @-popup lookup fallback.
                        string? mapped = matchedMember?.PublicMentionName;
                        if (string.IsNullOrWhiteSpace(mapped) &&
                            cachedGrp is not null &&
                            cachedGrp.MemberMentionNames.TryGetValue(a, out var cachedMemberMention))
                        {
                            mapped = cachedMemberMention;
                        }
                        var contactMatch = matchedMember is null ? reader?.FindContact(a) : null;
                        if (string.IsNullOrWhiteSpace(mapped))
                        {
                            mapped = contactMatch?.PublicMentionName;
                        }
                        if (string.IsNullOrWhiteSpace(mapped) &&
                            AppServices.WeChat4Sync.TryGetCachedContactTarget(a, out var cachedAtContact) &&
                            cachedAtContact is not null)
                        {
                            mapped = !string.IsNullOrWhiteSpace(cachedAtContact.NickName)
                                ? cachedAtContact.NickName
                                : cachedAtContact.Alias;
                        }
                        // If a caller supplied a local Remark string instead of wxid, translate it to public nickname too
                        if (string.IsNullOrWhiteSpace(mapped) && grp is not null)
                        {
                            bool alreadyPublicName = grp.Members.Any(m =>
                                string.Equals(m.GroupNickname, a, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(m.NickName, a, StringComparison.OrdinalIgnoreCase));
                            if (!alreadyPublicName)
                            {
                                var byRemarkMember = grp.Members
                                    .FirstOrDefault(m => string.Equals(m.Remark, a, StringComparison.OrdinalIgnoreCase));
                                if (byRemarkMember is not null)
                                {
                                    matchedMember = byRemarkMember;
                                    if (!string.IsNullOrWhiteSpace(byRemarkMember.PublicMentionName))
                                    {
                                        mapped = byRemarkMember.PublicMentionName;
                                    }
                                }
                            }
                            else
                            {
                                matchedMember = grp.Members.FirstOrDefault(m =>
                                    string.Equals(m.GroupNickname, a, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(m.NickName, a, StringComparison.OrdinalIgnoreCase));
                            }
                        }

                        string publicLabel = !string.IsNullOrWhiteSpace(mapped) ? mapped : a;
                        var altPopupNames = new List<string>(4);
                        void AddAlt(string? v)
                        {
                            if (!string.IsNullOrWhiteSpace(v) &&
                                !OcrTextMatcher.IsUnsearchableRawWeChatId(v) &&
                                !altPopupNames.Contains(v.Trim(), StringComparer.OrdinalIgnoreCase))
                            {
                                altPopupNames.Add(v.Trim());
                            }
                        }
                        if (matchedMember is not null)
                        {
                            AddAlt(matchedMember.GroupNickname);
                            AddAlt(matchedMember.Remark);
                            AddAlt(matchedMember.NickName);
                            AddAlt(matchedMember.DisplayName);
                        }
                        else if (contactMatch is not null)
                        {
                            AddAlt(contactMatch.Remark);
                            AddAlt(contactMatch.NickName);
                            AddAlt(contactMatch.DisplayName);
                        }

                        resolvedAtNames.Add(publicLabel);
                        var searchTokens = OcrTextMatcher.BuildAtPopupSearchTokens(publicLabel, altPopupNames);
                        resolvedAtSpecs.Add(new GroupAtMentionTarget(
                            publicLabel,
                            searchTokens,
                            altPopupNames.Count > 0 ? altPopupNames : null));
                    }
                }

                // Also support inline leading "@成员名 正文" typed directly in workbench group chat when AtTargets is empty
                if (resolvedAtSpecs.Count == 0 && !string.IsNullOrWhiteSpace(textForWeChatSend))
                {
                    var memberLookup = grp?.Members
                        .Where(m => !string.IsNullOrWhiteSpace(m.PublicMentionName) || !string.IsNullOrWhiteSpace(m.DisplayName))
                        .Select(m =>
                        {
                            string pub = !string.IsNullOrWhiteSpace(m.PublicMentionName) ? m.PublicMentionName : m.DisplayName;
                            IReadOnlyList<string> aliases = new[] { m.GroupNickname, m.Remark, m.NickName, m.DisplayName }
                                .Where(s => !string.IsNullOrWhiteSpace(s) && !OcrTextMatcher.IsUnsearchableRawWeChatId(s))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                            return (pub, aliases);
                        })
                        .ToList() ?? [];

                    var (inlineMentions, strippedBody) = OcrTextMatcher.TryExtractInlineLeadingAtMentions(textForWeChatSend, memberLookup);
                    if (inlineMentions.Count > 0)
                    {
                        foreach (var (pub, alts) in inlineMentions)
                        {
                            resolvedAtNames.Add(pub);
                            string pubLabel = pub.Equals("notify@all", StringComparison.OrdinalIgnoreCase) ? "所有人" : pub;
                            var tokens = OcrTextMatcher.BuildAtPopupSearchTokens(pub, alts);
                            resolvedAtSpecs.Add(new GroupAtMentionTarget(pubLabel, tokens, alts.Count > 0 ? alts : null));
                        }
                        textForWeChatSend = strippedBody;
                    }
                }
            }
            else
            {
                static bool IsRawUnsearchableId(string? val) => OcrTextMatcher.IsUnsearchableRawWeChatId(val);

                static (string Name, string Alias) ResolveContactFromReaderAndCache(WeChat4Reader? r, string targetId)
                {
                    string name = string.Empty;
                    string alias = string.Empty;
                    if (string.IsNullOrWhiteSpace(targetId)) return (name, alias);

                    var friend = r?.FindContact(targetId) ??
                                 r?.GetFriendsSnapshot().FirstOrDefault(f => string.Equals(f.Username, targetId, StringComparison.OrdinalIgnoreCase));
                    if (friend is not null)
                    {
                        if (!IsRawUnsearchableId(friend.DisplayName)) name = friend.DisplayName.Trim();
                        if (!IsRawUnsearchableId(friend.Alias)) alias = friend.Alias.Trim();
                    }

                    if (string.IsNullOrWhiteSpace(name) && r is not null)
                    {
                        // Also check group member profiles (handles newly-added friends from a shared group before IsFriend refreshes)
                        var groups = r.GetGroupsSnapshot();
                        foreach (var g in groups)
                        {
                            var gm = g.Members.FirstOrDefault(m => string.Equals(m.Username, targetId, StringComparison.OrdinalIgnoreCase));
                            if (gm is not null)
                            {
                                if (string.IsNullOrWhiteSpace(name) && !IsRawUnsearchableId(gm.DisplayName)) name = gm.DisplayName.Trim();
                                if (string.IsNullOrWhiteSpace(alias) && !IsRawUnsearchableId(gm.Alias)) alias = gm.Alias.Trim();
                                if (!string.IsNullOrWhiteSpace(name)) break;
                            }
                        }
                    }

                    if ((string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(alias)) &&
                        AppServices.WeChat4Sync.TryGetCachedContactTarget(targetId, out var cached) &&
                        cached is not null)
                    {
                        if (string.IsNullOrWhiteSpace(name) && !IsRawUnsearchableId(cached.DisplayName)) name = cached.DisplayName.Trim();
                        if (string.IsNullOrWhiteSpace(alias) && !IsRawUnsearchableId(cached.Alias)) alias = cached.Alias.Trim();
                    }

                    return (name, alias);
                }

                var (resolvedName, resolvedAlias) = ResolveContactFromReaderAndCache(reader, req.TargetId);

                if (string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    // Wait for in-progress refresh OR force one reload to pick up brand-new friends from contact store
                    await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: reader is not null, ct: ct);
                    reader = AppServices.WeChat4Sync.ActiveReader;
                    (resolvedName, resolvedAlias) = ResolveContactFromReaderAndCache(reader, req.TargetId);
                }

                string? fallbackAliasKey = null;
                if (string.IsNullOrWhiteSpace(displayName) || IsRawUnsearchableId(displayName))
                {
                    displayName = !string.IsNullOrWhiteSpace(resolvedName) ? resolvedName : req.TargetId;
                }

                string candidateAlias = !string.IsNullOrWhiteSpace(resolvedAlias) && !IsRawUnsearchableId(resolvedAlias)
                    ? resolvedAlias
                    : (!string.IsNullOrWhiteSpace(searchKey) && !IsRawUnsearchableId(searchKey) &&
                       !string.Equals(searchKey, displayName, StringComparison.OrdinalIgnoreCase)
                        ? searchKey
                        : string.Empty);

                var (optPrimary, optFallback) = ChooseOptimalPrivateSearchOrder(reader, displayName, candidateAlias);
                if (!string.IsNullOrWhiteSpace(optPrimary) && !IsRawUnsearchableId(optPrimary))
                {
                    searchKey = optPrimary;
                    fallbackAliasKey = optFallback;
                }
                else if (string.IsNullOrWhiteSpace(searchKey) || IsRawUnsearchableId(searchKey))
                {
                    searchKey = !string.IsNullOrWhiteSpace(candidateAlias) ? candidateAlias : displayName;
                }

                if (IsRawUnsearchableId(searchKey) && IsRawUnsearchableId(displayName))
                {
                    totalSw.Stop();
                    return new ImOutboundResult
                    {
                        Success = false,
                        ResolvedDisplayName = req.TargetId,
                        ResolvedVerifyId = verifyKey,
                        Message = $"未能解析好友昵称或微信号（{req.TargetId} 无法直接在微信搜索框命中），已中止发送防止误发。",
                        ElapsedMs = totalSw.ElapsedMilliseconds
                    };
                }

                reqFallbackKey = fallbackAliasKey;
            }

            // Only reuse a speculative PreparedGroupSession if NO other WeChat RPA action mutated the window in between!
            long curEpoch = Volatile.Read(ref _weChatUiMutationEpoch);
            PreparedGroupSession? validPrepared = req.PreparedWeChatSession is { Success: true } p && p.UiEpoch == curEpoch
                ? p
                : null;

            var res = await _weChatExecutor.SendMessageAsync(
                searchKey: searchKey,
                expectedDisplayName: displayName,
                isGroup: isGroup,
                text: textForWeChatSend,
                filePaths: req.FilePaths,
                voiceAudioPath: req.VoiceAudioPath,
                atDisplayNames: resolvedAtNames.Count > 0 ? resolvedAtNames : null,
                verifySessionKey: verifyKey,
                preparedSession: validPrepared,
                autoSend: req.AutoSend,
                verifyWal: req.VerifyWal,
                fallbackSearchKey: reqFallbackKey,
                ct: ct,
                atMentionSpecs: resolvedAtSpecs.Count > 0 ? resolvedAtSpecs : null);

            long nextEpoch = Interlocked.Increment(ref _weChatUiMutationEpoch);
            if (res.Session is not null)
            {
                res.Session.UiEpoch = nextEpoch;
            }

            string effectiveText = isGroup && resolvedAtNames.Count > 0
                ? OcrTextMatcher.PrependAtMentionText(textForWeChatSend, resolvedAtNames)
                : (req.Text ?? string.Empty).Trim();
            var verifiedRows = AppServices.WeChat4Sync.ConsumeLastVerifiedOutgoingRows(verifyKey);
            IReadOnlyList<ImConfirmedRow> confirmedRows = res.VerifiedWal && verifiedRows.Count > 0
                ? verifiedRows.Select(m => new ImConfirmedRow(m.Shard, m.LocalId, m.SortSeq, m.ServerId)).ToList()
                : [];

            totalSw.Stop();
            return new ImOutboundResult
            {
                Success = res.Success,
                WasSent = res.WasSent,
                VerifiedWal = res.VerifiedWal,
                UsedNativeVoiceBubble = res.UsedNativeVoiceBubble,
                WasCancelledByEsc = res.WasCancelledByEsc,
                WasSkippedByDraft = res.WasSkippedByDraft,
                ResolvedDisplayName = displayName,
                ResolvedVerifyId = verifyKey,
                EffectiveSentText = effectiveText,
                ConfirmedRows = confirmedRows,
                Message = res.Message,
                ElapsedMs = totalSw.ElapsedMilliseconds,
                UpdatedWeChatSession = res.Session
            };
        }

        // =========================================================================
        // Canonical WeCom 4.x/5.x Target Resolution + Dispatch
        // =========================================================================

        private async Task<ImOutboundResult> DispatchWeComLockedAsync(
            ImOutboundRequest req,
            Stopwatch totalSw,
            CancellationToken ct)
        {
            // When AccountId is explicitly bound (e.g. WeCom 1-License-1-Enterprise IM downlink), stay strictly scoped to that enterprise!
            WeComReader? scopedReader = !string.IsNullOrWhiteSpace(req.AccountId)
                ? AppServices.WeComSync.GetExactReaderForAccount(req.AccountId)
                : null;

            WeComReader? groupReader = scopedReader;
            WeComGroup? foundGroup = !string.IsNullOrWhiteSpace(req.TargetId) ? scopedReader?.FindGroup(req.TargetId) : null;
            WeComReader? userReader = scopedReader;
            WeComUser? foundUser = !string.IsNullOrWhiteSpace(req.TargetId) ? scopedReader?.FindUser(req.TargetId) : null;

            if (scopedReader is null && !string.IsNullOrWhiteSpace(req.TargetId))
            {
                (groupReader, foundGroup) = AppServices.WeComSync.FindGroupAcrossAccounts(req.TargetId, req.AccountId);
                (userReader, foundUser) = AppServices.WeComSync.FindUserAcrossAccounts(req.TargetId, req.AccountId);
            }

            bool isGroup = req.IsGroup ||
                           req.TargetId.StartsWith("R:", StringComparison.OrdinalIgnoreCase) ||
                           foundGroup is not null;
            var reader = scopedReader
                         ?? (isGroup ? groupReader : userReader)
                         ?? AppServices.WeComSync.GetReaderForAccount(req.AccountId)
                         ?? AppServices.WeComSync.ActiveReader;

            string displayName = req.DisplayName.Trim();
            string searchKey = req.SearchKey.Trim();
            string verifyConvId = req.TargetId.Trim();
            string corpName = req.CorpName.Trim();
            var resolvedAtNames = new List<string>();
            var resolvedWeComAtSpecs = new List<GroupAtMentionTarget>(req.AtTargets.Count);
            string textForWeComSend = req.Text ?? string.Empty;

            if (isGroup)
            {
                var grp = foundGroup ?? (!string.IsNullOrWhiteSpace(req.TargetId) ? reader?.FindGroup(req.TargetId) : null);
                if (string.IsNullOrWhiteSpace(displayName)) displayName = grp?.DisplayName ?? req.TargetId;
                if (string.IsNullOrWhiteSpace(searchKey)) searchKey = displayName;
                if (string.IsNullOrWhiteSpace(corpName)) corpName = !string.IsNullOrWhiteSpace(grp?.OwnerCorpName) ? grp.OwnerCorpName : (reader?.SelfCorpName ?? string.Empty);

                if (!string.IsNullOrWhiteSpace(grp?.ConversationId))
                {
                    verifyConvId = grp.ConversationId;
                }
                else if (!string.IsNullOrWhiteSpace(verifyConvId) && !verifyConvId.StartsWith("R:", StringComparison.OrdinalIgnoreCase))
                {
                    verifyConvId = "R:" + verifyConvId;
                }

                foreach (string rawAt in req.AtTargets)
                {
                    string a = (rawAt ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(a)) continue;
                    if (a.Equals("notify@all", StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedAtNames.Add("notify@all");
                        resolvedWeComAtSpecs.Add(new GroupAtMentionTarget("所有人", (string[])["所有人"]));
                    }
                    else
                    {
                        var matchedMember = grp?.Members
                            .FirstOrDefault(m => string.Equals(m.UserId, a, StringComparison.OrdinalIgnoreCase));
                        string? mapped = matchedMember?.PublicMentionName;
                        var userMatch = matchedMember is null ? reader?.FindUser(a) : null;
                        if (string.IsNullOrWhiteSpace(mapped))
                        {
                            mapped = userMatch?.PublicMentionName;
                        }
                        if (string.IsNullOrWhiteSpace(mapped) && grp is not null)
                        {
                            bool alreadyPublicName = grp.Members.Any(m =>
                                string.Equals(m.GroupNickname, a, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(m.Name, a, StringComparison.OrdinalIgnoreCase));
                            if (!alreadyPublicName)
                            {
                                var byRemarkMember = grp.Members
                                    .FirstOrDefault(m => string.Equals(m.Remark, a, StringComparison.OrdinalIgnoreCase));
                                if (byRemarkMember is not null)
                                {
                                    matchedMember = byRemarkMember;
                                    if (!string.IsNullOrWhiteSpace(byRemarkMember.PublicMentionName))
                                    {
                                        mapped = byRemarkMember.PublicMentionName;
                                    }
                                }
                            }
                            else
                            {
                                matchedMember = grp.Members.FirstOrDefault(m =>
                                    string.Equals(m.GroupNickname, a, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(m.Name, a, StringComparison.OrdinalIgnoreCase));
                            }
                        }
                        string publicLabel = !string.IsNullOrWhiteSpace(mapped) ? mapped : a;
                        var altPopupNames = new List<string>(4);
                        void AddAlt(string? v)
                        {
                            if (!string.IsNullOrWhiteSpace(v) && !altPopupNames.Contains(v.Trim(), StringComparer.OrdinalIgnoreCase))
                            {
                                altPopupNames.Add(v.Trim());
                            }
                        }
                        if (matchedMember is not null)
                        {
                            AddAlt(matchedMember.GroupNickname);
                            AddAlt(matchedMember.Remark);
                            AddAlt(matchedMember.Name);
                            AddAlt(matchedMember.DisplayName);
                        }
                        else if (userMatch is not null)
                        {
                            AddAlt(userMatch.Remark);
                            AddAlt(userMatch.Name);
                            AddAlt(userMatch.DisplayName);
                        }
                        resolvedAtNames.Add(publicLabel);
                        var searchTokens = OcrTextMatcher.BuildAtPopupSearchTokens(publicLabel, altPopupNames);
                        resolvedWeComAtSpecs.Add(new GroupAtMentionTarget(
                            publicLabel,
                            searchTokens,
                            altPopupNames.Count > 0 ? altPopupNames : null));
                    }
                }

                if (resolvedWeComAtSpecs.Count == 0 && !string.IsNullOrWhiteSpace(textForWeComSend))
                {
                    var memberLookup = grp?.Members
                        .Where(m => !string.IsNullOrWhiteSpace(m.PublicMentionName) || !string.IsNullOrWhiteSpace(m.DisplayName))
                        .Select(m =>
                        {
                            string pub = !string.IsNullOrWhiteSpace(m.PublicMentionName) ? m.PublicMentionName : m.DisplayName;
                            IReadOnlyList<string> aliases = new[] { m.GroupNickname, m.Remark, m.Name, m.DisplayName }
                                .Where(s => !string.IsNullOrWhiteSpace(s))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                            return (pub, aliases);
                        })
                        .ToList() ?? [];

                    var (inlineMentions, strippedBody) = OcrTextMatcher.TryExtractInlineLeadingAtMentions(textForWeComSend, memberLookup);
                    if (inlineMentions.Count > 0)
                    {
                        foreach (var (pub, alts) in inlineMentions)
                        {
                            resolvedAtNames.Add(pub);
                            string pubLabel = pub.Equals("notify@all", StringComparison.OrdinalIgnoreCase) ? "所有人" : pub;
                            var tokens = OcrTextMatcher.BuildAtPopupSearchTokens(pub, alts);
                            resolvedWeComAtSpecs.Add(new GroupAtMentionTarget(pubLabel, tokens, alts.Count > 0 ? alts : null));
                        }
                        textForWeComSend = strippedBody;
                    }
                }
            }
            else
            {
                var user = foundUser ?? (!string.IsNullOrWhiteSpace(req.TargetId) ? reader?.FindUser(req.TargetId) : null);
                if (string.IsNullOrWhiteSpace(displayName)) displayName = user?.DisplayName ?? req.TargetId;
                if (string.IsNullOrWhiteSpace(searchKey))
                {
                    searchKey = !string.IsNullOrWhiteSpace(user?.Remark) ? user.Remark : displayName;
                }
                if (string.IsNullOrWhiteSpace(corpName)) corpName = !string.IsNullOrWhiteSpace(user?.OwnerCorpName) ? user.OwnerCorpName : (reader?.SelfCorpName ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(user?.ConversationId))
                {
                    verifyConvId = user.ConversationId;
                }
                else if (reader is not null && !string.IsNullOrWhiteSpace(req.TargetId) && !req.TargetId.StartsWith("S:", StringComparison.OrdinalIgnoreCase))
                {
                    verifyConvId = reader.BuildSingleConversationId(req.TargetId);
                }
            }

            // WeCom PC 5.0.10 has no native voice-record button -> merge VoiceAudioPath cleanly into attachments
            var allFiles = new List<string>(req.FilePaths.Count + 1);
            foreach (string fp in req.FilePaths)
            {
                if (!string.IsNullOrWhiteSpace(fp) && File.Exists(fp)) allFiles.Add(fp);
            }
            if (!string.IsNullOrWhiteSpace(req.VoiceAudioPath) && File.Exists(req.VoiceAudioPath))
            {
                allFiles.Add(req.VoiceAudioPath);
            }

            string? primaryFile = allFiles.Count > 0 ? allFiles[0] : null;
            IReadOnlyList<string>? extraFiles = allFiles.Count > 1 ? allFiles.Skip(1).ToList() : null;

            string resolvedAccountId = !string.IsNullOrWhiteSpace(req.AccountId)
                ? req.AccountId.Trim()
                : (reader?.AccountId ?? string.Empty);

            var (ok, walConfirmed, msg) = await _weComExecutor.SendMessageAsync(
                searchKey: searchKey,
                expectedDisplayName: displayName,
                isGroup: isGroup,
                text: textForWeComSend,
                filePath: primaryFile,
                atDisplayNames: resolvedAtNames.Count > 0 ? resolvedAtNames : null,
                verifyConversationId: req.VerifyWal ? verifyConvId : null,
                targetCorpName: corpName,
                extraFilePaths: extraFiles,
                autoSend: req.AutoSend,
                ct: ct,
                targetAccountId: string.IsNullOrWhiteSpace(resolvedAccountId) ? null : resolvedAccountId,
                atMentionSpecs: resolvedWeComAtSpecs.Count > 0 ? resolvedWeComAtSpecs : null);

            string effectiveText = isGroup && resolvedAtNames.Count > 0
                ? OcrTextMatcher.PrependAtMentionText(textForWeComSend, resolvedAtNames)
                : (req.Text ?? string.Empty).Trim();
            var verifiedRow = AppServices.WeComSync.ConsumeLastVerifiedOutgoingRow(verifyConvId);
            IReadOnlyList<ImConfirmedRow> confirmedRows = walConfirmed && verifiedRow is { MessageId: > 0 } vr
                ? [new ImConfirmedRow(0, vr.MessageId, 0, vr.ServerId.ToString(System.Globalization.CultureInfo.InvariantCulture))]
                : [];

            totalSw.Stop();
            return new ImOutboundResult
            {
                Success = ok,
                WasSent = ok && req.AutoSend,
                VerifiedWal = walConfirmed,
                UsedNativeVoiceBubble = false,
                ResolvedDisplayName = displayName,
                ResolvedVerifyId = verifyConvId,
                EffectiveSentText = effectiveText,
                ConfirmedRows = confirmedRows,
                Message = msg,
                ElapsedMs = totalSw.ElapsedMilliseconds
            };
        }
    }
}
