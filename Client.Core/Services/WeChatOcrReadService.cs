using System.Diagnostics;
using Client.Models;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace Client.Services
{
    public sealed record WeChatOcrReadTrigger
    {
        public string? SessionUsername { get; init; }
        public string? DisplayName { get; init; }
        public IReadOnlyList<string>? AlternateDisplayNames { get; init; }
        public string? MessagePreview { get; init; }
        public bool IsGroup { get; init; }
        public string TriggerSource { get; init; } = "auto";
        public nint TargetHwnd { get; init; }
        public int ScenarioMask { get; init; } = 0b111;
        public ImPlatform Platform { get; init; } = ImPlatform.WeChat;
        public string? AccountId { get; init; }
        public string? CorpName { get; init; }
    }

    /// <summary>
    /// WeChat 4.x desktop automation &amp; visual OCR message/sidebar reading orchestrator:
    /// 1) Double-click left-rail Run-1 unread Messages icon -> click top unread session -> capture &amp; OCR chat pane
    /// 2) Click top-right "聊天记录" -> downward drag multi-select in "的聊天记录" popup -> click "复制" (with clipboard backup/restore)
    /// 3) Private chat: click top-right "..." -> click top sidebar avatar -> scan &amp; OCR floating profile card -> dismiss -> restore "...";
    ///    Group chat: click top-right "..." -> scan &amp; OCR right group-info sidebar -> restore "..."
    /// Runs strictly at <see cref="ImOutboundPriority.Low"/> on <see cref="ImOutboundService"/>'s shared RPA gate.
    /// </summary>
    public sealed class WeChatOcrReadService : IDisposable
    {
        private const int MaxPendingQueueSize = 8;
        private const long AutoTriggerCooldownMs = 2200;

        private readonly object _queueLock = new();
        private readonly Queue<string> _pendingOrder = new();
        private readonly Dictionary<string, WeChatOcrReadTrigger> _pendingByKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _lastCompletedMsByKey = new(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource _disposeCts = new();

        private string? _activeKey;
        private WeChatOcrReadTrigger? _activeTrigger;
        private bool _activeStartedExecution;
        private bool _workerRunning;
        private long _queueGeneration;
        private long _gateExecutedCount;
        private WeChatOcrReadTrigger? _lastGateExecutedTrigger;
        private TaskCompletionSource<bool>? _idleTcs;
        private volatile bool _disposed;

        internal long TotalGateExecutions => Volatile.Read(ref _gateExecutedCount);
        internal WeChatOcrReadTrigger? LastGateExecutedTrigger => Volatile.Read(ref _lastGateExecutedTrigger);

        public void EnqueueAutoRead(WeChatOcrReadTrigger trigger)
        {
            if (_disposed || trigger is null || !AppServices.Settings.Current.RpaAutoOcrRead)
            {
                return;
            }

            string key = BuildCoalesceKey(trigger);
            bool isBackgroundAuto = IsBackgroundAutoSource(trigger.TriggerSource);
            if (isBackgroundAuto)
            {
                if (trigger.Platform == ImPlatform.WeCom)
                {
                    if (WeComDb.WeComReader.EvaluateChatSessionEligibility(
                        conversationId: trigger.SessionUsername,
                        peerId: trigger.SessionUsername,
                        senderId: null,
                        senderName: null,
                        displayName: trigger.DisplayName,
                        isGroup: trigger.IsGroup,
                        selfUserId: trigger.AccountId,
                        accountId: trigger.AccountId) == WeComDb.WeComSessionChatEligibility.RejectNonChat)
                    {
                        return;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(trigger.SessionUsername) &&
                         WeChat4Db.WeChat4Reader.IsKnownNonChatSessionUsername(trigger.SessionUsername))
                {
                    return;
                }
            }

            lock (_queueLock)
            {
                if (_disposed) return;

                if (isBackgroundAuto &&
                    _lastCompletedMsByKey.TryGetValue(key, out long lastDoneMs) &&
                    Environment.TickCount64 - lastDoneMs < AutoTriggerCooldownMs)
                {
                    return;
                }

                if (string.Equals(_activeKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    if (!_activeStartedExecution && _activeTrigger is not null)
                    {
                        _activeTrigger = MergeTriggers(_activeTrigger, trigger);
                    }
                    return;
                }

                if (_pendingByKey.TryGetValue(key, out var existing))
                {
                    _pendingByKey[key] = MergeTriggers(existing, trigger);
                    return;
                }

                while (_pendingOrder.Count >= MaxPendingQueueSize)
                {
                    string droppedKey = _pendingOrder.Dequeue();
                    _pendingByKey.Remove(droppedKey);
                }

                _pendingByKey[key] = trigger;
                _pendingOrder.Enqueue(key);

                if (_idleTcs is null || _idleTcs.Task.IsCompleted)
                {
                    _idleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                if (!_workerRunning)
                {
                    _workerRunning = true;
                    _ = Task.Run(DrainQueueAsync, CancellationToken.None);
                }
            }
        }

        public async Task<bool> RunReadAsync(WeChatOcrReadTrigger trigger, CancellationToken ct = default)
        {
            if (_disposed || trigger is null || ct.IsCancellationRequested)
            {
                return false;
            }

            CancellationTokenSource linked;
            lock (_queueLock)
            {
                if (_disposed)
                {
                    return false;
                }
                CancellationToken disposeToken = _disposeCts.Token;
                linked = CancellationTokenSource.CreateLinkedTokenSource(ct, disposeToken);
            }

            using (linked)
            {
                try
                {
                    return await RunReadInternalAsync(trigger, isAutoTrigger: false, activeKeyForMerge: null, linked.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return false;
                }
                catch (ObjectDisposedException) when (!ct.IsCancellationRequested)
                {
                    return false;
                }
            }
        }

        public Task WaitForIdleAsync(CancellationToken ct = default)
        {
            Task? waitTask;
            lock (_queueLock)
            {
                if (!_workerRunning && _pendingOrder.Count == 0)
                {
                    return Task.CompletedTask;
                }

                _idleTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _idleTcs.Task;
            }

            return ct.CanBeCanceled ? waitTask.WaitAsync(ct) : waitTask;
        }

        public void CancelPending()
        {
            CancelPendingCore(disposing: false);
        }

        public void Dispose()
        {
            if (_disposed) return;
            CancelPendingCore(disposing: true);
            OcrVisualOverlay.EndScanSession(0);
        }

        private void CancelPendingCore(bool disposing)
        {
            CancellationTokenSource oldCts;
            TaskCompletionSource<bool>? tcsToComplete = null;
            lock (_queueLock)
            {
                if (disposing)
                {
                    if (_disposed) return;
                    _disposed = true;
                }
                _queueGeneration++;
                _pendingOrder.Clear();
                _pendingByKey.Clear();
                _lastCompletedMsByKey.Clear();
                _activeKey = null;
                _activeTrigger = null;
                _activeStartedExecution = false;
                oldCts = _disposeCts;
                if (!_disposed)
                {
                    _disposeCts = new CancellationTokenSource();
                }
                if (!_workerRunning && (_disposed || _pendingOrder.Count == 0))
                {
                    tcsToComplete = _idleTcs;
                }
            }
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
            tcsToComplete?.TrySetResult(true);
        }

        private async Task DrainQueueAsync()
        {
            while (true)
            {
                string key;
                WeChatOcrReadTrigger nextTrigger;
                CancellationTokenSource batchCts;
                long gen;

                lock (_queueLock)
                {
                    if (_disposed || _pendingOrder.Count == 0)
                    {
                        _activeKey = null;
                        _activeTrigger = null;
                        _activeStartedExecution = false;
                        _workerRunning = false;
                        _idleTcs?.TrySetResult(true);
                        return;
                    }

                    key = _pendingOrder.Dequeue();
                    if (!_pendingByKey.Remove(key, out var dequeued))
                    {
                        continue;
                    }
                    _activeKey = key;
                    _activeTrigger = dequeued;
                    _activeStartedExecution = false;
                    nextTrigger = dequeued;
                    gen = _queueGeneration;
                    batchCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                }

                bool completed = false;
                try
                {
                    using (batchCts)
                    {
                        if (!AppServices.Settings.Current.RpaAutoOcrRead)
                        {
                            continue;
                        }
                        completed = await RunReadInternalAsync(
                            nextTrigger,
                            isAutoTrigger: true,
                            activeKeyForMerge: key,
                            ct: batchCts.Token,
                            expectedGeneration: gen).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Graceful stop
                }
                catch (ObjectDisposedException)
                {
                    // Graceful stop during concurrent cancellation/disposal
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("AUTO", $"[OCR读取] 队列执行异常：{ex.Message}");
                }
                finally
                {
                    lock (_queueLock)
                    {
                        if (gen == _queueGeneration)
                        {
                            if (completed)
                            {
                                _lastCompletedMsByKey[key] = Environment.TickCount64;
                            }
                            _activeKey = null;
                            _activeTrigger = null;
                            _activeStartedExecution = false;
                        }
                    }
                }
            }
        }

        private async Task<bool> RunReadInternalAsync(
            WeChatOcrReadTrigger initialTrigger,
            bool isAutoTrigger,
            string? activeKeyForMerge,
            CancellationToken ct,
            long? expectedGeneration = null)
        {
            if (_disposed || ct.IsCancellationRequested || Win32WindowHelper.IsEscapePressed())
            {
                return false;
            }
            if (isAutoTrigger && !AppServices.Settings.Current.RpaAutoOcrRead)
            {
                return false;
            }

            return await AppServices.ImOutbound.RunLowPriorityDesktopRpaAsync(async gateCt =>
            {
                if (_disposed || gateCt.IsCancellationRequested || Win32WindowHelper.IsEscapePressed())
                {
                    return false;
                }

                WeChatOcrReadTrigger trigger = initialTrigger;
                if (activeKeyForMerge is not null)
                {
                    lock (_queueLock)
                    {
                        if (expectedGeneration is { } expGen && expGen != _queueGeneration)
                        {
                            return false;
                        }
                        if (_activeTrigger is not null && string.Equals(_activeKey, activeKeyForMerge, StringComparison.OrdinalIgnoreCase))
                        {
                            trigger = _activeTrigger;
                        }
                        _activeStartedExecution = true;
                    }
                }

                Interlocked.Increment(ref _gateExecutedCount);
                Volatile.Write(ref _lastGateExecutedTrigger, trigger);

                if (isAutoTrigger && !AppServices.Settings.Current.RpaAutoOcrRead)
                {
                    return false;
                }

                var deskStatus = WindowsSessionGuard.CheckInteractiveStatus();
                if (!deskStatus.IsInteractive)
                {
                    AppServices.Logs.Warn("AUTO", $"[OCR读取] 非交互式桌面环境，已跳过：{deskStatus.ReasonCode}");
                    return false;
                }

                var (threadDesk, inputDesk, isDesktopMismatch) = WindowsSessionGuard.GetDesktopIsolationDiagnostic();
                if (isDesktopMismatch)
                {
                    AppServices.Logs.Warn("AUTO",
                        $"[OCR读取] 检测到桌面隔离（threadDesk={threadDesk}, inputDesk={inputDesk}），跨桌面截屏与 SendInput 可能被内核拒绝。");
                }

                if (isAutoTrigger && (AppServices.IsModalDialogOpen || AppServices.VirtualAudio.IsRecordingMic))
                {
                    return false;
                }

                if (trigger.Platform == ImPlatform.WeCom)
                {
                    return await RunWeComReadInternalAsync(trigger, gateCt).ConfigureAwait(false);
                }

                nint hwnd = await ResolveAndValidateTargetWindowAsync(trigger, gateCt);
                if (hwnd == nint.Zero)
                {
                    return false;
                }

                string? uipiErr = Win32WindowHelper.GetPrivilegeMismatchDetail(hwnd);
                if (!string.IsNullOrWhiteSpace(uipiErr))
                {
                    AppServices.Logs.Warn("AUTO", $"[OCR读取] 权限隔离阻止桌面交互：{uipiErr}");
                    return false;
                }

                bool activated = Win32WindowHelper.EnsureWindowTrulyActive(hwnd, humanJitter: true);
                if (!activated && Win32WindowHelper.GetForegroundWindow() != hwnd)
                {
                    _ = Win32WindowHelper.ForceBringToForeground(hwnd);
                    await OcrRpaHelper.DelayJitteredAsync(42, 78, gateCt);
                }

                if (trigger.TargetHwnd == nint.Zero)
                {
                    bool normalized = Win32WindowHelper.EnsureFixedOcrWindowLayout(
                        hwnd,
                        Win32WindowHelper.StandardOcrWeChatLogicalWidth,
                        Win32WindowHelper.StandardOcrWeChatLogicalHeight);
                    if (normalized)
                    {
                        _ = Win32WindowHelper.EnsureWindowTrulyActive(hwnd, humanJitter: true);
                        await OcrRpaHelper.DelayJitteredAsync(72, 118, gateCt);
                    }
                }

                if (!Win32WindowHelper.IsWindow(hwnd) || !Win32WindowHelper.IsWindowVisible(hwnd))
                {
                    return false;
                }

                var visRect = OcrRpaHelper.GetEffectiveWindowRect(
                    hwnd, default, preferVisibleBounds: true, minWidth: 240, minHeight: 200);
                if (visRect.Width < 240 || visRect.Height < 200)
                {
                    return false;
                }

                uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
                double scale = dpi >= 96 ? dpi / 96.0 : 1.0;
                _ = Win32WindowHelper.GetWindowThreadProcessId(hwnd, out uint rawPid);
                int ownerPid = unchecked((int)rawPid);

                // Window is validated and ready — mark WeChat UI mutation epoch before performing desktop interactions
                AppServices.ImOutbound.MarkWeChatUiMutated();

                bool runS1 = (trigger.ScenarioMask & 1) != 0;
                bool runS2 = (trigger.ScenarioMask & 2) != 0;
                bool runS3 = (trigger.ScenarioMask & 4) != 0;
                int totalSteps = (runS1 ? 1 : 0) + (runS2 ? 1 : 0) + (runS3 ? 1 : 0);
                if (totalSteps == 0)
                {
                    return true;
                }

                var cfg = AppServices.Settings.Current;
                using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(cfg);
                using var clipScope = new OcrRpaHelper.ClipboardBackupScope(true);

                int dividerX = Math.Clamp((int)Math.Round(visRect.Width * 0.28), 160, Math.Max(180, visRect.Width / 2));
                int headerBottomY = Math.Clamp((int)Math.Round(56 * scale), 44, Math.Max(48, visRect.Height / 5));
                int stepIndex = 0;

                try
                {
                    if (runS1)
                    {
                        if (Win32WindowHelper.IsEscapePressed()) return false;
                        if (!await ExecuteScenario1Async(
                            hwnd, visRect, scale, trigger, ++stepIndex, totalSteps,
                            div => { dividerX = div.DividerX; headerBottomY = div.HeaderBottomY; },
                            gateCt))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        // Refresh divider geometry when Scenario 1 was skipped
                        var layout = await DetectLayoutFromWindowAsync(visRect, scale, gateCt);
                        dividerX = layout.DividerX;
                        headerBottomY = layout.HeaderBottomY;
                    }

                    if (AppServices.ImOutbound.HasPendingHighPriority || Win32WindowHelper.IsEscapePressed())
                    {
                        return true;
                    }

                    if (runS2)
                    {
                        if (!await ExecuteScenario2Async(
                            hwnd, ownerPid, visRect, dividerX, headerBottomY, scale,
                            ++stepIndex, totalSteps, clipScope, gateCt))
                        {
                            return false;
                        }
                    }

                    if (AppServices.ImOutbound.HasPendingHighPriority || Win32WindowHelper.IsEscapePressed())
                    {
                        return true;
                    }

                    if (runS3)
                    {
                        if (!await ExecuteScenario3Async(
                            hwnd, ownerPid, visRect, dividerX, headerBottomY, scale,
                            trigger.IsGroup, ++stepIndex, totalSteps, gateCt))
                        {
                            return false;
                        }
                    }

                    return true;
                }
                finally
                {
                    OcrVisualOverlay.EndScanSession(fadeMs: OcrRpaHelper.NextJitterMs(90, 130));
                    await clipScope.RestoreAsync(delayMs: OcrRpaHelper.NextJitterMs(15, 34));
                }
            }, ct);
        }

        internal sealed record WeComUnreadReadLoopResult(
            int SessionsRead,
            bool PreemptedByHighPriority,
            bool Cancelled,
            IReadOnlyList<string> VisitedTitles);

        internal static async Task<WeComUnreadReadLoopResult> RunWeComUnreadReadLoopAsync(
            IReadOnlyList<OcrRpaHelper.WeComUnreadSessionCandidate> candidates,
            int maxSessions,
            Func<OcrRpaHelper.WeComUnreadSessionCandidate, int, CancellationToken, Task<bool>> clickAndReadSessionAsync,
            Func<bool> hasPendingHighPriority,
            Func<bool> isEscapePressed,
            CancellationToken ct)
        {
            var visited = new List<string>();
            if (candidates is null || candidates.Count == 0)
            {
                return new WeComUnreadReadLoopResult(0, PreemptedByHighPriority: false, Cancelled: false, visited);
            }

            int sessionsRead = 0;
            int limit = Math.Min(candidates.Count, Math.Clamp(maxSessions, 1, 8));
            for (int idx = 0; idx < limit; idx++)
            {
                if (idx > 0 && hasPendingHighPriority())
                {
                    return new WeComUnreadReadLoopResult(sessionsRead, PreemptedByHighPriority: true, Cancelled: false, visited);
                }
                if (ct.IsCancellationRequested || isEscapePressed())
                {
                    return new WeComUnreadReadLoopResult(sessionsRead, PreemptedByHighPriority: false, Cancelled: true, visited);
                }

                var candidate = candidates[idx];
                bool ok = await clickAndReadSessionAsync(candidate, idx, ct).ConfigureAwait(false);
                if (ok)
                {
                    sessionsRead++;
                    if (!string.IsNullOrWhiteSpace(candidate.Title))
                    {
                        visited.Add(candidate.Title);
                    }
                }
            }

            return new WeComUnreadReadLoopResult(sessionsRead, PreemptedByHighPriority: false, Cancelled: false, visited);
        }

        private async Task<bool> RunWeComReadInternalAsync(
            WeChatOcrReadTrigger trigger,
            CancellationToken gateCt)
        {
            nint hwnd = await ResolveAndValidateWeComWindowAsync(trigger, gateCt).ConfigureAwait(false);
            if (hwnd == nint.Zero)
            {
                return false;
            }

            string? uipiErr = Win32WindowHelper.GetPrivilegeMismatchDetail(hwnd);
            if (!string.IsNullOrWhiteSpace(uipiErr))
            {
                AppServices.Logs.Warn("AUTO", $"[企微OCR读取] 权限隔离阻止桌面交互：{uipiErr}");
                return false;
            }

            bool activated = Win32WindowHelper.EnsureWindowTrulyActive(hwnd, humanJitter: true);
            if (!activated && Win32WindowHelper.GetForegroundWindow() != hwnd)
            {
                _ = Win32WindowHelper.ForceBringToForeground(hwnd);
                await OcrRpaHelper.DelayJitteredAsync(42, 78, gateCt);
            }

            if (trigger.TargetHwnd == nint.Zero)
            {
                bool normalized = Win32WindowHelper.EnsureFixedOcrWindowLayout(
                    hwnd,
                    Win32WindowHelper.StandardOcrWeComLogicalWidth,
                    Win32WindowHelper.StandardOcrWeComLogicalHeight);
                if (normalized)
                {
                    _ = Win32WindowHelper.EnsureWindowTrulyActive(hwnd, humanJitter: true);
                    await OcrRpaHelper.DelayJitteredAsync(72, 118, gateCt);
                }
            }

            if (!Win32WindowHelper.IsWindow(hwnd) || !Win32WindowHelper.IsWindowVisible(hwnd) || Win32WindowHelper.IsIconic(hwnd))
            {
                return false;
            }

            var visRect = OcrRpaHelper.GetEffectiveWindowRect(
                hwnd, default, preferVisibleBounds: true, minWidth: 240, minHeight: 200);
            if (visRect.Width < 240 || visRect.Height < 200)
            {
                return false;
            }

            uint dpi = Win32WindowHelper.GetDpiForWindow(hwnd);
            double scale = dpi >= 96 ? dpi / 96.0 : 1.0;

            var cfg = AppServices.Settings.Current;
            using var overlayScope = OcrRpaHelper.RpaOverlayScope.FromSettings(cfg);
            using var clipScope = new OcrRpaHelper.ClipboardBackupScope(true);

            try
            {
                if (Win32WindowHelper.IsEscapePressed() || AppServices.ImOutbound.HasPendingHighPriority)
                {
                    return false;
                }

                var rail = await DetectWeComLeftRailGeometryAsync(hwnd, visRect, scale, gateCt).ConfigureAwait(false);

                // Ensure「消息」tab is active if WXWork is currently on a non-chat tab (NEVER send VK_ESCAPE!)
                if (AppServices.Ocr.RapidEngine.IsAvailable)
                {
                    double topFx = Math.Max(0.26, rail.ListDividerFrac + 0.005);
                    double topFw = Math.Max(0.40, 1.0 - topFx);
                    var topCheck = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                        hwnd, visRect, topFx, 0.0, topFw, 0.14,
                        "企微OCR顶部页签检查", gateCt, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true);
                    if (topCheck is { } tc &&
                        tc.Ocr.Lines.Any(l =>
                        {
                            string t = l.Text.Trim();
                            return t.Contains("通讯录", StringComparison.Ordinal) ||
                                   t.Contains("工作台", StringComparison.Ordinal) ||
                                   t.Contains("我的文档", StringComparison.Ordinal) ||
                                   t.Contains("收件箱", StringComparison.Ordinal);
                        }))
                    {
                        await EnsureWeComMessageTabActiveAsync(hwnd, visRect, scale, rail.RailRightFrac, gateCt).ConfigureAwait(false);
                        rail = await DetectWeComLeftRailGeometryAsync(hwnd, visRect, scale, gateCt).ConfigureAwait(false);
                    }
                }

                // Step B: Click「未读」in「分组」rail (or safely expand ~5% rail / fallback to「消息」badge)
                if (rail.UnreadButtonRect is { } unreadRect)
                {
                    await ClickWeComUnreadFilterAndWaitAsync(hwnd, visRect, rail, scale, unreadRect, gateCt).ConfigureAwait(false);
                }
                else
                {
                    bool usedUnreadFilter = false;
                    if (rail.ExpandToggleFallbackPoint is { } expandPt)
                    {
                        await OcrRpaHelper.DelayJitteredAsync(24, 52, gateCt);
                        Win32WindowHelper.LeftClickAt(
                            expandPt.X, expandPt.Y, hwnd, "企微展开左侧分组栏", skipReactivate: true, humanJitter: true);
                        await OcrRpaHelper.DelayJitteredAsync(210, 275, gateCt);

                        double popFx = Math.Max(0.035, rail.RailRightFrac + 0.002);
                        var popCheck = AppServices.Ocr.RapidEngine.IsAvailable
                            ? await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                                hwnd, visRect, popFx, 0.36, 0.38, 0.64,
                                "企微检查浮层状态", gateCt, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true)
                            : null;
                        if (popCheck is { } pc &&
                            pc.Ocr.Lines.Any(l => l.Text.Contains("创建", StringComparison.Ordinal) ||
                                                  l.Text.Contains("加入企业", StringComparison.Ordinal)))
                        {
                            DismissWeComPopupSafely(hwnd, visRect, scale);
                            await OcrRpaHelper.DelayJitteredAsync(90, 140, gateCt);
                        }

                        var refreshedRail = await DetectWeComLeftRailGeometryAsync(hwnd, visRect, scale, gateCt).ConfigureAwait(false);
                        if (refreshedRail.UnreadButtonRect is { } unreadAfterExpand)
                        {
                            rail = refreshedRail;
                            await ClickWeComUnreadFilterAndWaitAsync(hwnd, visRect, rail, scale, unreadAfterExpand, gateCt).ConfigureAwait(false);
                            usedUnreadFilter = true;
                        }
                    }

                    if (!usedUnreadFilter)
                    {
                        // Collapsed fallback: detect red unread badge on「消息」icon in ~5% left rail & double-click
                        var (badgeFound, msgX, msgY) = await DetectWeComMessagesUnreadIconAsync(
                            hwnd, visRect, rail, scale, gateCt).ConfigureAwait(false);
                        if (badgeFound || msgX > 0)
                        {
                            await OcrRpaHelper.DelayJitteredAsync(28, 56, gateCt);
                            Win32WindowHelper.DoubleClickAt(
                                msgX, msgY, hwnd, "双击企微左侧消息未读图标", skipReactivate: true, humanJitter: true);
                            await OcrRpaHelper.DelayJitteredAsync(120, 190, gateCt);
                        }
                    }
                }

                if (Win32WindowHelper.IsEscapePressed() || AppServices.ImOutbound.HasPendingHighPriority)
                {
                    return false;
                }

                // Step C: Capture & OCR chat list column to collect eligible unread sessions
                double listFx = Math.Clamp(rail.RailRightFrac + 0.004, 0.04, 0.30);
                double listFw = Math.Clamp(rail.ListDividerFrac - rail.RailRightFrac - 0.008, 0.14, 0.42);
                var listCap = AppServices.Ocr.RapidEngine.IsAvailable
                    ? await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                        hwnd, visRect, listFx, 0.085, listFw, 0.88,
                        "扫描企微未读会话列表", gateCt, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true)
                    : null;

                if (listCap is null)
                {
                    return false;
                }

                var candidates = OcrRpaHelper.ExtractWeComUnreadSessionCandidates(
                    listCap.Value.Ocr,
                    listCap.Value.CropRect,
                    trigger.DisplayName,
                    trigger.AlternateDisplayNames,
                    trigger.MessagePreview);

                if (candidates.Count == 0)
                {
                    AppServices.Logs.Info("AUTO", "[企微OCR读取] 未读列表中暂无可读取的聊天会话，已结束本次扫描。");
                    return true;
                }

                const int MaxWeComSessionsPerRun = 5;
                int totalSteps = Math.Min(candidates.Count, MaxWeComSessionsPerRun);
                var visitedSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var visitedTitleCores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var liveVisitedTitles = new List<string>(totalSteps);
                bool liveUnreadExhausted = false;

                var loopResult = await RunWeComUnreadReadLoopAsync(
                    candidates,
                    MaxWeComSessionsPerRun,
                    clickAndReadSessionAsync: async (initialCand, idx, token) =>
                    {
                        if (liveUnreadExhausted ||
                            token.IsCancellationRequested ||
                            Win32WindowHelper.IsEscapePressed() ||
                            AppServices.IsModalDialogOpen ||
                            AppServices.VirtualAudio.IsRecordingMic)
                        {
                            return false;
                        }

                        if (!Win32WindowHelper.IsWindow(hwnd) || !Win32WindowHelper.IsWindowVisible(hwnd) || Win32WindowHelper.IsIconic(hwnd))
                        {
                            return false;
                        }

                        visRect = OcrRpaHelper.GetEffectiveWindowRect(
                            hwnd, visRect, preferVisibleBounds: true, minWidth: 240, minHeight: 200);

                        OcrRpaHelper.WeComUnreadSessionCandidate liveCand = initialCand;
                        if (idx > 0)
                        {
                            // Re-scan live「未读」list because marking row 0 read removes/shifts subsequent rows!
                            var liveListCap = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                                hwnd, visRect, listFx, 0.085, listFw, 0.88,
                                "重扫企微未读列表", token, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true);
                            if (liveListCap is null)
                            {
                                liveUnreadExhausted = true;
                                return false;
                            }

                            var liveCandidates = OcrRpaHelper.ExtractWeComUnreadSessionCandidates(
                                liveListCap.Value.Ocr,
                                liveListCap.Value.CropRect,
                                trigger.DisplayName,
                                trigger.AlternateDisplayNames,
                                trigger.MessagePreview);

                            var nextUnvisited = liveCandidates.FirstOrDefault(c =>
                            {
                                if (visitedSignatures.Contains(c.RowSignature)) return false;
                                string tCore = OcrTextMatcher.ExtractTitleCore(c.Title);
                                if (!string.IsNullOrEmpty(tCore) && visitedTitleCores.Contains(tCore)) return false;
                                return true;
                            });

                            if (nextUnvisited is null)
                            {
                                liveUnreadExhausted = true;
                                return false;
                            }
                            liveCand = nextUnvisited;
                        }

                        visitedSignatures.Add(liveCand.RowSignature);
                        string liveTitleCore = OcrTextMatcher.ExtractTitleCore(liveCand.Title);
                        if (!string.IsNullOrEmpty(liveTitleCore))
                        {
                            visitedTitleCores.Add(liveTitleCore);
                        }

                        await OcrRpaHelper.DelayJitteredAsync(26, 54, token);
                        var clickDiag = Win32WindowHelper.LeftClickAt(
                            liveCand.ClickX,
                            liveCand.ClickY,
                            hwnd,
                            $"点击企微未读会话「{liveCand.Title}」",
                            skipReactivate: true,
                            humanJitter: true);
                        if (clickDiag.SendDown == 0 || clickDiag.SendUp == 0)
                        {
                            LogCriticalFailureTelemetry("企微未读读取-点击会话", clickDiag.LastError);
                            return false;
                        }

                        await OcrRpaHelper.DelayJitteredAsync(140, 220, token);
                        if (token.IsCancellationRequested || Win32WindowHelper.IsEscapePressed())
                        {
                            return false;
                        }

                        // Verify opened right-pane header does not match a blocked non-chat title
                        double hdrFx = Math.Max(0.26, rail.ListDividerFrac + 0.005);
                        double hdrFw = Math.Max(0.40, 1.0 - hdrFx);
                        var hdrCap = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                            hwnd, visRect, hdrFx, 0.0, hdrFw, 0.14,
                            "企微核验右侧会话标题", token, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true);
                        if (hdrCap is { } hc)
                        {
                            var headerRows = OcrTextMatcher.MergeSameRowFragments(
                                hc.Ocr.Lines
                                    .Where(l => !string.IsNullOrWhiteSpace(l.Text) &&
                                                l.Bounds.X <= hc.Ocr.ImageWidth * 0.88 &&
                                                (l.Bounds.Y + l.Bounds.Height * 0.5) <= hc.Ocr.ImageHeight * 0.85)
                                    .OrderBy(l => l.Bounds.Y)
                                    .ThenBy(l => l.Bounds.X)
                                    .ToList());
                            if (headerRows.Any(r => OcrTextMatcher.IsBlockedWeComNonChatTitle(r.Text)))
                            {
                                AppServices.Logs.Info("AUTO", $"[企微OCR读取] 跳过非聊天系统会话「{liveCand.Title}」。");
                                return false;
                            }
                        }

                        double paneFx = Math.Max(0.26, rail.ListDividerFrac + 0.004);
                        double paneFw = Math.Max(0.40, 1.0 - paneFx - 0.01);
                        var chatCap = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                            hwnd, visRect, paneFx, 0.12, paneFw, 0.70,
                            "识别企微未读会话消息", token,
                            settleDelayMs: OcrRpaHelper.NextJitterMs(15, 32),
                            showOverlay: false,
                            preferVisibleBounds: true);

                        if (chatCap is { } cc)
                        {
                            var boxes = ConvertOcrLinesToVisualBoxes(cc.CropRect, cc.Ocr, highlightFirstCount: 2);
                            var streamLines = cc.Ocr.Lines
                                .Select(l => l.Text.Trim())
                                .Where(t => !string.IsNullOrWhiteSpace(t))
                                .Take(6)
                                .ToList();

                            OcrVisualOverlay.BeginScanSession(
                                ToRectInt32(visRect),
                                "企微未读消息视觉识别",
                                idx + 1,
                                totalSteps);
                            OcrVisualOverlay.UpdateScanTarget(
                                ToRectInt32(cc.CropRect),
                                $"企微会话消息区（{liveCand.Title}）",
                                $"OCR 已识别 {boxes.Count} 行文本");
                            OcrVisualOverlay.AppendRecognizedLines(boxes, "企微会话内容 OCR 识别", streamLines);
                            liveVisitedTitles.Add(liveCand.Title);
                            AppServices.Logs.Info("AUTO",
                                $"[企微OCR读取] 已识别未读会话「{liveCand.Title}」：{boxes.Count} 行（进度={idx + 1}/{totalSteps}）。");
                            await DelayForOverlayViewingAsync(OcrRpaHelper.NextJitterMs(190, 280), token);
                            return true;
                        }

                        return false;
                    },
                    hasPendingHighPriority: () => AppServices.ImOutbound.HasPendingHighPriority,
                    isEscapePressed: Win32WindowHelper.IsEscapePressed,
                    ct: gateCt).ConfigureAwait(false);

                AppServices.Logs.Info("AUTO",
                    $"[企微OCR读取] 扫描完成：读取={loopResult.SessionsRead}，抢占={loopResult.PreemptedByHighPriority}，取消={loopResult.Cancelled}，会话=[{string.Join("、", liveVisitedTitles)}]。");
                return true;
            }
            finally
            {
                OcrVisualOverlay.EndScanSession(fadeMs: OcrRpaHelper.NextJitterMs(90, 130));
                await clipScope.RestoreAsync(delayMs: OcrRpaHelper.NextJitterMs(15, 34));
            }
        }

        private static async Task<nint> ResolveAndValidateWeComWindowAsync(
            WeChatOcrReadTrigger trigger,
            CancellationToken ct)
        {
            static bool IsLoginWindow(nint hwnd)
            {
                string cls = Win32WindowHelper.GetWindowClassName(hwnd);
                return cls.Equals("WeChatLogin", StringComparison.OrdinalIgnoreCase) ||
                       cls.Equals("WeWorkLoginWindow", StringComparison.OrdinalIgnoreCase);
            }

            if (trigger.TargetHwnd != nint.Zero)
            {
                if (!Win32WindowHelper.IsWindow(trigger.TargetHwnd) ||
                    !Win32WindowHelper.IsWindowVisible(trigger.TargetHwnd) ||
                    Win32WindowHelper.IsIconic(trigger.TargetHwnd) ||
                    IsLoginWindow(trigger.TargetHwnd))
                {
                    AppServices.Logs.Warn("AUTO", $"[企微OCR读取] 指定目标窗口无效、不可见或为登录页 (0x{trigger.TargetHwnd:X})，已跳过。");
                    return nint.Zero;
                }

                if (!Win32WindowHelper.GetVisibleWindowRect(trigger.TargetHwnd, out var rect) ||
                    rect.Width < 240 || rect.Height < 200)
                {
                    AppServices.Logs.Warn("AUTO", $"[企微OCR读取] 指定目标窗口尺寸无效 (0x{trigger.TargetHwnd:X})，已跳过。");
                    return nint.Zero;
                }

                return trigger.TargetHwnd;
            }

            var ensure = await AppServices.WeChatWindows.EnsureEnterpriseWeChatWindowReadyAsync(ct).ConfigureAwait(false);
            if (!ensure.Success || ensure.Window is null || IsLoginWindow(ensure.Window.Hwnd))
            {
                AppServices.Logs.Info("AUTO", $"[企微OCR读取] 未检测到可用企业微信主窗口：{ensure.Message}");
                return nint.Zero;
            }

            return ensure.Window.Hwnd;
        }

        private static async Task<OcrRpaHelper.WeComLeftRailGeometry> DetectWeComLeftRailGeometryAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            double scale,
            CancellationToken ct)
        {
            int stripW = Math.Clamp((int)Math.Ceiling(visRect.Width * 0.50), 160, visRect.Width);
            using var leftStripBmp = await Task.Run(
                () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(visRect.Left, visRect.Top, stripW, visRect.Height),
                ct);

            OcrRecognitionResult? railOcr = null;
            Win32WindowHelper.RECT railCropRect = new()
            {
                Left = visRect.Left,
                Top = visRect.Top + (int)Math.Floor(visRect.Height * 0.42),
                Right = visRect.Left + Math.Max(64, (int)Math.Ceiling(visRect.Width * 0.17)),
                Bottom = visRect.Bottom
            };

            if (AppServices.Ocr.RapidEngine.IsAvailable)
            {
                var railCap = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                    hwnd, visRect, 0.0, 0.42, 0.17, 0.58,
                    "企微OCR检测左侧分组栏", ct, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true);
                if (railCap is { } rc)
                {
                    railOcr = rc.Ocr;
                    railCropRect = rc.CropRect;
                }
            }

            return OcrRpaHelper.DetectWeComLeftRailFromInputs(visRect, leftStripBmp, railOcr, railCropRect, scale);
        }

        private static void DismissWeComPopupSafely(nint hwnd, Win32WindowHelper.RECT visRect, double scale)
        {
            if (hwnd == nint.Zero || !Win32WindowHelper.IsWindowVisible(hwnd) || Win32WindowHelper.IsIconic(hwnd))
            {
                return;
            }
            int safeX = visRect.Left + (int)Math.Round(visRect.Width * 0.62);
            int safeY = visRect.Top + (int)Math.Round(16 * Math.Max(0.4, scale));
            if (Win32WindowHelper.IsPointOwnedByWindowProcess(safeX, safeY, hwnd))
            {
                Win32WindowHelper.LeftClickAt(safeX, safeY, hwnd, "企微OCR点击标题栏空白收起浮层", skipReactivate: true);
            }
        }

        private static async Task EnsureWeComMessageTabActiveAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            double scale,
            double railRightFrac,
            CancellationToken ct)
        {
            if (AppServices.Ocr.RapidEngine.IsAvailable)
            {
                double railFw = Math.Clamp(railRightFrac + 0.025, 0.08, 0.22);
                var railCap = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                    hwnd, visRect, 0.0, 0.06, railFw, 0.28,
                    "企微OCR定位消息页签", ct, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true);
                if (railCap is { } rc)
                {
                    var msgLine = rc.Ocr.Lines.FirstOrDefault(l => l.Text.Trim().Equals("消息", StringComparison.Ordinal));
                    if (msgLine is not null)
                    {
                        var (mx, my) = OcrRpaHelper.ImageCenterToScreen(rc.CropRect, rc.Ocr, msgLine.Bounds);
                        Win32WindowHelper.LeftClickAt(mx, my, hwnd, "企微OCR切回消息页签", skipReactivate: true, humanJitter: true);
                        await OcrRpaHelper.DelayJitteredAsync(140, 210, ct);
                        return;
                    }
                }
            }

            double s = scale > 0.4 ? scale : 1.0;
            int fbX = railRightFrac >= 0.08
                ? visRect.Left + (int)Math.Round(visRect.Width * Math.Max(0.03, railRightFrac * 0.45))
                : visRect.Left + (int)Math.Round(Math.Clamp(28 * s, 16, Math.Max(28, visRect.Width * 0.04)));
            int fbY = visRect.Top + (int)Math.Round(86 * s);
            Win32WindowHelper.LeftClickAt(fbX, fbY, hwnd, "企微OCR切回消息图标(兜底)", skipReactivate: true, humanJitter: true);
            await OcrRpaHelper.DelayJitteredAsync(140, 210, ct);
        }

        private static async Task ClickWeComUnreadFilterAndWaitAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            OcrRpaHelper.WeComLeftRailGeometry rail,
            double scale,
            RectInt32 unreadRect,
            CancellationToken ct)
        {
            var (listRect, _) = OcrRpaHelper.ComputeWeComSessionListBounds(visRect, rail, scale);
            byte[]? beforeListBgra = Win32WindowHelper.CaptureScreenRectBgra(
                listRect.Left, listRect.Top, listRect.Width, listRect.Height);

            int ux = unreadRect.X + unreadRect.Width / 2;
            int uy = unreadRect.Y + unreadRect.Height / 2;
            await OcrRpaHelper.DelayJitteredAsync(24, 52, ct);
            Win32WindowHelper.LeftClickAt(ux, uy, hwnd, "点击企微左侧「未读」分组", skipReactivate: true, humanJitter: true);

            _ = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                listRect,
                beforeListBgra,
                minDiffPixels: 28,
                maxWaitMs: 420,
                pollIntervalMs: 28,
                settleMs: 48,
                pixelStep: 2,
                ct: ct,
                jitterTiming: true);
        }

        private static async Task<(bool FoundBadge, int ScreenX, int ScreenY)> DetectWeComMessagesUnreadIconAsync(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            OcrRpaHelper.WeComLeftRailGeometry rail,
            double scale,
            CancellationToken ct)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int stripW = Math.Clamp(rail.RailRightX + (int)Math.Round(12 * s), 48, Math.Max(64, visRect.Width / 4));
            int stripH = Math.Clamp((int)Math.Round(visRect.Height * 0.35), 140, visRect.Height);
            using var bmp = await Task.Run(
                () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(visRect.Left, visRect.Top, stripW, stripH),
                ct);

            if (bmp is not null)
            {
                byte[] pixels = CoreMediaImagingService.CopyBgraPixels(bmp);
                int w = bmp.PixelWidth;
                int h = bmp.PixelHeight;
                int x0 = Math.Clamp((int)Math.Round(4 * s), 0, w - 1);
                int x1 = Math.Clamp(rail.RailRightX, x0 + 1, w);
                int y0 = Math.Clamp((int)Math.Round(44 * s), 0, h - 1);
                int y1 = Math.Clamp((int)Math.Round(165 * s), y0 + 1, h);

                long sumRedX = 0;
                long sumRedY = 0;
                int redPixels = 0;
                for (int y = y0; y < y1; y++)
                {
                    int rowOff = y * w * 4;
                    for (int x = x0; x < x1; x++)
                    {
                        int idx = rowOff + x * 4;
                        byte b = pixels[idx];
                        byte g = pixels[idx + 1];
                        byte r = pixels[idx + 2];
                        if (r >= 195 && g <= 110 && b <= 110 && (r - Math.Max(g, b)) >= 95)
                        {
                            sumRedX += x;
                            sumRedY += y;
                            redPixels++;
                        }
                    }
                }

                if (redPixels >= Math.Max(8, (int)Math.Round(10 * s * s)))
                {
                    int avgX = (int)(sumRedX / redPixels);
                    int avgY = (int)(sumRedY / redPixels);
                    int iconX = visRect.Left + Math.Clamp(avgX - (int)Math.Round(8 * s), (int)Math.Round(14 * s), Math.Max(16, rail.RailRightX - 10));
                    int iconY = visRect.Top + Math.Clamp(avgY + (int)Math.Round(6 * s), y0, y1 - 4);
                    return (true, iconX, iconY);
                }
            }

            if (AppServices.Ocr.RapidEngine.IsAvailable)
            {
                double railFw = Math.Clamp(rail.RailRightFrac + 0.025, 0.08, 0.22);
                var railCap = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                    hwnd, visRect, 0.0, 0.06, railFw, 0.28,
                    "企微定位消息图标", ct, settleDelayMs: 0, showOverlay: false, preferVisibleBounds: true);
                if (railCap is { } rc)
                {
                    var msgLine = rc.Ocr.Lines.FirstOrDefault(l => l.Text.Trim().Equals("消息", StringComparison.Ordinal));
                    if (msgLine is not null)
                    {
                        var (mx, my) = OcrRpaHelper.ImageCenterToScreen(rc.CropRect, rc.Ocr, msgLine.Bounds);
                        return (false, mx, my);
                    }
                }
            }

            int fbX = visRect.Left + Math.Clamp((int)Math.Round(28 * s), 14, Math.Max(20, rail.RailRightX / 2));
            int fbY = visRect.Top + (int)Math.Round(96 * s);
            return (false, fbX, fbY);
        }

        private static async Task<nint> ResolveAndValidateTargetWindowAsync(
            WeChatOcrReadTrigger trigger,
            CancellationToken ct)
        {
            if (trigger.TargetHwnd != nint.Zero)
            {
                if (!Win32WindowHelper.IsWindow(trigger.TargetHwnd) ||
                    !Win32WindowHelper.IsWindowVisible(trigger.TargetHwnd) ||
                    Win32WindowHelper.IsIconic(trigger.TargetHwnd))
                {
                    AppServices.Logs.Warn("AUTO", $"[OCR读取] 指定目标窗口无效或不可见 (0x{trigger.TargetHwnd:X})，已跳过。");
                    return nint.Zero;
                }

                if (!Win32WindowHelper.GetVisibleWindowRect(trigger.TargetHwnd, out var rect) ||
                    rect.Width < 240 || rect.Height < 200)
                {
                    AppServices.Logs.Warn("AUTO", $"[OCR读取] 指定目标窗口尺寸无效 (0x{trigger.TargetHwnd:X})，已跳过。");
                    return nint.Zero;
                }

                return trigger.TargetHwnd;
            }

            var ensure = await AppServices.WeChatWindows.EnsurePersonalWeChatWindowReadyAsync(
                autoLaunchIfClosed: false,
                allowLoginPageSuccess: false,
                ct: ct);
            if (!ensure.Success || ensure.Window is null)
            {
                AppServices.Logs.Info("AUTO", $"[OCR读取] 未检测到可用微信 4.x 主窗口：{ensure.Message}");
                return nint.Zero;
            }

            return ensure.Window.Hwnd;
        }

        private static async Task<(int DividerX, int HeaderBottomY)> DetectLayoutFromWindowAsync(
            Win32WindowHelper.RECT visRect,
            double scale,
            CancellationToken ct)
        {
            double s = scale > 0.4 ? scale : 1.0;
            int capH = Math.Clamp((int)Math.Ceiling(visRect.Height * 0.22), 64, Math.Max(64, visRect.Height));
            using var bmp = await Task.Run(
                () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(
                    visRect.Left, visRect.Top, visRect.Width, capH),
                ct);
            if (bmp is null)
            {
                int fallbackX = Math.Clamp((int)Math.Round(visRect.Width * 0.26), 140, Math.Max(140, visRect.Width / 2));
                int fallbackHeaderY = Math.Clamp(
                    Math.Max((int)Math.Round(visRect.Height * 0.102), (int)Math.Round(56 * s)),
                    54,
                    Math.Max(54, visRect.Height - 2));
                return (fallbackX, fallbackHeaderY);
            }

            var ocr = AppServices.Ocr.RapidEngine.IsAvailable
                ? await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct)
                : new OcrRecognitionResult { ImageWidth = bmp.PixelWidth, ImageHeight = bmp.PixelHeight, Lines = [] };

            return OcrRpaHelper.DetectWeChatLayoutDividers(bmp, ocr, visRect.Height, scale);
        }

        internal sealed record UnreadJumpLoopResult(
            bool Matched,
            int MatchedRowIndex,
            bool AlreadyOpenInRightPane,
            bool PreemptedByHighPriority,
            bool InputFailed,
            int AttemptsDone,
            OcrRpaHelper.SessionRowMatchEvaluation? LastEvaluation);

        internal static async Task<UnreadJumpLoopResult> RunUnreadJumpVerificationLoopAsync(
            WeChatOcrReadTrigger trigger,
            int maxAttempts,
            bool ocrAvailable,
            Func<int, CancellationToken, Task<(bool SendOk, bool ListChanged)>> performDoubleClickAsync,
            Func<int, CancellationToken, Task<OcrRecognitionResult?>> captureSessionRowOcrAsync,
            Func<CancellationToken, Task<OcrRecognitionResult?>> captureRightHeaderOcrAsync,
            Func<bool> hasPendingHighPriority,
            Func<bool> isEscapePressed,
            CancellationToken ct)
        {
            int safeMax = Math.Clamp(maxAttempts, 1, 12);
            var seenRowSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            OcrRpaHelper.SessionRowMatchEvaluation? lastRowEval = null;
            int attemptsDone = 0;
            bool listStoppedMoving = false;
            string targetLabel = trigger.DisplayName ?? trigger.SessionUsername ?? "最新会话";

            for (int attempt = 1; attempt <= safeMax; attempt++)
            {
                if (ct.IsCancellationRequested || isEscapePressed())
                {
                    return new UnreadJumpLoopResult(false, -1, false, false, false, attemptsDone, lastRowEval);
                }
                if (attempt > 1 && hasPendingHighPriority())
                {
                    return new UnreadJumpLoopResult(false, -1, false, true, false, attemptsDone, lastRowEval);
                }

                var (sendOk, listChanged) = await performDoubleClickAsync(attempt, ct).ConfigureAwait(false);
                if (!sendOk)
                {
                    return new UnreadJumpLoopResult(false, -1, false, false, true, attemptsDone, lastRowEval);
                }
                attemptsDone = attempt;

                if (attempt >= 2 && !listChanged)
                {
                    listStoppedMoving = true;
                    break;
                }

                if (!ocrAvailable)
                {
                    return new UnreadJumpLoopResult(true, 0, false, false, false, attemptsDone, null);
                }

                var row1Ocr = await captureSessionRowOcrAsync(0, ct).ConfigureAwait(false);
                var eval = OcrRpaHelper.EvaluateFirstSessionRowMatch(
                    row1Ocr,
                    trigger.DisplayName,
                    trigger.AlternateDisplayNames,
                    trigger.MessagePreview,
                    trigger.SessionUsername);
                lastRowEval = eval;

                if (eval.IsMatch)
                {
                    AppServices.Logs.Info("AUTO",
                        $"[OCR读取-未读定位] 第 {attempt} 次双击未读图标命中首行目标会话「{targetLabel}」（判定={eval.Kind}，识别={eval.ObservedSummary}）。");
                    return new UnreadJumpLoopResult(true, 0, false, false, false, attemptsDone, eval);
                }

                AppServices.Logs.Info("AUTO",
                    $"[OCR读取-未读定位] 第 {attempt} 次双击未读图标首行为「{eval.ObservedSummary}」（{eval.Kind}，非目标「{targetLabel}」），继续双击排查。");

                if (eval.RowSignature.Length >= 3)
                {
                    if (attempt >= 2 && !seenRowSignatures.Add(eval.RowSignature))
                    {
                        break;
                    }
                    seenRowSignatures.Add(eval.RowSignature);
                }
            }

            if (ocrAvailable && listStoppedMoving)
            {
                for (int rowIdx = 1; rowIdx <= 2; rowIdx++)
                {
                    if (ct.IsCancellationRequested || isEscapePressed()) break;
                    var candOcr = await captureSessionRowOcrAsync(rowIdx, ct).ConfigureAwait(false);
                    var candEval = OcrRpaHelper.EvaluateFirstSessionRowMatch(
                        candOcr,
                        trigger.DisplayName,
                        trigger.AlternateDisplayNames,
                        trigger.MessagePreview,
                        trigger.SessionUsername);
                    if (candEval.IsMatch)
                    {
                        AppServices.Logs.Info("AUTO",
                            $"[OCR读取-未读定位] 列表已到底部，在可见第 {rowIdx + 1} 行命中目标会话「{targetLabel}」（{candEval.ObservedSummary}）。");
                        return new UnreadJumpLoopResult(true, rowIdx, false, false, false, attemptsDone, candEval);
                    }
                }
            }

            if (ocrAvailable && !ct.IsCancellationRequested && !isEscapePressed())
            {
                var headerOcr = await captureRightHeaderOcrAsync(ct).ConfigureAwait(false);
                if (OcrRpaHelper.MatchesChatHeaderTitle(headerOcr, trigger.DisplayName, trigger.AlternateDisplayNames))
                {
                    AppServices.Logs.Info("AUTO",
                        $"[OCR读取-未读定位] 目标会话「{targetLabel}」已在右侧打开，跳过误点未读首行（首行：「{lastRowEval?.ObservedSummary}」）。");
                    return new UnreadJumpLoopResult(false, -1, true, false, false, attemptsDone, lastRowEval);
                }
            }

            return new UnreadJumpLoopResult(false, -1, false, false, false, attemptsDone, lastRowEval);
        }

        private static async Task<bool> ExecuteScenario1Async(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            double scale,
            WeChatOcrReadTrigger trigger,
            int stepIndex,
            int totalSteps,
            Action<(int DividerX, int HeaderBottomY)> onLayoutDetected,
            CancellationToken ct)
        {
            using var fullBmp = await Task.Run(
                () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(
                    visRect.Left, visRect.Top, visRect.Width, visRect.Height),
                ct);
            if (fullBmp is null)
            {
                LogCriticalFailureTelemetry("未读定位-初始截屏", lastError: 0);
                return false;
            }

            var topOcr = new OcrRecognitionResult
            {
                ImageWidth = fullBmp.PixelWidth,
                ImageHeight = fullBmp.PixelHeight,
                Lines = []
            };
            if (AppServices.Ocr.RapidEngine.IsAvailable)
            {
                var topRes = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                    hwnd, visRect,
                    fracX: 0.0, fracY: 0.0, fracW: 0.55, fracH: 0.16,
                    stageLabel: "定位左侧会话与分割线",
                    ct: ct,
                    settleDelayMs: 0,
                    showOverlay: false,
                    preferVisibleBounds: true);
                if (topRes is { } tr)
                {
                    topOcr = tr.Ocr;
                }
            }

            var layout = OcrRpaHelper.DetectWeChatLayoutDividers(fullBmp, topOcr, visRect.Height, scale);
            onLayoutDetected(layout);

            // 1a. Detect Run-1 Messages icon + red unread badge and repeatedly double-click until the first
            // visible session row matches the target conversation that received the message (skipping official accounts / other chats)
            bool hasRed = Win32WindowHelper.DetectWeChatMessagesUnreadBadgeInBitmap(
                fullBmp, scale, out int iconLocalX, out int iconLocalY, out _);
            int run1ScreenX = visRect.Left + iconLocalX;
            int run1ScreenY = visRect.Top + iconLocalY;
            if (!hasRed && Win32WindowHelper.TryGetWeChatMessagesUnreadAnchor(hwnd, out int pwX, out int pwY, out bool pwRed) && pwRed)
            {
                run1ScreenX = pwX;
                run1ScreenY = pwY;
                hasRed = true;
            }

            const int MaxUnreadJumpAttempts = 8;
            var listWatchRect = OcrRpaHelper.ComputeSessionListWatchRect(
                visRect, fullBmp, layout.DividerX, layout.HeaderBottomY, scale);
            var firstRowGeometry = OcrRpaHelper.ComputeFirstSessionRowTarget(
                visRect, fullBmp, layout.DividerX, layout.HeaderBottomY, scale);
            bool ocrAvailable = AppServices.Ocr.RapidEngine.IsAvailable;
            string targetLabel = trigger.DisplayName ?? trigger.SessionUsername ?? "最新会话";

            var jumpResult = await RunUnreadJumpVerificationLoopAsync(
                trigger,
                MaxUnreadJumpAttempts,
                ocrAvailable,
                performDoubleClickAsync: async (attempt, token) =>
                {
                    byte[]? beforeListBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        listWatchRect.Left, listWatchRect.Top, listWatchRect.Width, listWatchRect.Height);

                    await OcrRpaHelper.DelayJitteredAsync(attempt == 1 ? 22 : 34, attempt == 1 ? 46 : 64, token);
                    var dblDiag = Win32WindowHelper.DoubleClickAt(
                        run1ScreenX,
                        run1ScreenY,
                        hwnd,
                        attempt == 1 ? "双击未读消息图标" : $"第{attempt}次双击未读图标",
                        skipReactivate: true,
                        humanJitter: true);
                    if (dblDiag.SendDown == 0 || dblDiag.SendUp == 0)
                    {
                        LogCriticalFailureTelemetry("未读定位-双击未读图标", dblDiag.LastError);
                        return (false, false);
                    }

                    var (listChanged, _, _) = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                        listWatchRect,
                        beforeListBgra,
                        minDiffPixels: 36,
                        maxWaitMs: 125,
                        pollIntervalMs: 20,
                        settleMs: 24,
                        pixelStep: 3,
                        ct: token,
                        jitterTiming: true);
                    return (true, listChanged);
                },
                captureSessionRowOcrAsync: async (rowIdx, token) =>
                {
                    var rowTarget = rowIdx == 0
                        ? firstRowGeometry
                        : OcrRpaHelper.ComputeIndexedSessionRowTarget(
                            visRect, fullBmp, layout.DividerX, layout.HeaderBottomY, scale, rowIdx);
                    if (rowIdx > 0 && rowTarget.ScreenRect.Y <= firstRowGeometry.ScreenRect.Y + 12)
                    {
                        return null;
                    }
                    return await CaptureScreenRectOcrAsync(rowTarget.ScreenRect, token);
                },
                captureRightHeaderOcrAsync: async token =>
                {
                    int hdrLeft = visRect.Left + Math.Clamp(layout.DividerX + 6, 40, Math.Max(40, visRect.Width - 120));
                    int hdrW = Math.Max(64, visRect.Right - hdrLeft - (int)Math.Round(110 * Math.Max(0.4, scale)));
                    int hdrH = Math.Clamp(layout.HeaderBottomY, 32, Math.Max(32, visRect.Height / 5));
                    return await CaptureScreenRectOcrAsync(new RectInt32(hdrLeft, visRect.Top, hdrW, hdrH), token);
                },
                hasPendingHighPriority: () => AppServices.ImOutbound.HasPendingHighPriority,
                isEscapePressed: Win32WindowHelper.IsEscapePressed,
                ct: ct);

            if (jumpResult.InputFailed)
            {
                return false;
            }
            if (jumpResult.PreemptedByHighPriority)
            {
                return true;
            }

            OcrRpaHelper.TopSessionRowTarget? matchedRowTarget = null;
            if (jumpResult.Matched)
            {
                if (!ocrAvailable)
                {
                    using var postScrollBmp = await Task.Run(
                        () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(
                            visRect.Left, visRect.Top, visRect.Width, visRect.Height),
                        ct);
                    if (postScrollBmp is null)
                    {
                        LogCriticalFailureTelemetry("未读定位-滚动后截屏", lastError: 0);
                        return false;
                    }
                    matchedRowTarget = OcrRpaHelper.LocateTopUnreadSessionRow(
                        visRect, postScrollBmp, layout.DividerX, layout.HeaderBottomY, scale);
                }
                else
                {
                    matchedRowTarget = jumpResult.MatchedRowIndex == 0
                        ? firstRowGeometry
                        : OcrRpaHelper.ComputeIndexedSessionRowTarget(
                            visRect, fullBmp, layout.DividerX, layout.HeaderBottomY, scale, jumpResult.MatchedRowIndex);
                }
            }

            if (matchedRowTarget is null && !jumpResult.AlreadyOpenInRightPane)
            {
                AppServices.Logs.Warn("AUTO",
                    $"[OCR读取-未读定位] 经 {jumpResult.AttemptsDone} 次双击未读图标未匹配到目标会话「{targetLabel}」（最后首行：「{jumpResult.LastEvaluation?.ObservedSummary}」），已跳过点击以免误入公众号或其他会话。");
                return false;
            }

            int attemptsDone = jumpResult.AttemptsDone;

            if (matchedRowTarget is { } clickRow)
            {
                await OcrRpaHelper.DelayJitteredAsync(24, 52, ct);
                var rowClickDiag = Win32WindowHelper.LeftClickAt(
                    clickRow.ScreenX, clickRow.ScreenY, hwnd, "点击匹配未读会话", skipReactivate: true, humanJitter: true);
                if (rowClickDiag.SendDown == 0 || rowClickDiag.SendUp == 0)
                {
                    LogCriticalFailureTelemetry("未读定位-点击置顶会话", rowClickDiag.LastError);
                    return false;
                }
                await OcrRpaHelper.DelayJitteredAsync(62, 102, ct);
            }

            // 1c. Capture right message pane & run RapidOCR
            double paneFracX = Math.Clamp((double)(layout.DividerX + 4) / Math.Max(1, visRect.Width), 0.18, 0.55);
            double paneFracY = Math.Clamp((double)(layout.HeaderBottomY + 4) / Math.Max(1, visRect.Height), 0.05, 0.25);
            double paneFracW = Math.Clamp(1.0 - paneFracX - 0.01, 0.35, 0.80);
            double paneFracH = Math.Clamp(0.82 - paneFracY, 0.45, 0.82);

            var chatCap = await OcrRpaHelper.CaptureWindowCropAndOcrAsync(
                hwnd, visRect,
                fracX: paneFracX, fracY: paneFracY, fracW: paneFracW, fracH: paneFracH,
                stageLabel: "识别当前会话消息内容",
                ct: ct,
                settleDelayMs: OcrRpaHelper.NextJitterMs(15, 32),
                showOverlay: false,
                preferVisibleBounds: true);

            if (chatCap is { } cc)
            {
                var boxes = ConvertOcrLinesToVisualBoxes(cc.CropRect, cc.Ocr, highlightFirstCount: 2);
                var streamLines = cc.Ocr.Lines
                    .Select(l => l.Text.Trim())
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Take(6)
                    .ToList();

                OcrVisualOverlay.BeginScanSession(
                    ToRectInt32(visRect),
                    "未读消息定位与会话识别",
                    stepIndex,
                    totalSteps);
                OcrVisualOverlay.UpdateScanTarget(
                    ToRectInt32(cc.CropRect),
                    $"会话消息区（{trigger.DisplayName ?? trigger.SessionUsername ?? "未读会话"}）",
                    $"OCR 已识别 {boxes.Count} 行文本");
                OcrVisualOverlay.AppendRecognizedLines(boxes, "会话内容 OCR 识别", streamLines);
                AppServices.Logs.Info("AUTO",
                    $"[OCR读取-未读定位] 双击未读定位并识别会话「{targetLabel}」：{boxes.Count} 行（尝试={attemptsDone}次，红点={(hasRed ? "有" : "无")}）。");
                await DelayForOverlayViewingAsync(OcrRpaHelper.NextJitterMs(220, 310), ct);
            }
            return true;
        }

        private static async Task<OcrRecognitionResult?> CaptureScreenRectOcrAsync(
            RectInt32 screenRect,
            CancellationToken ct)
        {
            if (screenRect.Width <= 8 || screenRect.Height <= 8) return null;
            using var bmp = await Task.Run(
                () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(
                    screenRect.X, screenRect.Y, screenRect.Width, screenRect.Height),
                ct);
            if (bmp is null) return null;
            return await AppServices.Ocr.RapidEngine.RecognizeAsync(bmp, ct);
        }

        private static async Task<bool> ExecuteScenario2Async(
            nint mainHwnd,
            int ownerPid,
            Win32WindowHelper.RECT visRect,
            int dividerX,
            int headerBottomY,
            double scale,
            int stepIndex,
            int totalSteps,
            OcrRpaHelper.ClipboardBackupScope clipScope,
            CancellationToken ct)
        {
            var headerBtns = await OcrRpaHelper.LocateWeChatHeaderButtonsAsync(
                mainHwnd, visRect, dividerX, headerBottomY, scale, ct);

            await OcrRpaHelper.DelayJitteredAsync(25, 55, ct);
            var histClickDiag = Win32WindowHelper.LeftClickAt(
                headerBtns.ChatHistoryX,
                headerBtns.ChatHistoryY,
                mainHwnd,
                "点击聊天记录",
                skipReactivate: true,
                humanJitter: true);
            if (histClickDiag.SendDown == 0 || histClickDiag.SendUp == 0)
            {
                LogCriticalFailureTelemetry("记录提取-点击聊天记录", histClickDiag.LastError);
                return false;
            }

            Win32WindowHelper.TopLevelWindowRect? popup = null;
            for (int attempt = 0; attempt < 28; attempt++)
            {
                await OcrRpaHelper.DelayJitteredAsync(24, 44, ct);
                popup = OcrRpaHelper.FindChatHistoryPopupWindow(ownerPid, mainHwnd);
                if (popup is not null)
                {
                    break;
                }
            }

            if (popup is null)
            {
                AppServices.Logs.Warn("AUTO", "[OCR读取-记录提取] 未能发现「的聊天记录」弹窗窗口，跳过聊天记录下拉提取。");
                return true;
            }

            try
            {
                await OcrRpaHelper.DelayJitteredAsync(40, 72, ct);
                var popRect = OcrRpaHelper.GetEffectiveWindowRect(
                    popup.Hwnd, popup.Rect, preferVisibleBounds: true, minWidth: 240, minHeight: 200);
                uint popDpi = Win32WindowHelper.GetDpiForWindow(popup.Hwnd);
                double popScale = popDpi >= 96 ? popDpi / 96.0 : scale;

                OcrVisualOverlay.BeginScanSession(
                    ToRectInt32(popRect),
                    "聊天记录窗口全选提取",
                    stepIndex,
                    totalSteps);

                var (dragStartX, dragStartY, dragEndX, dragEndY) = OcrRpaHelper.ComputePopupDragPoints(popRect, popScale);
                var listHighlight = new RectInt32(
                    popRect.Left + 16,
                    Math.Max(popRect.Top + 40, dragStartY - 12),
                    Math.Max(120, popRect.Width - 32),
                    Math.Max(60, dragEndY - dragStartY + 24));

                OcrVisualOverlay.UpdateScanTarget(
                    listHighlight,
                    "聊天记录列表",
                    "按住鼠标向下拖动全选消息");

                clipScope.MarkTouched();
                var dragDiag = Win32WindowHelper.LeftDragAt(
                    dragStartX,
                    dragStartY,
                    dragEndX,
                    dragEndY,
                    expectedTargetHwnd: popup.Hwnd,
                    debugLabel: "下拉全选聊天记录",
                    steps: OcrRpaHelper.NextJitterMs(9, 13),
                    durationMs: OcrRpaHelper.NextJitterMs(120, 175),
                    skipReactivate: true,
                    humanJitter: true);
                if (dragDiag.SendDown == 0 || dragDiag.SendUp == 0)
                {
                    LogCriticalFailureTelemetry("记录提取-下拉全选拖拽", dragDiag.LastError);
                    return false;
                }

                await OcrRpaHelper.DelayJitteredAsync(55, 95, ct);

                var (copyX, copyY, _, _) = await OcrRpaHelper.LocatePopupCopyButtonAsync(
                    popup.Hwnd, popRect, popScale, ct);

                await OcrRpaHelper.DelayJitteredAsync(22, 48, ct);
                var copyDiag = Win32WindowHelper.LeftClickAt(
                    copyX, copyY, popup.Hwnd, "点击复制", skipReactivate: true, humanJitter: true);
                if (copyDiag.SendDown == 0 || copyDiag.SendUp == 0)
                {
                    LogCriticalFailureTelemetry("记录提取-点击复制", copyDiag.LastError);
                    return false;
                }
                await OcrRpaHelper.DelayJitteredAsync(55, 95, ct);

                string copied = Win32WindowHelper.TryGetClipboardUnicodeText() ?? string.Empty;
                var copiedLines = copied
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Take(6)
                    .ToList();
                if (copiedLines.Count == 0)
                {
                    copiedLines.Add("已完成聊天记录下拉全选并触发复制");
                }

                OcrVisualOverlay.AppendRecognizedLines([], "聊天记录提取结果", copiedLines);
                AppServices.Logs.Info("AUTO",
                    $"[OCR读取-记录提取] 已完成「{popup.Title}」下拉全选与复制（文本长度={copied.Length}）。");
                await DelayForOverlayViewingAsync(OcrRpaHelper.NextJitterMs(220, 310), ct);
                return true;
            }
            finally
            {
                // MockWeChatWindowHarness calls DestroyWindow on WM_CLOSE; hide mock popup cleanly instead
                if (popup.ClassName.StartsWith("MockWeChat", StringComparison.OrdinalIgnoreCase))
                {
                    _ = Win32WindowHelper.ShowWindow(popup.Hwnd, Win32WindowHelper.SW_HIDE);
                }
                else
                {
                    _ = Win32WindowHelper.EnsureWindowTrulyActive(popup.Hwnd, humanJitter: true);
                    Win32WindowHelper.SendVirtualKey(Win32WindowHelper.VK_ESCAPE);
                    await OcrRpaHelper.DelayJitteredAsync(45, 80, CancellationToken.None);
                    if (Win32WindowHelper.IsWindow(popup.Hwnd) && Win32WindowHelper.IsWindowVisible(popup.Hwnd))
                    {
                        _ = Win32WindowHelper.PostCloseMessage(popup.Hwnd);
                    }
                }
            }
        }

        private async Task<bool> ExecuteScenario3Async(
            nint mainHwnd,
            int ownerPid,
            Win32WindowHelper.RECT visRect,
            int dividerX,
            int headerBottomY,
            double scale,
            bool isGroup,
            int stepIndex,
            int totalSteps,
            CancellationToken ct)
        {
            double s = scale > 0.4 ? scale : 1.0;
            bool? preExpanded = OcrRpaHelper.DetectRightSidebarExpanded(visRect, dividerX, headerBottomY, s);
            bool wasAlreadyExpanded = preExpanded == true;
            OcrRpaHelper.WeChatHeaderButtonsTarget? headerBtns = null;
            var sidebarScreenRect = OcrRpaHelper.ComputeRightSidebarRect(visRect, headerBottomY, s);
            bool sidebarExpandedByUs = false;
            byte[]? baselineSidebarBgra = null;

            if (!wasAlreadyExpanded)
            {
                headerBtns = await OcrRpaHelper.LocateWeChatHeaderButtonsAsync(
                    mainHwnd, visRect, dividerX, headerBottomY, s, ct, sidebarExpanded: false);

                baselineSidebarBgra = Win32WindowHelper.CaptureScreenRectBgra(
                    sidebarScreenRect.Left, sidebarScreenRect.Top, sidebarScreenRect.Width, sidebarScreenRect.Height);

                await OcrRpaHelper.DelayJitteredAsync(28, 58, ct);
                var moreDiag = Win32WindowHelper.LeftClickAt(
                    headerBtns.MoreX,
                    headerBtns.MoreY,
                    mainHwnd,
                    isGroup ? "展开群聊侧栏" : "展开私聊侧栏",
                    skipReactivate: true,
                    humanJitter: true);
                if (moreDiag.SendDown == 0 || moreDiag.SendUp == 0)
                {
                    LogCriticalFailureTelemetry(isGroup ? "群信息栏-展开群聊侧栏" : "个人名片-展开私聊侧栏", moreDiag.LastError);
                    return false;
                }
                sidebarExpandedByUs = true;
            }

            bool restoredOk = true;
            try
            {
                if (sidebarExpandedByUs)
                {
                    _ = await OcrRpaHelper.WaitForRegionVisualChangeAndSettleAsync(
                        sidebarScreenRect,
                        baselineSidebarBgra,
                        minDiffPixels: 36,
                        maxWaitMs: 750,
                        pollIntervalMs: 28,
                        settleMs: 62,
                        pixelStep: 3,
                        ct: ct,
                        jitterTiming: true);
                }

                if (!isGroup)
                {
                    int sbCapH = Math.Min(sidebarScreenRect.Height, Math.Clamp((int)Math.Round(180 * s), 110, 320));
                    using var sbTopBmp = await Task.Run(
                        () => Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(
                            sidebarScreenRect.Left, sidebarScreenRect.Top, sidebarScreenRect.Width, sbCapH),
                        ct);
                    byte[]? sbTopBgra = sbTopBmp is not null ? CoreMediaImagingService.CopyBgraPixels(sbTopBmp) : null;
                    OcrRecognitionResult? sbTopOcr = null;
                    if (sbTopBmp is not null && AppServices.Ocr.RapidEngine.IsAvailable)
                    {
                        sbTopOcr = await AppServices.Ocr.RapidEngine.RecognizeAsync(sbTopBmp, ct);
                    }

                    var (avatarX, avatarY, _) = OcrRpaHelper.ComputePrivateSidebarAvatarTarget(
                        sidebarScreenRect,
                        s,
                        sbTopBgra,
                        sbTopBmp?.PixelWidth ?? sidebarScreenRect.Width,
                        sbTopBmp?.PixelHeight ?? sbCapH,
                        sbTopOcr);

                    var beforeHwnds = ownerPid > 0
                        ? Win32WindowHelper.EnumVisibleTopLevelWindowsForPid(ownerPid, mainHwnd).Select(w => w.Hwnd).ToHashSet()
                        : [];

                    var desktop = Win32WindowHelper.GetVirtualDesktopRect();
                    int szLeft = visRect.Left + Math.Min(dividerX, visRect.Width / 4);
                    int szTop = Math.Max(desktop.Top, visRect.Top + (int)Math.Round(20 * s));
                    int szRight = Math.Min(desktop.Right, visRect.Right + (int)Math.Round(440 * s));
                    int szBottom = Math.Min(desktop.Bottom, visRect.Bottom + (int)Math.Round(60 * s));
                    var searchZoneRect = new Win32WindowHelper.RECT
                    {
                        Left = szLeft,
                        Top = szTop,
                        Right = Math.Max(szLeft + 160, szRight),
                        Bottom = Math.Max(szTop + 180, szBottom)
                    };
                    byte[]? baselineSearchBgra = Win32WindowHelper.CaptureScreenRectBgra(
                        searchZoneRect.Left, searchZoneRect.Top, searchZoneRect.Width, searchZoneRect.Height);

                    await OcrRpaHelper.DelayJitteredAsync(42, 78, ct);

                    bool avatarClicked = false;
                    bool cardDismissed = false;
                    nint detectedPopupHwnd = nint.Zero;
                    Win32WindowHelper.RECT detectedCardRect = default;
                    byte[]? detectedCardPopupBgra = null;

                    try
                    {
                        var avatarDiag = Win32WindowHelper.LeftClickAt(
                            avatarX,
                            avatarY,
                            mainHwnd,
                            "点击侧栏头像打开名片",
                            skipReactivate: true,
                            humanJitter: true);
                        if (avatarDiag.SendDown == 0 || avatarDiag.SendUp == 0)
                        {
                            LogCriticalFailureTelemetry("个人名片-点击侧栏头像", avatarDiag.LastError);
                            return false;
                        }
                        avatarClicked = true;

                        var card = await OcrRpaHelper.WaitForPrivateProfileCardAsync(
                            mainHwnd, ownerPid, visRect, dividerX, s, beforeHwnds, baselineSearchBgra, searchZoneRect, ct);

                        if (card is { } c)
                        {
                            detectedPopupHwnd = c.PopupHwnd;
                            detectedCardRect = c.CardRect;
                            detectedCardPopupBgra = c.PopupHwnd == nint.Zero
                                ? Win32WindowHelper.CaptureScreenRectBgra(c.CardRect.Left, c.CardRect.Top, c.CardRect.Width, c.CardRect.Height)
                                : null;

                            var sessionRect = OcrRpaHelper.ComputeUnionClampedToDesktop(visRect, c.CardRect);
                            var boxes = ConvertOcrLinesToVisualBoxes(c.CardRect, c.Ocr, highlightFirstCount: 3);
                            var streamLines = c.Ocr.Lines
                                .Select(l => l.Text.Trim())
                                .Where(t => !string.IsNullOrWhiteSpace(t))
                                .Take(6)
                                .ToList();
                            if (streamLines.Count == 0)
                            {
                                streamLines.Add("已识别联系人个人名片信息");
                            }

                            OcrVisualOverlay.BeginScanSession(
                                ToRectInt32(sessionRect),
                                "个人名片信息识别",
                                stepIndex,
                                totalSteps);
                            OcrVisualOverlay.UpdateScanTarget(
                                ToRectInt32(c.CardRect),
                                "个人信息名片",
                                $"OCR 已识别 {boxes.Count} 项资料",
                                showScanSweep: true);
                            OcrVisualOverlay.AppendRecognizedLines(boxes, "个人名片 OCR 识别", streamLines);
                            AppServices.Logs.Info("AUTO",
                                $"[OCR读取-个人名片] 已点击侧栏头像打开个人名片并完成 OCR 识别（{boxes.Count} 行）。");
                            await DelayForOverlayViewingAsync(OcrRpaHelper.NextJitterMs(240, 340), ct);
                        }
                        else
                        {
                            AppServices.Logs.Warn("AUTO", "[OCR读取-个人名片] 未检测到弹出的个人信息名片卡片，准备收起侧栏归位。");
                        }
                    }
                    finally
                    {
                        if (avatarClicked && !cardDismissed && !_disposed && Win32WindowHelper.IsWindow(mainHwnd) && !Win32WindowHelper.IsEscapePressed())
                        {
                            nint cleanupPopupHwnd = detectedPopupHwnd;
                            if (cleanupPopupHwnd == nint.Zero && detectedCardRect.Width == 0 && ownerPid > 0)
                            {
                                cleanupPopupHwnd = Win32WindowHelper.EnumVisibleTopLevelWindowsForPid(ownerPid, mainHwnd)
                                    .Where(w =>
                                        !beforeHwnds.Contains(w.Hwnd) &&
                                        !string.Equals(w.ClassName, "WeixinOrcOcrHudOverlayClass", StringComparison.Ordinal) &&
                                        !string.Equals(w.ClassName, "WeixinOrcClickOverlayClass", StringComparison.Ordinal) &&
                                        !w.Title.Contains("聊天记录", StringComparison.Ordinal) &&
                                        w.Rect.Width >= 180 && w.Rect.Height >= 200 &&
                                        w.Rect.Width <= Math.Max(480, (int)Math.Round(720 * s)) &&
                                        w.Rect.Height <= Math.Max(520, (int)Math.Round(920 * s)))
                                    .Select(w => w.Hwnd)
                                    .FirstOrDefault();
                            }

                            if (cleanupPopupHwnd != nint.Zero || detectedCardRect.Width > 0 || ct.IsCancellationRequested)
                            {
                                await OcrRpaHelper.DismissPrivateProfileCardAsync(
                                    mainHwnd, cleanupPopupHwnd, visRect, dividerX, headerBottomY, detectedCardRect, detectedCardPopupBgra);
                                await OcrRpaHelper.DelayJitteredAsync(48, 85, CancellationToken.None);
                            }
                            cardDismissed = true;
                        }
                    }
                }
                else
                {
                    var sbCap = await OcrRpaHelper.CaptureRightSidebarAndOcrAsync(
                        mainHwnd, visRect, headerBottomY, s, ct);

                    if (sbCap is { } sc)
                    {
                        var boxes = ConvertOcrLinesToVisualBoxes(sc.CropRect, sc.Ocr, highlightFirstCount: 3);
                        var lines = sc.Ocr.Lines
                            .Select(l => l.Text.Trim())
                            .Where(t => !string.IsNullOrWhiteSpace(t))
                            .Take(6)
                            .ToList();

                        OcrVisualOverlay.BeginScanSession(
                            ToRectInt32(visRect),
                            "群聊信息侧栏识别",
                            stepIndex,
                            totalSteps);
                        OcrVisualOverlay.UpdateScanTarget(
                            ToRectInt32(sc.CropRect),
                            "群聊信息侧栏",
                            $"OCR 已识别 {boxes.Count} 项群聊属性",
                            showScanSweep: true);
                        OcrVisualOverlay.AppendRecognizedLines(boxes, "群聊信息侧栏识别结果", lines);
                        AppServices.Logs.Info("AUTO",
                            $"[OCR读取-群信息栏] 已展开群聊右侧信息栏并完成 OCR 识别（{boxes.Count} 行）。");
                        await DelayForOverlayViewingAsync(OcrRpaHelper.NextJitterMs(220, 310), ct);
                    }
                    else
                    {
                        AppServices.Logs.Info("AUTO", "[OCR读取-群信息栏] 已展开群聊右侧信息栏完成 OCR 识别。");
                    }
                }
            }
            finally
            {
                if (sidebarExpandedByUs && headerBtns is not null && !_disposed && Win32WindowHelper.IsWindow(mainHwnd) && !Win32WindowHelper.IsEscapePressed())
                {
                    // Re-locate "..." only when OCR matched text (e.g. MockWeChatWindowHarness where paneRight shifts when expanded);
                    // on live icon-only header (!MatchedOcrText), reuse headerBtns.MoreX/MoreY directly without hiding the overlay.
                    var restoreBtns = headerBtns.MatchedOcrText
                        ? await OcrRpaHelper.LocateWeChatHeaderButtonsAsync(mainHwnd, visRect, dividerX, headerBottomY, s, CancellationToken.None, sidebarExpanded: true)
                        : headerBtns;
                    await OcrRpaHelper.DelayJitteredAsync(38, 72, CancellationToken.None);
                    var restoreDiag = Win32WindowHelper.LeftClickAt(
                        restoreBtns.MoreX,
                        restoreBtns.MoreY,
                        mainHwnd,
                        isGroup ? "收起群聊侧栏" : "收起私聊侧栏",
                        skipReactivate: true,
                        humanJitter: true);
                    if (restoreDiag.SendDown == 0 || restoreDiag.SendUp == 0)
                    {
                        LogCriticalFailureTelemetry(isGroup ? "群信息栏-收起群聊侧栏" : "个人名片-收起私聊侧栏", restoreDiag.LastError);
                        restoredOk = false;
                    }
                    else
                    {
                        await OcrRpaHelper.DelayJitteredAsync(48, 85, CancellationToken.None);
                    }
                }
            }

            return restoredOk;
        }

        private static void LogCriticalFailureTelemetry(string stage, int lastError)
        {
            var (threadDesk, inputDesk, isMismatch) = WindowsSessionGuard.GetDesktopIsolationDiagnostic();
            string threadLabel = string.IsNullOrEmpty(threadDesk) ? "<unknown>" : threadDesk;
            string inputLabel = string.IsNullOrEmpty(inputDesk) ? "<unknown>" : inputDesk;
            AppServices.Logs.Warn("AUTO",
                $"[OCR读取] {stage} 关键交互/截屏失败: err={lastError}, threadDesk={threadLabel}, inputDesk={inputLabel}, desktopMismatch={isMismatch}");
        }

        private static async Task DelayForOverlayViewingAsync(int totalMs, CancellationToken ct)
        {
            if (totalMs <= 0) return;
            int remaining = totalMs;
            while (remaining > 0)
            {
                if (ct.IsCancellationRequested ||
                    AppServices.ImOutbound.HasPendingHighPriority ||
                    Win32WindowHelper.IsEscapePressed())
                {
                    return;
                }
                int sliceMs = OcrRpaHelper.NextJitterMs(38, 62);
                int step = Math.Min(sliceMs, remaining);
                await Task.Delay(step, ct).ConfigureAwait(false);
                remaining -= step;
            }
        }

        private static List<OcrVisualBox> ConvertOcrLinesToVisualBoxes(
            Win32WindowHelper.RECT cropRect,
            OcrRecognitionResult ocr,
            int highlightFirstCount)
        {
            double sxRatio = ocr.ImageWidth > 0 ? (double)cropRect.Width / ocr.ImageWidth : 1.0;
            double syRatio = ocr.ImageHeight > 0 ? (double)cropRect.Height / ocr.ImageHeight : 1.0;
            var boxes = new List<OcrVisualBox>(ocr.Lines.Count);
            for (int i = 0; i < ocr.Lines.Count; i++)
            {
                var line = ocr.Lines[i];
                boxes.Add(new OcrVisualBox(
                    ScreenX: cropRect.Left + line.Bounds.X * sxRatio,
                    ScreenY: cropRect.Top + line.Bounds.Y * syRatio,
                    Width: Math.Max(6, line.Bounds.Width * sxRatio),
                    Height: Math.Max(6, line.Bounds.Height * syRatio),
                    Index: line.Index,
                    Text: line.Text,
                    Confidence: line.Confidence,
                    IsMatched: i < highlightFirstCount,
                    IsWarning: false,
                    Tag: i == 0 ? "识别命中" : null));
            }
            return boxes;
        }

        private static string BuildCoalesceKey(WeChatOcrReadTrigger trigger)
        {
            string raw = !string.IsNullOrWhiteSpace(trigger.SessionUsername)
                ? trigger.SessionUsername
                : (!string.IsNullOrWhiteSpace(trigger.DisplayName) ? trigger.DisplayName : "*");
            string session = raw.Trim().ToLowerInvariant();
            return trigger.Platform == ImPlatform.WeChat
                ? $"{trigger.TargetHwnd}:{session}"
                : $"{trigger.Platform.ToString().ToLowerInvariant()}:{trigger.TargetHwnd}:{session}";
        }

        private static bool IsBackgroundAutoSource(string? source) =>
            string.Equals(source, "sync_auto", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source, "connector_auto", StringComparison.OrdinalIgnoreCase);

        private static WeChatOcrReadTrigger MergeTriggers(WeChatOcrReadTrigger existing, WeChatOcrReadTrigger incoming)
        {
            IReadOnlyList<string>? mergedAlts = existing.AlternateDisplayNames;
            if (incoming.AlternateDisplayNames is { Count: > 0 })
            {
                var set = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (existing.AlternateDisplayNames is not null)
                {
                    foreach (string s in existing.AlternateDisplayNames)
                    {
                        if (!string.IsNullOrWhiteSpace(s) && seen.Add(s.Trim())) set.Add(s.Trim());
                    }
                }
                foreach (string s in incoming.AlternateDisplayNames)
                {
                    if (!string.IsNullOrWhiteSpace(s) && seen.Add(s.Trim())) set.Add(s.Trim());
                }
                mergedAlts = set.Count > 0 ? set : null;
            }

            return existing with
            {
                DisplayName = !string.IsNullOrWhiteSpace(incoming.DisplayName) ? incoming.DisplayName : existing.DisplayName,
                AlternateDisplayNames = mergedAlts,
                MessagePreview = !string.IsNullOrWhiteSpace(incoming.MessagePreview) ? incoming.MessagePreview : existing.MessagePreview,
                IsGroup = existing.IsGroup || incoming.IsGroup,
                ScenarioMask = existing.ScenarioMask | incoming.ScenarioMask,
                TriggerSource = !string.IsNullOrWhiteSpace(incoming.TriggerSource) ? incoming.TriggerSource : existing.TriggerSource,
                AccountId = !string.IsNullOrWhiteSpace(incoming.AccountId) ? incoming.AccountId : existing.AccountId,
                CorpName = !string.IsNullOrWhiteSpace(incoming.CorpName) ? incoming.CorpName : existing.CorpName
            };
        }

        private static RectInt32 ToRectInt32(Win32WindowHelper.RECT r) =>
            new(r.Left, r.Top, Math.Max(1, r.Width), Math.Max(1, r.Height));
    }
}
