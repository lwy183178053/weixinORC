using System.Diagnostics;
using Client.Models;
using Microsoft.Win32;

namespace Client.Services
{
    public sealed class WeChatWindowService
    {
        private static readonly HashSet<string> PersonalWeChatProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "WeChat",
            "Weixin"
        };

        private static readonly HashSet<string> EnterpriseWeChatProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "WXWork"
        };

        private static readonly HashSet<string> KnownLoginClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            "WeChatLoginWndForPC",
            "WeWorkLoginWindow",
            "WeChatLogin"
        };

        private static readonly HashSet<string> KnownMainClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            "WeChatMainWndForPC",
            "WeWorkWindow",
            "mmui::MainWindow"
        };

        private static readonly HashSet<string> StandaloneExcludedTitles = new(StringComparer.OrdinalIgnoreCase)
        {
            "微信", "WeChat", "Weixin", "企业微信", "WeCom", "WXWork",
            "设置", "朋友圈", "视频号", "搜一搜", "看一看", "小程序",
            "通讯录管理", "通讯录", "聊天记录", "图片查看", "图片和视频", "文件预览",
            "语音通话", "视频通话", "登录", "安全验证", "微信更新", "收藏", "笔记",
            "文档", "微盘", "邮件", "日程", "会议", "工作台", "审批", "打卡", "汇报", "企业微信-文档"
        };

        private static readonly string[] StandaloneExcludedTitleSubstrings =
        [
            "登录", "安全验证", "通讯录管理", "企业微信-文档", "微盘", "视频会议", "语音通话", "视频通话"
        ];

        private static readonly string[] StandaloneExcludedClassKeywords =
        [
            "ImagePreview", "ContactManage", "Setting", "SnsWnd", "Chrome_WidgetWin",
            "Tray", "Menu", "Toast", "Notify", "Tooltip", "Shadow", "Splash", "Update", "Voip",
            "Doc", "Mail", "Calendar", "Meeting", "Browser"
        ];

        public sealed record StandaloneChatWindowMatch(
            nint Hwnd,
            int ProcessId,
            string ClassName,
            string Title,
            bool IsMinimized,
            bool IsForeground,
            double Score);

        internal static bool IsGenericChatWindowTitle(ImPlatform platform, string? title)
        {
            _ = platform;
            string t = (title ?? string.Empty).Trim();
            return string.IsNullOrEmpty(t) || StandaloneExcludedTitles.Contains(t);
        }

        /// <summary>
        /// Lists all currently visible non-main, non-login, non-tool top-level secondary windows for either
        /// Personal WeChat (<c>Weixin</c>/<c>WeChat</c>) or Enterprise WeCom (<c>WXWork</c>), used to discover
        /// both manually popped-out chat windows and brand-new windows spawned by double-clicking a chat row.
        /// </summary>
        public List<StandaloneChatWindowMatch> ListVisibleSecondaryWindows(ImPlatform platform, nint excludeMainHwnd = 0)
        {
            var matches = new List<StandaloneChatWindowMatch>();
            var processCache = new Dictionary<int, string>();
            bool isWeCom = platform == ImPlatform.WeCom;
            var childPids = isWeCom
                ? new HashSet<int>() // Multi-corp WXWork uses --switch-account child processes that can own real chat windows
                : Win32WindowHelper.GetChildSubprocessPidsByExeName("Weixin.exe");
            int currentPid = Environment.ProcessId;
            nint fgHwnd = Win32WindowHelper.GetForegroundWindow();

            Win32WindowHelper.EnumWindows((hWnd, lParam) =>
            {
                if (hWnd == excludeMainHwnd) return true;
                if (!Win32WindowHelper.IsWindowVisible(hWnd)) return true;

                _ = Win32WindowHelper.GetWindowThreadProcessId(hWnd, out uint rawPid);
                int pid = unchecked((int)rawPid);
                if (pid <= 0 || pid == currentPid || childPids.Contains(pid)) return true;

                if (!processCache.TryGetValue(pid, out string? procName))
                {
                    procName = TryGetProcessName(pid);
                    processCache[pid] = procName;
                }
                if (string.IsNullOrEmpty(procName)) return true;
                bool procMatch = isWeCom
                    ? EnterpriseWeChatProcesses.Contains(procName)
                    : PersonalWeChatProcesses.Contains(procName);
                if (!procMatch) return true;

                string cls = Win32WindowHelper.GetWindowClassName(hWnd);
                if (KnownMainClasses.Contains(cls) || KnownLoginClasses.Contains(cls)) return true;
                if (Win32WindowHelper.IsWindowToolWindow(hWnd)) return true;
                foreach (string badKw in StandaloneExcludedClassKeywords)
                {
                    if (cls.Contains(badKw, StringComparison.OrdinalIgnoreCase)) return true;
                }

                string title = Win32WindowHelper.GetWindowTitleText(hWnd).Trim();
                foreach (string badSub in StandaloneExcludedTitleSubstrings)
                {
                    if (title.Contains(badSub, StringComparison.OrdinalIgnoreCase)) return true;
                }
                if (title.Equals("设置", StringComparison.Ordinal) ||
                    title.Equals("朋友圈", StringComparison.Ordinal) ||
                    title.Equals("视频号", StringComparison.Ordinal) ||
                    title.Equals("小程序", StringComparison.Ordinal) ||
                    title.Equals("工作台", StringComparison.Ordinal) ||
                    title.Equals("文档", StringComparison.Ordinal) ||
                    title.Equals("邮件", StringComparison.Ordinal) ||
                    title.Equals("日程", StringComparison.Ordinal) ||
                    title.Equals("会议", StringComparison.Ordinal))
                {
                    return true;
                }

                bool isMinimized = Win32WindowHelper.IsIconic(hWnd);
                if (!isMinimized)
                {
                    if (!Win32WindowHelper.GetWindowRect(hWnd, out var rect) ||
                        rect.Width < 340 || rect.Height < 300)
                    {
                        return true;
                    }
                }

                matches.Add(new StandaloneChatWindowMatch(
                    Hwnd: hWnd,
                    ProcessId: pid,
                    ClassName: cls,
                    Title: title,
                    IsMinimized: isMinimized,
                    IsForeground: hWnd == fgHwnd,
                    Score: 0));
                return true;
            }, nint.Zero);

            return matches;
        }

        /// <summary>
        /// Enumerates open standalone pop-out chat windows with non-generic Win32 titles in ~0.05ms
        /// via pure Win32 EnumWindows + GetWindowText (works for both WeChat &amp; WeCom).
        /// </summary>
        public List<StandaloneChatWindowMatch> ListStandaloneChatWindows(ImPlatform platform) =>
            ListVisibleSecondaryWindows(platform)
                .Where(w => !IsGenericChatWindowTitle(platform, w.Title))
                .ToList();

        internal static bool MatchesStandaloneChatTitle(
            string expectedTitle,
            string windowTitle,
            bool isGroup,
            bool hasCollidingPrivateFriend,
            out double score)
        {
            score = 0;
            string cleanExpected = (expectedTitle ?? string.Empty).Trim();
            string cleanWinTitle = (windowTitle ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanExpected) || string.IsNullOrWhiteSpace(cleanWinTitle)) return false;
            if (StandaloneExcludedTitles.Contains(cleanWinTitle)) return false;

            double sim = OcrTextMatcher.ComputeStrictChatTitleSimilarity(cleanExpected, cleanWinTitle);
            if (sim < 0.85) return false;

            // Polarity guard 1: never deliver a private message into a standalone group window ("群名 (6)")
            if (!isGroup && OcrTextMatcher.LooksLikeGroupHeader(cleanWinTitle, cleanExpected))
            {
                return false;
            }

            // Polarity guard 2: if targeting a group AND a private friend literally shares the exact same name,
            // require an explicit group hint ("(N)" / WeCom badge) on the standalone title to avoid any ambiguity!
            if (isGroup && hasCollidingPrivateFriend &&
                !OcrTextMatcher.HasTrailingMemberCount(cleanWinTitle) &&
                !OcrTextMatcher.HasWeComBadge(cleanWinTitle))
            {
                return false;
            }

            score = sim;
            return true;
        }

        /// <summary>
        /// Finds an open standalone pop-out chat window whose exact Win32 title strictly matches
        /// <paramref name="expectedTitle"/> (~0.05ms, zero OCR, zero search). Enforces group/private polarity guards.
        /// </summary>
        public StandaloneChatWindowMatch? FindStandaloneChatWindow(
            ImPlatform platform,
            string expectedTitle,
            bool isGroup,
            bool hasCollidingPrivateFriend = false)
        {
            string cleanExpected = (expectedTitle ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cleanExpected)) return null;

            StandaloneChatWindowMatch? best = null;
            foreach (var w in ListStandaloneChatWindows(platform))
            {
                if (!MatchesStandaloneChatTitle(cleanExpected, w.Title, isGroup, hasCollidingPrivateFriend, out double score))
                {
                    continue;
                }

                bool isChatCls = w.ClassName.Contains("Chat", StringComparison.OrdinalIgnoreCase);
                double rank = score + (isChatCls ? 0.02 : 0.0) + (w.IsForeground ? 0.005 : 0.0) - (w.IsMinimized ? 0.005 : 0.0);
                if (best is null || rank > best.Score)
                {
                    best = w with { Score = rank };
                }
            }

            return best;
        }

        private string _cachedPersonalExePath = string.Empty;
        private string _cachedEnterpriseExePath = string.Empty;

        public string ResolveWeChatExecutablePath()
        {
            foreach (string procName in PersonalWeChatProcesses)
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        using (p)
                        {
                            string path = TryGetProcessPath(p);
                            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                            {
                                _cachedPersonalExePath = path;
                                return path;
                            }
                        }
                    }
                }
                catch { }
            }

            // 2. User-configured path in settings
            string configured = AppServices.Settings.Current.WeChatExecutablePath;
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            {
                return configured;
            }

            // 3. Cached runtime path
            if (!string.IsNullOrWhiteSpace(_cachedPersonalExePath) && File.Exists(_cachedPersonalExePath))
            {
                return _cachedPersonalExePath;
            }

            // 4. Windows Registry (WeChat 4.x Weixin & WeChat 3.x WeChat)
            string? fromRegistry = TryFindFromRegistry();
            if (!string.IsNullOrWhiteSpace(fromRegistry) && File.Exists(fromRegistry))
            {
                _cachedPersonalExePath = fromRegistry;
                return fromRegistry;
            }

            // 5. Common default install paths
            string[] candidates =
            [
                @"C:\Program Files\Tencent\Weixin\Weixin.exe",
                @"C:\Program Files (x86)\Tencent\WeChat\WeChat.exe",
                @"C:\Program Files\Tencent\WeChat\WeChat.exe",
                @"D:\Program Files\Tencent\Weixin\Weixin.exe",
                @"D:\Program Files (x86)\Tencent\WeChat\WeChat.exe",
                @"D:\Tencent\Weixin\Weixin.exe",
                @"D:\Tencent\WeChat\WeChat.exe"
            ];
            foreach (string path in candidates)
            {
                if (File.Exists(path))
                {
                    _cachedPersonalExePath = path;
                    return path;
                }
            }

            return string.Empty;
        }

        public string ResolveWeComExecutablePath()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("WXWork"))
                {
                    using (p)
                    {
                        string path = TryGetProcessPath(p);
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        {
                            _cachedEnterpriseExePath = path;
                            return path;
                        }
                    }
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(_cachedEnterpriseExePath) && File.Exists(_cachedEnterpriseExePath))
            {
                return _cachedEnterpriseExePath;
            }

            string? fromRegistry = TryFindWeComFromRegistry();
            if (!string.IsNullOrWhiteSpace(fromRegistry) && File.Exists(fromRegistry))
            {
                _cachedEnterpriseExePath = fromRegistry;
                return fromRegistry;
            }

            string[] candidates =
            [
                @"C:\Program Files (x86)\WXWork\WXWork.exe",
                @"C:\Program Files\WXWork\WXWork.exe",
                @"D:\Program Files (x86)\WXWork\WXWork.exe",
                @"D:\Program Files\WXWork\WXWork.exe",
                @"D:\WXWork\WXWork.exe",
                @"C:\WXWork\WXWork.exe"
            ];
            foreach (string path in candidates)
            {
                if (File.Exists(path))
                {
                    _cachedEnterpriseExePath = path;
                    return path;
                }
            }

            return string.Empty;
        }

        /// <summary>
        /// 确保企业微信主窗口 (WeWorkWindow) 处于桌面可见状态，用于企微 RPA 发送与定位。
        /// 关键原则（绝不重复拉起新企微进程！）：
        /// 1. 企业微信多企业模式会派生多个后台 --broker / --switch-account 子进程，各自持有不可见的未绘制黑屏 WeWorkWindow；
        ///    EnumerateWindows 已过滤子进程隐藏窗口，绝不对子进程窗口调用 ShowWindow。
        /// 2. 优先恢复已可见的主窗口（含最小化到任务栏、小窗、贴边折叠），直接用 Win32 原地恢复并规整回屏内；
        /// 3. 若主窗口隐藏在系统托盘，直接原地唤起主进程自身的 WeWorkWindow（带黑屏检测自动回退，绝不调用 Process.Start 拉起重复进程）。
        /// </summary>
        public async Task<WeChatEnsureWindowResult> EnsureEnterpriseWeChatWindowReadyAsync(CancellationToken ct = default)
        {
            var windows = EnumerateWindows(includeAllVisibleWindows: false)
                .Where(w => w.AccountType == WeChatAccountType.Enterprise)
                .ToList();

            // Check for visible login / security-verification window FIRST (e.g. WeChatLogin / WeWorkLoginWindow)!
            // Never attempt to click or automate while a login or phone QR security-verification screen is displayed.
            var activeLoginWin = windows.FirstOrDefault(w => w.IsVisible && w.DetectedState == WeChatLoginState.LoginPage);
            if (activeLoginWin is not null)
            {
                return new WeChatEnsureWindowResult
                {
                    Success = false,
                    Window = activeLoginWin,
                    IsLoginPage = true,
                    Message = "检测到企业微信当前处于登录或安全验证界面（需手机扫码验证），已自动暂停操作，请先在手机完成验证后再试。"
                };
            }

            // 1. Prefer an ALREADY-VISIBLE main window (includes taskbar-minimized IsIconic, compact small windows, & edge-docked windows)
            var visibleMainWin = PickBestMainWindow(windows.Where(w => w.IsVisible).ToList());
            if (visibleMainWin is not null)
            {
                bool collapsedOrOffScreen = Win32WindowHelper.IsWindowCollapsedOrOffScreen(visibleMainWin.Hwnd);
                bool neededRestore = visibleMainWin.IsMinimized || !visibleMainWin.IsForeground || collapsedOrOffScreen;
                if (neededRestore)
                {
                    _ = await Task.Run(() => Win32WindowHelper.WakeExistingWindow(
                        visibleMainWin.Hwnd,
                        Win32WindowHelper.StandardOcrWeComLogicalWidth,
                        Win32WindowHelper.StandardOcrWeComLogicalHeight,
                        isEnterprise: true), ct);
                    await Task.Delay(260, ct);
                }

                var refreshed = EnumerateWindows(includeAllVisibleWindows: false)
                    .FirstOrDefault(w => w.Hwnd == visibleMainWin.Hwnd && w.IsVisible)
                    ?? PickBestMainWindow(EnumerateWindows(includeAllVisibleWindows: false)
                        .Where(w => w.AccountType == WeChatAccountType.Enterprise && w.IsVisible).ToList())
                    ?? visibleMainWin;

                if (refreshed.DetectedState == WeChatLoginState.LoginPage)
                {
                    return new WeChatEnsureWindowResult
                    {
                        Success = false,
                        Window = refreshed,
                        IsLoginPage = true,
                        Message = "企业微信当前处于待扫码登录界面，请先扫码登录。"
                    };
                }

                return new WeChatEnsureWindowResult
                {
                    Success = true,
                    Window = refreshed,
                    WasAutoRestored = neededRestore,
                    Message = neededRestore ? "已自动从后台/小窗状态原地恢复企业微信主窗口。" : "企业微信主窗口已就绪。"
                };
            }

            // 2. Tray-hidden primary WXWork.exe main window (child --broker/--switch-account PIDs are already excluded by EnumerateWindows!)
            // Wake strictly IN-PLACE via Win32 ShowWindow/WM_SYSCOMMAND — NEVER spawn a new WXWork.exe process!
            var hiddenMainCandidates = windows
                .Where(w => !w.IsVisible && w.WindowRole == "主窗口")
                .OrderByDescending(w => w.Title.Equals("企业微信", StringComparison.Ordinal))
                .ThenByDescending(w => w.Width * w.Height)
                .ToList();

            foreach (var cand in hiddenMainCandidates)
            {
                AppServices.Logs.Info("WIN", $"企业微信主窗口在托盘隐藏（PID {cand.ProcessId}, {cand.ClassName}），正在通过系统托盘原生恢复（不拉起新进程）...");
                _ = await Task.Run(() => Win32WindowHelper.WakeExistingWindow(
                    cand.Hwnd,
                    Win32WindowHelper.StandardOcrWeComLogicalWidth,
                    Win32WindowHelper.StandardOcrWeComLogicalHeight,
                    isEnterprise: true), ct);
                await Task.Delay(350, ct);

                if (!Win32WindowHelper.IsWindowVisible(cand.Hwnd) || Win32WindowHelper.IsIconic(cand.Hwnd))
                {
                    continue;
                }

                // Safety guard: if this hidden window turned out to be an unpainted solid-black frame, re-hide it cleanly!
                if (Win32WindowHelper.LooksLikeUnpaintedBlackWindow(cand.Hwnd))
                {
                    AppServices.Logs.Warn("WIN", $"检测到企微隐藏窗口 0x{cand.Hwnd:X} 未绘制（纯黑），已立即恢复隐藏。");
                    _ = Win32WindowHelper.ShowWindow(cand.Hwnd, Win32WindowHelper.SW_HIDE);
                    continue;
                }

                var refreshed = EnumerateWindows(includeAllVisibleWindows: false)
                    .FirstOrDefault(w => w.Hwnd == cand.Hwnd && w.IsVisible) ?? cand;

                if (refreshed.DetectedState == WeChatLoginState.LoginPage)
                {
                    return new WeChatEnsureWindowResult
                    {
                        Success = false,
                        Window = refreshed,
                        WasAutoRestored = true,
                        IsLoginPage = true,
                        Message = "已原地恢复企业微信窗口，但当前处于待扫码登录界面，请先登录。"
                    };
                }

                return new WeChatEnsureWindowResult
                {
                    Success = true,
                    Window = refreshed,
                    WasAutoRestored = true,
                    Message = "已自动从系统托盘原地唤起企业微信主窗口。"
                };
            }

            if (HasRunningEnterpriseWeChat())
            {
                return new WeChatEnsureWindowResult
                {
                    Success = false,
                    Message = "检测到企业微信已在后台运行（可能最小化至系统托盘或存在权限隔离），为防止重复拉起新进程未执行重启，请先点击右下角托盘图标打开企业微信主界面。"
                };
            }

            return new WeChatEnsureWindowResult
            {
                Success = false,
                Message = "未检测到运行中的企业微信，请先启动并登录企业微信。"
            };
        }

        /// <summary>
        /// 确保个人微信主窗口处于桌面可见状态（用于批量导入、窗口 OCR 诊断、自动回复等场景）：
        /// 1. 若微信已在运行（含小窗、最小化、贴边折叠或隐藏至系统托盘），严格原地通过 Win32 恢复并置顶，绝不重复拉起新微信进程；
        /// 2. 仅当系统中完全没有运行中的个人微信进程且允许自动启动时，才启动微信程序。
        /// </summary>
        public async Task<WeChatEnsureWindowResult> EnsurePersonalWeChatWindowReadyAsync(
            bool autoLaunchIfClosed = true,
            bool allowLoginPageSuccess = false,
            CancellationToken ct = default)
        {
            var windows = EnumerateWindows(includeAllVisibleWindows: false)
                .Where(w => w.AccountType == WeChatAccountType.Personal)
                .ToList();

            var mainWin = PickBestMainWindow(windows);
            if (mainWin is not null)
            {
                bool collapsedOrOffScreen = Win32WindowHelper.IsWindowCollapsedOrOffScreen(mainWin.Hwnd);
                bool neededRestore = !mainWin.IsVisible || mainWin.IsMinimized || !mainWin.IsForeground || collapsedOrOffScreen;
                if (neededRestore)
                {
                    // Strictly wake IN-PLACE natively via system tray icon (for tray-hidden Qt6 WeChat 4.x) or SW_RESTORE
                    // — NEVER raw ShowWindow(SW_SHOW) on hidden Qt6 (causes frozen red-X UI) and NEVER spawn a second Weixin.exe!
                    bool wokeOk = await Task.Run(() => Win32WindowHelper.WakeExistingWindow(
                        mainWin.Hwnd,
                        Win32WindowHelper.StandardOcrWeChatLogicalWidth,
                        Win32WindowHelper.StandardOcrWeChatLogicalHeight,
                        isEnterprise: false), ct);
                    if (!wokeOk && !Win32WindowHelper.IsWindowVisible(mainWin.Hwnd))
                    {
                        return new WeChatEnsureWindowResult
                        {
                            Success = false,
                            Window = mainWin,
                            Message = "检测到微信当前最小化至系统托盘，自动点击托盘图标及 Ctrl+Alt+W 唤醒均未命中（为避免触发微信 4.x 卡死已禁止强行 ShowWindow），请先点一下右下角微信托盘图标后再试。"
                        };
                    }
                    await Task.Delay(260, ct);
                }

                // Re-read fresh window state after restore
                var refreshed = EnumerateWindows(includeAllVisibleWindows: false)
                    .FirstOrDefault(w => w.Hwnd == mainWin.Hwnd) ?? mainWin;
                if (refreshed.DetectedState == WeChatLoginState.LoginPage)
                {
                    return new WeChatEnsureWindowResult
                    {
                        Success = allowLoginPageSuccess,
                        Window = refreshed,
                        WasAutoRestored = neededRestore,
                        IsLoginPage = true,
                        Message = "已原地恢复微信窗口，当前处于待扫码登录界面，请先扫码登录后重试。"
                    };
                }

                AppServices.Logs.Info("WIN", neededRestore
                    ? $"已原地唤起微信窗口：{refreshed.DisplayTitle} (PID {refreshed.ProcessId})"
                    : $"已定位微信主窗口：{refreshed.DisplayTitle} (PID {refreshed.ProcessId})");

                return new WeChatEnsureWindowResult
                {
                    Success = true,
                    Window = refreshed,
                    WasAutoRestored = neededRestore,
                    Message = neededRestore ? "已自动从后台/小窗/托盘原地恢复微信主窗口。" : "微信主窗口已就绪。"
                };
            }

            // Check if only login window is open
            var loginWin = windows.FirstOrDefault(w => w.DetectedState == WeChatLoginState.LoginPage);
            if (loginWin is not null)
            {
                _ = await Task.Run(() => Win32WindowHelper.WakeExistingWindow(
                    loginWin.Hwnd,
                    Win32WindowHelper.StandardOcrWeChatLogicalWidth,
                    Win32WindowHelper.StandardOcrWeChatLogicalHeight,
                    isEnterprise: false), ct);
                return new WeChatEnsureWindowResult
                {
                    Success = allowLoginPageSuccess,
                    Window = loginWin,
                    WasAutoRestored = true,
                    IsLoginPage = true,
                    Message = "已原地弹出微信登录窗口，请先扫码登录后重试。"
                };
            }

            // HARD GUARD: If a personal WeChat process is ALREADY running (e.g. minimized to system tray or UAC-elevated),
            // NEVER call Process.Start(Weixin.exe / WeChat.exe), which would launch a duplicate second WeChat instance!
            bool wasRunning = HasRunningPersonalWeChat();
            if (wasRunning)
            {
                AppServices.Logs.Warn("WIN", "检测到个人微信进程已在后台运行，但未匹配到可原地恢复的主窗口句柄（可能藏于托盘或以管理员权限运行），已禁止重复拉起新进程。");
                return new WeChatEnsureWindowResult
                {
                    Success = false,
                    Message = "检测到个人微信已在后台运行（可能最小化至系统托盘或存在权限隔离），为防止重复拉起新微信进程未执行重启，请先点击右下角托盘图标打开微信主窗口。"
                };
            }

            if (!autoLaunchIfClosed)
            {
                return new WeChatEnsureWindowResult
                {
                    Success = false,
                    Message = "未检测到运行中的个人微信。"
                };
            }

            string exePath = ResolveWeChatExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return new WeChatEnsureWindowResult
                {
                    Success = false,
                    Message = "未检测到微信窗口，且未自动找到微信安装路径；请先在「微信监控」页面配置微信程序路径。"
                };
            }

            AppServices.Logs.Info("WIN", $"微信未运行，正在启动：{exePath}");
            if (!TryStartExecutable(exePath))
            {
                return new WeChatEnsureWindowResult
                {
                    Success = false,
                    Message = $"自动启动微信失败（路径：{exePath}）。"
                };
            }

            var popped = await WaitForPersonalWindowAsync(timeoutMs: 9000, ct);
            if (popped is null)
            {
                return new WeChatEnsureWindowResult
                {
                    Success = false,
                    WasAutoLaunched = true,
                    Message = "已启动微信程序，但等待窗口弹出超时，请稍候再试。"
                };
            }

            _ = Win32WindowHelper.ForceBringToForeground(popped.Hwnd);
            await Task.Delay(250, ct);

            // Refresh once more so dimensions & state are accurate
            popped = EnumerateWindows(includeAllVisibleWindows: false)
                .FirstOrDefault(w => w.Hwnd == popped.Hwnd) ?? popped;

            if (popped.DetectedState == WeChatLoginState.LoginPage)
            {
                return new WeChatEnsureWindowResult
                {
                    Success = allowLoginPageSuccess,
                    Window = popped,
                    WasAutoLaunched = true,
                    IsLoginPage = true,
                    Message = "已自动启动并弹出微信窗口，请先完成扫码登录后重试。"
                };
            }

            return new WeChatEnsureWindowResult
            {
                Success = true,
                Window = popped,
                WasAutoLaunched = true,
                Message = "已自动启动并弹出微信主窗口。"
            };
        }

        public List<WeChatWindowInfo> EnumerateWindows(bool includeAllVisibleWindows = false)
        {
            var results = new List<WeChatWindowInfo>();
            var processCache = new Dictionary<int, string>();
            var wxWorkChildPids = Win32WindowHelper.GetChildSubprocessPidsByExeName("WXWork.exe");
            var weixinChildPids = Win32WindowHelper.GetChildSubprocessPidsByExeName("Weixin.exe");
            int currentPid = Environment.ProcessId;
            nint foregroundHwnd = Win32WindowHelper.GetForegroundWindow();

            Win32WindowHelper.EnumWindows((hWnd, lParam) =>
            {
                _ = Win32WindowHelper.GetWindowThreadProcessId(hWnd, out uint rawPid);
                int pid = unchecked((int)rawPid);
                if (pid <= 0 || pid == currentPid)
                {
                    return true;
                }

                if (!processCache.TryGetValue(pid, out string? processName))
                {
                    processName = TryGetProcessName(pid);
                    processCache[pid] = processName;
                }

                if (string.IsNullOrEmpty(processName))
                {
                    return true;
                }

                var accountType = ClassifyProcess(processName);
                bool isTargetWeChat = accountType is WeChatAccountType.Personal or WeChatAccountType.Enterprise;

                if (!isTargetWeChat && !includeAllVisibleWindows)
                {
                    return true;
                }

                bool isVisible = Win32WindowHelper.IsWindowVisible(hWnd);
                bool isMinimized = Win32WindowHelper.IsIconic(hWnd);
                string title = Win32WindowHelper.GetWindowTitleText(hWnd);
                string className = Win32WindowHelper.GetWindowClassName(hWnd);

                if (!Win32WindowHelper.GetWindowRect(hWnd, out var rect))
                {
                    return true;
                }

                if (!isTargetWeChat)
                {
                    if (!isVisible || string.IsNullOrWhiteSpace(title) || rect.Width < 200 || rect.Height < 150)
                    {
                        return true;
                    }
                }
                else
                {
                    // Skip hidden helper windows owned by child subprocesses (WXWork --broker/--switch-account, Weixin WebEngine)
                    if (!isVisible &&
                        ((accountType == WeChatAccountType.Enterprise && wxWorkChildPids.Contains(pid)) ||
                         (accountType == WeChatAccountType.Personal && weixinChildPids.Contains(pid))))
                    {
                        return true;
                    }

                    string cleanTitle = title.Trim();
                    bool isKnownMainTitle =
                        cleanTitle.Equals("微信", StringComparison.Ordinal) ||
                        cleanTitle.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                        cleanTitle.Equals("Weixin", StringComparison.OrdinalIgnoreCase) ||
                        cleanTitle.Equals("企业微信", StringComparison.Ordinal);
                    bool isKnownClass = KnownLoginClasses.Contains(className) ||
                                        KnownMainClasses.Contains(className) ||
                                        (isKnownMainTitle && className.Contains("QWindow", StringComparison.OrdinalIgnoreCase));
                    bool isContactMgr = cleanTitle.Contains("通讯录管理", StringComparison.Ordinal) ||
                                        className.Contains("ContactManage", StringComparison.OrdinalIgnoreCase);
                    bool looksLikeMainWindow = !string.IsNullOrWhiteSpace(cleanTitle) || isKnownClass || isContactMgr;
                    bool hasReasonableSize = isMinimized || isKnownClass || isKnownMainTitle || isContactMgr || (rect.Width >= 240 && rect.Height >= 200);
                    if (!looksLikeMainWindow || (!isVisible && !isKnownClass && !isKnownMainTitle && !isContactMgr) || !hasReasonableSize)
                    {
                        return true;
                    }
                }

                int safeW = Math.Max(0, rect.Width);
                int safeH = Math.Max(0, rect.Height);
                bool isToolWindow = Win32WindowHelper.IsWindowToolWindow(hWnd);
                bool isResizableOrMaximizable = Win32WindowHelper.IsWindowResizableOrMaximizable(hWnd);
                string role = InferWindowRole(className, title, safeW, safeH, isVisible, isMinimized, isToolWindow, isResizableOrMaximizable);
                var initialState = InferInitialState(className, title, role, isVisible, isMinimized);

                results.Add(new WeChatWindowInfo
                {
                    Hwnd = hWnd,
                    ProcessId = pid,
                    ProcessName = processName,
                    ClassName = className,
                    Title = title,
                    WindowRole = role,
                    AccountType = accountType,
                    IsVisible = isVisible,
                    IsMinimized = isMinimized,
                    IsForeground = hWnd == foregroundHwnd,
                    Width = safeW,
                    Height = safeH,
                    DetectedState = initialState
                });

                return true;
            }, nint.Zero);

            return results
                .OrderBy(w => w.AccountType == WeChatAccountType.OtherWindow ? 2 : w.AccountType == WeChatAccountType.Personal ? 0 : 1)
                .ThenBy(w => w.WindowRole == "主窗口" ? 0 : w.WindowRole == "登录窗口" ? 1 : w.WindowRole == "通讯录管理" ? 2 : 3)
                .ThenByDescending(w => w.Width * w.Height)
                .ToList();
        }

        private async Task<WeChatWindowInfo?> WaitForPersonalWindowAsync(int timeoutMs, CancellationToken ct)
        {
            int elapsed = 0;
            const int step = 300;
            while (elapsed < timeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                var list = EnumerateWindows(includeAllVisibleWindows: false)
                    .Where(w => w.AccountType == WeChatAccountType.Personal)
                    .ToList();
                var best = PickBestMainWindow(list) ?? list.FirstOrDefault(w => w.DetectedState == WeChatLoginState.LoginPage);
                if (best is not null && (best.IsVisible || best.Width >= 220))
                {
                    return best;
                }
                await Task.Delay(step, ct);
                elapsed += step;
            }
            return null;
        }

        private static WeChatWindowInfo? PickBestMainWindow(List<WeChatWindowInfo> candidateWindows)
        {
            static int TitleRank(WeChatWindowInfo w)
            {
                string t = (w.Title ?? string.Empty).Trim();
                if (t.Equals("微信", StringComparison.Ordinal) ||
                    t.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("Weixin", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("企业微信", StringComparison.Ordinal))
                {
                    return 0;
                }
                return KnownMainClasses.Contains(w.ClassName) ? 1 : 2;
            }

            return candidateWindows
                .Where(w => w.WindowRole == "主窗口")
                .OrderBy(TitleRank)
                .ThenByDescending(w => w.IsVisible && !w.IsMinimized)
                .ThenByDescending(w => w.Width * w.Height)
                .FirstOrDefault()
                ?? candidateWindows
                    .Where(w => w.WindowRole != "通讯录管理" && w.WindowRole != "登录窗口" && w.WindowRole != "悬浮窗" && w.Width >= 420)
                    .OrderByDescending(w => w.Width * w.Height)
                    .FirstOrDefault();
        }

        private static bool HasRunningPersonalWeChat()
        {
            foreach (string name in PersonalWeChatProcesses)
            {
                try
                {
                    var procs = Process.GetProcessesByName(name);
                    bool any = procs.Length > 0;
                    foreach (var p in procs) p.Dispose();
                    if (any) return true;
                }
                catch { }
            }
            return false;
        }

        private static bool HasRunningEnterpriseWeChat()
        {
            foreach (string name in EnterpriseWeChatProcesses)
            {
                try
                {
                    var procs = Process.GetProcessesByName(name);
                    bool any = procs.Length > 0;
                    foreach (var p in procs) p.Dispose();
                    if (any) return true;
                }
                catch { }
            }
            return false;
        }

        private static bool TryStartExecutable(string exePath)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                AppServices.Logs.Error("WIN", $"启动程序失败 ({exePath})：{ex.Message}");
                return false;
            }
        }

        private static string? TryFindFromRegistry()
        {
            string?[] regChecks =
            [
                ReadRegInstallExe(Registry.CurrentUser, @"Software\Tencent\Weixin", "InstallPath", "Weixin.exe"),
                ReadRegInstallExe(Registry.CurrentUser, @"Software\Tencent\WeChat", "InstallPath", "WeChat.exe"),
                ReadRegUninstallExe(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Weixin", "Weixin.exe"),
                ReadRegUninstallExe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Weixin", "Weixin.exe"),
                ReadRegUninstallExe(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\WeChat", "WeChat.exe"),
                ReadRegUninstallExe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WeChat", "WeChat.exe")
            ];

            return regChecks.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        }

        private static string? TryFindWeComFromRegistry()
        {
            string?[] regChecks =
            [
                ReadRegInstallExe(Registry.CurrentUser, @"Software\Tencent\WXWork", "Executable", "WXWork.exe"),
                ReadRegInstallExe(Registry.CurrentUser, @"Software\Tencent\WXWork", "InstallPath", "WXWork.exe"),
                ReadRegUninstallExe(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\企业微信", "WXWork.exe"),
                ReadRegUninstallExe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\企业微信", "WXWork.exe"),
                ReadRegUninstallExe(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\WXWork", "WXWork.exe"),
                ReadRegUninstallExe(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WXWork", "WXWork.exe")
            ];

            return regChecks.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        }

        private static string? ReadRegInstallExe(RegistryKey root, string subKey, string valueName, string exeName)
        {
            try
            {
                using var key = root.OpenSubKey(subKey);
                string? dir = key?.GetValue(valueName) as string;
                if (string.IsNullOrWhiteSpace(dir)) return null;
                dir = dir.Trim().Trim('"');
                if (dir.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return dir;
                return Path.Combine(dir, exeName);
            }
            catch
            {
                return null;
            }
        }

        private static string? ReadRegUninstallExe(RegistryKey root, string subKey, string exeName)
        {
            try
            {
                using var key = root.OpenSubKey(subKey);
                if (key is null) return null;

                if (key.GetValue("DisplayIcon") is string icon && !string.IsNullOrWhiteSpace(icon))
                {
                    string clean = icon.Split(',')[0].Trim().Trim('"');
                    if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(clean))
                        return clean;
                }

                if (key.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                {
                    string candidate = Path.Combine(loc.Trim().Trim('"'), exeName);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }
            return null;
        }

        private static string InferWindowRole(
            string className,
            string title,
            int width,
            int height,
            bool isVisible,
            bool isMinimized,
            bool isToolWindow,
            bool isResizableOrMaximizable)
        {
            if (KnownLoginClasses.Contains(className) ||
                title.Contains("登录", StringComparison.Ordinal) ||
                title.Contains("安全验证", StringComparison.Ordinal))
            {
                return "登录窗口";
            }

            if (title.Contains("通讯录管理", StringComparison.Ordinal) ||
                className.Contains("ContactManage", StringComparison.OrdinalIgnoreCase))
            {
                return "通讯录管理";
            }

            // Floating mini-widgets / notification popups / tool windows must not masquerade as the main window
            if (isToolWindow && !KnownMainClasses.Contains(className))
            {
                return "悬浮窗";
            }

            // WeChat 4.x QR / confirm-login card uses a compact portrait mmui::MainWindow (~280x400 / 368x484 @125% DPI;
            // Qt still attaches WS_THICKFRAME, whereas a logged-in main window is ALWAYS landscape & wider than 440px).
            if (className.Equals("mmui::MainWindow", StringComparison.OrdinalIgnoreCase) &&
                isVisible && !isMinimized &&
                width >= 200 && width <= 430 && height >= 300 && height <= 580 && height > width)
            {
                return "登录窗口";
            }

            if (KnownMainClasses.Contains(className) ||
                title.Equals("微信", StringComparison.Ordinal) ||
                title.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("Weixin", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("企业微信", StringComparison.Ordinal))
            {
                return "主窗口";
            }

            return "子窗口";
        }

        private static WeChatLoginState InferInitialState(string className, string title, string role, bool isVisible, bool isMinimized)
        {
            if (role == "登录窗口")
            {
                return WeChatLoginState.LoginPage;
            }

            if (!isVisible || isMinimized)
            {
                return WeChatLoginState.HiddenOrMinimized;
            }

            if (role is "主窗口" or "通讯录管理" || KnownMainClasses.Contains(className))
            {
                return WeChatLoginState.LoggedIn;
            }

            return WeChatLoginState.Unknown;
        }

        private static WeChatAccountType ClassifyProcess(string processName)
        {
            if (PersonalWeChatProcesses.Contains(processName)) return WeChatAccountType.Personal;
            if (EnterpriseWeChatProcesses.Contains(processName)) return WeChatAccountType.Enterprise;
            return WeChatAccountType.OtherWindow;
        }

        private static string TryGetProcessName(int pid)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                return proc.ProcessName;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string TryGetProcessPath(Process proc)
        {
            try { return proc.MainModule?.FileName ?? string.Empty; }
            catch { return string.Empty; }
        }
    }
}
