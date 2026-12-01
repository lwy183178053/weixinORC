using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Client.Services
{
    /// <summary>
    /// Zero-dependency, read-only Windows UI Automation (COM <c>IUIAutomation</c>) inspector for WeChat 4.x (Qt 6)
    /// and Enterprise WeCom (WXWork 5.x).
    /// Provides deterministic ~3~12ms control lookup (exact Unicode chat titles, left-pane session rows,
    /// input box text via <c>IUIAutomationValuePattern</c>, and Send / Friend-Accept buttons) as a primary fast-path
    /// before falling back seamlessly to RapidOCR whenever a client build trims or hides accessibility nodes.
    /// </summary>
    internal static class UiAutomationHelper
    {
        private const int TreeScope_Descendants = 4;
        private const int UIA_ValuePatternId = 10002;

        // Standard Windows UIA ControlType IDs (UIAutomationClient.h)
        internal const int UIA_ButtonControlTypeId = 50000;
        internal const int UIA_EditControlTypeId = 50004;
        internal const int UIA_ListControlTypeId = 50008;
        internal const int UIA_ListItemControlTypeId = 50007;
        internal const int UIA_TextControlTypeId = 50020;
        internal const int UIA_DocumentControlTypeId = 50030;

        private static readonly Guid ClsidCUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");

        // Remember windows whose UIA tree exposed <3 usable controls (e.g. WeChat 4.x MMUIRenderSubWindowHW hardware canvas)
        // for 10 minutes so we never waste 79ms re-traversing an empty accessibility tree.
        private const long EmptyTreeCooldownMs = 600_000;
        private static readonly ConcurrentDictionary<nint, long> EmptyTreeCooldownUntilTicks = new();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint FindWindowExW(nint hwndParent, nint hwndChildAfter, string? lpszClass, string? lpszWindow);

        internal sealed record UiaNodeInfo(
            string Name,
            string AutomationId,
            string ClassName,
            int ControlType,
            Win32WindowHelper.RECT Bounds,
            string? ValueText);

        /// <summary>
        /// Snapshots visible, on-screen UIA descendant nodes of <paramref name="hwnd"/> bounded by <paramref name="maxNodes"/>.
        /// Returns an empty list immediately (~0.01ms) for known hardware-rendered surfaces without an accessibility tree
        /// (such as WeChat 4.x <c>MMUIRenderSubWindowHW</c>) or HWNDs cached in negative cooldown.
        /// </summary>
        internal static List<UiaNodeInfo> TrySnapshotWindowNodes(nint hwnd, int maxNodes = 420, bool readEditValues = false)
        {
            var result = new List<UiaNodeInfo>();
            if (hwnd == nint.Zero || !Win32WindowHelper.IsWindow(hwnd) || !Win32WindowHelper.IsWindowVisible(hwnd))
            {
                return result;
            }

            long nowTicks = Environment.TickCount64;
            if (EmptyTreeCooldownUntilTicks.TryGetValue(hwnd, out long until) && nowTicks < until)
            {
                return result;
            }

            // 0.01ms short-circuit: empirically verified on WeChat 4.x — windows hosting the custom hardware-accelerated
            // MMUIRenderSubWindowHW canvas expose only 2 shell nodes (0 titles/buttons/edits) while FindAll costs ~79ms!
            if (FindWindowExW(hwnd, nint.Zero, "MMUIRenderSubWindowHW", null) != nint.Zero)
            {
                CacheEmptyTreeHwnd(hwnd, nowTicks);
                return result;
            }

            IUIAutomation? uia = null;
            IUIAutomationCondition? trueCond = null;
            IUIAutomationElement? root = null;
            IUIAutomationElementArray? arr = null;

            try
            {
                Type? uiaType = Type.GetTypeFromCLSID(ClsidCUIAutomation, throwOnError: false);
                if (uiaType is null) return result;
                uia = Activator.CreateInstance(uiaType) as IUIAutomation;
                if (uia is null) return result;

                if (uia.CreateTrueCondition(out trueCond) != 0 || trueCond is null) return result;
                if (uia.ElementFromHandle(hwnd, out root) != 0 || root is null) return result;
                if (root.FindAll(TreeScope_Descendants, trueCond, out arr) != 0 || arr is null) return result;
                if (arr.get_Length(out int len) != 0 || len <= 0)
                {
                    CacheEmptyTreeHwnd(hwnd, nowTicks);
                    return result;
                }

                int cap = Math.Min(len, Math.Max(40, maxNodes));
                for (int i = 0; i < cap; i++)
                {
                    IUIAutomationElement? el = null;
                    try
                    {
                        if (arr.GetElement(i, out el) != 0 || el is null) continue;
                        if (el.get_CurrentIsOffscreen(out int offscreen) == 0 && offscreen != 0) continue;
                        if (el.get_CurrentBoundingRectangle(out var rect) != 0 || rect.Width <= 1 || rect.Height <= 1) continue;

                        _ = el.get_CurrentControlType(out int ctrlType);
                        _ = el.get_CurrentName(out string? name);
                        _ = el.get_CurrentAutomationId(out string? autoId);
                        _ = el.get_CurrentClassName(out string? clsName);

                        string? valText = null;
                        if (readEditValues && ctrlType is UIA_EditControlTypeId or UIA_DocumentControlTypeId)
                        {
                            valText = TryReadValuePatternText(el);
                        }

                        string cleanName = (name ?? string.Empty).Trim();
                        if (cleanName.Length == 0 && valText is null &&
                            ctrlType is not (UIA_EditControlTypeId or UIA_DocumentControlTypeId or UIA_ButtonControlTypeId))
                        {
                            continue;
                        }

                        result.Add(new UiaNodeInfo(
                            cleanName,
                            (autoId ?? string.Empty).Trim(),
                            (clsName ?? string.Empty).Trim(),
                            ctrlType,
                            rect,
                            valText));
                    }
                    catch { }
                    finally
                    {
                        SafeRelease(el);
                    }
                }

                if (result.Count < 3)
                {
                    CacheEmptyTreeHwnd(hwnd, nowTicks);
                }
                else
                {
                    EmptyTreeCooldownUntilTicks.TryRemove(hwnd, out _);
                }
            }
            catch { }
            finally
            {
                SafeRelease(arr);
                SafeRelease(root);
                SafeRelease(trueCond);
                SafeRelease(uia);
            }

            return result;
        }

        private static void CacheEmptyTreeHwnd(nint hwnd, long nowTicks)
        {
            if (EmptyTreeCooldownUntilTicks.Count > 64)
            {
                foreach (var kv in EmptyTreeCooldownUntilTicks)
                {
                    if (kv.Value <= nowTicks || !Win32WindowHelper.IsWindow(kv.Key))
                    {
                        EmptyTreeCooldownUntilTicks.TryRemove(kv.Key, out _);
                    }
                }
            }
            EmptyTreeCooldownUntilTicks[hwnd] = nowTicks + EmptyTreeCooldownMs;
        }

        /// <summary>
        /// UIA-first check for whether the right-pane chat header ALREADY matches <paramref name="targetName"/>
        /// with exact Unicode precision (zero OCR error) and an idle search bar.
        /// Returns <c>true</c> ONLY when UIA positively confirms both the header match and search-box state.
        /// </summary>
        internal static bool TryConfirmAlreadyInTargetChat(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            string targetName,
            bool isGroup,
            bool requireGroupHint,
            out string detectedTitle)
        {
            detectedTitle = string.Empty;
            var nodes = TrySnapshotWindowNodes(hwnd, maxNodes: 320, readEditValues: true);
            if (nodes.Count < 3) return false;

            // Abort fast-path if any top-left Search edit box currently holds non-empty search text
            int searchMaxX = visRect.Left + (int)Math.Round(visRect.Width * 0.44);
            int headerMaxY = visRect.Top + (int)Math.Round(visRect.Height * 0.13);
            foreach (var n in nodes)
            {
                if (n.ControlType == UIA_EditControlTypeId &&
                    n.Bounds.Left <= searchMaxX &&
                    n.Bounds.Top <= headerMaxY)
                {
                    string v = (n.ValueText ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(v) && !v.Equals("搜索", StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
            }

            int rightMinX = visRect.Left + (int)Math.Round(visRect.Width * 0.24);
            int rightMaxX = visRect.Left + (int)Math.Round(visRect.Width * 0.86);
            int minY = visRect.Top + 4;

            string bestText = string.Empty;
            double bestScore = 0;

            foreach (var n in nodes)
            {
                if (n.ControlType is not (UIA_TextControlTypeId or UIA_ButtonControlTypeId or UIA_EditControlTypeId)) continue;
                if (string.IsNullOrWhiteSpace(n.Name)) continue;
                int cy = n.Bounds.Top + n.Bounds.Height / 2;
                if (n.Bounds.Left < rightMinX || n.Bounds.Left > rightMaxX) continue;
                if (cy < minY || cy > headerMaxY) continue;
                if (n.Name.Contains("搜索", StringComparison.Ordinal)) continue;
                if (n.Name is "最小化" or "最大化" or "关闭" or "置顶" or "取消置顶" or "聊天信息" or "语音聊天" or "视频聊天") continue;

                double score = OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetName, n.Name);
                if (score <= 0) continue;
                if (!isGroup && OcrTextMatcher.LooksLikeGroupHeader(n.Name, targetName)) continue;

                if (isGroup && requireGroupHint &&
                    !OcrTextMatcher.HasTrailingMemberCount(n.Name) &&
                    !OcrTextMatcher.HasTrailingEllipsis(n.Name) &&
                    !OcrTextMatcher.HasWeComBadge(n.Name) &&
                    OcrTextMatcher.ExtractTitleCore(targetName).Length <= 8)
                {
                    continue;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestText = n.Name;
                }
            }

            if (bestScore >= 0.80)
            {
                detectedTitle = bestText;
                return true;
            }
            return false;
        }

        /// <summary>
        /// UIA-first locator for a visible chat item in the left session list or search dropdown (zero OCR).
        /// </summary>
        internal static bool TryFindLeftPaneTarget(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            string targetName,
            bool isGroup,
            double minScore,
            out string matchedName,
            out Win32WindowHelper.RECT bounds)
        {
            matchedName = string.Empty;
            bounds = default;
            var nodes = TrySnapshotWindowNodes(hwnd, maxNodes: 360, readEditValues: false);
            if (nodes.Count < 3) return false;

            int minX = visRect.Left + (int)Math.Round(visRect.Width * 0.04);
            int maxX = visRect.Left + (int)Math.Round(visRect.Width * 0.45);
            int minY = visRect.Top + (int)Math.Round(visRect.Height * 0.08);
            int maxY = visRect.Bottom - 8;

            UiaNodeInfo? best = null;
            double bestScore = 0;

            foreach (var n in nodes)
            {
                if (n.ControlType is not (UIA_ListItemControlTypeId or UIA_TextControlTypeId or UIA_ButtonControlTypeId)) continue;
                if (string.IsNullOrWhiteSpace(n.Name)) continue;
                int cx = n.Bounds.Left + n.Bounds.Width / 2;
                int cy = n.Bounds.Top + n.Bounds.Height / 2;
                if (cx < minX || cx > maxX || cy < minY || cy > maxY) continue;
                if (n.Bounds.Height > 110) continue; // Skip whole-list containers

                // ListItem Name often combines "标题 消息摘要 时间" across newlines -> check first line too!
                string primaryLine = n.Name.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                if (string.IsNullOrWhiteSpace(primaryLine)) continue;
                if (OcrTextMatcher.IsSessionTimestamp(primaryLine)) continue;
                if (OcrTextMatcher.LooksLikeSessionPreviewLine(primaryLine, targetName)) continue;
                if (!isGroup && OcrTextMatcher.LooksLikeGroupHeader(primaryLine, targetName)) continue;

                double score = OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetName, primaryLine);
                if (score >= minScore && score > bestScore)
                {
                    bestScore = score;
                    best = n;
                    matchedName = primaryLine;
                }
            }

            if (best is not null)
            {
                bounds = best.Bounds;
                return true;
            }
            return false;
        }

        /// <summary>
        /// UIA-first locator for the bottom-right chat input editor and「发送」button (0 OCR).
        /// </summary>
        internal static bool TryLocateInputAndSendControls(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            out int inputX,
            out int inputY,
            out int sendX,
            out int sendY,
            out bool hasSend)
        {
            inputX = inputY = sendX = sendY = 0;
            hasSend = false;

            var nodes = TrySnapshotWindowNodes(hwnd, maxNodes: 360, readEditValues: false);
            if (nodes.Count < 3) return false;

            int minX = visRect.Left + (int)Math.Round(visRect.Width * 0.24);
            int inputMinY = visRect.Top + (int)Math.Round(visRect.Height * 0.62);
            int sendMinX = visRect.Left + (int)Math.Round(visRect.Width * 0.72);
            int sendMinY = visRect.Top + (int)Math.Round(visRect.Height * 0.76);

            UiaNodeInfo? sendBtn = null;
            UiaNodeInfo? editBox = null;

            foreach (var n in nodes)
            {
                if (n.ControlType == UIA_ButtonControlTypeId &&
                    n.Bounds.Left >= sendMinX &&
                    n.Bounds.Top >= sendMinY &&
                    (n.Name.Equals("发送", StringComparison.Ordinal) ||
                     n.Name.Equals("发送(S)", StringComparison.OrdinalIgnoreCase) ||
                     n.Name.Equals("Send", StringComparison.OrdinalIgnoreCase)))
                {
                    sendBtn = n;
                }
                else if (n.ControlType is UIA_EditControlTypeId or UIA_DocumentControlTypeId &&
                         n.Bounds.Left >= minX &&
                         n.Bounds.Top >= inputMinY &&
                         n.Bounds.Width >= 140 &&
                         n.Bounds.Height >= 24)
                {
                    // Prefer the largest bottom-right composer edit area
                    if (editBox is null ||
                        (long)n.Bounds.Width * n.Bounds.Height > (long)editBox.Bounds.Width * editBox.Bounds.Height)
                    {
                        editBox = n;
                    }
                }
            }

            if (sendBtn is null && editBox is null) return false;

            if (sendBtn is not null)
            {
                sendX = sendBtn.Bounds.Left + sendBtn.Bounds.Width / 2;
                sendY = sendBtn.Bounds.Top + sendBtn.Bounds.Height / 2;
                hasSend = true;
            }

            if (editBox is not null)
            {
                inputX = editBox.Bounds.Left + Math.Min(editBox.Bounds.Width / 2, 180);
                inputY = editBox.Bounds.Top + editBox.Bounds.Height / 2;
            }
            else if (sendBtn is not null)
            {
                inputX = visRect.Left + (int)Math.Round(visRect.Width * 0.56);
                inputY = Math.Max(visRect.Top + (int)Math.Round(visRect.Height * 0.84), sendY - 46);
            }

            return inputX > 0 && inputY > 0;
        }

        /// <summary>
        /// Reads the exact Unicode text currently inside the bottom-right chat input box via UIA <c>ValuePattern</c>.
        /// Returns <c>true</c> only when a live composer Edit control exposes <c>ValuePattern</c> cleanly.
        /// </summary>
        internal static bool TryReadInputBoxText(
            nint hwnd,
            Win32WindowHelper.RECT visRect,
            out string text)
        {
            text = string.Empty;
            var nodes = TrySnapshotWindowNodes(hwnd, maxNodes: 320, readEditValues: true);
            if (nodes.Count < 3) return false;

            int minX = visRect.Left + (int)Math.Round(visRect.Width * 0.24);
            int minY = visRect.Top + (int)Math.Round(visRect.Height * 0.62);

            UiaNodeInfo? best = null;
            foreach (var n in nodes)
            {
                if (n.ControlType is UIA_EditControlTypeId or UIA_DocumentControlTypeId &&
                    n.ValueText is not null &&
                    n.Bounds.Left >= minX &&
                    n.Bounds.Top >= minY &&
                    n.Bounds.Width >= 140 &&
                    n.Bounds.Height >= 24)
                {
                    if (best is null ||
                        (long)n.Bounds.Width * n.Bounds.Height > (long)best.Bounds.Width * best.Bounds.Height)
                    {
                        best = n;
                    }
                }
            }

            if (best is not null && best.ValueText is not null)
            {
                text = best.ValueText;
                return true;
            }
            return false;
        }

        /// <summary>
        /// UIA-first exact button/control finder inside <paramref name="regionRect"/> matching any label in
        /// <paramref name="candidateLabels"/> (used by Friend Auto-Accept for「接受」「前往验证」「添加到通讯录」「确定」etc.).
        /// </summary>
        internal static bool TryFindButtonByLabels(
            nint hwnd,
            Win32WindowHelper.RECT regionRect,
            IReadOnlyList<string> candidateLabels,
            out string matchedLabel,
            out Win32WindowHelper.RECT bounds)
        {
            matchedLabel = string.Empty;
            bounds = default;
            if (candidateLabels.Count == 0) return false;

            var nodes = TrySnapshotWindowNodes(hwnd, maxNodes: 360, readEditValues: false);
            if (nodes.Count < 3) return false;

            foreach (string wanted in candidateLabels)
            {
                foreach (var n in nodes)
                {
                    if (n.ControlType is not (UIA_ButtonControlTypeId or UIA_TextControlTypeId or UIA_ListItemControlTypeId)) continue;
                    if (string.IsNullOrWhiteSpace(n.Name)) continue;
                    int cx = n.Bounds.Left + n.Bounds.Width / 2;
                    int cy = n.Bounds.Top + n.Bounds.Height / 2;
                    if (cx < regionRect.Left || cx > regionRect.Right || cy < regionRect.Top || cy > regionRect.Bottom) continue;

                    string clean = n.Name.Trim();
                    if (clean.Equals(wanted, StringComparison.Ordinal) ||
                        (clean.StartsWith(wanted, StringComparison.Ordinal) && clean.Length <= wanted.Length + 3))
                    {
                        matchedLabel = clean;
                        bounds = n.Bounds;
                        return true;
                    }
                }
            }
            return false;
        }

        private static string? TryReadValuePatternText(IUIAutomationElement el)
        {
            object? patObj = null;
            try
            {
                if (el.GetCurrentPattern(UIA_ValuePatternId, out patObj) == 0 &&
                    patObj is IUIAutomationValuePattern valPat &&
                    valPat.get_CurrentValue(out string? val) == 0)
                {
                    return val ?? string.Empty;
                }
            }
            catch { }
            finally
            {
                SafeRelease(patObj);
            }
            return null;
        }

        private static void SafeRelease(object? comObj)
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                try { Marshal.FinalReleaseComObject(comObj); } catch { }
            }
        }

        // =========================================================================
        // Verified Windows SDK 10.0.26100.0 UIAutomationClient.h COM Interfaces
        // =========================================================================

        [ComImport]
        [Guid("352ffba8-0973-437c-a61f-f64cafd81df9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationCondition
        {
        }

        [ComImport]
        [Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationValuePattern
        {
            [PreserveSig] int SetValue([MarshalAs(UnmanagedType.BStr)] string val);
            [PreserveSig] int get_CurrentValue([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentIsReadOnly(out int retVal);
            [PreserveSig] int get_CachedValue([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CachedIsReadOnly(out int retVal);
        }

        [ComImport]
        [Guid("14314595-b4bc-4055-95f2-58f2e42c9855")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElementArray
        {
            [PreserveSig] int get_Length(out int length);
            [PreserveSig] int GetElement(int index, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
        }

        [ComImport]
        [Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            [PreserveSig] int SetFocus();
            [PreserveSig] int GetRuntimeId(out nint runtimeId);
            [PreserveSig] int FindFirst(int scope, IUIAutomationCondition condition, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? found);
            [PreserveSig] int FindAll(int scope, IUIAutomationCondition condition, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElementArray? found);
            [PreserveSig] int FindFirstBuildCache(int scope, IUIAutomationCondition condition, nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? found);
            [PreserveSig] int FindAllBuildCache(int scope, IUIAutomationCondition condition, nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElementArray? found);
            [PreserveSig] int BuildUpdatedCache(nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? updatedElement);
            [PreserveSig] int GetCurrentPropertyValue(int propertyId, out object? retVal);
            [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, out object? retVal);
            [PreserveSig] int GetCachedPropertyValue(int propertyId, out object? retVal);
            [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, out object? retVal);
            [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, out nint patternObject);
            [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, out nint patternObject);
            [PreserveSig] int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
            [PreserveSig] int GetCachedPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
            [PreserveSig] int GetCachedParent([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? parent);
            [PreserveSig] int GetCachedChildren([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElementArray? children);
            [PreserveSig] int get_CurrentProcessId(out int retVal);
            [PreserveSig] int get_CurrentControlType(out int retVal);
            [PreserveSig] int get_CurrentLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentAcceleratorKey([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentAccessKey([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentHasKeyboardFocus(out int retVal);
            [PreserveSig] int get_CurrentIsKeyboardFocusable(out int retVal);
            [PreserveSig] int get_CurrentIsEnabled(out int retVal);
            [PreserveSig] int get_CurrentAutomationId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentClassName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentHelpText([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentCulture(out int retVal);
            [PreserveSig] int get_CurrentIsControlElement(out int retVal);
            [PreserveSig] int get_CurrentIsContentElement(out int retVal);
            [PreserveSig] int get_CurrentIsPassword(out int retVal);
            [PreserveSig] int get_CurrentNativeWindowHandle(out nint retVal);
            [PreserveSig] int get_CurrentItemType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentIsOffscreen(out int retVal);
            [PreserveSig] int get_CurrentOrientation(out int retVal);
            [PreserveSig] int get_CurrentFrameworkId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentIsRequiredForForm(out int retVal);
            [PreserveSig] int get_CurrentItemStatus([MarshalAs(UnmanagedType.BStr)] out string? retVal);
            [PreserveSig] int get_CurrentBoundingRectangle(out Win32WindowHelper.RECT retVal);
        }

        [ComImport]
        [Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
            [PreserveSig] int CompareRuntimeIds(nint id1, nint id2, out int areSame);
            [PreserveSig] int GetRootElement([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? root);
            [PreserveSig] int ElementFromHandle(nint hwnd, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int ElementFromPoint(Win32WindowHelper.POINT pt, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int GetFocusedElement([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int GetRootElementBuildCache(nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? root);
            [PreserveSig] int ElementFromHandleBuildCache(nint hwnd, nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int ElementFromPointBuildCache(Win32WindowHelper.POINT pt, nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int GetFocusedElementBuildCache(nint cacheRequest, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
            [PreserveSig] int CreateTreeWalker(IUIAutomationCondition pCondition, out nint walker);
            [PreserveSig] int get_ControlViewWalker(out nint walker);
            [PreserveSig] int get_ContentViewWalker(out nint walker);
            [PreserveSig] int get_RawViewWalker(out nint walker);
            [PreserveSig] int get_RawViewCondition([MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? condition);
            [PreserveSig] int get_ControlViewCondition([MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? condition);
            [PreserveSig] int get_ContentViewCondition([MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? condition);
            [PreserveSig] int CreateCacheRequest(out nint cacheRequest);
            [PreserveSig] int CreateTrueCondition([MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? newCondition);
        }
    }
}
