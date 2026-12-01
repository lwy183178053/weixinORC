using System.Collections.Concurrent;

namespace Client.Services
{
    /// <summary>
    /// Shared, thread-safe standalone pop-out chat window discovery and LRU pool manager for both
    /// Personal WeChat (WeChat 4.x / 3.x) and Enterprise WeCom (WXWork 4.x / 5.x).
    ///
    /// Identification model:
    /// 1. Primary (0.05ms live OS discovery): enumerates live top-level windows via Win32 EnumWindows + GetWindowText,
    ///    matching exact Unicode chat titles with group/private polarity guards — works automatically for ALL
    ///    manually popped-out windows (even those opened before this app started) AND auto-popped windows.
    /// 2. Safety fallback: if a specific Qt/DirectUI build spawns a standalone window with an empty or generic OS
    ///    title ("微信" / "企业微信"), remembers the exact newly-spawned HWND (since a popped-out chat window has no
    ///    sidebar and stays locked to its single conversation for its entire lifetime).
    ///
    /// Pool eviction rule:
    /// - Tracks which HWNDs were opened automatically by our program (<c>OpenedByUs == true</c>).
    /// - When a platform's live auto-opened standalone count exceeds <c>RpaMaxPopoutWindows</c> (default 15),
    ///   gracefully sends <c>WM_CLOSE</c> ONLY to the least-recently-used auto-opened window.
    /// - NEVER closes standalone windows opened manually by the user!
    /// </summary>
    internal static class StandaloneChatWindowPool
    {
        internal sealed record ManagedPopoutEntry(
            ImPlatform Platform,
            nint Hwnd,
            string SessionKey,
            string Title,
            bool IsGroup,
            bool OpenedByUs,
            DateTimeOffset LastUsedUtc);

        private static readonly ConcurrentDictionary<(ImPlatform Platform, nint Hwnd), ManagedPopoutEntry> Entries = new();

        internal static bool HasCollidingPrivateFriend(ImPlatform platform, string targetName, bool isGroup)
        {
            if (!isGroup || string.IsNullOrWhiteSpace(targetName)) return false;
            if (OcrTextMatcher.ExtractTitleCore(targetName).Length > 10) return false;

            if (platform == ImPlatform.WeChat)
            {
                var reader = AppServices.WeChat4Sync.ActiveReader;
                if (reader is null) return false;
                foreach (var f in reader.Friends)
                {
                    if (!string.IsNullOrWhiteSpace(f.DisplayName) &&
                        OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetName, f.DisplayName) >= 0.85)
                    {
                        return true;
                    }
                }
                return false;
            }

            var wwReader = AppServices.WeComSync.ActiveReader;
            if (wwReader is null) return false;
            foreach (var u in wwReader.Users)
            {
                if (!string.IsNullOrWhiteSpace(u.DisplayName) &&
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetName, u.DisplayName) >= 0.85)
                {
                    return true;
                }
            }
            return false;
        }

        internal static (int TotalAutoOpened, int WeChatAutoOpened, int WeComAutoOpened) GetLiveAutoOpenedCounts()
        {
            PruneDeadEntries();
            int wx = 0, wc = 0;
            foreach (var e in Entries.Values)
            {
                if (!e.OpenedByUs) continue;
                if (e.Platform == ImPlatform.WeChat) wx++;
                else wc++;
            }
            return (wx + wc, wx, wc);
        }

        /// <summary>
        /// Gracefully closes all standalone windows that were opened automatically by our program,
        /// leaving all manually user-opened windows untouched.
        /// </summary>
        internal static int CloseAllAutoOpenedWindows()
        {
            PruneDeadEntries();
            int closed = 0;
            foreach (var kv in Entries)
            {
                if (!kv.Value.OpenedByUs) continue;
                if (Win32WindowHelper.PostCloseMessage(kv.Value.Hwnd))
                {
                    Entries.TryRemove(kv.Key, out _);
                    closed++;
                }
            }
            if (closed > 0)
            {
                AppServices.Logs.Info("AUTO", $"已手动清理并优雅关闭 {closed} 个程序自动弹出的独立聊天窗口（未触碰人工打开的窗口）。");
            }
            return closed;
        }

        internal static void TrackAndEnforceLru(
            ImPlatform platform,
            nint hwnd,
            string sessionKey,
            string title,
            bool isGroup,
            bool openedByUs,
            int maxPoolSize)
        {
            if (hwnd == nint.Zero) return;
            var now = DateTimeOffset.UtcNow;
            var key = (platform, hwnd);

            // Preserve OpenedByUs=true if already opened by us; never hijack user-opened standalone windows!
            Entries.AddOrUpdate(
                key,
                _ => new ManagedPopoutEntry(platform, hwnd, sessionKey, title, isGroup, openedByUs, now),
                (_, existing) => existing with
                {
                    SessionKey = string.IsNullOrWhiteSpace(sessionKey) ? existing.SessionKey : sessionKey,
                    Title = string.IsNullOrWhiteSpace(title) ? existing.Title : title,
                    IsGroup = isGroup,
                    OpenedByUs = existing.OpenedByUs || openedByUs,
                    LastUsedUtc = now
                });

            PruneDeadEntries();

            if (maxPoolSize <= 0) return;

            var ourLiveWindows = Entries.Values
                .Where(e => e.Platform == platform &&
                            e.OpenedByUs &&
                            Win32WindowHelper.IsWindow(e.Hwnd) &&
                            Win32WindowHelper.IsWindowVisible(e.Hwnd))
                .OrderBy(e => e.LastUsedUtc)
                .ToList();

            int excess = ourLiveWindows.Count - maxPoolSize;
            string platLabel = platform == ImPlatform.WeCom ? "企微" : "微信";
            foreach (var victim in ourLiveWindows)
            {
                if (excess <= 0) break;
                if (victim.Hwnd == hwnd) continue;

                if (Win32WindowHelper.PostCloseMessage(victim.Hwnd))
                {
                    Entries.TryRemove((platform, victim.Hwnd), out _);
                    excess--;
                    AppServices.Logs.Info("AUTO",
                        $"{platLabel}独立窗口池已达上限({maxPoolSize})，已优雅关闭最久未用的自动独立窗「{victim.Title}」(0x{victim.Hwnd:X})。");
                }
            }
        }

        /// <summary>
        /// Finds an open standalone chat window for <paramref name="cleanTarget"/>:
        /// 1. Live Win32 OS discovery via EnumWindows + GetWindowText (0.05ms, works for manual &amp; auto windows).
        /// 2. Generic-title fallback for any build whose standalone HWND leaves OS WindowText empty/"微信"/"企业微信".
        /// </summary>
        internal static (nint Hwnd, string Title, string ClassName, bool OpenedByUs)? FindExisting(
            ImPlatform platform,
            string cleanTarget,
            bool isGroup,
            string? verifySessionKey)
        {
            bool hasCollision = HasCollidingPrivateFriend(platform, cleanTarget, isGroup);
            var osMatch = AppServices.WeChatWindows.FindStandaloneChatWindow(platform, cleanTarget, isGroup, hasCollision);
            if (osMatch is not null)
            {
                bool wasOurs = Entries.TryGetValue((platform, osMatch.Hwnd), out var existing) && existing.OpenedByUs;
                return (osMatch.Hwnd, osMatch.Title, osMatch.ClassName, wasOurs);
            }

            string cleanSessionKey = (verifySessionKey ?? string.Empty).Trim();
            foreach (var entry in Entries.Values
                .Where(e => e.Platform == platform && e.IsGroup == isGroup)
                .OrderByDescending(e => e.LastUsedUtc))
            {
                bool same = !string.IsNullOrWhiteSpace(cleanSessionKey) && !string.IsNullOrWhiteSpace(entry.SessionKey)
                    ? string.Equals(entry.SessionKey, cleanSessionKey, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(entry.Title, cleanTarget, StringComparison.OrdinalIgnoreCase);
                if (!same) continue;

                if (!Win32WindowHelper.IsWindow(entry.Hwnd) || !Win32WindowHelper.IsWindowVisible(entry.Hwnd))
                {
                    Entries.TryRemove((platform, entry.Hwnd), out _);
                    continue;
                }

                string liveTitle = Win32WindowHelper.GetWindowTitleText(entry.Hwnd).Trim();
                if (WeChatWindowService.IsGenericChatWindowTitle(platform, liveTitle) ||
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(cleanTarget, liveTitle) >= 0.85)
                {
                    return (entry.Hwnd, entry.Title, Win32WindowHelper.GetWindowClassName(entry.Hwnd), entry.OpenedByUs);
                }
            }

            return null;
        }

        internal static HashSet<nint> SnapshotSecondaryHwnds(ImPlatform platform, nint excludeMainHwnd) =>
            AppServices.WeChatWindows
                .ListVisibleSecondaryWindows(platform, excludeMainHwnd)
                .Select(w => w.Hwnd)
                .ToHashSet();

        /// <summary>
        /// Polls briefly after double-clicking a left-sidebar chat row to capture the newly popped-out standalone window.
        /// Prefers live OS title matching, falling back to detecting a brand-new secondary HWND spawned by the double-click.
        /// </summary>
        internal static async Task<WeChatWindowService.StandaloneChatWindowMatch?> WaitForNewlyPoppedWindowAsync(
            ImPlatform platform,
            nint mainHwnd,
            HashSet<nint> beforeSecondaryHwnds,
            string expectedTitle,
            bool isGroup,
            int maxWaitMs,
            CancellationToken ct)
        {
            bool hasCollision = HasCollidingPrivateFriend(platform, expectedTitle, isGroup);
            int waited = 0;
            while (waited < maxWaitMs && !ct.IsCancellationRequested)
            {
                await Task.Delay(45, ct);
                waited += 45;

                var byTitle = AppServices.WeChatWindows.FindStandaloneChatWindow(platform, expectedTitle, isGroup, hasCollision);
                if (byTitle is not null)
                {
                    return byTitle;
                }

                var newlySpawned = AppServices.WeChatWindows
                    .ListVisibleSecondaryWindows(platform, excludeMainHwnd: mainHwnd)
                    .FirstOrDefault(w => !beforeSecondaryHwnds.Contains(w.Hwnd));
                if (newlySpawned is not null)
                {
                    return newlySpawned;
                }
            }
            return null;
        }

        private static void PruneDeadEntries()
        {
            foreach (var kv in Entries)
            {
                if (!Win32WindowHelper.IsWindow(kv.Value.Hwnd) || !Win32WindowHelper.IsWindowVisible(kv.Value.Hwnd))
                {
                    Entries.TryRemove(kv.Key, out _);
                }
            }
        }
    }
}
