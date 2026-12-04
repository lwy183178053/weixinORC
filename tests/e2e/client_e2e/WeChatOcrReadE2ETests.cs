using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Client.Models;
using Client.Services;
using Client.Services.WeChat4Db;
using ClientE2E.Tests.Helpers;
using NUnit.Framework;
using Windows.Graphics.Imaging;

namespace ClientE2E.Tests;

[TestFixture]
[Category("R2")]
public sealed class WeChatOcrReadE2ETests
{
    private string _scratchDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _scratchDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "r2_scratch", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_scratchDir))
            {
                Directory.Delete(_scratchDir, recursive: true);
            }
        }
        catch
        {
            // ignore cleanup errors
        }
    }

    [Test]
    [Category("Tier1")]
    public void T1_R2_01_AppSettings_RpaAutoOcrReadDefaultsTrueAndRoundTrips()
    {
        var prop = typeof(AppSettingsData).GetProperty("RpaAutoOcrRead", BindingFlags.Public | BindingFlags.Instance);
        Assert.That(prop, Is.Not.Null, "AppSettingsData must define public bool property RpaAutoOcrRead.");
        Assert.That(prop!.PropertyType, Is.EqualTo(typeof(bool)), "RpaAutoOcrRead must be a boolean property.");

        var defaults = new AppSettingsData();
        bool defaultVal = (bool)prop.GetValue(defaults)!;
        Assert.That(defaultVal, Is.True, "RpaAutoOcrRead must default to true per R2.");

        prop.SetValue(defaults, false);
        string json = JsonSerializer.Serialize(defaults);
        var roundTripped = JsonSerializer.Deserialize<AppSettingsData>(json);
        Assert.That(roundTripped, Is.Not.Null);
        Assert.That((bool)prop.GetValue(roundTripped!)!, Is.False, "RpaAutoOcrRead=false must persist through JSON round-trip.");

        prop.SetValue(roundTripped, true);
        string json2 = JsonSerializer.Serialize(roundTripped);
        var roundTripped2 = JsonSerializer.Deserialize<AppSettingsData>(json2);
        Assert.That((bool)prop.GetValue(roundTripped2!)!, Is.True, "RpaAutoOcrRead=true must persist through JSON round-trip.");
    }

    [Test]
    [Category("Tier1")]
    public void T1_R2_02_Win32LeftDragAtAndOcrReadServiceContractsPresent()
    {
        var winHelper = Win32OverlayProbe.ResolveRequiredClientType("Client.Services.Win32WindowHelper");
        var leftDragAt = Win32OverlayProbe.ResolveRequiredMethod(winHelper, "LeftDragAt");
        Assert.That(leftDragAt.GetParameters().Length, Is.GreaterThanOrEqualTo(4),
            "Win32WindowHelper.LeftDragAt must accept start/end coordinates.");

        var readServiceType = ResolveOcrReadServiceType();
        Assert.That(readServiceType, Is.Not.Null, "Client.Services.WeChatOcrReadService must exist.");
        Win32OverlayProbe.ResolveRequiredMethod(readServiceType!, "EnqueueAutoRead");
        Win32OverlayProbe.ResolveRequiredMethod(readServiceType!, "RunReadAsync");
        Win32OverlayProbe.ResolveRequiredMethod(readServiceType!, "WaitForIdleAsync");

        var triggerType = typeof(AppServices).Assembly.GetType("Client.Services.WeChatOcrReadTrigger", throwOnError: false);
        Assert.That(triggerType, Is.Not.Null, "Client.Services.WeChatOcrReadTrigger must exist.");

        bool hasTargetHwnd = HasContractFieldOrParam(triggerType!, "TargetHwnd");
        bool hasScenarioMask = HasContractFieldOrParam(triggerType!, "ScenarioMask");
        Assert.That(hasTargetHwnd, Is.True, "WeChatOcrReadTrigger must support TargetHwnd per PROJECT.md.");
        Assert.That(hasScenarioMask, Is.True, "WeChatOcrReadTrigger must support ScenarioMask per PROJECT.md.");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R2_03_Scenario1_LeftRailUnreadDoubleClickAndTopSessionOcr()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();

        using var mock = new MockWeChatWindowHarness(isGroup: false, hasUnreadBadge: true, title: "客户张三");
        mock.BringToFront();
        await Task.Delay(120);

        object trigger = BuildOcrReadTrigger(
            targetId: "wxid_zhangsan",
            displayName: "客户张三",
            isGroup: false,
            targetHwnd: mock.MainHwnd,
            scenarioMask: 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool readOk = await InvokeRunReadAsync(readServiceType, readServiceInstance, trigger, cts.Token);
        Assert.That(readOk, Is.True, "RunReadAsync must return true for Scenario 1 on valid mock window.");

        Assert.That(mock.Run1DoubleClickCount, Is.GreaterThanOrEqualTo(1),
            "Scenario 1 must double-click Run-1 unread Messages icon on left rail.");
        Assert.That(mock.TopSessionClickCount, Is.GreaterThanOrEqualTo(1),
            "Scenario 1 must click top unread session row.");

        // Independently verify OCR engine can read the mock chat surface cleanly
        var chatRect = mock.GetChatMessagePaneScreenRect();
        byte[]? bgra = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(chatRect.Left, chatRect.Top, chatRect.Width, chatRect.Height);
        Assert.That(bgra, Is.Not.Null);
        using var ocrEngine = new RapidOcrEngine();
        Assert.That(ocrEngine.IsAvailable, Is.True, ocrEngine.AvailabilityNote);
        var ocrRes = await Win32OverlayProbe.RecognizeBgraAsync(ocrEngine, bgra!, chatRect.Width, chatRect.Height);
        Assert.That(ocrRes.FullText, Does.Contain("清单").Or.Contain("测试").Or.Contain("核对"),
            $"Expected Scenario 1 OCR to recognize mock chat text, got: {ocrRes.FullText}");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R2_08_Scenario1_MultiDoubleClickSkipsOfficialAccountsUntilTargetSessionMatched()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();

        string[] cycle = ["订阅号消息", "微信支付", "招商银行公众号", "客户张三"];
        using var mock = new MockWeChatWindowHarness(
            isGroup: false,
            hasUnreadBadge: true,
            title: "客户张三",
            unreadCycleTitles: cycle);
        mock.BringToFront();
        await Task.Delay(120);

        object trigger = BuildOcrReadTrigger(
            targetId: "wxid_zhangsan_cycle",
            displayName: "客户张三",
            isGroup: false,
            targetHwnd: mock.MainHwnd,
            scenarioMask: 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        bool readOk = await InvokeRunReadAsync(readServiceType, readServiceInstance, trigger, cts.Token);
        Assert.That(readOk, Is.True, "RunReadAsync must succeed after cycling past official accounts to target chat.");

        Assert.That(mock.Run1DoubleClickCount, Is.EqualTo(4),
            $"Expected 4 double-clicks to skip 订阅号消息/微信支付/招商银行公众号 and land on 客户张三, got {mock.Run1DoubleClickCount}.");
        Assert.That(mock.TopSessionClickCount, Is.EqualTo(1),
            "Top session row must only be clicked once after matching the target session.");
        Assert.That(mock.ClickedTopSessionTitles, Is.EqualTo(new[] { "客户张三" }),
            "Must never click official-account rows before landing on the target session.");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R2_09_Scenario1_OnlyOfficialAccountsUnread_WrapAroundPreventsMisclick()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();

        string[] cycle = ["订阅号消息", "微信支付"];
        using var mock = new MockWeChatWindowHarness(
            isGroup: false,
            hasUnreadBadge: true,
            title: "无关好友",
            unreadCycleTitles: cycle);
        mock.BringToFront();
        await Task.Delay(120);

        object trigger = BuildOcrReadTrigger(
            targetId: "wxid_missing_target",
            displayName: "客户张三",
            isGroup: false,
            targetHwnd: mock.MainHwnd,
            scenarioMask: 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool readOk = await InvokeRunReadAsync(readServiceType, readServiceInstance, trigger, cts.Token);
        Assert.That(readOk, Is.False,
            "RunReadAsync must abort cleanly when unread double-clicks only encounter official accounts / non-target sessions.");

        Assert.That(mock.Run1DoubleClickCount, Is.InRange(2, 3),
            $"Expected loop to detect wrap-around in 2..3 double-clicks, got {mock.Run1DoubleClickCount}.");
        Assert.That(mock.TopSessionClickCount, Is.EqualTo(0),
            "Must NOT click top row when none of the unread rows match the target session.");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R2_04_Scenario2_ChatHistoryPopupDownwardDragAndCopyButton()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();

        const string originalClipboard = "USER_ORIGINAL_CLIPBOARD_R2_04";
        SetClipboardUnicode(originalClipboard);

        using var mock = new MockWeChatWindowHarness(isGroup: false, hasUnreadBadge: true, title: "客户张三");
        mock.BringToFront();
        await Task.Delay(120);

        object trigger = BuildOcrReadTrigger(
            targetId: "wxid_zhangsan",
            displayName: "客户张三",
            isGroup: false,
            targetHwnd: mock.MainHwnd,
            scenarioMask: 2);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        bool readOk = await InvokeRunReadAsync(readServiceType, readServiceInstance, trigger, cts.Token);
        Assert.That(readOk, Is.True, "RunReadAsync must return true for Scenario 2 on valid mock window.");

        Assert.That(mock.ChatHistoryClickCount, Is.GreaterThanOrEqualTo(1),
            "Scenario 2 must click header 聊天记录 button to open history popup.");
        Assert.That(mock.PopupDragCount, Is.GreaterThanOrEqualTo(1),
            "Scenario 2 must perform downward mouse drag inside '的聊天记录' popup.");
        Assert.That(mock.PopupCopyClickCount, Is.GreaterThanOrEqualTo(1),
            "Scenario 2 must locate and click bottom '复制' toolbar button.");
        Assert.That(GetClipboardUnicode(), Is.EqualTo(originalClipboard),
            "ClipboardBackupScope must restore user's original clipboard text after Scenario 2 copy.");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R2_05_Scenario3_GroupChatMoreButtonExpandsRightSidebarAndOcrs()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();

        using var mock = new MockWeChatWindowHarness(isGroup: true, hasUnreadBadge: true, title: "VIP项目沟通群 (6)");
        mock.BringToFront();
        await Task.Delay(120);

        var capturedLogs = new List<AppLogEntry>();
        void OnLog(object? _, AppLogEntry entry)
        {
            lock (capturedLogs) capturedLogs.Add(entry);
        }
        AppServices.Logs.LogAdded += OnLog;
        try
        {
            object trigger = BuildOcrReadTrigger(
                targetId: "123456@chatroom",
                displayName: "VIP项目沟通群",
                isGroup: true,
                targetHwnd: mock.MainHwnd,
                scenarioMask: 4);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            bool readOk = await InvokeRunReadAsync(readServiceType, readServiceInstance, trigger, cts.Token);
            Assert.That(readOk, Is.True, "RunReadAsync must return true for Scenario 3 on valid mock group window.");

            Assert.That(mock.SidebarToggleClickCount, Is.GreaterThanOrEqualTo(1),
                "Scenario 3 must click top-right '...' button in group chat.");
            Assert.That(mock.SidebarExpandedCount, Is.GreaterThanOrEqualTo(1),
                "Scenario 3 must expand the group chat right sidebar via '...' click (no manual fallback).");

            if (mock.SidebarExpanded)
            {
                var sbRect = mock.GetRightSidebarScreenRect();
                byte[]? bgra = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(sbRect.Left, sbRect.Top, sbRect.Width, sbRect.Height);
                Assert.That(bgra, Is.Not.Null);
                using var ocrEngine = new RapidOcrEngine();
                var ocrRes = await Win32OverlayProbe.RecognizeBgraAsync(ocrEngine, bgra!, sbRect.Width, sbRect.Height);
                Assert.That(ocrRes.FullText, Does.Contain("群聊").Or.Contain("公告").Or.Contain("昵称"),
                    $"Expected Scenario 3 OCR to recognize group sidebar fields, got: {ocrRes.FullText}");
            }
            else
            {
                // Service expanded sidebar, OCR'd it, and restored it
                Assert.That(mock.SidebarToggleClickCount, Is.GreaterThanOrEqualTo(2),
                    "If sidebar is collapsed after Scenario 3, service must have clicked '...' to expand and again to restore.");
                List<AppLogEntry> logsSnapshot;
                lock (capturedLogs) logsSnapshot = [.. capturedLogs];
                bool hasOcrReadLog = logsSnapshot.Any(e =>
                    e.Category == AppLogCategory.Automation ||
                    e.Message.Contains("OCR", StringComparison.OrdinalIgnoreCase) ||
                    e.Message.Contains("侧栏", StringComparison.Ordinal) ||
                    e.Message.Contains("群", StringComparison.Ordinal));
                Assert.That(hasOcrReadLog, Is.True,
                    "Expected WeChatOcrReadService to emit automation/OCR log output during Scenario 3 execution.");
            }
        }
        finally
        {
            AppServices.Logs.LogAdded -= OnLog;
        }
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R2_07_Scenario3_PrivateChatProfileCardFlowAndRestore()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();

        using var mock = new MockWeChatWindowHarness(isGroup: false, hasUnreadBadge: true, title: "客户张三");
        mock.BringToFront();
        await Task.Delay(120);

        var capturedLogs = new List<AppLogEntry>();
        void OnLog(object? _, AppLogEntry entry)
        {
            lock (capturedLogs) capturedLogs.Add(entry);
        }
        AppServices.Logs.LogAdded += OnLog;
        try
        {
            object trigger = BuildOcrReadTrigger(
                targetId: "wxid_priv_card_t1",
                displayName: "客户张三",
                isGroup: false,
                targetHwnd: mock.MainHwnd,
                scenarioMask: 4);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            bool readOk = await InvokeRunReadAsync(readServiceType, readServiceInstance, trigger, cts.Token);
            Assert.That(readOk, Is.True, "RunReadAsync must return true for private Scenario 3.");

            List<AppLogEntry> logsSnapshot;
            lock (capturedLogs) logsSnapshot = [.. capturedLogs];
            Assert.That(mock.MoreClickCount, Is.GreaterThanOrEqualTo(2),
                "Private Scenario 3 must click '...' to expand sidebar and again to restore.");
            Assert.That(mock.SidebarExpandedCount, Is.GreaterThanOrEqualTo(1),
                "Private Scenario 3 must expand right sidebar before clicking avatar.");
            Assert.That(mock.PrivateAvatarClickCount, Is.GreaterThanOrEqualTo(1),
                "Private Scenario 3 must click top-left sidebar avatar to open profile card.");
            Assert.That(mock.ProfileCardOpenedCount, Is.GreaterThanOrEqualTo(1),
                "Clicking private sidebar avatar must open floating profile card.");
            Assert.That(mock.ProfileCardDismissedCount, Is.GreaterThanOrEqualTo(1),
                "Private Scenario 3 must dismiss floating profile card after OCR.");
            Assert.That(mock.ProfileCardVisible, Is.False,
                "Floating profile card must be closed before completion.");
            Assert.That(mock.SidebarExpanded, Is.False,
                "Right sidebar must be restored/collapsed after private Scenario 3.");

            bool hasCardOcrLog = logsSnapshot.Any(e =>
                e.Message.Contains("名片", StringComparison.Ordinal) ||
                e.Message.Contains("OCR", StringComparison.OrdinalIgnoreCase));
            Assert.That(hasCardOcrLog, Is.True,
                "Expected automation log recording private profile card OCR.");

            // Independently verify RapidOcrEngine can recognize the floating profile card fields
            mock.ShowProfileCardWindow();
            await Task.Delay(120);
            try
            {
                var cardRect = mock.GetProfileCardScreenRect();
                Assert.That(cardRect.Right, Is.GreaterThan(mock.Left + mock.Width),
                    "Mock profile card intentionally overhangs past main window right edge to test unclipped overlay bounds.");
                byte[]? cardBgra = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(
                    cardRect.Left, cardRect.Top, cardRect.Width, cardRect.Height);
                Assert.That(cardBgra, Is.Not.Null);
                using var ocrEngine = new RapidOcrEngine();
                Assert.That(ocrEngine.IsAvailable, Is.True, ocrEngine.AvailabilityNote);
                var ocrRes = await Win32OverlayProbe.RecognizeBgraAsync(ocrEngine, cardBgra!, cardRect.Width, cardRect.Height);
                Assert.That(ocrRes.FullText, Does.Contain("昵称").Or.Contain("微信号").Or.Contain("地区").Or.Contain("发消息"),
                    $"Expected profile card OCR to recognize profile fields, got: {ocrRes.FullText}");
            }
            finally
            {
                mock.HideProfileCardWindow();
            }
        }
        finally
        {
            AppServices.Logs.LogAdded -= OnLog;
        }
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R2_06_DefaultAutoTrigger_SyncIncomingEventEnqueuesOcrReadOnLowGate()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();
        var enqueue = Win32OverlayProbe.ResolveRequiredMethod(readServiceType, "EnqueueAutoRead");

        // Verify AppSettingsData.RpaAutoOcrRead defaults to true and WeChat4SyncService exposes incoming sync events
        var settingsProp = typeof(AppSettingsData).GetProperty("RpaAutoOcrRead");
        Assert.That(settingsProp, Is.Not.Null);
        Assert.That((bool)settingsProp!.GetValue(AppServices.Settings.Current)!, Is.True,
            "RpaAutoOcrRead must default to true for default auto-triggering.");
        Assert.That(typeof(WeChat4SyncService).GetEvent("GroupNewMessagesSynced"), Is.Not.Null);
        Assert.That(typeof(WeChat4SyncService).GetEvent("SyncCompleted"), Is.Not.Null);

        using var mock = new MockWeChatWindowHarness(isGroup: false, hasUnreadBadge: true, title: "自动触发客户");
        mock.BringToFront();
        await Task.Delay(120);

        long epochBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
        object trigger = BuildOcrReadTrigger("wxid_auto_t1", "自动触发客户", isGroup: false, targetHwnd: mock.MainHwnd, scenarioMask: 1);
        object? ret = enqueue.Invoke(readServiceInstance, [trigger]);
        if (ret is Task t)
        {
            await t;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await InvokeWaitForIdleAsync(readServiceType, readServiceInstance, cts.Token);

        Assert.That(mock.Run1DoubleClickCount, Is.GreaterThan(0),
            "EnqueueAutoRead must actually execute Scenario 1 against target window (no-op stub must fail).");
        Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.GreaterThan(epochBefore),
            "EnqueueAutoRead execution must strictly increment CurrentWeChatUiEpoch.");
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R2_01_BurstCoalescing_TenRapidTriggersDeduplicated()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();
        var enqueue = Win32OverlayProbe.ResolveRequiredMethod(readServiceType, "EnqueueAutoRead");

        using var mockA = new MockWeChatWindowHarness(left: 40, top: 60, width: 560, height: 460, isGroup: false, hasUnreadBadge: true, title: "突发客户A");
        using var mockB = new MockWeChatWindowHarness(left: 620, top: 60, width: 560, height: 460, isGroup: false, hasUnreadBadge: true, title: "突发客户B");
        mockA.BringToFront();
        mockB.BringToFront();
        await Task.Delay(120);

        using var gateEntered = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);

        var holdTask = AppServices.ImOutbound.TryRunExclusiveDesktopRpaAsync(false, async ct =>
        {
            gateEntered.Set();
            while (!releaseGate.IsSet && !ct.IsCancellationRequested)
            {
                await Task.Delay(20, ct);
            }
            return true;
        });

        Assert.That(gateEntered.Wait(TimeSpan.FromSeconds(3)), Is.True, "Expected exclusive RPA gate acquisition.");

        long epochBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
        for (int i = 0; i < 10; i++)
        {
            bool isA = i % 2 == 0;
            string target = isA ? "wxid_burst_a" : "wxid_burst_b";
            nint hwnd = isA ? mockA.MainHwnd : mockB.MainHwnd;
            object trigger = BuildOcrReadTrigger(target, target, isGroup: false, targetHwnd: hwnd, scenarioMask: 1);
            enqueue.Invoke(readServiceInstance, [trigger]);
        }

        releaseGate.Set();
        var holdRes = await holdTask;
        Assert.That(holdRes.Acquired, Is.True);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await InvokeWaitForIdleAsync(readServiceType, readServiceInstance, cts.Token);

        int totalRuns = mockA.Run1DoubleClickCount + mockB.Run1DoubleClickCount;
        Assert.That(totalRuns, Is.InRange(1, 2),
            $"10 rapid burst triggers (5 for A, 5 for B) must coalesce to 1..2 executions, got total={totalRuns} (A={mockA.Run1DoubleClickCount}, B={mockB.Run1DoubleClickCount}).");
        Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.GreaterThan(epochBefore),
            "Coalesced ocrRead execution must increment CurrentWeChatUiEpoch.");
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R2_02_HighPriorityDownlinkPreemptsQueuedLowPriorityOcrRead()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();
        var enqueue = Win32OverlayProbe.ResolveRequiredMethod(readServiceType, "EnqueueAutoRead");

        using var mock = new MockWeChatWindowHarness(isGroup: false, hasUnreadBadge: true, title: "抢占测试客户");
        mock.BringToFront();
        await Task.Delay(120);

        using var gateHeld = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);

        var holdTask = AppServices.ImOutbound.TryRunExclusiveDesktopRpaAsync(false, async ct =>
        {
            gateHeld.Set();
            while (!releaseGate.IsSet && !ct.IsCancellationRequested)
            {
                await Task.Delay(20, ct);
            }
            return true;
        });

        Assert.That(gateHeld.Wait(TimeSpan.FromSeconds(3)), Is.True);

        enqueue.Invoke(readServiceInstance, [BuildOcrReadTrigger("wxid_low_ocrRead", "低优先级OCR读取", isGroup: false, targetHwnd: mock.MainHwnd, scenarioMask: 1)]);
        await Task.Delay(30);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var highSendTask = AppServices.ImOutbound.SendAsync(new ImOutboundRequest
        {
            Platform = ImPlatform.WeChat,
            TargetId = "wxid_high_vip",
            DisplayName = "高优先级回复",
            Text = "优先发送测试",
            Priority = ImOutboundPriority.High,
            CallerTag = "E2E-HighPreempt"
        }, cts.Token);

        await Task.Delay(40);
        Assert.That(AppServices.ImOutbound.HasPendingHighPriority, Is.True,
            "High-priority downlink must be flagged as pending while gate is held.");
        Assert.That(mock.Run1DoubleClickCount, Is.EqualTo(0),
            "Low-priority ocrRead must not run while gate is held.");

        releaseGate.Set();
        await holdTask;
        var highRes = await highSendTask;
        long highCompletedTicks = Stopwatch.GetTimestamp();
        Assert.That(highRes, Is.Not.Null);

        using var idleCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await InvokeWaitForIdleAsync(readServiceType, readServiceInstance, idleCts.Token);

        Assert.That(mock.Run1DoubleClickCount, Is.GreaterThanOrEqualTo(1),
            "Queued Low-priority ocrRead must actually execute after High-priority task finishes.");
        Assert.That(mock.FirstInputTimestampTicks, Is.GreaterThan(0),
            "Expected Low-priority ocrRead interaction timestamp on mock window.");
        Assert.That(highCompletedTicks, Is.LessThanOrEqualTo(mock.FirstInputTimestampTicks),
            "High-priority SendAsync must acquire/complete BEFORE queued Low-priority ocrRead interacts with mock window.");
    }

    [Test]
    [Category("Tier2")]
    public void T2_R2_03_ClipboardBackupScope_RestoredOnCompletionAndCancellation()
    {
        var _ = ResolveOcrReadServiceType();
        var rpaHelperType = Win32OverlayProbe.ResolveRequiredClientType("Client.Services.OcrRpaHelper");
        var scopeType = rpaHelperType.GetNestedType("ClipboardBackupScope", BindingFlags.Public | BindingFlags.NonPublic);
        Assert.That(scopeType, Is.Not.Null, "OcrRpaHelper.ClipboardBackupScope must exist.");

        string currentClip = "USER_IMPORTANT_CLIPBOARD_DATA_KEEP";
        var ctor = scopeType!.GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            [typeof(bool), typeof(Func<string?>), typeof(Func<string, bool>)],
            null);
        Assert.That(ctor, Is.Not.Null);

        Func<string?> getter = () => currentClip;
        Func<string, bool> setter = s => { currentClip = s; return true; };

        // Normal completion restore
        using (var scope = (IDisposable)ctor!.Invoke([true, getter, setter]))
        {
            scopeType.GetMethod("MarkTouched")!.Invoke(scope, null);
            currentClip = "COPIED_CHAT_HISTORY_OVERWRITE";
        }
        Assert.That(currentClip, Is.EqualTo("USER_IMPORTANT_CLIPBOARD_DATA_KEEP"));

        // Cancellation path restore
        using var cts = new CancellationTokenSource();
        try
        {
            using var scope2 = (IDisposable)ctor.Invoke([true, getter, setter]);
            scopeType.GetMethod("MarkTouched")!.Invoke(scope2, null);
            currentClip = "PARTIAL_DRAG_COPY_BEFORE_CANCEL";
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // expected
        }
        Assert.That(currentClip, Is.EqualTo("USER_IMPORTANT_CLIPBOARD_DATA_KEEP"));
    }

    [Test]
    [Category("Tier2")]
    public void T2_R2_04_PrivateVsGroupPolarity_CollidingNamesWithParens()
    {
        var _ = ResolveOcrReadServiceType();
        var svc = new WeChatWindowService();
        var matcherMethod = typeof(WeChatWindowService).GetMethod(
            "MatchesStandaloneChatTitle",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.That(matcherMethod, Is.Not.Null);

        object?[] args1 = ["项目讨论", "项目讨论 (6)", false, true, 0.0];
        bool privateMatchedGroup = (bool)matcherMethod!.Invoke(null, args1)!;
        Assert.That(privateMatchedGroup, Is.False, "Private contact must NEVER match a '(6)' group header.");

        object?[] args2 = ["项目讨论(内部)", "项目讨论(内部)", false, false, 0.0];
        bool privateExact = (bool)matcherMethod.Invoke(null, args2)!;
        Assert.That(privateExact, Is.True);

        Assert.That(Client.Services.WeChat4Db.WeChat4Reader.IsGroupUsername("123456@chatroom"), Is.True);
        Assert.That(Client.Services.WeChat4Db.WeChat4Reader.IsGroupUsername("wxid_private_paren"), Is.False);
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R2_05_DisabledSettingOrMissingWindow_AbortsGracefullyWithoutCrash()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();
        var prop = typeof(AppSettingsData).GetProperty("RpaAutoOcrRead");
        Assert.That(prop, Is.Not.Null);

        using var mock = new MockWeChatWindowHarness(isGroup: false, hasUnreadBadge: true, title: "开关校验客户");
        mock.BringToFront();
        await Task.Delay(120);

        bool orig = (bool)prop!.GetValue(AppServices.Settings.Current)!;
        try
        {
            var enqueue = Win32OverlayProbe.ResolveRequiredMethod(readServiceType, "EnqueueAutoRead");

            // Case 1: RpaAutoOcrRead=false with a valid mock target -> zero interactions, unchanged epoch
            prop.SetValue(AppServices.Settings.Current, false);
            long epochDisabledBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
            enqueue.Invoke(readServiceInstance, [BuildOcrReadTrigger("wxid_disabled", "禁用自动读取", isGroup: false, targetHwnd: mock.MainHwnd, scenarioMask: 1)]);
            using (var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                await InvokeWaitForIdleAsync(readServiceType, readServiceInstance, cts1.Token);
            }
            Assert.That(mock.Run1DoubleClickCount, Is.EqualTo(0),
                "When RpaAutoOcrRead=false, EnqueueAutoRead must not click valid target window.");
            Assert.That(mock.Events, Is.Empty,
                "When RpaAutoOcrRead=false, zero input events may hit mock window.");
            Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.EqualTo(epochDisabledBefore),
                "When RpaAutoOcrRead=false, EnqueueAutoRead must not mutate WeChat UI epoch.");

            // Case 2a: RpaAutoOcrRead=true with valid mock target -> ocrRead executes (falsifies no-op stub!)
            prop.SetValue(AppServices.Settings.Current, true);
            long epochEnabledBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
            enqueue.Invoke(readServiceInstance, [BuildOcrReadTrigger("wxid_enabled_valid", "启用自动读取", isGroup: false, targetHwnd: mock.MainHwnd, scenarioMask: 1)]);
            using (var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                await InvokeWaitForIdleAsync(readServiceType, readServiceInstance, cts2.Token);
            }
            Assert.That(mock.Run1DoubleClickCount, Is.GreaterThanOrEqualTo(1),
                "When RpaAutoOcrRead=true with valid target, ocrRead must execute.");
            Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.GreaterThan(epochEnabledBefore),
                "When RpaAutoOcrRead=true with valid target, UI epoch must increment.");

            // Case 2b: RpaAutoOcrRead=true with invalid/missing window -> aborts gracefully without exception or epoch increment
            long epochMissingBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
            using (var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                bool missingOk = await InvokeRunReadAsync(
                    readServiceType,
                    readServiceInstance,
                    BuildOcrReadTrigger("wxid_missing_win", "缺失窗口", isGroup: false, targetHwnd: new nint(0x00DEAD01), scenarioMask: 1),
                    cts3.Token);
                Assert.That(missingOk, Is.False,
                    "RunReadAsync with invalid/missing window HWND must return false cleanly.");
            }
            Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.EqualTo(epochMissingBefore),
                "Missing window must abort without mutating WeChat UI epoch.");
        }
        finally
        {
            prop.SetValue(AppServices.Settings.Current, orig);
        }
    }

    [Test]
    [Category("Tier3")]
    public async Task T3_R2_01_Pairwise_PolarityXTriggerSourceXSettingsXGateContention()
    {
        var (readServiceType, readServiceInstance) = ResolveOcrReadServiceAndInstance();
        AssertInteractiveDesktop();
        var prop = typeof(AppSettingsData).GetProperty("RpaAutoOcrRead");
        Assert.That(prop, Is.Not.Null);
        bool orig = (bool)prop!.GetValue(AppServices.Settings.Current)!;

        var matrix = new[]
        {
            (IsGroup: false, AutoEnabled: true, HoldGate: false),
            (IsGroup: false, AutoEnabled: false, HoldGate: true),
            (IsGroup: true, AutoEnabled: true, HoldGate: true),
            (IsGroup: true, AutoEnabled: false, HoldGate: false)
        };

        try
        {
            var enqueue = Win32OverlayProbe.ResolveRequiredMethod(readServiceType, "EnqueueAutoRead");
            foreach (var (isGroup, autoEnabled, holdGate) in matrix)
            {
                using var mock = new MockWeChatWindowHarness(
                    isGroup: isGroup,
                    hasUnreadBadge: true,
                    title: isGroup ? "PairGroup (3)" : "PairPriv");
                mock.BringToFront();
                await Task.Delay(100);

                prop.SetValue(AppServices.Settings.Current, autoEnabled);
                using var release = new ManualResetEventSlim(!holdGate);
                Task<(bool, bool)>? hold = null;
                if (holdGate)
                {
                    using var entered = new ManualResetEventSlim(false);
                    hold = AppServices.ImOutbound.TryRunExclusiveDesktopRpaAsync(false, async ct =>
                    {
                        entered.Set();
                        while (!release.IsSet && !ct.IsCancellationRequested) await Task.Delay(15, ct);
                        return true;
                    });
                    Assert.That(entered.Wait(TimeSpan.FromSeconds(3)), Is.True);
                }

                long epochBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
                object trigger = BuildOcrReadTrigger(
                    isGroup ? "9988@chatroom" : "wxid_pair_priv",
                    isGroup ? "PairGroup (3)" : "PairPriv",
                    isGroup,
                    targetHwnd: mock.MainHwnd,
                    scenarioMask: 0b111);
                object? r = enqueue.Invoke(readServiceInstance, [trigger]);
                if (r is Task t) await t;

                release.Set();
                if (hold is not null) await hold;

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await InvokeWaitForIdleAsync(readServiceType, readServiceInstance, cts.Token);

                if (!autoEnabled)
                {
                    Assert.That(mock.Events, Is.Empty,
                        $"Disabled RpaAutoOcrRead must produce 0 mock events (isGroup={isGroup}, holdGate={holdGate}).");
                    Assert.That(mock.Run1DoubleClickCount, Is.EqualTo(0));
                    Assert.That(mock.GroupMoreClickCount, Is.EqualTo(0));
                    Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.EqualTo(epochBefore),
                        $"Disabled RpaAutoOcrRead must not increment epoch (isGroup={isGroup}, holdGate={holdGate}).");
                }
                else
                {
                    Assert.That(mock.Run1DoubleClickCount, Is.GreaterThanOrEqualTo(1),
                        $"Enabled RpaAutoOcrRead must execute ocrRead (isGroup={isGroup}, holdGate={holdGate}).");
                    Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.GreaterThan(epochBefore),
                        $"Enabled RpaAutoOcrRead must increment epoch (isGroup={isGroup}, holdGate={holdGate}).");
                    if (isGroup)
                    {
                        Assert.That(mock.GroupMoreClickCount, Is.GreaterThanOrEqualTo(1),
                            "Group chat with ScenarioMask=0b111 must execute Scenario 3 '...' sidebar.");
                    }
                    else
                    {
                        Assert.That(mock.MoreClickCount, Is.GreaterThanOrEqualTo(2),
                            "Private chat with ScenarioMask=0b111 must expand '...' sidebar and click '...' again to restore.");
                        Assert.That(mock.SidebarExpandedCount, Is.GreaterThanOrEqualTo(1));
                        Assert.That(mock.PrivateAvatarClickCount, Is.GreaterThanOrEqualTo(1),
                            "Private chat Scenario 3 must click sidebar avatar.");
                        Assert.That(mock.ProfileCardOpenedCount, Is.GreaterThanOrEqualTo(1));
                        Assert.That(mock.ProfileCardDismissedCount, Is.GreaterThanOrEqualTo(1));
                        Assert.That(mock.ProfileCardVisible, Is.False);
                        Assert.That(mock.SidebarExpanded, Is.False);
                    }
                }
            }
        }
        finally
        {
            prop.SetValue(AppServices.Settings.Current, orig);
        }
    }

    [Test]
    [Category("Tier3")]
    public void T3_R2_02_Pairwise_DpiScaleXWindowSizeXTheme_AnchorLocators()
    {
        var winHelper = Win32OverlayProbe.ResolveRequiredClientType("Client.Services.Win32WindowHelper");
        var detectRail = Win32OverlayProbe.ResolveRequiredMethod(winHelper, "DetectWeChatLeftRailIcons");
        var rpaHelper = Win32OverlayProbe.ResolveRequiredClientType("Client.Services.OcrRpaHelper");
        var detectDividers = Win32OverlayProbe.ResolveRequiredMethod(rpaHelper, "DetectWeChatLayoutDividers");

        var pairs = new[]
        {
            (Scale: 1.0, W: 760, H: 580, Dark: false),
            (Scale: 1.0, W: 1040, H: 720, Dark: true),
            (Scale: 1.5, W: 760, H: 580, Dark: true),
            (Scale: 1.5, W: 1040, H: 720, Dark: false),
            (Scale: 2.0, W: 1040, H: 720, Dark: false),
            (Scale: 2.0, W: 760, H: 580, Dark: true)
        };

        foreach (var (scale, w, h, dark) in pairs)
        {
            using var mock = new MockWeChatWindowHarness(
                left: 0, top: 0, width: w, height: h, scale: scale,
                isGroup: true, darkTheme: dark, hasUnreadBadge: true,
                createLiveWindows: false);
            using SoftwareBitmap bmp = mock.RenderMainSurfaceToSoftwareBitmap();

            var iconsObj = detectRail.Invoke(null, [bmp, scale]) as System.Collections.ICollection;
            Assert.That(iconsObj, Is.Not.Null);
            Assert.That(iconsObj!.Count, Is.GreaterThanOrEqualTo(2),
                $"Expected >=2 left-rail icons (Avatar + Messages) at scale={scale}, size={w}x{h}, dark={dark}.");

            var emptyOcr = new OcrRecognitionResult { ImageWidth = w, ImageHeight = h, Lines = [] };
            object? divResult = detectDividers.Invoke(null, [bmp, emptyOcr, h, scale]);
            Assert.That(divResult, Is.Not.Null);
            int vertX = (int)divResult!.GetType().GetField("Item1")!.GetValue(divResult)!;
            Assert.That(vertX, Is.InRange((int)(w * 0.20), (int)(w * 0.50)),
                $"Vertical divider out of range at scale={scale}, size={w}x{h}, dark={dark}: {vertX}");
        }
    }

    internal static Type? ResolveOcrReadServiceType() =>
        typeof(AppServices).Assembly.GetType("Client.Services.WeChatOcrReadService", throwOnError: false);

    internal static (Type OcrReadType, object? Instance) ResolveOcrReadServiceAndInstance()
    {
        var readServiceType = ResolveOcrReadServiceType();
        Assert.That(readServiceType, Is.Not.Null, "Client.Services.WeChatOcrReadService must be implemented in M2.");

        foreach (var p in typeof(AppServices).GetProperties(BindingFlags.Public | BindingFlags.Static))
        {
            if (p.PropertyType == readServiceType)
            {
                return (readServiceType!, p.GetValue(null));
            }
        }

        var instanceProp = readServiceType!.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (instanceProp is not null)
        {
            return (readServiceType, instanceProp.GetValue(null));
        }

        var ctor = readServiceType.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (ctor is not null)
        {
            return (readServiceType, ctor.Invoke(null));
        }

        return (readServiceType, null);
    }

    internal static object BuildOcrReadTrigger(string targetId, string displayName, bool isGroup, nint targetHwnd, int scenarioMask)
    {
        var triggerType = typeof(AppServices).Assembly.GetType("Client.Services.WeChatOcrReadTrigger", throwOnError: false);
        Assert.That(triggerType, Is.Not.Null, "Client.Services.WeChatOcrReadTrigger must exist.");

        var defaultCtor = triggerType!.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        object inst;
        if (defaultCtor is not null)
        {
            inst = defaultCtor.Invoke(null);
            SetPropIfExists(inst, "SessionUsername", targetId);
            SetPropIfExists(inst, "TargetId", targetId);
            SetPropIfExists(inst, "SessionKey", targetId);
            SetPropIfExists(inst, "DisplayName", displayName);
            SetPropIfExists(inst, "ChatTitle", displayName);
            SetPropIfExists(inst, "IsGroup", isGroup);
            SetPropIfExists(inst, "TriggerSource", "e2e_test");
            SetPropIfExists(inst, "TargetHwnd", targetHwnd);
            SetPropIfExists(inst, "WindowHwnd", targetHwnd);
            SetPropIfExists(inst, "ScenarioMask", scenarioMask);
            return inst;
        }

        var ctor = triggerType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var ps = ctor.GetParameters();
        var args = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            string n = (ps[i].Name ?? string.Empty).ToLowerInvariant();
            Type pt = ps[i].ParameterType;
            args[i] = n switch
            {
                "sessionusername" or "targetid" or "sessionkey" or "username" => targetId,
                "displayname" or "chattitle" or "title" => displayName,
                "isgroup" => isGroup,
                "triggersource" => "e2e_test",
                "targethwnd" or "hwnd" or "windowhwnd" => targetHwnd,
                "scenariomask" => scenarioMask,
                _ => ps[i].HasDefaultValue ? ps[i].DefaultValue : (pt.IsValueType ? Activator.CreateInstance(pt) : null)
            };
        }
        return ctor.Invoke(args);
    }

    internal static async Task<bool> InvokeRunReadAsync(Type readServiceType, object? instance, object trigger, CancellationToken ct)
    {
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        MethodInfo? runMethod = readServiceType.GetMethod("RunReadAsync", flags);
        Assert.That(runMethod, Is.Not.Null,
            $"{readServiceType.FullName} must implement Task<bool> RunReadAsync(WeChatOcrReadTrigger, CancellationToken) per PROJECT.md.");

        var ps = runMethod!.GetParameters();
        object?[] args = ps.Length switch
        {
            1 => [trigger],
            2 => [trigger, ct],
            _ => BuildTrailingDefaults(ps, trigger, ct)
        };
        object? res = runMethod.Invoke(runMethod.IsStatic ? null : instance, args);
        Assert.That(res, Is.InstanceOf<Task<bool>>(), "RunReadAsync must return Task<bool>.");
        return await (Task<bool>)res!;
    }

    internal static async Task InvokeWaitForIdleAsync(Type readServiceType, object? instance, CancellationToken ct)
    {
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        MethodInfo? waitMethod = readServiceType.GetMethod("WaitForIdleAsync", flags);
        Assert.That(waitMethod, Is.Not.Null,
            $"{readServiceType.FullName} must implement Task WaitForIdleAsync(CancellationToken) per PROJECT.md.");

        var ps = waitMethod!.GetParameters();
        object?[]? args = ps.Length switch
        {
            0 => null,
            1 => [ct],
            _ => BuildTrailingDefaults(ps, ct)
        };
        object? res = waitMethod.Invoke(waitMethod.IsStatic ? null : instance, args);
        Assert.That(res, Is.InstanceOf<Task>(), "WaitForIdleAsync must return Task.");
        await (Task)res!;
    }

    private static bool HasContractFieldOrParam(Type triggerType, string name)
    {
        if (triggerType.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.IgnoreCase) is not null)
            return true;
        if (triggerType.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.IgnoreCase) is not null)
            return true;
        return triggerType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Any(c => c.GetParameters().Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)));
    }

    private static object?[] BuildTrailingDefaults(ParameterInfo[] ps, params object?[] prefix)
    {
        var arr = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            arr[i] = i < prefix.Length ? prefix[i] : (ps[i].HasDefaultValue ? ps[i].DefaultValue : null);
        }
        return arr;
    }

    private static void SetPropIfExists(object target, string name, object value)
    {
        var p = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (p is not null && p.CanWrite && p.PropertyType.IsAssignableFrom(value.GetType()))
        {
            p.SetValue(target, value);
        }
    }

    private static void AssertInteractiveDesktop()
    {
        var st = WindowsSessionGuard.CheckInteractiveStatus();
        Assert.That(st.IsInteractive, Is.True, $"Interactive Windows desktop required for GUI automation test: {st.ReasonCode} - {st.Message}");
    }

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint hMem);

    private static bool TryOpenClipboardWithRetry()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0)) return true;
            Thread.Sleep(25);
        }
        return false;
    }

    internal static void SetClipboardUnicode(string text)
    {
        if (!TryOpenClipboardWithRetry()) Assert.Fail("Failed to open Win32 clipboard after retries.");
        try
        {
            EmptyClipboard();
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            nint hMem = GlobalAlloc(0x0002, (nuint)bytes.Length);
            nint ptr = GlobalLock(hMem);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            GlobalUnlock(hMem);
            SetClipboardData(13, hMem);
        }
        finally
        {
            CloseClipboard();
        }
    }

    internal static string? GetClipboardUnicode()
    {
        if (!TryOpenClipboardWithRetry()) return null;
        try
        {
            nint hData = GetClipboardData(13);
            if (hData == 0) return null;
            nint ptr = GlobalLock(hData);
            if (ptr == 0) return null;
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                GlobalUnlock(hData);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }
}
