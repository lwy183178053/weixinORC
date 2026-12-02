using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Client.Models;
using Client.Services;
using NUnit.Framework;
using SkiaSharp;
using Windows.Graphics;

namespace Client.Tests;

[TestFixture]
public sealed class R3VisualOverlayTests
{
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const int GWL_EXSTYLE = -20;

    private string? _ephemeralFrameDir;

    [SetUp]
    public void SetUp()
    {
        OcrVisualOverlay.IsEnabled = true;
        ClickVisualOverlay.IsEnabled = true;
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            OcrVisualOverlay.EndScanSession(0);
            OcrVisualOverlay.HideAllOverlaysForCapture();
            OcrVisualOverlay.IsEnabled = true;
            ClickVisualOverlay.IsEnabled = true;
        }
        catch
        {
            // ignore cleanup errors
        }

        if (!string.IsNullOrEmpty(_ephemeralFrameDir) && Directory.Exists(_ephemeralFrameDir))
        {
            try
            {
                Directory.Delete(_ephemeralFrameDir, recursive: true);
            }
            catch
            {
                // ignore temp cleanup errors
            }
        }
        _ephemeralFrameDir = null;
    }

    [Test]
    public void ScanOverlayAnimation_ScanSweepAndTargetHighlight_Produces30FpsPixelDeltasAndValidPngs()
    {
        var winRect = new RectInt32(100, 80, 920, 620);
        var targetRect = new RectInt32(150, 150, 520, 340);

        byte[] frame0 = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect, "定位未读会话并扫描", 1, 3, animationMs: 33,
            out int w0, out int h0,
            targetRect: targetRect,
            targetLabel: "聊天消息区",
            statusText: "激光扫描中",
            showScanSweep: true);

        byte[] frame1 = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect, "定位未读会话并扫描", 1, 3, animationMs: 66,
            out _, out _,
            targetRect: targetRect,
            targetLabel: "聊天消息区",
            statusText: "激光扫描中",
            showScanSweep: true);

        byte[] frame2 = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect, "定位未读会话并扫描", 1, 3, animationMs: 165,
            out _, out _,
            targetRect: targetRect,
            targetLabel: "聊天消息区",
            statusText: "激光扫描中",
            showScanSweep: true);

        Assert.That(w0, Is.EqualTo(920));
        Assert.That(h0, Is.EqualTo(620));
        Assert.That(CountNonTransparentPixels(frame0), Is.GreaterThan(5000));
        Assert.That(CountPixelDifferences(frame0, frame1), Is.GreaterThan(300));
        Assert.That(CountPixelDifferences(frame1, frame2), Is.GreaterThan(800));

        string outDir = ResolveFrameProofDirectory();
        SaveAndVerifyPng(Path.Combine(outDir, "01_scan_sweep_t033.png"), frame0, w0, h0);
        SaveAndVerifyPng(Path.Combine(outDir, "02_scan_sweep_t165.png"), frame2, w0, h0);
    }

    [Test]
    public void ScanOverlayAnimation_DragTrailAndStreamingOcr_ProducesDistinctVisualStates()
    {
        var winRect = new RectInt32(100, 80, 920, 620);
        var targetRect = new RectInt32(180, 150, 480, 360);
        var dragStart = new PointInt32(380, 210);
        var dragEnd = new PointInt32(380, 460);

        byte[] preDrag = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect, "聊天记录下拉全选", 2, 3, animationMs: 66,
            out int w, out int h,
            targetRect: targetRect,
            targetLabel: "聊天记录弹窗",
            statusText: "准备下拉",
            showScanSweep: true);

        byte[] dragT1 = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect, "聊天记录下拉全选", 2, 3, animationMs: 99,
            out _, out _,
            targetRect: targetRect,
            targetLabel: "聊天记录弹窗",
            statusText: "向下拖动全选",
            showScanSweep: true,
            dragStart: dragStart,
            dragEnd: dragEnd,
            dragLabel: "下拉全选消息");

        byte[] dragT2 = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect, "聊天记录下拉全选", 2, 3, animationMs: 165,
            out _, out _,
            targetRect: targetRect,
            targetLabel: "聊天记录弹窗",
            statusText: "向下拖动全选",
            showScanSweep: true,
            dragStart: dragStart,
            dragEnd: dragEnd,
            dragLabel: "下拉全选消息");

        Assert.That(CountPixelDifferences(preDrag, dragT1), Is.GreaterThan(1000));
        Assert.That(CountPixelDifferences(dragT1, dragT2), Is.GreaterThan(250));

        var boxes = new List<OcrVisualBox>
        {
            new(200, 180, 280, 30, 1, "客户张三: 请确认本周交付清单", 0.98f, IsMatched: true, Tag: "消息1"),
            new(200, 224, 260, 28, 2, "客服小美: 已核对完成，准备打包", 0.96f, IsMatched: false),
            new(200, 268, 240, 28, 3, "项目群: 联调与验收均已通过", 0.94f, IsMatched: false),
            new(490, 445, 96, 32, 4, "复制", 0.99f, IsMatched: true, Tag: "目标按钮")
        };
        string[] streamLines =
        [
            "客户张三: 请确认本周交付清单",
            "客服小美: 已核对完成，准备打包",
            "项目群: 联调与验收均已通过",
            "已命中底部“复制”操作按钮"
        ];

        byte[] streamT0 = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect, "群聊侧栏与消息实时识别", 3, 3, animationMs: 10,
            out _, out _,
            targetRect: targetRect,
            targetLabel: "OCR 识别区",
            statusText: "流式输出中",
            showScanSweep: true,
            dragStart: dragStart,
            dragEnd: dragEnd,
            dragLabel: "点击复制",
            boxes: boxes,
            summaryTitle: "实时 OCR 识别流",
            streamingLines: streamLines);

        byte[] streamT210 = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect, "群聊侧栏与消息实时识别", 3, 3, animationMs: 210,
            out _, out _,
            targetRect: targetRect,
            targetLabel: "OCR 识别区",
            statusText: "识别完成",
            showScanSweep: true,
            dragStart: dragStart,
            dragEnd: dragEnd,
            dragLabel: "点击复制",
            boxes: boxes,
            summaryTitle: "实时 OCR 识别流",
            streamingLines: streamLines);

        Assert.That(CountPixelDifferences(dragT2, streamT0), Is.GreaterThan(1500));
        Assert.That(CountPixelDifferences(streamT0, streamT210), Is.GreaterThan(500));

        string outDir = ResolveFrameProofDirectory();
        SaveAndVerifyPng(Path.Combine(outDir, "03_drag_trail_t099.png"), dragT1, w, h);
        SaveAndVerifyPng(Path.Combine(outDir, "04_streaming_ocr_t210.png"), streamT210, w, h);
    }

    [Test]
    public void ClickVisualOverlay_DualRippleProgressionAndWarningColorDiffer()
    {
        byte[] f1 = ClickVisualOverlay.RenderFlashFrameToBgra(320, 240, false, "点击聊天记录", 0.12, out int w, out int h);
        byte[] f2 = ClickVisualOverlay.RenderFlashFrameToBgra(320, 240, false, "点击聊天记录", 0.35, out _, out _);
        byte[] fWarn = ClickVisualOverlay.RenderFlashFrameToBgra(320, 240, true, "目标被遮挡", 0.35, out _, out _);

        Assert.That(w, Is.GreaterThan(128));
        Assert.That(h, Is.GreaterThanOrEqualTo(128));
        Assert.That(CountNonTransparentPixels(f1), Is.GreaterThan(600));
        Assert.That(CountPixelDifferences(f1, f2), Is.GreaterThan(200));
        Assert.That(CountPixelDifferences(f2, fWarn), Is.GreaterThan(400));

        string outDir = ResolveFrameProofDirectory();
        SaveAndVerifyPng(Path.Combine(outDir, "05_click_ripple_t035.png"), f2, w, h);
    }

    [Test]
    public void ScanOverlayApis_DisabledAndInvalidBounds_AreSafeFastNoOps()
    {
        OcrVisualOverlay.IsEnabled = false;
        ClickVisualOverlay.IsEnabled = false;

        OcrVisualOverlay.BeginScanSession(new RectInt32(100, 100, 640, 480), "Disabled", 1, 3);
        OcrVisualOverlay.UpdateScanTarget(new RectInt32(120, 120, 200, 140), "Target", "Status", true);
        OcrVisualOverlay.UpdateDragTrail(new PointInt32(150, 150), new PointInt32(150, 300), "Drag");
        OcrVisualOverlay.AppendRecognizedLines((OcrVisualBox[])[], "Summary", (string[])["Line 1"]);
        ClickVisualOverlay.FlashAt(200, 200, false, "Click");

        Assert.That(OcrVisualOverlay.IsVisible, Is.False);
        Assert.That(ClickVisualOverlay.IsVisible, Is.False);

        var sw = Stopwatch.StartNew();
        OcrVisualOverlay.HideAllOverlaysForCapture();
        sw.Stop();
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(50));

        OcrVisualOverlay.IsEnabled = true;
        OcrVisualOverlay.BeginScanSession(new RectInt32(0, 0, 0, 0), "Zero", 1, 3);
        OcrVisualOverlay.BeginScanSession(new RectInt32(100, 100, 4, 4), "Tiny", 1, 3);
        OcrVisualOverlay.UpdateScanTarget(new RectInt32(-500, -500, 0, 0), "Offscreen", "Status", true);
        OcrVisualOverlay.EndScanSession(0);

        Assert.That(OcrVisualOverlay.IsVisible, Is.False);
    }

    [Test]
    public async Task ScanOverlayApis_EmptyNullInputsAndFadeOut_HideCleanly()
    {
        OcrVisualOverlay.BeginScanSession(new RectInt32(140, 140, 500, 360), string.Empty, 0, 0);
        OcrVisualOverlay.UpdateScanTarget(new RectInt32(170, 180, 220, 140), string.Empty, string.Empty, false);
        OcrVisualOverlay.UpdateDragTrail(new PointInt32(220, 220), new PointInt32(220, 220), string.Empty);
        OcrVisualOverlay.AppendRecognizedLines([], string.Empty, []);
        OcrVisualOverlay.EndScanSession(100);

        await Task.Delay(260);
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);

        OcrVisualOverlay.EndScanSession(0);
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);
    }

    [Test]
    public async Task ScanOverlayApis_20ConcurrentThreads_NoDeadlockAndCleanTeardown()
    {
        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
        {
            OcrVisualOverlay.BeginScanSession(new RectInt32(120, 100, 620, 420), $"Stage-{i}", (i % 3) + 1, 3);
            OcrVisualOverlay.UpdateScanTarget(new RectInt32(160, 140, 280, 180), $"Target-{i}", "Scanning", true);
            OcrVisualOverlay.UpdateDragTrail(new PointInt32(200, 170), new PointInt32(200, 290), "Drag");
            OcrVisualOverlay.AppendRecognizedLines(
                (OcrVisualBox[])[new OcrVisualBox(180, 180, 180, 26, 1, $"Line-{i}", 0.96f, IsMatched: true)],
                "Stream",
                (string[])[$"Line-{i}"]);
            OcrVisualOverlay.HideAllOverlaysForCapture();
            OcrVisualOverlay.EndScanSession(0);
        })).ToArray();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Task.WhenAll(tasks).WaitAsync(cts.Token);

        OcrVisualOverlay.HideAllOverlaysForCapture();
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);
        Assert.That(ClickVisualOverlay.IsVisible, Is.False);
    }

    [Test]
    public async Task EndScanSession_ThenHideAllOverlaysForCapture_CollectsExpiredSessionAndPreventsResurrection()
    {
        var sessionField = typeof(OcrVisualOverlay).GetField("_scanSession", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var stateLockField = typeof(OcrVisualOverlay).GetField("StateLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.That(sessionField, Is.Not.Null);
        Assert.That(stateLockField, Is.Not.Null);
        object stateLock = stateLockField.GetValue(null)!;

        // 1. Begin a scan session with boxes + stage title, start fade-out, then hide for capture
        OcrVisualOverlay.BeginScanSession(new RectInt32(120, 100, 640, 440), "OLD_STALE_STAGE", 1, 3);
        OcrVisualOverlay.AppendRecognizedLines(
            (OcrVisualBox[])[new OcrVisualBox(150, 160, 200, 24, 1, "旧识别行", 0.96f, IsMatched: true)],
            "OLD_SUMMARY",
            (string[])["旧流式输出"]);
        OcrVisualOverlay.EndScanSession(80);
        await Task.Delay(15);
        OcrVisualOverlay.HideAllOverlaysForCapture();
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);

        // Wait past fade completion; OverlayLoop must collect the hidden expired session
        await Task.Delay(200);
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);
        lock (stateLock)
        {
            Assert.That(sessionField.GetValue(null), Is.Null, "Expired hidden scan session must be collected by OverlayLoop.");
        }

        // Calling UpdateScanTarget afterwards must start a fresh session rather than resurrecting OLD_STALE_STAGE
        OcrVisualOverlay.UpdateScanTarget(new RectInt32(200, 180, 220, 120), "新目标", "新状态", true);
        lock (stateLock)
        {
            object? current = sessionField.GetValue(null);
            Assert.That(current, Is.Not.Null);
            string? stageTitle = (string?)current!.GetType().GetField("StageTitle")!.GetValue(current);
            var boxes = (System.Collections.ICollection)current.GetType().GetField("Boxes")!.GetValue(current)!;
            var lines = (System.Collections.ICollection)current.GetType().GetField("StreamingLines")!.GetValue(current)!;
            Assert.That(stageTitle, Is.Not.EqualTo("OLD_STALE_STAGE"));
            Assert.That(boxes.Count, Is.EqualTo(0));
            Assert.That(lines.Count, Is.EqualTo(0));
        }

        // 2. Also verify immediate non-resurrection right after fade expiry even before OverlayLoop's wakeup
        OcrVisualOverlay.BeginScanSession(new RectInt32(120, 100, 640, 440), "STALE_FAST_RACE", 1, 3);
        OcrVisualOverlay.AppendRecognizedLines(
            (OcrVisualBox[])[new OcrVisualBox(150, 160, 200, 24, 1, "竞态旧行", 0.96f, IsMatched: true)],
            "STALE_SUMMARY",
            (string[])["竞态旧输出"]);
        OcrVisualOverlay.EndScanSession(60);
        await Task.Delay(10);
        OcrVisualOverlay.HideAllOverlaysForCapture();
        await Task.Delay(95);

        OcrVisualOverlay.UpdateScanTarget(new RectInt32(220, 200, 220, 120), "新目标2", "新状态2", true);
        lock (stateLock)
        {
            object? current = sessionField.GetValue(null);
            Assert.That(current, Is.Not.Null);
            string? stageTitle = (string?)current!.GetType().GetField("StageTitle")!.GetValue(current);
            var boxes = (System.Collections.ICollection)current.GetType().GetField("Boxes")!.GetValue(current)!;
            Assert.That(stageTitle, Is.Not.EqualTo("STALE_FAST_RACE"));
            Assert.That(boxes.Count, Is.EqualTo(0));
        }
    }

    [Test]
    public void Truncation_EmojiSurrogatePairs_NeverProduceUnpairedSurrogatesAndRenderNonZeroPixels()
    {
        string[] emojis = ["🚀", "🔥", "🏎️", "👨‍👩‍👧‍👦"];
        for (int i = 0; i <= 30; i++)
        {
            foreach (string emoji in emojis)
            {
                string sample = new string('测', i) + emoji + "后续文字";
                for (int max = 0; max <= 30; max++)
                {
                    string truncated = OcrVisualOverlay.TruncateText(sample, max);
                    Assert.That(HasUnpairedSurrogate(truncated), Is.False,
                        $"Unpaired surrogate detected for i={i}, max={max}, emoji={emoji}");
                }

                // Verify OcrVisualOverlay.RenderScanFrameToBgra renders non-zero bright text pixels
                // in the target pill region & streaming card when emoji straddles truncation boundaries
                var winRect = new RectInt32(100, 80, 720, 480);
                var targetRect = new RectInt32(140, 150, 360, 180);
                var boxes = new List<OcrVisualBox>
                {
                    new(160, 180, 220, 26, 1, sample, 0.97f, IsMatched: true, Tag: "群名" + emoji)
                };
                byte[] scanBgra = OcrVisualOverlay.RenderScanFrameToBgra(
                    winRect,
                    stageTitle: new string('群', i) + emoji + "识别阶段",
                    stepIndex: 1,
                    totalSteps: 3,
                    animationMs: 120,
                    out int dw,
                    out int dh,
                    targetRect: targetRect,
                    targetLabel: sample,
                    statusText: "状态" + emoji,
                    showScanSweep: false,
                    boxes: boxes,
                    summaryTitle: "四驱兄弟 🏎️ (4)",
                    streamingLines: (string[])[sample]);

                Assert.That(dw, Is.EqualTo(720));
                Assert.That(dh, Is.EqualTo(480));
                // Target pill sits right above targetRect: local y in [42..68], x in [40..320]
                int targetPillBrightPixels = CountBrightTextPixels(scanBgra, dw, dh, 58, 42, 320, 68);
                Assert.That(targetPillBrightPixels, Is.GreaterThan(25),
                    $"Expected rendered target label pixels for i={i}, emoji={emoji}");

                // ClickVisualOverlay.RenderFlashFrameToBgra: pill interior text starts at x=111, y in [55..72]
                string clickLabel = new string('点', i) + emoji + "点击按钮";
                byte[] clickBgra = ClickVisualOverlay.RenderFlashFrameToBgra(
                    320, 240, isWarning: false, label: clickLabel, progress: 0.25, out int cw, out int ch);
                int clickLabelBrightPixels = CountBrightTextPixels(clickBgra, cw, ch, 110, 55, 250, 72);
                Assert.That(clickLabelBrightPixels, Is.GreaterThan(30),
                    $"Expected rendered ClickVisualOverlay label pixels for i={i}, emoji={emoji}");
            }
        }
    }

    [Test]
    public void NarrowWindow_StreamingCardFitsByPixelWidthWithoutRightEdgeOverflow()
    {
        const int winW = 460;
        const int winH = 360;
        float cardW = Math.Clamp(winW * 0.43f, 220f, Math.Min(380f, winW - 20f)); // 220f
        float maxLineTextWidth = cardW - 40f; // 180f

        string longCjkLine = "客户张三：请核对本周交付清单与合同条款确认🏎️🔥🚀全部完成";
        using (var tf = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Normal))
        using (var font = new SKFont(tf, 11.5f) { Subpixel = true, Edging = SKFontEdging.Antialias })
        {
            string fitted = OcrVisualOverlay.TruncateToWidth(longCjkLine, font, maxLineTextWidth);
            Assert.That(HasUnpairedSurrogate(fitted), Is.False);
            Assert.That(font.MeasureText(fitted), Is.LessThanOrEqualTo(maxLineTextWidth + 0.5f));
            Assert.That(fitted.Length, Is.LessThan(longCjkLine.Length));
        }

        byte[] bgra = OcrVisualOverlay.RenderScanFrameToBgra(
            new RectInt32(100, 80, winW, winH),
            stageTitle: "窄窗口流式识别测试",
            stepIndex: 2,
            totalSteps: 3,
            animationMs: 0, // cursor ON
            out int w,
            out int h,
            summaryTitle: "实时识别流超长标题测试🏎️",
            streamingLines: (string[])[longCjkLine, "第二行：四驱兄弟 🏎️ (4) 确认无误"]);

        Assert.That(w, Is.EqualTo(winW));
        Assert.That(h, Is.EqualTo(winH));

        // Card sits at cardX = 460 - 220 - 12 = 228 .. 448, cardY = 360 - 86 - 12 = 262 .. 348
        int cardInteriorTextPixels = CountBrightTextPixels(bgra, w, h, 254, 296, 440, 344);
        Assert.That(cardInteriorTextPixels, Is.GreaterThan(40));

        // Rightmost 4px inner margin inside card (x=441..445) should remain clear of overflowing white text
        int overflowWhitePixels = CountPureWhiteTextPixels(bgra, w, h, 441, 296, 446, 344);
        Assert.That(overflowWhitePixels, Is.EqualTo(0));
    }

    [Test]
    public void RenderScanFrameToBgra_SideHudWithRightTargetRect_PlacesCardBesideTargetWithoutOverlap()
    {
        string[] sampleLines =
        [
            "大数据25 刘德康",
            "昵称: 世味煮成茶",
            "微信号: ldk13562865798",
            "地区: 山东 泰安",
            "来源: 通过扫一扫添加"
        ];

        var cases = new[]
        {
            (
                Name: "group_sidebar_right",
                WinRect: new RectInt32(100, 80, 1040, 720),
                TargetRect: new RectInt32(870, 136, 270, 664),
                ExpectCardLeftOfTarget: true,
                ProofFile: "06_side_hud_group_sidebar.png"
            ),
            (
                Name: "private_profile_card_overhang",
                WinRect: new RectInt32(100, 80, 1210, 720),
                TargetRect: new RectInt32(1010, 148, 300, 390),
                ExpectCardLeftOfTarget: true,
                ProofFile: "07_side_hud_profile_card.png"
            ),
            (
                Name: "left_target_card_on_right",
                WinRect: new RectInt32(100, 80, 960, 600),
                TargetRect: new RectInt32(120, 140, 280, 360),
                ExpectCardLeftOfTarget: false,
                ProofFile: "08_side_hud_left_target.png"
            )
        };

        string outDir = ResolveFrameProofDirectory();

        foreach (var c in cases)
        {
            byte[] baseline = OcrVisualOverlay.RenderScanFrameToBgra(
                c.WinRect,
                "侧栏与名片 OCR 识别",
                3, 3,
                animationMs: 260,
                out int w, out int h,
                targetRect: c.TargetRect,
                targetLabel: "目标信息面板",
                statusText: "OCR 已识别 5 项资料",
                showScanSweep: true,
                boxes: [],
                summaryTitle: null,
                streamingLines: []);

            byte[] withCard = OcrVisualOverlay.RenderScanFrameToBgra(
                c.WinRect,
                "侧栏与名片 OCR 识别",
                3, 3,
                animationMs: 260,
                out int w2, out int h2,
                targetRect: c.TargetRect,
                targetLabel: "目标信息面板",
                statusText: "OCR 已识别 5 项资料",
                showScanSweep: true,
                boxes: [],
                summaryTitle: "个人名片 OCR 识别",
                streamingLines: sampleLines);

            Assert.That(w2, Is.EqualTo(w));
            Assert.That(h2, Is.EqualTo(h));

            int roiLocalL = Math.Clamp(c.TargetRect.X - c.WinRect.X, 6, w - 24);
            int roiLocalT = Math.Clamp(c.TargetRect.Y - c.WinRect.Y, 6, h - 24);
            int roiLocalR = Math.Clamp(c.TargetRect.X + c.TargetRect.Width - c.WinRect.X, Math.Min(roiLocalL + 16, w - 6), w - 6);
            int roiLocalB = Math.Clamp(c.TargetRect.Y + c.TargetRect.Height - c.WinRect.Y, Math.Min(roiLocalT + 16, h - 6), h - 6);

            int diffInsideTarget = CountRegionPixelDifferences(
                baseline, withCard, w,
                roiLocalL + 8, roiLocalT + 8,
                Math.Max(1, roiLocalR - roiLocalL - 16),
                Math.Max(1, roiLocalB - roiLocalT - 16),
                tolerance: 8);
            Assert.That(diffInsideTarget, Is.EqualTo(0),
                $"Summary card overlapped scanRoi interior for case {c.Name} (diffInsideTarget={diffInsideTarget}).");

            int sideX = c.ExpectCardLeftOfTarget ? 10 : roiLocalR + 10;
            int sideW = c.ExpectCardLeftOfTarget ? Math.Max(1, roiLocalL - 20) : Math.Max(1, w - roiLocalR - 20);
            int diffOnExpectedSide = CountRegionPixelDifferences(
                baseline, withCard, w,
                sideX, 46, sideW, Math.Max(1, h - 56),
                tolerance: 8);
            Assert.That(diffOnExpectedSide, Is.GreaterThan(500),
                $"Expected side HUD card pixels on {(c.ExpectCardLeftOfTarget ? "left" : "right")} of scanRoi for {c.Name}, got {diffOnExpectedSide}.");

            SaveAndVerifyPng(Path.Combine(outDir, c.ProofFile), withCard, w, h);
        }
    }

    [Test]
    public void RenderScanFrameToBgra_TightAndOverhangChallengerLayouts_ZeroScanRoiInteriorOverlap()
    {
        string[] sampleLines =
        [
            "大数据25 刘德康",
            "昵称: 世味煮成茶",
            "微信号: ldk13562865798",
            "地区: 山东 泰安",
            "来源: 通过扫一扫添加"
        ];

        var cases = new[]
        {
            (
                Name: "4c_card_above_roi_nudged_by_target_pill",
                WinRect: new RectInt32(100, 80, 460, 520),
                TargetRect: new RectInt32(115, 284, 430, 200)
            ),
            (
                Name: "2_wide_overhang_narrow_left_right0",
                WinRect: new RectInt32(100, 80, 540, 540),
                TargetRect: new RectInt32(240, 130, 400, 360)
            ),
            (
                Name: "1_tiny_320x240_right_target",
                WinRect: new RectInt32(100, 80, 320, 240),
                TargetRect: new RectInt32(250, 140, 160, 170)
            )
        };

        foreach (var c in cases)
        {
            byte[] baseline = OcrVisualOverlay.RenderScanFrameToBgra(
                c.WinRect,
                "紧约束布局识别",
                3, 3,
                animationMs: 260,
                out int w, out int h,
                targetRect: c.TargetRect,
                targetLabel: "个人信息名片",
                statusText: "OCR 已识别 5 项资料",
                showScanSweep: true,
                boxes: [],
                summaryTitle: null,
                streamingLines: []);

            byte[] withCard = OcrVisualOverlay.RenderScanFrameToBgra(
                c.WinRect,
                "紧约束布局识别",
                3, 3,
                animationMs: 260,
                out int w2, out int h2,
                targetRect: c.TargetRect,
                targetLabel: "个人信息名片",
                statusText: "OCR 已识别 5 项资料",
                showScanSweep: true,
                boxes: [],
                summaryTitle: "个人名片 OCR 识别",
                streamingLines: sampleLines);

            Assert.That(w2, Is.EqualTo(w));
            Assert.That(h2, Is.EqualTo(h));

            int roiLocalL = Math.Clamp(c.TargetRect.X - c.WinRect.X, 6, w - 24);
            int roiLocalT = Math.Clamp(c.TargetRect.Y - c.WinRect.Y, 6, h - 24);
            int roiLocalR = Math.Clamp(c.TargetRect.X + c.TargetRect.Width - c.WinRect.X, Math.Min(roiLocalL + 16, w - 6), w - 6);
            int roiLocalB = Math.Clamp(c.TargetRect.Y + c.TargetRect.Height - c.WinRect.Y, Math.Min(roiLocalT + 16, h - 6), h - 6);

            int checkTop = Math.Max(44, roiLocalT + 6);
            int checkH = Math.Max(0, (roiLocalB - 6) - checkTop);
            int checkW = Math.Max(0, (roiLocalR - 6) - (roiLocalL + 6));
            int diffInsideTarget = checkW > 0 && checkH > 0
                ? CountRegionPixelDifferences(baseline, withCard, w, roiLocalL + 6, checkTop, checkW, checkH, tolerance: 8)
                : 0;
            Assert.That(diffInsideTarget, Is.EqualTo(0),
                $"Expected zero scanRoi interior overlap for {c.Name}, got {diffInsideTarget}.");

            int totalCardDiff = CountRegionPixelDifferences(baseline, withCard, w, 0, 44, w, h - 44, tolerance: 8);
            Assert.That(totalCardDiff, Is.GreaterThan(200),
                $"Expected streaming summary card to render in non-overlapping slot for {c.Name}.");
        }
    }

    [Test]
    public void NarrowWindow_TargetPillAndDragPill_TruncateAndClipWithoutRightEdgeOverflow()
    {
        foreach (var (winW, winH) in new[] { (460, 360), (240, 240) })
        {
            var winRect = new RectInt32(100, 80, winW, winH);
            var targetRect = new RectInt32(120, 150, winW - 40, winH - 100);
            var dragStart = new PointInt32(100 + winW / 2, 165);
            var dragEnd = new PointInt32(100 + winW / 2, 80 + winH - 35);

            byte[] bgra = OcrVisualOverlay.RenderScanFrameToBgra(
                winRect,
                stageTitle: "窄窗口气泡防溢出验证",
                stepIndex: 2,
                totalSteps: 3,
                animationMs: 120,
                out int w,
                out int h,
                targetRect: targetRect,
                targetLabel: "超长目标区域标签名称确认🏎️🔥🚀",
                statusText: "超长状态描述信息持续扫描识别中🎯",
                showScanSweep: false,
                dragStart: dragStart,
                dragEnd: dragEnd,
                dragLabel: "超长拖拽动作标签下拉全选全部消息🔥");

            Assert.That(w, Is.EqualTo(winW));
            Assert.That(h, Is.EqualTo(winH));
            Assert.That(CountNonTransparentPixels(bgra), Is.GreaterThan(500));

            // Pills are clamped inside [6 .. winW - 6] with text truncated to (winW - 44) and clipped to [Left+4 .. Right-4].
            // Check that no rendered pill text (white target label or mint status/drag label) overflows into
            // the rightmost 11px edge [winW - 11 .. winW] across the pill vertical band [40 .. winH - 24].
            int pillTextOverflow = CountPillTextPixels(bgra, w, h, w - 11, 40, w, h - 24);
            Assert.That(pillTextOverflow, Is.EqualTo(0),
                $"Expected zero TargetPill/DragPill text overflow on narrow {winW}x{winH} window.");

            // Verify truncated text pixels actually rendered inside the pill interior
            int interiorTextPixels = CountPillTextPixels(bgra, w, h, 20, 42, w - 12, h - 24);
            Assert.That(interiorTextPixels, Is.GreaterThan(25),
                $"Expected rendered TargetPill/DragPill text inside {winW}x{winH} window.");
        }
    }

    [Test]
    public async Task MidSession_IsEnabledFalse_DismissesBothOverlaysWithin150Ms()
    {
        OcrVisualOverlay.BeginScanSession(new RectInt32(140, 120, 620, 420), "即时关闭测试", 1, 3);
        OcrVisualOverlay.UpdateScanTarget(new RectInt32(180, 160, 260, 160), "目标区域", "扫描中", true);
        ClickVisualOverlay.FlashAt(280, 220, false, "点击测试");

        var waitSw = Stopwatch.StartNew();
        while (waitSw.ElapsedMilliseconds < 600 && (!OcrVisualOverlay.IsVisible || !ClickVisualOverlay.IsVisible))
        {
            await Task.Delay(15);
        }

        Assert.That(OcrVisualOverlay.IsVisible, Is.True, "Expected OcrVisualOverlay to become visible before disabling.");
        Assert.That(ClickVisualOverlay.IsVisible, Is.True, "Expected ClickVisualOverlay to become visible before disabling.");

        var dismissSw = Stopwatch.StartNew();
        OcrVisualOverlay.IsEnabled = false;
        ClickVisualOverlay.IsEnabled = false;

        while (dismissSw.ElapsedMilliseconds < 150 && (OcrVisualOverlay.IsVisible || ClickVisualOverlay.IsVisible))
        {
            await Task.Delay(10);
        }
        dismissSw.Stop();

        Assert.That(OcrVisualOverlay.IsVisible, Is.False, $"OcrVisualOverlay remained visible after IsEnabled=false ({dismissSw.ElapsedMilliseconds}ms).");
        Assert.That(ClickVisualOverlay.IsVisible, Is.False, $"ClickVisualOverlay remained visible after IsEnabled=false ({dismissSw.ElapsedMilliseconds}ms).");
        Assert.That(dismissSw.ElapsedMilliseconds, Is.LessThan(150));
    }

    [Test]
    public void LegacyHud_LongStageLabelWithEmoji_ClampsWithinWindowBounds()
    {
        var crop = new Win32WindowHelper.RECT { Left = 100, Top = 100, Right = 320, Bottom = 220 };
        var ocr = new OcrRecognitionResult
        {
            ImageWidth = 220,
            ImageHeight = 120,
            ElapsedMilliseconds = 45,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "四驱兄弟 🏎️ (4)", Confidence = 0.98f, Bounds = new PixelRect(16, 20, 140, 24) }
            ]
        };

        string longStage = new string('微', 18) + "🏎️" + new string('信', 60) + "🚀";
        byte[] bgra = OcrVisualOverlay.RenderLegacyFrameToBgra(
            crop, ocr, longStage, animationMs: 60, out int w, out int h,
            verdictText: "已命中目标🔥", tone: OcrVisualTone.Success);

        Assert.That(w, Is.GreaterThanOrEqualTo(220));
        Assert.That(h, Is.GreaterThanOrEqualTo(120));
        Assert.That(CountNonTransparentPixels(bgra), Is.GreaterThan(1000));
        // Top stage HUD bar sits in y in [10..42]
        Assert.That(CountBrightTextPixels(bgra, w, h, 20, 10, w - 6, 40), Is.GreaterThan(40));
    }

    [Test]
    public void HideAllOverlaysForCapture_FirstFrameRaceStress_NeverLeavesVisibleOverlay()
    {
        for (int i = 0; i < 40; i++)
        {
            OcrVisualOverlay.BeginScanSession(new RectInt32(120, 100, 560, 380), $"Race-{i}", 1, 3);
            ClickVisualOverlay.FlashAt(260, 220, false, $"Click-{i}");
            if ((i % 3) == 1) Thread.Sleep(1);
            if ((i % 3) == 2) Thread.Sleep(3);

            OcrVisualOverlay.HideAllOverlaysForCapture();
            Assert.That(OcrVisualOverlay.IsVisible, Is.False, $"OcrVisualOverlay leaked visibility on iteration {i}.");
            Assert.That(ClickVisualOverlay.IsVisible, Is.False, $"ClickVisualOverlay leaked visibility on iteration {i}.");
        }
    }

    [Test]
    public async Task HideAllOverlaysForCapture_HidesClickOverlayEvenWhenOcrDisabled()
    {
        OcrVisualOverlay.IsEnabled = false;
        ClickVisualOverlay.IsEnabled = true;

        ClickVisualOverlay.FlashAt(280, 220, false, "ClickOnly");
        await Task.Delay(80);

        OcrVisualOverlay.HideAllOverlaysForCapture();
        Assert.That(ClickVisualOverlay.IsVisible, Is.False);
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);
    }

    [Test]
    public async Task InteractiveDesktop_VerifiesLayeredClickThroughWindowFlags()
    {
        if (!WindowsSessionGuard.CheckInteractiveStatus().IsInteractive)
        {
            Assert.Pass("Non-interactive desktop; offscreen SkiaSharp tests already verified frame output.");
            return;
        }

        OcrVisualOverlay.BeginScanSession(new RectInt32(160, 120, 640, 440), "交互样式校验", 1, 3);
        OcrVisualOverlay.UpdateScanTarget(new RectInt32(200, 170, 320, 180), "目标区域", "正在扫描", true);
        ClickVisualOverlay.FlashAt(320, 260, false, "点击目标");
        await Task.Delay(160);

        var ocrHwnds = FindVisibleWindowsByClass("WeixinOrcOcrHudOverlayClass");
        var clickHwnds = FindVisibleWindowsByClass("WeixinOrcClickOverlayClass");

        Assert.That(ocrHwnds, Is.Not.Empty, "Expected visible WeixinOrcOcrHudOverlayClass window.");
        Assert.That(clickHwnds, Is.Not.Empty, "Expected visible WeixinOrcClickOverlayClass window.");

        uint required = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
        foreach (nint hwnd in ocrHwnds.Concat(clickHwnds))
        {
            uint exStyle = unchecked((uint)GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64());
            Assert.That(exStyle & required, Is.EqualTo(required), $"Window 0x{hwnd:X} missing click-through topmost no-activate flags.");
        }

        OcrVisualOverlay.HideAllOverlaysForCapture();
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);
        Assert.That(ClickVisualOverlay.IsVisible, Is.False);
    }

    [Test]
    public void RenderScanFrameToBgra_NullElementsInBoxesAndStreamingLines_FilteredCleanlyWithoutThrow()
    {
        var winRect = new RectInt32(100, 80, 720, 480);
        var boxesWithNull = new List<OcrVisualBox>
        {
            null!,
            new(160, 180, 220, 26, 1, "有效识别行", 0.96f, IsMatched: true, Tag: "命中"),
            null!
        };
        string[] linesWithNull = [null!, "   ", "有效流式文本"];

        byte[] bgraMixed = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect,
            stageTitle: "空元素过滤测试",
            stepIndex: 1,
            totalSteps: 3,
            animationMs: 120,
            out int w1,
            out int h1,
            targetRect: new RectInt32(140, 140, 360, 200),
            targetLabel: "目标",
            statusText: "扫描中",
            showScanSweep: true,
            boxes: boxesWithNull,
            summaryTitle: "识别流",
            streamingLines: linesWithNull);

        Assert.That(w1, Is.EqualTo(720));
        Assert.That(h1, Is.EqualTo(480));
        Assert.That(CountNonTransparentPixels(bgraMixed), Is.GreaterThan(500));

        byte[] bgraAllNull = OcrVisualOverlay.RenderScanFrameToBgra(
            winRect,
            stageTitle: "全空元素测试",
            stepIndex: 1,
            totalSteps: 1,
            animationMs: 60,
            out int w2,
            out int h2,
            boxes: (OcrVisualBox[])[null!],
            summaryTitle: "识别流",
            streamingLines: (string[])[null!, ""]);

        Assert.That(w2, Is.EqualTo(720));
        Assert.That(h2, Is.EqualTo(480));
        Assert.That(CountNonTransparentPixels(bgraAllNull), Is.GreaterThan(500));
    }

    [Test]
    public void RenderScanFrameToBgra_NarrowWindowWidthsAndHeights_WithStreamingContent_DoesNotThrow()
    {
        var boxes = new List<OcrVisualBox>
        {
            new(130, 150, 80, 22, 1, "复制", 0.99f, IsMatched: true, Tag: "目标")
        };
        string[] lines = ["客户消息第一行", "客服回复第二行"];

        foreach (int narrowW in new[] { 0, 64, 180, 200, 239, 240 })
        {
            byte[] bgra = OcrVisualOverlay.RenderScanFrameToBgra(
                new RectInt32(0, 0, narrowW, 120),
                stageTitle: "窄宽度流式测试",
                stepIndex: 1,
                totalSteps: 3,
                animationMs: 250,
                out int w,
                out int h,
                targetRect: new RectInt32(10, 48, Math.Max(8, narrowW - 20), 44),
                targetLabel: "目标",
                statusText: "扫描中",
                showScanSweep: true,
                dragStart: new PointInt32(20, 60),
                dragEnd: new PointInt32(40, 100),
                dragLabel: "拖拽",
                boxes: boxes,
                summaryTitle: "实时识别流",
                streamingLines: lines);

            int expectedW = Math.Clamp(narrowW, 64, 3840);
            Assert.That(w, Is.EqualTo(expectedW));
            Assert.That(h, Is.EqualTo(120));
            Assert.That(bgra.Length, Is.EqualTo(expectedW * 120 * 4));
            Assert.That(CountNonTransparentPixels(bgra), Is.GreaterThan(100));
        }

        foreach (int narrowH in new[] { 0, 64, 100, 106, 120, 200 })
        {
            foreach (int testW in new[] { 200, 300 })
            {
                byte[] bgra = OcrVisualOverlay.RenderScanFrameToBgra(
                    new RectInt32(0, 0, testW, narrowH),
                    stageTitle: "窄高度流式测试",
                    stepIndex: 2,
                    totalSteps: 3,
                    animationMs: 180,
                    out int w,
                    out int h,
                    targetRect: new RectInt32(12, 40, 160, 44),
                    targetLabel: "按钮",
                    statusText: "识别中",
                    showScanSweep: true,
                    boxes: boxes,
                    summaryTitle: "实时识别流",
                    streamingLines: lines);

                int expectedH = Math.Clamp(narrowH, 64, 2160);
                Assert.That(w, Is.EqualTo(testW));
                Assert.That(h, Is.EqualTo(expectedH));
                Assert.That(bgra.Length, Is.EqualTo(testW * expectedH * 4));
                Assert.That(CountNonTransparentPixels(bgra), Is.GreaterThan(100));
            }
        }
    }

    [Test]
    public async Task OverlayLoop_ConcurrentSmallTarget200x44_AppendLinesAndEndSession_DoesNotCrashProcess()
    {
        var boxes = new List<OcrVisualBox>
        {
            new(130, 148, 90, 24, 1, "复制按钮", 0.98f, IsMatched: true, Tag: "命中")
        };
        string[] lines = ["第一行识别文本", "第二行识别文本"];

        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            for (int iter = 0; iter < 15; iter++)
            {
                OcrVisualOverlay.UpdateScanTarget(
                    new RectInt32(120, 140, 200, 44),
                    $"小目标-{i}",
                    "扫描中",
                    showScanSweep: true);
                OcrVisualOverlay.AppendRecognizedLines(boxes, "识别流", lines);
                if ((iter % 3) == 0)
                {
                    OcrVisualOverlay.EndScanSession(0);
                }
            }
        })).ToArray();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Task.WhenAll(tasks).WaitAsync(cts.Token);

        OcrVisualOverlay.EndScanSession(0);
        OcrVisualOverlay.HideAllOverlaysForCapture();
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);

        // Verify background OverlayLoop thread remained alive and responsive
        OcrVisualOverlay.BeginScanSession(new RectInt32(120, 120, 400, 280), "存活校验", 1, 1);
        await Task.Delay(60);
        OcrVisualOverlay.EndScanSession(0);
        OcrVisualOverlay.HideAllOverlaysForCapture();
        Assert.That(OcrVisualOverlay.IsVisible, Is.False);
    }

    private string ResolveFrameProofDirectory()
    {
        string? envDir = Environment.GetEnvironmentVariable("WEIXINORC_OVERLAY_FRAME_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            Directory.CreateDirectory(envDir);
            return envDir;
        }

        _ephemeralFrameDir ??= Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "r3_overlay_frames_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_ephemeralFrameDir);
        return _ephemeralFrameDir;
    }

    private static void SaveAndVerifyPng(string path, byte[] bgra, int width, int height)
    {
        byte[] png = OcrVisualOverlay.EncodeBgraToPng(bgra, width, height);
        Assert.That(png.Length, Is.GreaterThan(1024), $"Encoded PNG too small for {path}");
        Assert.That(png[0], Is.EqualTo(0x89));
        Assert.That(png[1], Is.EqualTo(0x50));
        Assert.That(png[2], Is.EqualTo(0x4E));
        Assert.That(png[3], Is.EqualTo(0x47));
        File.WriteAllBytes(path, png);
    }

    private static bool HasUnpairedSurrogate(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                {
                    return true;
                }
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }
        return false;
    }

    private static int CountBrightTextPixels(byte[] bgra, int width, int height, int x0, int y0, int x1, int y1)
    {
        int lx0 = Math.Clamp(x0, 0, width);
        int lx1 = Math.Clamp(x1, 0, width);
        int ly0 = Math.Clamp(y0, 0, height);
        int ly1 = Math.Clamp(y1, 0, height);
        int count = 0;
        for (int y = ly0; y < ly1; y++)
        {
            int rowOffset = y * width * 4;
            for (int x = lx0; x < lx1; x++)
            {
                int idx = rowOffset + x * 4;
                byte b = bgra[idx];
                byte g = bgra[idx + 1];
                byte r = bgra[idx + 2];
                byte a = bgra[idx + 3];
                if (a > 120 && (r > 130 || g > 130 || b > 130))
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static int CountPureWhiteTextPixels(byte[] bgra, int width, int height, int x0, int y0, int x1, int y1)
    {
        int lx0 = Math.Clamp(x0, 0, width);
        int lx1 = Math.Clamp(x1, 0, width);
        int ly0 = Math.Clamp(y0, 0, height);
        int ly1 = Math.Clamp(y1, 0, height);
        int count = 0;
        for (int y = ly0; y < ly1; y++)
        {
            int rowOffset = y * width * 4;
            for (int x = lx0; x < lx1; x++)
            {
                int idx = rowOffset + x * 4;
                byte b = bgra[idx];
                byte g = bgra[idx + 1];
                byte r = bgra[idx + 2];
                byte a = bgra[idx + 3];
                if (a > 180 && r > 200 && g > 200 && b > 200)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static int CountPillTextPixels(byte[] bgra, int width, int height, int x0, int y0, int x1, int y1)
    {
        int lx0 = Math.Clamp(x0, 0, width);
        int lx1 = Math.Clamp(x1, 0, width);
        int ly0 = Math.Clamp(y0, 0, height);
        int ly1 = Math.Clamp(y1, 0, height);
        int count = 0;
        for (int y = ly0; y < ly1; y++)
        {
            int rowOffset = y * width * 4;
            for (int x = lx0; x < lx1; x++)
            {
                int idx = rowOffset + x * 4;
                byte b = bgra[idx];
                byte g = bgra[idx + 1];
                byte r = bgra[idx + 2];
                byte a = bgra[idx + 3];
                if (a > 140 && (r > 200 || (g > 200 && b > 160)))
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static int CountNonTransparentPixels(byte[] bgra)
    {
        int count = 0;
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] > 8) count++;
        }
        return count;
    }

    private static int CountPixelDifferences(byte[] a, byte[] b, int tolerance = 8)
    {
        int len = Math.Min(a.Length, b.Length);
        int diffs = 0;
        for (int i = 0; i + 3 < len; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > tolerance ||
                Math.Abs(a[i + 1] - b[i + 1]) > tolerance ||
                Math.Abs(a[i + 2] - b[i + 2]) > tolerance ||
                Math.Abs(a[i + 3] - b[i + 3]) > tolerance)
            {
                diffs++;
            }
        }
        return diffs;
    }

    private static int CountRegionPixelDifferences(
        byte[] a, byte[] b, int width, int rx, int ry, int rw, int rh, int tolerance = 8)
    {
        int diffs = 0;
        int maxY = ry + rh;
        int maxX = rx + rw;
        for (int y = Math.Max(0, ry); y < maxY; y++)
        {
            for (int x = Math.Max(0, rx); x < maxX; x++)
            {
                int idx = (y * width + x) * 4;
                if (idx + 3 >= a.Length || idx + 3 >= b.Length) continue;
                if (Math.Abs(a[idx] - b[idx]) > tolerance ||
                    Math.Abs(a[idx + 1] - b[idx + 1]) > tolerance ||
                    Math.Abs(a[idx + 2] - b[idx + 2]) > tolerance ||
                    Math.Abs(a[idx + 3] - b[idx + 3]) > tolerance)
                {
                    diffs++;
                }
            }
        }
        return diffs;
    }

    private static List<nint> FindVisibleWindowsByClass(string className)
    {
        var result = new List<nint>();
        _ = EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var sb = new StringBuilder(128);
            _ = GetClassName(hwnd, sb, sb.Capacity);
            if (string.Equals(sb.ToString(), className, StringComparison.Ordinal))
            {
                result.Add(hwnd);
            }
            return true;
        }, nint.Zero);
        return result;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hwnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int nIndex);
}
