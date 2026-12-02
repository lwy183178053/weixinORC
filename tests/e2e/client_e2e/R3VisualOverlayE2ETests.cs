using System.Diagnostics;
using System.Reflection;
using Client.Models;
using Client.Services;
using ClientE2E.Tests.Helpers;
using NUnit.Framework;

namespace ClientE2E.Tests;

[TestFixture]
[Category("R3")]
public sealed class R3VisualOverlayE2ETests
{
    [SetUp]
    public void SetUp()
    {
        Win32OverlayProbe.SetOverlayEnabled(true, true);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            var ocrType = typeof(AppServices).Assembly.GetType("Client.Services.OcrVisualOverlay", false);
            var endMethod = ocrType?.GetMethod("EndScanSession", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (endMethod is not null)
            {
                var ps = endMethod.GetParameters();
                endMethod.Invoke(null, ps.Length == 0 ? null : [0]);
            }
            Win32OverlayProbe.InvokeHideAllOverlaysForCapture();
            Win32OverlayProbe.SetOverlayEnabled(true, true);
        }
        catch
        {
            // ignore cleanup errors
        }
    }

    [Test]
    [Category("Tier1")]
    public void T1_R3_01_OverlayScanContractApisExistWithExactSignatures()
    {
        var ocrType = Win32OverlayProbe.ResolveRequiredClientType("Client.Services.OcrVisualOverlay");
        Win32OverlayProbe.ResolveRequiredMethod(ocrType, "ShowOcrResult");
        Win32OverlayProbe.ResolveRequiredMethod(ocrType, "ShowOverlayPreview");
        Win32OverlayProbe.ResolveRequiredMethod(ocrType, "HideAllOverlaysForCapture");
        Win32OverlayProbe.ResolveRequiredMethod(ocrType, "BeginScanSession");
        Win32OverlayProbe.ResolveRequiredMethod(ocrType, "UpdateScanTarget");
        Win32OverlayProbe.ResolveRequiredMethod(ocrType, "UpdateDragTrail");
        Win32OverlayProbe.ResolveRequiredMethod(ocrType, "AppendRecognizedLines");
        Win32OverlayProbe.ResolveRequiredMethod(ocrType, "EndScanSession");

        var clickType = Win32OverlayProbe.ResolveRequiredClientType("Client.Services.ClickVisualOverlay");
        Win32OverlayProbe.ResolveRequiredMethod(clickType, "FlashAt");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R3_02_Win32OverlayExStyles_ClickThroughAndNonStealingFocus()
    {
        AssertInteractiveDesktop();

        using var backdrop = new Win32OverlayProbe.SolidBackdropWindow(180, 120, 760, 520, 0x12, 0x24, 0x36);
        Win32OverlayProbe.SetForegroundWindow(backdrop.Hwnd);
        await Task.Delay(80);
        nint fgBefore = Win32OverlayProbe.GetForegroundWindow();

        Win32OverlayProbe.InvokeBeginScanSession(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height, "R3 样式校验", 1, 3);
        Win32OverlayProbe.InvokeUpdateScanTarget(backdrop.Left + 80, backdrop.Top + 80, 320, 180, "目标区域", "正在扫描", true);
        Win32OverlayProbe.InvokeFlashAt(backdrop.Left + 240, backdrop.Top + 170, false, "点击目标");
        await Task.Delay(180);

        var ocrWindows = Win32OverlayProbe.FindVisibleWindowsByClass(Win32OverlayProbe.OcrHudWindowClass);
        var clickWindows = Win32OverlayProbe.FindVisibleWindowsByClass(Win32OverlayProbe.ClickOverlayWindowClass);

        Assert.That(ocrWindows, Is.Not.Empty, "Expected visible WeixinOrcOcrHudOverlayClass window during scan session.");
        Assert.That(clickWindows, Is.Not.Empty, "Expected visible WeixinOrcClickOverlayClass window during FlashAt.");

        foreach (var win in ocrWindows.Concat(clickWindows))
        {
            Win32OverlayProbe.AssertClickThroughTopmostNoActivateStyles(win);
        }

        // Verify OS WindowFromPoint hits the underlying backdrop (not the transparent overlay!)
        nint hitHwnd = Win32OverlayProbe.WindowFromPoint(new Win32OverlayProbe.POINT
        {
            X = backdrop.Left + backdrop.Width / 2,
            Y = backdrop.Top + backdrop.Height / 2
        });
        Assert.That(hitHwnd, Is.EqualTo(backdrop.Hwnd),
            "Overlay must be 100% click-through to WindowFromPoint so underlying Win32 automation is never blocked.");

        // Verify overlay did NOT steal foreground window focus
        Assert.That(Win32OverlayProbe.GetForegroundWindow(), Is.EqualTo(fgBefore),
            "WS_EX_NOACTIVATE overlays must never steal foreground focus.");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R3_03_MultiFrameScanlineAndTargetHighlightAnimationVerifiedByBitBlt()
    {
        AssertInteractiveDesktop();

        using var backdrop = new Win32OverlayProbe.SolidBackdropWindow(180, 120, 760, 520, 0x10, 0x20, 0x30);
        Win32OverlayProbe.SetForegroundWindow(backdrop.Hwnd);
        await Task.Delay(80);

        Win32OverlayProbe.InvokeBeginScanSession(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height, "自动化扫描识别", 1, 3);
        Win32OverlayProbe.InvokeUpdateScanTarget(backdrop.Left + 60, backdrop.Top + 60, 420, 260, "聊天消息区", "激光扫描中...", true);
        await Task.Delay(120);

        var frames = new List<byte[]>();
        for (int i = 0; i < 8; i++)
        {
            Win32OverlayProbe.DwmFlush();
            frames.Add(Win32OverlayProbe.CaptureRawScreenRectBgra(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height));
            await Task.Delay(45);
        }

        int overlayPixels = Win32OverlayProbe.CountNonBackdropPixels(frames[0], backdrop.R, backdrop.G, backdrop.B);
        Assert.That(overlayPixels, Is.GreaterThan(200), "Expected visible overlay graphics over solid backdrop.");

        int animatedTransitions = 0;
        for (int i = 1; i < frames.Count; i++)
        {
            if (Win32OverlayProbe.CountPixelDifferences(frames[i - 1], frames[i]) > 25)
            {
                animatedTransitions++;
            }
        }
        Assert.That(animatedTransitions, Is.GreaterThanOrEqualTo(2),
            "Expected continuous ~30fps frame-to-frame pixel animation (scanline sweep / pulsing highlight), not static draw.");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R3_04_DragTrailAndStreamingRecognizedLinesVisualPresentation()
    {
        AssertInteractiveDesktop();

        using var backdrop = new Win32OverlayProbe.SolidBackdropWindow(180, 120, 760, 520, 0x14, 0x22, 0x34);
        Win32OverlayProbe.SetForegroundWindow(backdrop.Hwnd);
        await Task.Delay(80);

        Win32OverlayProbe.InvokeBeginScanSession(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height, "聊天记录下拉复制", 2, 3);
        byte[] frameBeforeDrag = Win32OverlayProbe.CaptureRawScreenRectBgra(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height);

        Win32OverlayProbe.InvokeUpdateDragTrail(backdrop.Left + 220, backdrop.Top + 140, backdrop.Left + 220, backdrop.Top + 340, "下拉全选消息");
        await Task.Delay(120);
        byte[] frameWithDrag = Win32OverlayProbe.CaptureRawScreenRectBgra(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height);

        int dragDelta = Win32OverlayProbe.CountPixelDifferences(frameBeforeDrag, frameWithDrag);
        Assert.That(dragDelta, Is.GreaterThan(40), "UpdateDragTrail must render visible trajectory feedback.");

        Win32OverlayProbe.InvokeAppendRecognizedLines(
            ((double X, double Y, double W, double H, int Index, string Text, float Confidence, bool IsMatched)[])[
                (backdrop.Left + 100, backdrop.Top + 120, 260, 28, 1, "客户张三: 请确认交付", 0.98f, true),
                (backdrop.Left + 100, backdrop.Top + 160, 240, 28, 2, "客服小美: 已核对完成", 0.96f, false)
            ],
            "实时 OCR 识别流",
            (string[])["客户张三: 请确认交付", "客服小美: 已核对完成"]);
        await Task.Delay(140);

        byte[] frameWithStream = Win32OverlayProbe.CaptureRawScreenRectBgra(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height);
        int streamDelta = Win32OverlayProbe.CountPixelDifferences(frameWithDrag, frameWithStream);
        Assert.That(streamDelta, Is.GreaterThan(40), "AppendRecognizedLines must update HUD panel with recognized lines.");

        Win32OverlayProbe.InvokeEndScanSession(100);
        await Task.Delay(250);
        Assert.That(Win32OverlayProbe.GetOcrOverlayIsVisible(), Is.False, "Overlay must hide after EndScanSession completes.");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R3_05_HideAllOverlaysForCapture_ZeroOcclusionBeforeBitBlt()
    {
        AssertInteractiveDesktop();

        using var backdrop = new Win32OverlayProbe.SolidBackdropWindow(180, 120, 760, 520, 0x12, 0x24, 0x36);
        Win32OverlayProbe.SetForegroundWindow(backdrop.Hwnd);
        await Task.Delay(80);

        Win32OverlayProbe.InvokeBeginScanSession(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height, "遮罩防遮挡测试", 1, 3);
        Win32OverlayProbe.InvokeUpdateScanTarget(backdrop.Left + 80, backdrop.Top + 80, 360, 200, "ROI", "活跃遮罩", true);
        Win32OverlayProbe.InvokeFlashAt(backdrop.Left + 260, backdrop.Top + 180, false, "点击标记");
        await Task.Delay(140);

        // Raw BitBlt without hiding must observe overlay pixels
        byte[] rawWithOverlay = Win32OverlayProbe.CaptureRawScreenRectBgra(backdrop.Left + 40, backdrop.Top + 40, backdrop.Width - 80, backdrop.Height - 80);
        Assert.That(Win32OverlayProbe.CountNonBackdropPixels(rawWithOverlay, backdrop.R, backdrop.G, backdrop.B), Is.GreaterThan(100));

        // Client's CaptureScreenRectBgra hides overlays synchronously before BitBlt
        byte[]? cleanBgra = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(backdrop.Left + 40, backdrop.Top + 40, backdrop.Width - 80, backdrop.Height - 80);
        Assert.That(cleanBgra, Is.Not.Null);
        int leakedPixels = Win32OverlayProbe.CountNonBackdropPixels(cleanBgra!, backdrop.R, backdrop.G, backdrop.B, tolerance: 6);
        Assert.That(leakedPixels, Is.EqualTo(0),
            $"HideAllOverlaysForCapture must leave 0 overlay pixels in BitBlt capture; found {leakedPixels} leaked pixels.");
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R3_06_RightTargetScanSweepAndSideHud_NoOverlapAndCleanCapture()
    {
        AssertInteractiveDesktop();

        using var backdrop = new Win32OverlayProbe.SolidBackdropWindow(140, 100, 960, 620, 0x12, 0x20, 0x30);
        Win32OverlayProbe.SetForegroundWindow(backdrop.Hwnd);
        await Task.Delay(80);

        Win32OverlayProbe.InvokeBeginScanSession(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height, "个人名片信息识别", 3, 3);
        Win32OverlayProbe.InvokeUpdateScanTarget(backdrop.Left + 620, backdrop.Top + 60, 300, 420, "个人信息名片", "OCR 已识别 4 项资料", true);
        Win32OverlayProbe.InvokeAppendRecognizedLines(
            ((double X, double Y, double W, double H, int Index, string Text, float Confidence, bool IsMatched)[])[
                (backdrop.Left + 640, backdrop.Top + 95, 220, 26, 1, "昵称: 客户张三", 0.98f, true),
                (backdrop.Left + 640, backdrop.Top + 132, 240, 26, 2, "微信号: wxid_mock_zhangsan", 0.97f, true),
                (backdrop.Left + 640, backdrop.Top + 170, 210, 26, 3, "地区: 上海 浦东新区", 0.96f, false),
                (backdrop.Left + 640, backdrop.Top + 208, 220, 26, 4, "来源: 通过扫一扫添加", 0.95f, false)
            ],
            "个人名片 OCR 识别",
            (string[])["昵称: 客户张三", "微信号: wxid_mock_zhangsan", "地区: 上海 浦东新区", "来源: 通过扫一扫添加"]);
        await Task.Delay(180);

        byte[] frame1 = Win32OverlayProbe.CaptureRawScreenRectBgra(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height);
        await Task.Delay(60);
        byte[] frame2 = Win32OverlayProbe.CaptureRawScreenRectBgra(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height);

        int roiAnimated = Win32OverlayProbe.CountRegionPixelDifferences(
            frame1, frame2, backdrop.Width, 628, 68, 284, 404, tolerance: 6);
        Assert.That(roiAnimated, Is.GreaterThan(0),
            "Laser scan sweep must animate inside right-side target ROI.");

        // Side HUD card renders to the left of target ROI (x in [180..606], y in [60..460])
        byte[] leftStrip = Win32OverlayProbe.CaptureRawScreenRectBgra(backdrop.Left + 180, backdrop.Top + 60, 426, 400);
        int leftSideHudPixels = Win32OverlayProbe.CountNonBackdropPixels(leftStrip, backdrop.R, backdrop.G, backdrop.B, tolerance: 6);
        Assert.That(leftSideHudPixels, Is.GreaterThan(300),
            $"Expected side HUD card pixels to the left of right-side target ROI, got {leftSideHudPixels}.");

        byte[]? clean = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(backdrop.Left + 40, backdrop.Top + 40, backdrop.Width - 80, backdrop.Height - 80);
        Assert.That(clean, Is.Not.Null);
        Assert.That(Win32OverlayProbe.CountNonBackdropPixels(clean!, backdrop.R, backdrop.G, backdrop.B, tolerance: 6), Is.EqualTo(0));
    }

    [Test]
    [Category("Tier2")]
    public void T2_R3_01_OverlaysDisabled_ZeroVisibleWindowsAndInstantHide()
    {
        var _ = Win32OverlayProbe.ResolveRequiredMethod(
            Win32OverlayProbe.ResolveRequiredClientType("Client.Services.OcrVisualOverlay"),
            "BeginScanSession");

        Win32OverlayProbe.SetOverlayEnabled(false, false);

        Win32OverlayProbe.InvokeBeginScanSession(100, 100, 600, 400, "Disabled", 1, 3);
        Win32OverlayProbe.InvokeUpdateScanTarget(120, 120, 200, 120, "Target", "Status", true);
        Win32OverlayProbe.InvokeFlashAt(200, 200, false, "DisabledClick");

        Assert.That(Win32OverlayProbe.GetOcrOverlayIsVisible(), Is.False);
        Assert.That(Win32OverlayProbe.GetClickOverlayIsVisible(), Is.False);
        Assert.That(Win32OverlayProbe.FindVisibleWindowsByClass(Win32OverlayProbe.OcrHudWindowClass), Is.Empty);
        Assert.That(Win32OverlayProbe.FindVisibleWindowsByClass(Win32OverlayProbe.ClickOverlayWindowClass), Is.Empty);

        var sw = Stopwatch.StartNew();
        Win32OverlayProbe.InvokeHideAllOverlaysForCapture();
        sw.Stop();
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(50), "HideAllOverlaysForCapture must return immediately when disabled.");
    }

    [Test]
    [Category("Tier2")]
    public void T2_R3_02_ZeroSizeAndTinyRoiBounds_SafeNoOpWithoutCrash()
    {
        Win32OverlayProbe.ResolveRequiredMethod(
            Win32OverlayProbe.ResolveRequiredClientType("Client.Services.OcrVisualOverlay"),
            "BeginScanSession");

        Win32OverlayProbe.InvokeBeginScanSession(0, 0, 0, 0, "ZeroRect", 1, 3);
        Win32OverlayProbe.InvokeBeginScanSession(100, 100, 4, 4, "TinyRect", 1, 3);
        Win32OverlayProbe.InvokeUpdateScanTarget(-500, -500, 0, 0, "OffscreenZero", "Test", true);
        Win32OverlayProbe.InvokeEndScanSession(0);

        Assert.That(Win32OverlayProbe.GetOcrOverlayIsVisible(), Is.False);
    }

    [Test]
    [Category("Tier2")]
    public void T2_R3_03_EmptyBoxesAndNullStrings_HandledCleanlyByScanApis()
    {
        Win32OverlayProbe.InvokeBeginScanSession(150, 150, 500, 400, string.Empty, 0, 0);
        Win32OverlayProbe.InvokeUpdateScanTarget(180, 180, 240, 160, string.Empty, string.Empty, false);
        Win32OverlayProbe.InvokeUpdateDragTrail(200, 200, 200, 200, string.Empty);
        Win32OverlayProbe.InvokeAppendRecognizedLines([], string.Empty, []);
        Win32OverlayProbe.InvokeEndScanSession(0);
        Win32OverlayProbe.InvokeHideAllOverlaysForCapture();

        Assert.That(Win32OverlayProbe.GetOcrOverlayIsVisible(), Is.False);
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R3_04_RapidConcurrentScanSessionTransitions_NoDeadlockOrLeak()
    {
        Win32OverlayProbe.ResolveRequiredMethod(
            Win32OverlayProbe.ResolveRequiredClientType("Client.Services.OcrVisualOverlay"),
            "BeginScanSession");

        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
        {
            Win32OverlayProbe.InvokeBeginScanSession(160, 120, 640, 420, $"Stage-{i}", i % 3 + 1, 3);
            Win32OverlayProbe.InvokeUpdateScanTarget(190, 160, 300, 180, $"Target-{i}", "Scanning", true);
            Win32OverlayProbe.InvokeUpdateDragTrail(220, 180, 220, 300, "Drag");
            Win32OverlayProbe.InvokeAppendRecognizedLines(
                ((double X, double Y, double W, double H, int Index, string Text, float Confidence, bool IsMatched)[])[(200, 200, 160, 24, 1, $"Line-{i}", 0.95f, true)],
                "Stream",
                (string[])[$"Line-{i}"]);
            Win32OverlayProbe.InvokeHideAllOverlaysForCapture();
            Win32OverlayProbe.InvokeEndScanSession(0);
        })).ToArray();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Task.WhenAll(tasks).WaitAsync(cts.Token);

        Win32OverlayProbe.InvokeHideAllOverlaysForCapture();
        Assert.That(Win32OverlayProbe.GetOcrOverlayIsVisible(), Is.False);
    }

    [Test]
    [Category("Tier2")]
    public void T2_R3_05_InteractiveSessionGuard_NonInteractiveCheckHandledDeterministically()
    {
        var missingStatus = WindowsSessionGuard.CheckTargetWindowForHealth(0, "微信");
        if (WindowsSessionGuard.CheckInteractiveStatus().IsInteractive)
        {
            Assert.That(missingStatus.IsInteractive, Is.False);
            Assert.That(missingStatus.ReasonCode, Is.EqualTo("window_missing"));
        }

        // Backdrop lifecycle should leave zero residual windows after dispose
        using (var backdrop = new Win32OverlayProbe.SolidBackdropWindow(180, 120, 320, 240, 0x20, 0x30, 0x40))
        {
            Assert.That(backdrop.Hwnd, Is.Not.EqualTo(nint.Zero));
        }
    }

    [Test]
    [Category("Tier3")]
    public async Task T3_R3_01_Pairwise_OverlayEnabledXAnimationStageXCaptureTiming()
    {
        AssertInteractiveDesktop();

        using var backdrop = new Win32OverlayProbe.SolidBackdropWindow(180, 120, 760, 520, 0x12, 0x24, 0x36);
        Win32OverlayProbe.SetForegroundWindow(backdrop.Hwnd);
        await Task.Delay(80);

        var pairs = new[]
        {
            (OcrOn: true, ClickOn: true, Stage: "scan"),
            (OcrOn: true, ClickOn: false, Stage: "drag"),
            (OcrOn: false, ClickOn: true, Stage: "stream"),
            (OcrOn: false, ClickOn: false, Stage: "scan")
        };

        foreach (var (ocrOn, clickOn, stage) in pairs)
        {
            Win32OverlayProbe.SetOverlayEnabled(ocrOn, clickOn);
            Win32OverlayProbe.InvokeBeginScanSession(backdrop.Left, backdrop.Top, backdrop.Width, backdrop.Height, $"Pair-{stage}", 1, 3);
            if (stage == "scan")
                Win32OverlayProbe.InvokeUpdateScanTarget(backdrop.Left + 80, backdrop.Top + 80, 360, 200, "ROI", "Scan", true);
            else if (stage == "drag")
                Win32OverlayProbe.InvokeUpdateDragTrail(backdrop.Left + 200, backdrop.Top + 140, backdrop.Left + 200, backdrop.Top + 320, "Drag");
            else
                Win32OverlayProbe.InvokeAppendRecognizedLines(((double X, double Y, double W, double H, int Index, string Text, float Confidence, bool IsMatched)[])[(backdrop.Left + 100, backdrop.Top + 120, 240, 26, 1, "识别文本", 0.95f, true)], "HUD", (string[])["识别文本"]);

            if (clickOn)
                Win32OverlayProbe.InvokeFlashAt(backdrop.Left + 240, backdrop.Top + 180, false, "PairClick");

            await Task.Delay(110);

            byte[]? clean = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(backdrop.Left + 30, backdrop.Top + 30, backdrop.Width - 60, backdrop.Height - 60);
            Assert.That(clean, Is.Not.Null);
            Assert.That(Win32OverlayProbe.CountNonBackdropPixels(clean!, backdrop.R, backdrop.G, backdrop.B, 6), Is.EqualTo(0));

            Win32OverlayProbe.InvokeEndScanSession(0);
        }
    }

    [Test]
    [Category("Tier3")]
    public async Task T3_R3_02_Pairwise_ScanOverlayOverMockWeChatWindow_OcrNotCorruptedByHud()
    {
        AssertInteractiveDesktop();

        foreach (bool isGroup in new[] { false, true })
        {
            using var mock = new MockWeChatWindowHarness(
                left: 140, top: 90, width: 1000, height: 680,
                isGroup: isGroup,
                title: isGroup ? "VIP项目沟通群 (6)" : "客户张三");
            mock.SetMode(isGroup, isGroup ? "VIP项目沟通群 (6)" : "客户张三", hasUnreadBadge: true, sidebarExpanded: isGroup);
            mock.BringToFront();
            await Task.Delay(120);

            Win32OverlayProbe.InvokeBeginScanSession(mock.Left, mock.Top, mock.Width, mock.Height, "OCR 识别遮罩", isGroup ? 3 : 1, 3);
            var paneRect = mock.GetChatMessagePaneScreenRect();
            Win32OverlayProbe.InvokeUpdateScanTarget(paneRect.Left, paneRect.Top, paneRect.Width, paneRect.Height, "消息区域", "识别中", true);
            await Task.Delay(120);

            // CaptureScreenRectBgra hides overlays synchronously before BitBlt so HUD labels never pollute OCR
            byte[]? bgra = Win32OverlayProbe.InvokeClientCaptureScreenRectBgra(paneRect.Left, paneRect.Top, paneRect.Width, paneRect.Height);
            Assert.That(bgra, Is.Not.Null);

            using var ocr = new RapidOcrEngine();
            var res = await Win32OverlayProbe.RecognizeBgraAsync(ocr, bgra!, paneRect.Width, paneRect.Height);
            Assert.That(res.FullText, Does.Contain("清单").Or.Contain("核对").Or.Contain("服务端"),
                $"Expected clean mock chat OCR without HUD corruption (isGroup={isGroup}), got: {res.FullText}");
            Assert.That(res.FullText, Does.Not.Contain("OCR 识别遮罩"),
                "HUD overlay text must NEVER appear inside OCR capture result.");

            Win32OverlayProbe.InvokeEndScanSession(0);
        }
    }

    private static void AssertInteractiveDesktop()
    {
        var st = WindowsSessionGuard.CheckInteractiveStatus();
        Assert.That(st.IsInteractive, Is.True, $"Interactive Windows desktop required for overlay verification: {st.ReasonCode} - {st.Message}");
    }
}
