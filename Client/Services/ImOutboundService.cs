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
                waiter.Reg = ct.Register(() =>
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
        public string Message { get; init; } = string.Empty;
        public long ElapsedMs { get; init; }
        public PreparedGroupSession? UpdatedWeChatSession { get; init; }
    }

    /// <summary>
    /// Single canonical OCR + Win32 RPA outbound/downlink hub for the entire desktop application.
    /// Unifies ALL outbound callers into ONE serialized, collision-free pipeline:
    ///   1. Zhimei IM WebSocket Downlink (ZhimeiImConnectorService)
    ///   2. Dual-Platform Group @ AI Auto-Reply (GroupAutoReplyService)
    ///   3. Workbench Chat &amp; Group Pages (CustomersPage / GroupsPage / WeComContactsPage / WeComGroupsPage)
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

        public async Task<PreparedGroupSession> PrepareWeChatGroupAsync(
            string groupName,
            AutoReplyConfigData config,
            CancellationToken ct = default)
        {
            await _desktopRpaGate.WaitAsync(ImOutboundPriority.Low, ct);
            try
            {
                var session = await _weChatExecutor.PrepareGroupChatAsync(groupName, config, ct);
                long epoch = Interlocked.Increment(ref _weChatUiMutationEpoch);
                session.UiEpoch = epoch;
                return session;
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
                return await _weChatExecutor.OpenChatSessionInWeChatAsync(searchKey, expectedDisplayName, isGroup, ct);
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

        private async Task<ImOutboundResult> DispatchWeChatLockedAsync(
            ImOutboundRequest req,
            Stopwatch totalSw,
            CancellationToken ct)
        {
            var reader = AppServices.WeChat4Sync.ActiveReader;
            bool isGroup = req.IsGroup || WeChat4Reader.IsGroupUsername(req.TargetId);

            string displayName = req.DisplayName.Trim();
            string searchKey = req.SearchKey.Trim();
            string verifyKey = req.TargetId.Trim();
            var resolvedAtNames = new List<string>();

            if (isGroup)
            {
                var grp = !string.IsNullOrWhiteSpace(req.TargetId)
                    ? reader?.Groups.FirstOrDefault(g => string.Equals(g.Username, req.TargetId, StringComparison.OrdinalIgnoreCase))
                    : null;

                if (string.IsNullOrWhiteSpace(displayName)) displayName = grp?.GroupName ?? req.TargetId;
                if (string.IsNullOrWhiteSpace(searchKey)) searchKey = displayName;

                foreach (string rawAt in req.AtTargets)
                {
                    string a = (rawAt ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(a)) continue;
                    if (a.Equals("notify@all", StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedAtNames.Add("notify@all");
                    }
                    else
                    {
                        string mapped = grp?.Members
                            .FirstOrDefault(m => string.Equals(m.Username, a, StringComparison.OrdinalIgnoreCase))
                            ?.DisplayName ?? a;
                        resolvedAtNames.Add(mapped);
                    }
                }
            }
            else
            {
                var friend = !string.IsNullOrWhiteSpace(req.TargetId)
                    ? (reader?.FindContact(req.TargetId) ??
                       reader?.Friends.FirstOrDefault(f => string.Equals(f.Username, req.TargetId, StringComparison.OrdinalIgnoreCase)))
                    : null;

                if (string.IsNullOrWhiteSpace(displayName)) displayName = friend?.DisplayName ?? req.TargetId;
                if (string.IsNullOrWhiteSpace(searchKey))
                {
                    searchKey = !string.IsNullOrWhiteSpace(friend?.Alias) ? friend.Alias : displayName;
                }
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
                text: req.Text,
                filePaths: req.FilePaths,
                voiceAudioPath: req.VoiceAudioPath,
                atDisplayNames: resolvedAtNames.Count > 0 ? resolvedAtNames : null,
                verifySessionKey: verifyKey,
                preparedSession: validPrepared,
                autoSend: req.AutoSend,
                verifyWal: req.VerifyWal,
                ct: ct);

            long nextEpoch = Interlocked.Increment(ref _weChatUiMutationEpoch);
            if (res.Session is not null)
            {
                res.Session.UiEpoch = nextEpoch;
            }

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
                    }
                    else
                    {
                        string mapped = grp?.Members
                            .FirstOrDefault(m => string.Equals(m.UserId, a, StringComparison.OrdinalIgnoreCase))
                            ?.DisplayName
                            ?? reader?.FindUser(a)?.DisplayName
                            ?? a;
                        resolvedAtNames.Add(mapped);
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

            var (ok, walConfirmed, msg) = await _weComExecutor.SendMessageAsync(
                searchKey: searchKey,
                expectedDisplayName: displayName,
                isGroup: isGroup,
                text: req.Text,
                filePath: primaryFile,
                atDisplayNames: resolvedAtNames.Count > 0 ? resolvedAtNames : null,
                verifyConversationId: req.VerifyWal ? verifyConvId : null,
                targetCorpName: corpName,
                extraFilePaths: extraFiles,
                autoSend: req.AutoSend,
                ct: ct);

            totalSw.Stop();
            return new ImOutboundResult
            {
                Success = ok,
                WasSent = ok && req.AutoSend,
                VerifiedWal = walConfirmed,
                UsedNativeVoiceBubble = false,
                ResolvedDisplayName = displayName,
                ResolvedVerifyId = verifyConvId,
                Message = msg,
                ElapsedMs = totalSw.ElapsedMilliseconds
            };
        }
    }
}
