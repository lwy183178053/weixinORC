using System.Collections.Concurrent;

namespace Client.Services
{
    /// <summary>
    /// Unified, real-time standalone pop-out chat window manager for BOTH Personal WeChat (4.x / 3.x)
    /// and Enterprise WeCom (WXWork 4.x / 5.x) in a fully-automated unattended workstation.
    ///
    /// Design:
    /// 1. Real-time discovery &amp; DB binding (<see cref="SyncLiveWindows"/>):
    ///    - Enumerates ALL open standalone chat windows (both manually double-clicked by the user AND
    ///      automatically opened by the program) via Win32 EnumWindows + GetWindowText (~0.05ms).
    ///    - Matches each window's exact Unicode title against the decrypted local chat database
    ///      (<c>WeChat4Sync.ActiveReader</c> / <c>WeComSync.LoadedAccounts</c>) to bind its exact
    ///      <c>SessionKey</c> (<c>wxid_*</c> / <c>*@chatroom</c> / <c>S:*</c> / <c>R:*</c>), group/private
    ///      polarity, and last chat timestamp.
    /// 2. Unified LRU cap enforcement:
    ///    - Every open standalone chat window (manual or automatic) is managed uniformly under the same pool cap
    ///      (<c>RpaMaxPopoutWindows</c>, default 15 per platform).
    ///    - When live windows exceed the cap, least-recently-used windows are gracefully closed via <c>WM_CLOSE</c>.
    /// </summary>
    internal static class StandaloneChatWindowPool
    {
        internal sealed record ManagedPopoutEntry(
            ImPlatform Platform,
            nint Hwnd,
            string SessionKey,
            string Title,
            string OsTitle,
            bool IsGroup,
            bool BoundToDb,
            DateTimeOffset LastUsedUtc);

        private static readonly ConcurrentDictionary<(ImPlatform Platform, nint Hwnd), ManagedPopoutEntry> Entries = new();
        private static readonly ConcurrentDictionary<ImPlatform, string> LastLoggedSignature = new();

        internal static bool HasCollidingPrivateFriend(ImPlatform platform, string targetName, bool isGroup)
        {
            if (!isGroup || string.IsNullOrWhiteSpace(targetName)) return false;
            if (OcrTextMatcher.ExtractTitleCore(targetName).Length > 10) return false;

            if (platform == ImPlatform.WeChat)
            {
                var reader = AppServices.WeChat4Sync.ActiveReader;
                if (reader is null) return false;
                var friends = reader.GetFriendsSnapshot();
                foreach (var f in friends)
                {
                    if (!string.IsNullOrWhiteSpace(f.DisplayName) &&
                        OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetName, f.DisplayName) >= 0.85)
                    {
                        return true;
                    }
                }
                return false;
            }

            foreach (var r in EnumerateWeComReaders())
            {
                foreach (var u in r.Users)
                {
                    if (!string.IsNullOrWhiteSpace(u.DisplayName) &&
                        OcrTextMatcher.ComputeStrictChatTitleSimilarity(targetName, u.DisplayName) >= 0.85)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static IEnumerable<WeComDb.WeComReader> EnumerateWeComReaders()
        {
            var yielded = new HashSet<WeComDb.WeComReader>();
            var active = AppServices.WeComSync.ActiveReader;
            if (active is not null && yielded.Add(active))
            {
                yield return active;
            }
            foreach (var snap in AppServices.WeComSync.LoadedAccounts)
            {
                if (snap.Reader is not null && yielded.Add(snap.Reader))
                {
                    yield return snap.Reader;
                }
            }
        }

        /// <summary>
        /// Resolves a standalone window's exact Win32 title against the decrypted local WeChat / WeCom database
        /// so every open window (including pre-existing user-opened windows) is immediately bound to its real chat session.
        /// </summary>
        private static (bool Matched, string SessionKey, string DisplayName, bool IsGroup, long LastMsgTs) TryResolveSessionFromDatabase(
            ImPlatform platform,
            string windowTitle)
        {
            string cleanTitle = (windowTitle ?? string.Empty).Trim();
            if (WeChatWindowService.IsGenericChatWindowTitle(platform, cleanTitle))
            {
                return (false, string.Empty, cleanTitle, false, 0);
            }

            bool hasGroupHint = OcrTextMatcher.HasTrailingMemberCount(cleanTitle) ||
                                OcrTextMatcher.HasWeComBadge(cleanTitle);

            double bestScore = 0;
            string bestKey = string.Empty;
            string bestName = cleanTitle;
            bool bestIsGroup = hasGroupHint;
            long bestTs = 0;

            void Consider(string sessionKey, string candName, bool candIsGroup, long lastMsgTs)
            {
                if (string.IsNullOrWhiteSpace(sessionKey) || string.IsNullOrWhiteSpace(candName)) return;
                if (!candIsGroup && OcrTextMatcher.LooksLikeGroupHeader(cleanTitle, candName)) return;

                double sim = OcrTextMatcher.ComputeStrictChatTitleSimilarity(candName, cleanTitle);
                if (sim < 0.85) return;

                double weighted = sim;
                if (hasGroupHint && candIsGroup) weighted += 0.05;
                else if (!hasGroupHint && !candIsGroup) weighted += 0.02;

                if (weighted > bestScore || (Math.Abs(weighted - bestScore) < 0.001 && lastMsgTs > bestTs))
                {
                    bestScore = weighted;
                    bestKey = sessionKey;
                    bestName = candName;
                    bestIsGroup = candIsGroup;
                    bestTs = lastMsgTs;
                }
            }

            if (platform == ImPlatform.WeChat)
            {
                var reader = AppServices.WeChat4Sync.ActiveReader;
                if (reader is not null)
                {
                    var groups = reader.GetGroupsSnapshot();
                    foreach (var g in groups)
                    {
                        Consider(g.Username, g.GroupName, candIsGroup: true, g.LastMessageTime);
                    }
                    var friends = reader.GetFriendsSnapshot();
                    foreach (var f in friends)
                    {
                        Consider(f.Username, f.DisplayName, candIsGroup: false, f.LastMessageTime);
                    }
                }
            }
            else
            {
                foreach (var r in EnumerateWeComReaders())
                {
                    foreach (var g in r.Groups)
                    {
                        Consider(g.ConversationId, g.DisplayName, candIsGroup: true, g.LastMessageTime);
                    }
                    foreach (var u in r.Users)
                    {
                        Consider(u.ConversationId, u.DisplayName, candIsGroup: false, u.LastMessageTime);
                    }
                }
            }

            return bestScore >= 0.85
                ? (true, bestKey, bestName, bestIsGroup, bestTs)
                : (false, string.Empty, cleanTitle, hasGroupHint, 0);
        }

        /// <summary>
        /// Real-time synchronization: enumerates all currently open standalone chat windows (manual + automatic),
        /// binds each one to its corresponding local database chat session, prunes closed windows, and optionally
        /// enforces <c>RpaMaxPopoutWindows</c> across ALL managed windows on that platform.
        /// </summary>
        internal static void SyncLiveWindows(
            ImPlatform? filterPlatform = null,
            bool enforceCap = false,
            nint keepHwnd = 0)
        {
            ImPlatform[] platforms = filterPlatform is { } p
                ? [p]
                : [ImPlatform.WeChat, ImPlatform.WeCom];

            foreach (var plat in platforms)
            {
                SyncPlatformLiveWindows(plat, enforceCap, keepHwnd);
            }
        }

        private static void SyncPlatformLiveWindows(ImPlatform platform, bool enforceCap, nint keepHwnd)
        {
            var liveWins = AppServices.WeChatWindows.ListStandaloneChatWindows(platform);
            var liveHwndSet = new HashSet<nint>(liveWins.Count);

            foreach (var w in liveWins)
            {
                liveHwndSet.Add(w.Hwnd);
                var key = (platform, w.Hwnd);
                var (matched, dbSessionKey, dbName, dbIsGroup, dbLastTs) = TryResolveSessionFromDatabase(platform, w.Title);

                Entries.AddOrUpdate(
                    key,
                    _ =>
                    {
                        // Initialize LRU timestamp for newly discovered pre-existing windows from DB chat activity
                        // so genuinely idle windows are evicted before active chats if over the cap!
                        var initialLastUsed = dbLastTs > 1_500_000_000
                            ? DateTimeOffset.FromUnixTimeSeconds(dbLastTs)
                            : DateTimeOffset.UtcNow;
                        return new ManagedPopoutEntry(
                            Platform: platform,
                            Hwnd: w.Hwnd,
                            SessionKey: matched ? dbSessionKey : string.Empty,
                            Title: matched ? dbName : w.Title,
                            OsTitle: w.Title,
                            IsGroup: dbIsGroup,
                            BoundToDb: matched,
                            LastUsedUtc: initialLastUsed);
                    },
                    (_, existing) =>
                    {
                        // Preserve explicit DB SessionKey once bound so homonymous contacts/groups never clobber each other!
                        bool keepExistingKey = existing.BoundToDb && !string.IsNullOrWhiteSpace(existing.SessionKey);
                        return existing with
                        {
                            SessionKey = keepExistingKey ? existing.SessionKey : (matched ? dbSessionKey : existing.SessionKey),
                            Title = keepExistingKey
                                ? (!string.IsNullOrWhiteSpace(existing.Title) ? existing.Title : (matched ? dbName : w.Title))
                                : (matched ? dbName : (!string.IsNullOrWhiteSpace(existing.Title) ? existing.Title : w.Title)),
                            OsTitle = w.Title,
                            IsGroup = keepExistingKey ? existing.IsGroup : (matched ? dbIsGroup : existing.IsGroup),
                            BoundToDb = existing.BoundToDb || matched
                        };
                    });
            }

            // Prune closed/hidden windows (keep any still-visible generic-title fallback window tracked after double-click)
            foreach (var kv in Entries)
            {
                if (kv.Key.Platform != platform) continue;
                if (liveHwndSet.Contains(kv.Key.Hwnd)) continue;

                if (!Win32WindowHelper.IsWindow(kv.Key.Hwnd) || !Win32WindowHelper.IsWindowVisible(kv.Key.Hwnd))
                {
                    Entries.TryRemove(kv.Key, out _);
                }
            }

            // Log concise sync status only when the managed window list or DB bindings actually change
            var currentList = Entries.Values
                .Where(e => e.Platform == platform && Win32WindowHelper.IsWindow(e.Hwnd) && Win32WindowHelper.IsWindowVisible(e.Hwnd))
                .OrderByDescending(e => e.LastUsedUtc)
                .ToList();

            string sig = string.Join("|", currentList.Select(e => $"{e.Hwnd:X}:{e.SessionKey}:{e.Title}:{(e.BoundToDb ? 1 : 0)}"));
            string prevSig = LastLoggedSignature.GetOrAdd(platform, string.Empty);
            if (!string.Equals(sig, prevSig, StringComparison.Ordinal))
            {
                LastLoggedSignature[platform] = sig;
                if (currentList.Count > 0)
                {
                    string platLabel = platform == ImPlatform.WeCom ? "企微" : "个微";
                    int boundCount = currentList.Count(e => e.BoundToDb);
                    string preview = string.Join("、", currentList.Take(8).Select(e =>
                        $"{e.Title}({(e.IsGroup ? "群" : "私聊")}{(e.BoundToDb ? "" : "/待匹配DB")})"));
                    if (currentList.Count > 8) preview += $" 等{currentList.Count}个";
                    AppServices.Logs.Info("AUTO",
                        $"实时同步{platLabel}独立聊天窗口：共 {currentList.Count} 个（已绑定聊天记录 {boundCount} 个）：{preview}");
                }
            }

            if (enforceCap)
            {
                int maxPoolSize = AppServices.Settings.Current.RpaMaxPopoutWindows;
                if (maxPoolSize > 0)
                {
                    EnforceLruCapForPlatform(platform, maxPoolSize, keepHwnd);
                }
            }
        }

        private static void EnforceLruCapForPlatform(ImPlatform platform, int maxPoolSize, nint keepHwnd)
        {
            if (maxPoolSize <= 0) return;

            var liveWindows = Entries.Values
                .Where(e => e.Platform == platform &&
                            Win32WindowHelper.IsWindow(e.Hwnd) &&
                            Win32WindowHelper.IsWindowVisible(e.Hwnd))
                .OrderBy(e => e.LastUsedUtc)
                .ToList();

            int excess = liveWindows.Count - maxPoolSize;
            if (excess <= 0) return;

            string platLabel = platform == ImPlatform.WeCom ? "企微" : "个微";
            foreach (var victim in liveWindows)
            {
                if (excess <= 0) break;
                if (victim.Hwnd == keepHwnd) continue;

                if (Win32WindowHelper.PostCloseMessage(victim.Hwnd))
                {
                    Entries.TryRemove((platform, victim.Hwnd), out _);
                    excess--;
                    AppServices.Logs.Info("AUTO",
                        $"{platLabel}独立窗口数已达上限({maxPoolSize})，已自动关闭最久未用窗口「{victim.Title}」(0x{victim.Hwnd:X})。");
                }
            }
        }

        internal static (int Total, int WeChatCount, int WeComCount, int BoundCount, List<ManagedPopoutEntry> Items) GetLiveManagedSnapshot()
        {
            SyncLiveWindows(filterPlatform: null, enforceCap: false);
            var items = Entries.Values
                .Where(e => Win32WindowHelper.IsWindow(e.Hwnd) && Win32WindowHelper.IsWindowVisible(e.Hwnd))
                .OrderByDescending(e => e.LastUsedUtc)
                .ToList();

            int wx = items.Count(e => e.Platform == ImPlatform.WeChat);
            int wc = items.Count(e => e.Platform == ImPlatform.WeCom);
            int bound = items.Count(e => e.BoundToDb);
            return (items.Count, wx, wc, bound, items);
        }

        internal static void EnforceCapNow(int maxPoolSize)
        {
            if (maxPoolSize <= 0) return;
            SyncLiveWindows(filterPlatform: null, enforceCap: false);
            EnforceLruCapForPlatform(ImPlatform.WeChat, maxPoolSize, keepHwnd: 0);
            EnforceLruCapForPlatform(ImPlatform.WeCom, maxPoolSize, keepHwnd: 0);
        }

        /// <summary>
        /// Gracefully closes ALL currently open managed standalone chat windows (both user-opened and auto-opened).
        /// </summary>
        internal static int CloseAllManagedWindows()
        {
            SyncLiveWindows(filterPlatform: null, enforceCap: false);
            int closed = 0;
            foreach (var kv in Entries)
            {
                if (Win32WindowHelper.IsWindow(kv.Value.Hwnd) &&
                    Win32WindowHelper.IsWindowVisible(kv.Value.Hwnd) &&
                    Win32WindowHelper.PostCloseMessage(kv.Value.Hwnd))
                {
                    Entries.TryRemove(kv.Key, out _);
                    closed++;
                }
            }
            if (closed > 0)
            {
                LastLoggedSignature.Clear();
                AppServices.Logs.Info("AUTO", $"已一键优雅关闭全部 {closed} 个独立聊天窗口。");
            }
            return closed;
        }

        internal static void TrackAndEnforceLru(
            ImPlatform platform,
            nint hwnd,
            string sessionKey,
            string title,
            bool isGroup,
            int maxPoolSize)
        {
            if (hwnd == nint.Zero) return;

            // Real-time sync all open windows first (ensures manually opened windows are also counted & bound!)
            SyncLiveWindows(platform, enforceCap: false);

            var now = DateTimeOffset.UtcNow;
            var key = (platform, hwnd);
            string liveOsTitle = Win32WindowHelper.GetWindowTitleText(hwnd).Trim();
            string cleanKey = (sessionKey ?? string.Empty).Trim();
            string cleanTitle = (title ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(cleanKey))
            {
                var dbMatch = TryResolveSessionFromDatabase(platform, !string.IsNullOrWhiteSpace(liveOsTitle) ? liveOsTitle : cleanTitle);
                if (dbMatch.Matched)
                {
                    cleanKey = dbMatch.SessionKey;
                    if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = dbMatch.DisplayName;
                }
            }

            bool bound = !string.IsNullOrWhiteSpace(cleanKey);
            Entries.AddOrUpdate(
                key,
                _ => new ManagedPopoutEntry(platform, hwnd, cleanKey, cleanTitle, liveOsTitle, isGroup, bound, now),
                (_, existing) => existing with
                {
                    SessionKey = bound ? cleanKey : existing.SessionKey,
                    Title = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : existing.Title,
                    OsTitle = !string.IsNullOrWhiteSpace(liveOsTitle) ? liveOsTitle : existing.OsTitle,
                    IsGroup = isGroup,
                    BoundToDb = existing.BoundToDb || bound,
                    LastUsedUtc = now
                });

            if (maxPoolSize > 0)
            {
                EnforceLruCapForPlatform(platform, maxPoolSize, keepHwnd: hwnd);
            }
        }

        /// <summary>
        /// Finds an open standalone chat window for <paramref name="cleanTarget"/>:
        /// 1. Real-time syncs live OS windows &amp; DB chat bindings (~0.05ms).
        /// 2. Matches exact DB-bound <c>SessionKey</c> first (100% deterministic even for emoji/remark chats!).
        /// 3. Falls back to live OS <c>GetWindowText</c> title matching and generic-title HWND fallback.
        /// </summary>
        internal static (nint Hwnd, string Title, string ClassName)? FindExisting(
            ImPlatform platform,
            string cleanTarget,
            bool isGroup,
            string? verifySessionKey)
        {
            SyncLiveWindows(platform, enforceCap: false);

            string cleanSessionKey = (verifySessionKey ?? string.Empty).Trim();

            // Priority 1: Exact DB-bound SessionKey hit in our live-synced pool
            if (!string.IsNullOrWhiteSpace(cleanSessionKey))
            {
                foreach (var entry in Entries.Values
                    .Where(e => e.Platform == platform && e.IsGroup == isGroup &&
                                string.Equals(e.SessionKey, cleanSessionKey, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(e => e.LastUsedUtc))
                {
                    if (Win32WindowHelper.IsWindow(entry.Hwnd) && Win32WindowHelper.IsWindowVisible(entry.Hwnd))
                    {
                        return (entry.Hwnd, entry.Title, Win32WindowHelper.GetWindowClassName(entry.Hwnd));
                    }
                    Entries.TryRemove((platform, entry.Hwnd), out _);
                }
            }

            // Priority 2: Direct live Win32 OS GetWindowText match
            bool hasCollision = HasCollidingPrivateFriend(platform, cleanTarget, isGroup);
            var osMatch = AppServices.WeChatWindows.FindStandaloneChatWindow(platform, cleanTarget, isGroup, hasCollision);
            if (osMatch is not null)
            {
                return (osMatch.Hwnd, osMatch.Title, osMatch.ClassName);
            }

            // Priority 3: Tracked generic-title fallback (for builds whose standalone HWND leaves WindowText generic/empty)
            foreach (var entry in Entries.Values
                .Where(e => e.Platform == platform && e.IsGroup == isGroup)
                .OrderByDescending(e => e.LastUsedUtc))
            {
                if (!string.Equals(entry.Title, cleanTarget, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Win32WindowHelper.IsWindow(entry.Hwnd) || !Win32WindowHelper.IsWindowVisible(entry.Hwnd))
                {
                    Entries.TryRemove((platform, entry.Hwnd), out _);
                    continue;
                }

                string liveTitle = Win32WindowHelper.GetWindowTitleText(entry.Hwnd).Trim();
                if (WeChatWindowService.IsGenericChatWindowTitle(platform, liveTitle) ||
                    OcrTextMatcher.ComputeStrictChatTitleSimilarity(cleanTarget, liveTitle) >= 0.85)
                {
                    return (entry.Hwnd, entry.Title, Win32WindowHelper.GetWindowClassName(entry.Hwnd));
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
    }
}
