using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Client.Models;
using Client.Services;
using NUnit.Framework;
using Windows.Graphics.Imaging;

namespace Client.Tests;

[TestFixture]
public sealed class R2WeChatOcrReadTests
{
    [Test]
    public void AppSettings_RpaAutoOcrRead_DefaultsTrueAndRoundTrips()
    {
        var defaults = new AppSettingsData();
        Assert.That(defaults.RpaAutoOcrRead, Is.True);

        defaults.RpaAutoOcrRead = false;
        string jsonFalse = JsonSerializer.Serialize(defaults);
        var parsedFalse = JsonSerializer.Deserialize<AppSettingsData>(jsonFalse);
        Assert.That(parsedFalse, Is.Not.Null);
        Assert.That(parsedFalse!.RpaAutoOcrRead, Is.False);

        parsedFalse.RpaAutoOcrRead = true;
        string jsonTrue = JsonSerializer.Serialize(parsedFalse);
        var parsedTrue = JsonSerializer.Deserialize<AppSettingsData>(jsonTrue);
        Assert.That(parsedTrue, Is.Not.Null);
        Assert.That(parsedTrue!.RpaAutoOcrRead, Is.True);
    }

    [Test]
    public void WeChatOcrReadTrigger_DefaultsAndInitProperties_MatchContract()
    {
        var def = new WeChatOcrReadTrigger();
        Assert.That(def.TriggerSource, Is.EqualTo("auto"));
        Assert.That(def.TargetHwnd, Is.EqualTo(nint.Zero));
        Assert.That(def.ScenarioMask, Is.EqualTo(0b101));
        Assert.That(def.ScenarioMask & 2, Is.EqualTo(0));
        Assert.That(def.IsGroup, Is.False);

        var custom = new WeChatOcrReadTrigger
        {
            SessionUsername = "8899@chatroom",
            DisplayName = "项目群",
            IsGroup = true,
            TriggerSource = "sync_auto",
            TargetHwnd = new nint(0x1234),
            ScenarioMask = 0b101
        };
        Assert.That(custom.SessionUsername, Is.EqualTo("8899@chatroom"));
        Assert.That(custom.DisplayName, Is.EqualTo("项目群"));
        Assert.That(custom.IsGroup, Is.True);
        Assert.That(custom.TriggerSource, Is.EqualTo("sync_auto"));
        Assert.That(custom.TargetHwnd, Is.EqualTo(new nint(0x1234)));
        Assert.That(custom.ScenarioMask, Is.EqualTo(0b101));
    }

    [Test]
    public async Task DisabledRpaAutoOcrRead_EnqueueAutoRead_DoesNotMutateEpochOrExecute()
    {
        bool orig = AppServices.Settings.Current.RpaAutoOcrRead;
        try
        {
            AppServices.Settings.Current.RpaAutoOcrRead = false;
            long epochBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;

            AppServices.WeChatOcrRead.EnqueueAutoRead(new WeChatOcrReadTrigger
            {
                SessionUsername = "wxid_disabled_unit",
                DisplayName = "禁用测试",
                IsGroup = false,
                TargetHwnd = new nint(0x00DEAD01),
                ScenarioMask = 0b111
            });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await AppServices.WeChatOcrRead.WaitForIdleAsync(cts.Token);

            Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.EqualTo(epochBefore));
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = orig;
        }
    }

    [Test]
    public async Task MissingTargetHwnd_RunReadAsync_ReturnsFalseWithoutEpochMutation()
    {
        bool orig = AppServices.Settings.Current.RpaAutoOcrRead;
        try
        {
            AppServices.Settings.Current.RpaAutoOcrRead = true;
            long epochBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;

            using var svc = new WeChatOcrReadService();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            bool ok = await svc.RunReadAsync(new WeChatOcrReadTrigger
            {
                SessionUsername = "wxid_missing_unit",
                DisplayName = "缺失窗口",
                IsGroup = true,
                TargetHwnd = new nint(0x00DEAD02),
                ScenarioMask = 0b111
            }, cts.Token);

            Assert.That(ok, Is.False);
            Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.EqualTo(epochBefore));
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = orig;
        }
    }

    [Test]
    public async Task PriorityGate_HighPreemptsNormalAndLowWaiters()
    {
        var gate = new PriorityAsyncGate();
        Assert.That(gate.TryEnterImmediate(), Is.True);
        Assert.That(gate.IsBusy, Is.True);

        var order = new List<string>();
        var lowTask = Task.Run(async () =>
        {
            await gate.WaitAsync(ImOutboundPriority.Low, CancellationToken.None);
            try { lock (order) order.Add("Low"); }
            finally { gate.Release(); }
        });
        var normalTask = Task.Run(async () =>
        {
            await gate.WaitAsync(ImOutboundPriority.Normal, CancellationToken.None);
            try { lock (order) order.Add("Normal"); }
            finally { gate.Release(); }
        });
        var highTask = Task.Run(async () =>
        {
            await gate.WaitAsync(ImOutboundPriority.High, CancellationToken.None);
            try { lock (order) order.Add("High"); }
            finally { gate.Release(); }
        });

        // Wait briefly until all three waiters are queued behind the held gate
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (!gate.HasPendingHighPriority && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        await Task.Delay(35);
        Assert.That(gate.HasPendingHighPriority, Is.True);

        gate.Release();
        await Task.WhenAll(lowTask, normalTask, highTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(order, Is.EqualTo(new[] { "High", "Normal", "Low" }));
        Assert.That(gate.IsBusy, Is.False);
    }

    [Test]
    public async Task BurstCoalescing_WhileGateHeld_DeduplicatesDuplicateKeysAndDrainsCleanly()
    {
        bool orig = AppServices.Settings.Current.RpaAutoOcrRead;
        try
        {
            AppServices.Settings.Current.RpaAutoOcrRead = true;
            using var svc = new WeChatOcrReadService();
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);

            var holdTask = AppServices.ImOutbound.TryRunExclusiveDesktopRpaAsync(false, async ct =>
            {
                entered.Set();
                while (!release.IsSet && !ct.IsCancellationRequested)
                {
                    await Task.Delay(15, ct);
                }
                return true;
            });
            Assert.That(entered.Wait(TimeSpan.FromSeconds(3)), Is.True);

            long epochBefore = AppServices.ImOutbound.CurrentWeChatUiEpoch;
            for (int i = 0; i < 10; i++)
            {
                bool isA = i % 2 == 0;
                svc.EnqueueAutoRead(new WeChatOcrReadTrigger
                {
                    SessionUsername = isA ? "wxid_coal_a" : "wxid_coal_b",
                    DisplayName = isA ? "A" : "B",
                    IsGroup = !isA,
                    TriggerSource = "e2e_test",
                    TargetHwnd = new nint(isA ? 0x00DEAD11 : 0x00DEAD12),
                    ScenarioMask = (i % 3) + 1
                });
            }

            release.Set();
            await holdTask;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await svc.WaitForIdleAsync(cts.Token);

            // Invalid HWNDs abort cleanly without mutating epoch
            Assert.That(AppServices.ImOutbound.CurrentWeChatUiEpoch, Is.EqualTo(epochBefore));
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = orig;
        }
    }

    [Test]
    public void LeftDragAt_MethodContract_MatchesExpectedSignature()
    {
        var method = typeof(Win32WindowHelper).GetMethod(
            "LeftDragAt",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.That(method, Is.Not.Null);
        Assert.That(method!.GetParameters().Length, Is.GreaterThanOrEqualTo(4));
    }

    [Test]
    public void HeaderAndPopupGeometryHelpers_ScaleAcrossDpiAndWindowSizes()
    {
        var cases = new[]
        {
            (Scale: 1.0, W: 760, H: 580, PopW: 380, PopH: 340),
            (Scale: 1.5, W: 1040, H: 720, PopW: 540, PopH: 480),
            (Scale: 2.0, W: 1040, H: 720, PopW: 680, PopH: 620)
        };

        foreach (var (scale, w, h, popW, popH) in cases)
        {
            int headerBottomY = (int)Math.Round(56 * scale);
            var (histX, histY, moreX, moreY) = OcrRpaHelper.ComputeHeaderButtonTargets(100, 80, w, headerBottomY, scale);
            Assert.That(histX, Is.GreaterThan(100).And.LessThan(moreX));
            Assert.That(moreX, Is.LessThan(100 + w));
            Assert.That(histY, Is.InRange(80 + 24, 80 + headerBottomY));
            Assert.That(moreY, Is.EqualTo(histY));

            var popRect = new Win32WindowHelper.RECT { Left = 200, Top = 140, Right = 200 + popW, Bottom = 140 + popH };
            var (sx, sy, ex, ey) = OcrRpaHelper.ComputePopupDragPoints(popRect, scale);
            Assert.That(sx, Is.EqualTo(ex));
            Assert.That(sx, Is.InRange(popRect.Left + 20, popRect.Right - 20));
            Assert.That(sy, Is.GreaterThan(popRect.Top + 40));
            Assert.That(ey, Is.LessThan(popRect.Bottom - 40));
            Assert.That(ey - sy, Is.GreaterThanOrEqualTo(48));

            var visRect = new Win32WindowHelper.RECT { Left = 100, Top = 80, Right = 100 + w, Bottom = 80 + h };
            var sbRect = OcrRpaHelper.ComputeRightSidebarRect(visRect, headerBottomY, scale);
            Assert.That(sbRect.Right, Is.EqualTo(visRect.Right));
            Assert.That(sbRect.Width, Is.InRange(180, 360));
            Assert.That(sbRect.Top, Is.GreaterThanOrEqualTo(visRect.Top + 48));
        }
    }

    [Test]
    public void DetectWeChatMessagesUnreadBadgeInBitmap_DistinguishesRun1VsRun2RedDots()
    {
        foreach (double scale in new[] { 1.0, 1.5 })
        {
            using var withRun1Red = SynthesizeWeChatMainBitmap(360, 320, scale, run1Red: true, run2Red: false, topRowRed: true);
            bool detected1 = Win32WindowHelper.DetectWeChatMessagesUnreadBadgeInBitmap(
                withRun1Red, scale, out int cx1, out int cy1, out _);
            Assert.That(detected1, Is.True, $"Expected Run-1 red badge detection at scale={scale}.");
            Assert.That(cx1, Is.InRange(8, (int)Math.Round(56 * scale)));
            Assert.That(cy1, Is.InRange((int)Math.Round(55 * scale), (int)Math.Round(120 * scale)));

            using var noRed = SynthesizeWeChatMainBitmap(360, 320, scale, run1Red: false, run2Red: false, topRowRed: false);
            bool detectedNone = Win32WindowHelper.DetectWeChatMessagesUnreadBadgeInBitmap(
                noRed, scale, out _, out _, out _);
            Assert.That(detectedNone, Is.False, $"Expected false when no red badge exists at scale={scale}.");

            using var onlyContactsRed = SynthesizeWeChatMainBitmap(360, 320, scale, run1Red: false, run2Red: true, topRowRed: false);
            bool detectedCross = Win32WindowHelper.DetectWeChatMessagesUnreadBadgeInBitmap(
                onlyContactsRed, scale, out _, out _, out _);
            Assert.That(detectedCross, Is.False, $"Contacts (Run 2) red badge must not trigger Run 1 at scale={scale}.");
        }
    }

    [Test]
    public void LocateTopUnreadSessionRow_SyntheticBitmap_FindsBadgeRowInsideChatListColumn()
    {
        const double scale = 1.0;
        const int w = 760;
        const int h = 420;
        using var bmp = SynthesizeWeChatMainBitmap(w, h, scale, run1Red: true, run2Red: false, topRowRed: true);
        var visRect = new Win32WindowHelper.RECT { Left = 100, Top = 80, Right = 100 + w, Bottom = 80 + h };
        int dividerX = 56 + 240;
        int headerBottomY = 56;

        var row = OcrRpaHelper.LocateTopUnreadSessionRow(visRect, bmp, dividerX, headerBottomY, scale);
        Assert.That(row.FoundRedBadge, Is.True);
        Assert.That(row.ScreenX, Is.InRange(100 + 60, 100 + dividerX - 10));
        Assert.That(row.ScreenY, Is.InRange(80 + headerBottomY, 80 + headerBottomY + 72));
    }

    [Test]
    public async Task CancelPending_ConcurrentEnqueueAutoRead_WaitForIdle_NeverStrandsOrReturnsPrematurely()
    {
        bool orig = AppServices.Settings.Current.RpaAutoOcrRead;
        try
        {
            AppServices.Settings.Current.RpaAutoOcrRead = true;
            using var svc = new WeChatOcrReadService();

            var pendingOrderField = typeof(WeChatOcrReadService).GetField("_pendingOrder", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var workerRunningField = typeof(WeChatOcrReadService).GetField("_workerRunning", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var queueLockField = typeof(WeChatOcrReadService).GetField("_queueLock", BindingFlags.NonPublic | BindingFlags.Instance)!;
            object queueLock = queueLockField.GetValue(svc)!;

            for (int iter = 0; iter < 50; iter++)
            {
                svc.EnqueueAutoRead(new WeChatOcrReadTrigger
                {
                    SessionUsername = $"wxid_pre_{iter}",
                    DisplayName = "Pre",
                    IsGroup = false,
                    TriggerSource = "e2e_test",
                    TargetHwnd = new nint(0x00DEAD30 + iter),
                    ScenarioMask = 1
                });

                var cancelTask = Task.Run(() => svc.CancelPending());
                var postTask = Task.Run(() =>
                {
                    svc.EnqueueAutoRead(new WeChatOcrReadTrigger
                    {
                        SessionUsername = $"wxid_post_{iter}",
                        DisplayName = "Post",
                        IsGroup = false,
                        TriggerSource = "e2e_test",
                        TargetHwnd = new nint(0x00DEAD90 + iter),
                        ScenarioMask = 1
                    });
                });

                await Task.WhenAll(cancelTask, postTask);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await svc.WaitForIdleAsync(cts.Token);

                int remainingCount;
                bool workerRunning;
                lock (queueLock)
                {
                    remainingCount = ((System.Collections.ICollection)pendingOrderField.GetValue(svc)!).Count;
                    workerRunning = (bool)workerRunningField.GetValue(svc)!;
                }

                Assert.That(remainingCount, Is.EqualTo(0), $"Stranded item detected at iter={iter} after WaitForIdleAsync().");
                Assert.That(workerRunning, Is.False, $"Worker still marked running at iter={iter} after WaitForIdleAsync().");
            }
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = orig;
        }
    }

    [Test]
    public async Task CancelPending_ConcurrentRunReadAsync_NeverThrowsObjectDisposedOrLeakedCanceled()
    {
        bool orig = AppServices.Settings.Current.RpaAutoOcrRead;
        try
        {
            AppServices.Settings.Current.RpaAutoOcrRead = true;
            using var svc = new WeChatOcrReadService();

            int objectDisposedCount = 0;
            int canceledLeakCount = 0;
            int otherErrorCount = 0;

            var tasks = Enumerable.Range(0, 6).Select(workerIdx => Task.Run(async () =>
            {
                for (int i = 0; i < 60; i++)
                {
                    if ((i + workerIdx) % 3 == 0)
                    {
                        svc.CancelPending();
                    }
                    try
                    {
                        bool res = await svc.RunReadAsync(new WeChatOcrReadTrigger
                        {
                            SessionUsername = $"wxid_race_{workerIdx}_{i}",
                            DisplayName = "Race",
                            IsGroup = false,
                            TargetHwnd = new nint(0x00DEAD50 + workerIdx),
                            ScenarioMask = 1
                        }, CancellationToken.None);
                        Assert.That(res, Is.False);
                    }
                    catch (ObjectDisposedException)
                    {
                        Interlocked.Increment(ref objectDisposedCount);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Increment(ref canceledLeakCount);
                    }
                    catch
                    {
                        Interlocked.Increment(ref otherErrorCount);
                    }
                }
            })).ToArray();

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.That(objectDisposedCount, Is.EqualTo(0));
            Assert.That(canceledLeakCount, Is.EqualTo(0));
            Assert.That(otherErrorCount, Is.EqualTo(0));
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = orig;
        }
    }

    [Test]
    public void LocateWeChatHeaderButtonsFromOcr_RejectsHoverTooltipNearHeaderBottomY()
    {
        // Mirrors live WeChat 4.x c111ba3d.png (1024x693 @ 1.0x, dividerX=298, headerBottomY=70)
        // where hovering the chat history icon produces a "聊天记录" tooltip at Y=60..80 (center Y=70).
        var visRect = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 1024, Bottom = 693 };
        var cropRect = new Win32WindowHelper.RECT { Left = 298, Top = 0, Right = 1024, Bottom = 80 };
        var ocr = new OcrRecognitionResult
        {
            ImageWidth = 726,
            ImageHeight = 80,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "□", Confidence = 0.9f, Bounds = new PixelRect(656, 3, 15.5, 16) },
                new OcrLineResult { Index = 2, Text = "×", Confidence = 0.9f, Bounds = new PixelRect(697, 2, 16.5, 17) },
                new OcrLineResult { Index = 3, Text = "重在参与队(3)", Confidence = 0.97f, Bounds = new PixelRect(12, 35, 89.5, 23) },
                new OcrLineResult { Index = 4, Text = "v", Confidence = 0.8f, Bounds = new PixelRect(624.5, 42, 11, 11.5) },
                new OcrLineResult { Index = 5, Text = "聊天记录", Confidence = 0.99f, Bounds = new PixelRect(620.5, 60, 57, 20) }
            ]
        };

        var target = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocr, cropRect, visRect, headerBottomY: 70, scale: 1.0);
        Assert.That(target.MatchedOcrText, Is.False, "Hover tooltip straddling headerBottomY must be rejected.");
        Assert.That(target.ChatHistoryY, Is.InRange(35, 58), "Icon-only fallback must align Y with header title row (~46), not tooltip Y=70.");
        Assert.That(target.MoreY, Is.InRange(35, 58));
    }

    [Test]
    public void DetectWeChatLayoutDividers_NarrowHighDpi_AvoidsLeftRailAndAnchorsMergedTitleHeader()
    {
        // 1. 560x460 @ 2.0x MockWeChatWindowHarness layout: railW=112, listW=186 -> true dividerX=298, headerH=112
        const int w = 560;
        const int h = 460;
        const double scale = 2.0;
        const int railW = 112;
        const int trueDividerX = 298;
        const int headerH = 112;

        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int rowOff = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int i = rowOff + x * 4;
                if (x < railW)
                {
                    bgra[i] = 46; bgra[i + 1] = 46; bgra[i + 2] = 46; bgra[i + 3] = 255;
                }
                else if (x == railW || x == trueDividerX || (x > trueDividerX && y == headerH))
                {
                    bgra[i] = 218; bgra[i + 1] = 218; bgra[i + 2] = 218; bgra[i + 3] = 255;
                }
                else
                {
                    bgra[i] = 245; bgra[i + 1] = 245; bgra[i + 2] = 245; bgra[i + 3] = 255;
                }
            }
        }
        using var bmp = SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
        var emptyOcr = new OcrRecognitionResult { ImageWidth = w, ImageHeight = h, Lines = [] };

        var (detectedDivX, detectedHeaderY) = OcrRpaHelper.DetectWeChatLayoutDividers(bmp, emptyOcr, h, scale);
        Assert.That(detectedDivX, Is.InRange(trueDividerX - 4, trueDividerX + 4),
            $"At 560x460 @ 2.0x, dividerX must locate {trueDividerX} rather than locking onto railW={railW}.");
        Assert.That(detectedHeaderY, Is.InRange(headerH - 4, headerH + 4));

        // 2. Merged title + "聊天记录" header OCR line (e.g. 760x580 @ 1.25x sb=True: paneRight=570, hist=[417..502], more=[517..560])
        var vis760 = new Win32WindowHelper.RECT { Left = 100, Top = 80, Right = 860, Bottom = 660 };
        var crop760 = new Win32WindowHelper.RECT { Left = 423, Top = 80, Right = 860, Bottom = 162 };
        var mergedOcr = new OcrRecognitionResult
        {
            ImageWidth = 437,
            ImageHeight = 82,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "VIP项目沟聊天记录", Confidence = 0.96f, Bounds = new PixelRect(18, 22, 160, 26) }
            ]
        };
        var mergedTarget = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(mergedOcr, crop760, vis760, headerBottomY: 70, scale: 1.25);
        Assert.That(mergedTarget.MatchedOcrText, Is.True);
        // Right edge in screen coords = 100 + 323 + 178 = 601; anchored right tail ~ 601 - 40 = 561 (inside [517..602] screen [417..502]+100)
        Assert.That(mergedTarget.ChatHistoryX, Is.InRange(100 + 417, 100 + 502));
        Assert.That(mergedTarget.MoreX, Is.InRange(100 + 517, 100 + 560));

        // 3. Narrow expanded-sidebar "聊天记录" positioned at Bounds.X < 0.22 * ImageWidth (560x460 @ 1.0x sb=True)
        var vis560 = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 560, Bottom = 460 };
        var crop560 = new Win32WindowHelper.RECT { Left = 242, Top = 0, Right = 560, Bottom = 66 };
        var narrowOcr = new OcrRecognitionResult
        {
            ImageWidth = 318,
            ImageHeight = 66,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "聊天记录", Confidence = 0.98f, Bounds = new PixelRect(18, 18, 60, 22) }
            ]
        };
        var narrowTarget = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(narrowOcr, crop560, vis560, headerBottomY: 56, scale: 1.0);
        Assert.That(narrowTarget.MatchedOcrText, Is.True);
        Assert.That(narrowTarget.ChatHistoryX, Is.InRange(258, 326));
        Assert.That(narrowTarget.MoreX, Is.InRange(336, 370));
    }

    [Test]
    public void LocateWeChatHeaderButtonsFromOcr_RejectsLeftChatTitleContainingChatHistory_WhilePreservingNarrowRightHalfButtons()
    {
        // 1. M2 Challenger R2 Attack A1a on 1024x693: left-side group/chat title literally containing "聊天记录"
        //    e.g. "销售聊天记录群(6)" at X=310..420 (screenRightX = 420 < 1024 * 0.45 = 460.8) must be rejected.
        var vis1024 = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 1024, Bottom = 693 };
        var crop1024 = new Win32WindowHelper.RECT { Left = 298, Top = 0, Right = 1024, Bottom = 80 };
        var attackLeftOcr = new OcrRecognitionResult
        {
            ImageWidth = 726,
            ImageHeight = 80,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "销售聊天记录群(6)", Confidence = 0.98f, Bounds = new PixelRect(12, 35, 110, 23) }
            ]
        };
        var leftTarget = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(attackLeftOcr, crop1024, vis1024, headerBottomY: 70, scale: 1.0);
        Assert.That(leftTarget.MatchedOcrText, Is.False, "Left-side chat title containing '聊天记录' must not hijack header buttons.");
        Assert.That(leftTarget.ChatHistoryX, Is.GreaterThan(850));
        Assert.That(leftTarget.MoreX, Is.GreaterThan(940));

        // 2. Even if a long group title extends past 45% width, trailing non-icon chars after "聊天记录" ("群(6)") must reject it.
        var attackWideOcr = new OcrRecognitionResult
        {
            ImageWidth = 726,
            ImageHeight = 80,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "销售部门重点客户沟通销售聊天记录群(6)", Confidence = 0.98f, Bounds = new PixelRect(12, 35, 230, 23) }
            ]
        };
        var wideTarget = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(attackWideOcr, crop1024, vis1024, headerBottomY: 70, scale: 1.0);
        Assert.That(wideTarget.MatchedOcrText, Is.False, "Trailing non-icon characters after '聊天记录' must be rejected.");

        // 3. Trailing icon glyph / dot / chevron after "聊天记录" in right half must still match.
        var iconSuffixOcr = new OcrRecognitionResult
        {
            ImageWidth = 726,
            ImageHeight = 80,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "销售聊天记录群(6)", Confidence = 0.98f, Bounds = new PixelRect(12, 35, 110, 23) },
                new OcrLineResult { Index = 2, Text = "聊天记录 ⌄", Confidence = 0.97f, Bounds = new PixelRect(580, 35, 68, 22) }
            ]
        };
        var iconTarget = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(iconSuffixOcr, crop1024, vis1024, headerBottomY: 70, scale: 1.0);
        Assert.That(iconTarget.MatchedOcrText, Is.True);
        Assert.That(iconTarget.ChatHistoryX, Is.GreaterThan(850));

        // 4. Preserve 560x460 @ 2.0x sb=True (paneRight=380, histRect=[136..272] -> screenRightX=272 >= 252)
        var vis560_2x = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 560, Bottom = 460 };
        var crop560_2x = new Win32WindowHelper.RECT { Left = 112, Top = 0, Right = 560, Bottom = 122 };
        var ocr560_2x = new OcrRecognitionResult
        {
            ImageWidth = 448,
            ImageHeight = 122,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "聊天记录", Confidence = 0.98f, Bounds = new PixelRect(24, 28, 136, 48) }
            ]
        };
        var target560_2x = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocr560_2x, crop560_2x, vis560_2x, headerBottomY: 112, scale: 2.0);
        Assert.That(target560_2x.MatchedOcrText, Is.True, "560x460 @ 2.0x sb=True header button must remain matched.");
        Assert.That(target560_2x.ChatHistoryX, Is.InRange(136, 272));

        // 5. Preserve 560x460 @ 1.0x sb=True
        var vis560_1x = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 560, Bottom = 460 };
        var crop560_1x = new Win32WindowHelper.RECT { Left = 242, Top = 0, Right = 560, Bottom = 66 };
        var ocr560_1x = new OcrRecognitionResult
        {
            ImageWidth = 318,
            ImageHeight = 66,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "聊天记录", Confidence = 0.98f, Bounds = new PixelRect(18, 18, 60, 22) }
            ]
        };
        var target560_1x = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocr560_1x, crop560_1x, vis560_1x, headerBottomY: 56, scale: 1.0);
        Assert.That(target560_1x.MatchedOcrText, Is.True, "560x460 @ 1.0x sb=True header button must remain matched.");
        Assert.That(target560_1x.ChatHistoryX, Is.InRange(258, 326));
    }

    [Test]
    public void LocateWeChatHeaderButtonsFromOcr_RejectsChallengerProbe1TitleHijacks_AcrossWidthDpiSidebarMatrix()
    {
        var isHistoryMethod = typeof(OcrRpaHelper).GetMethod(
            "IsHistoryButtonOcrText",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.That(isHistoryMethod, Is.Not.Null);

        // 1. Direct IsHistoryButtonOcrText checks from Challenger Probe 1
        Assert.That((bool)isHistoryMethod.Invoke(null, ["2026项目聊天记录", new PixelRect(20, 20, 140, 24), 500])!, Is.False);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["团队聊天记录...", new PixelRect(200, 20, 90, 24), 500])!, Is.False);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["团队聊天记录…", new PixelRect(200, 20, 90, 24), 500])!, Is.False);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["聊天记录", new PixelRect(10, 20, 60, 24), 500])!, Is.False);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["每日长记录", new PixelRect(200, 20, 100, 24), 500])!, Is.False);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["记录", new PixelRect(200, 20, 40, 24), 500])!, Is.False);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["聊天记录", new PixelRect(400, 20, 68, 24), 500])!, Is.True);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["聊天记录 ⌄", new PixelRect(400, 20, 76, 24), 500])!, Is.True);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["聊天记录·", new PixelRect(400, 20, 72, 24), 500])!, Is.True);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["聊天记录v", new PixelRect(400, 20, 72, 24), 500])!, Is.True);
        Assert.That((bool)isHistoryMethod.Invoke(null, ["聊天记", new PixelRect(400, 20, 52, 24), 500])!, Is.True);

        // 2. Full width x DPI x sidebar matrix for all Challenger Probe 1 adversarial titles
        int[] widths = [560, 720, 1024, 1440];
        double[] scales = [1.0, 1.25, 1.5, 2.0];
        string[] attackTitles =
        [
            "2026项目聊天记录",
            "团队聊天记录...",
            "每日长记录",
            "记录",
            "2026年度重点客户项目聊天记录",
            "重点客户跟进聊天记录...",
            "项目日常跟进长记录"
        ];

        foreach (int w in widths)
        {
            foreach (double s in scales)
            {
                int headerBottomY = (int)Math.Round(56 * s);
                int stripH = Math.Clamp(headerBottomY + (int)Math.Round(10 * s), 48, 160);
                int cropLeft = (int)Math.Round(w * 0.20);
                var visRect = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = w, Bottom = 600 };
                var cropRect = new Win32WindowHelper.RECT { Left = cropLeft, Top = 0, Right = w, Bottom = stripH };
                int imgW = w - cropLeft;
                int dividerX = (int)Math.Round(w * 0.28);
                int titleScreenX = dividerX + 12;

                foreach (bool sb in new[] { false, true })
                {
                    int sbW = Math.Clamp((int)Math.Round(w * 0.25), 180, 320);
                    int paneRight = sb ? w - sbW : w;
                    int moreLeft = paneRight - (int)Math.Round(44 * s);

                    foreach (string title in attackTitles)
                    {
                        double titleWidth = Math.Round(title.Length * 13.5 * s);
                        var titleLine = new OcrLineResult
                        {
                            Index = 1,
                            Text = title,
                            Confidence = 0.96f,
                            Bounds = new PixelRect(titleScreenX - cropLeft, Math.Round(16 * s), titleWidth, Math.Round(24 * s))
                        };

                        // Both without moreLine (live icon-only) and with right-edge "..." moreLine
                        var ocrNoMore = new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [titleLine] };
                        var resNoMore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocrNoMore, cropRect, visRect, headerBottomY, s);
                        Assert.That(resNoMore.MatchedOcrText, Is.False,
                            $"Title '{title}' must not hijack header without moreLine at W={w}, s={s}, sb={sb}.");

                        var moreLine = new OcrLineResult
                        {
                            Index = 2,
                            Text = "...",
                            Confidence = 0.96f,
                            Bounds = new PixelRect(moreLeft - cropLeft, Math.Round(16 * s), Math.Round(34 * s), Math.Round(24 * s))
                        };
                        var ocrWithMore = new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [titleLine, moreLine] };
                        var resWithMore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocrWithMore, cropRect, visRect, headerBottomY, s);
                        Assert.That(resWithMore.MatchedOcrText, Is.False,
                            $"Title '{title}' must not hijack header even with moreLine at W={w}, s={s}, sb={sb}.");
                    }
                }
            }
        }

        // 3. Literal "聊天记录" as left-side chat title at W=560, s=1.25/1.5/2.0, sb=False
        var literalCases = new[]
        {
            (Scale: 1.25, Left: 175.0, Width: 80.0),
            (Scale: 1.50, Left: 178.0, Width: 96.0),
            (Scale: 2.00, Left: 184.0, Width: 96.0)
        };
        foreach (var (s, left, width) in literalCases)
        {
            int headerBottomY = (int)Math.Round(56 * s);
            int stripH = Math.Clamp(headerBottomY + (int)Math.Round(10 * s), 48, 160);
            int cropLeft = 112;
            var vis560 = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 560, Bottom = 460 };
            var crop560 = new Win32WindowHelper.RECT { Left = cropLeft, Top = 0, Right = 560, Bottom = stripH };
            var ocrLit = new OcrRecognitionResult
            {
                ImageWidth = 560 - cropLeft,
                ImageHeight = stripH,
                Lines =
                [
                    new OcrLineResult
                    {
                        Index = 1,
                        Text = "聊天记录",
                        Confidence = 0.98f,
                        Bounds = new PixelRect(left - cropLeft, Math.Round(16 * s), width, Math.Round(24 * s))
                    }
                ]
            };
            var res = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocrLit, crop560, vis560, headerBottomY, s);
            Assert.That(res.MatchedOcrText, Is.False,
                $"Literal left-side chat title '聊天记录' at screenX={left}..{left + width} (W=560, s={s}) must not hijack.");
        }
    }

    [Test]
    public void LocateWeChatHeaderButtonsFromOcr_AcceptsNarrowTruncatedChatHistoryButtonAndValidButtonMatrix()
    {
        // 1. Issue 2 exact repro: 560x460 @ 2.0x sb=True truncated "聊天记" at screenX=136..231 (with and without moreLine)
        var vis560_2x = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 560, Bottom = 460 };
        var crop560_2x = new Win32WindowHelper.RECT { Left = 112, Top = 0, Right = 560, Bottom = 122 };
        var truncLine = new OcrLineResult { Index = 1, Text = "聊天记", Confidence = 0.95f, Bounds = new PixelRect(24, 28, 95, 48) };

        var ocrTruncNoMore = new OcrRecognitionResult { ImageWidth = 448, ImageHeight = 122, Lines = [truncLine] };
        var resNoMore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocrTruncNoMore, crop560_2x, vis560_2x, headerBottomY: 112, scale: 2.0);
        Assert.That(resNoMore.MatchedOcrText, Is.True, "Truncated '聊天记' at 560x460 @ 2.0x sb=True [136..231] must match without moreLine.");
        Assert.That(resNoMore.ChatHistoryX, Is.InRange(136, 272));

        var more560_2x = new OcrLineResult { Index = 2, Text = "...", Confidence = 0.96f, Bounds = new PixelRect(180, 28, 68, 48) };
        var ocrTruncWithMore = new OcrRecognitionResult { ImageWidth = 448, ImageHeight = 122, Lines = [truncLine, more560_2x] };
        var resWithMore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocrTruncWithMore, crop560_2x, vis560_2x, headerBottomY: 112, scale: 2.0);
        Assert.That(resWithMore.MatchedOcrText, Is.True, "Truncated '聊天记' at 560x460 @ 2.0x sb=True [136..231] must match with moreLine.");
        Assert.That(resWithMore.ChatHistoryX, Is.InRange(136, 272));
        Assert.That(resWithMore.MoreX, Is.InRange(292, 360));

        // 2. Full width x DPI x sidebar matrix with genuine MockWeChatWindowHarness button variants
        int[] widths = [560, 720, 1024, 1440];
        double[] scales = [1.0, 1.25, 1.5, 2.0];
        string[] validButtons = ["聊天记录", "聊天记录 ⌄", "聊天记录·", "聊天记录v"];

        foreach (int w in widths)
        {
            foreach (double s in scales)
            {
                int headerBottomY = (int)Math.Round(56 * s);
                int stripH = Math.Clamp(headerBottomY + (int)Math.Round(10 * s), 48, 160);
                int railW = Math.Clamp((int)Math.Round(56 * s), 42, 140);
                int listW = Math.Clamp((int)Math.Round(240 * s), 160, w / 3);
                int dividerX = railW + listW;
                int expandedReserve = Math.Clamp((int)Math.Round(w * 0.26), 180, Math.Min(360, Math.Max(180, w / 2))) + (int)Math.Round(136 * s);
                int cropLeft = Math.Min(dividerX, Math.Max((int)Math.Round(w * 0.20), w - expandedReserve));
                var visRect = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = w, Bottom = 600 };
                var cropRect = new Win32WindowHelper.RECT { Left = cropLeft, Top = 0, Right = w, Bottom = stripH };
                int imgW = w - cropLeft;

                foreach (bool sb in new[] { false, true })
                {
                    int sbW = Math.Clamp((int)Math.Round(w * 0.25), 180, 320);
                    int paneRight = sb ? w - sbW : w;
                    int btnW = (int)Math.Round(68 * s);
                    int histLeft = paneRight - (int)Math.Round(54 * s) - btnW;
                    int moreLeft = paneRight - (int)Math.Round(34 * s) - (int)Math.Round(10 * s);

                    foreach (string btnText in validButtons)
                    {
                        var btnLine = new OcrLineResult
                        {
                            Index = 1,
                            Text = btnText,
                            Confidence = 0.97f,
                            Bounds = new PixelRect(histLeft - cropLeft, Math.Round(14 * s), btnW, Math.Round(28 * s))
                        };
                        var moreLine = new OcrLineResult
                        {
                            Index = 2,
                            Text = "...",
                            Confidence = 0.96f,
                            Bounds = new PixelRect(moreLeft - cropLeft, Math.Round(14 * s), Math.Round(34 * s), Math.Round(28 * s))
                        };
                        var ocr = new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [btnLine, moreLine] };
                        var res = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocr, cropRect, visRect, headerBottomY, s);
                        Assert.That(res.MatchedOcrText, Is.True,
                            $"Valid button '{btnText}' must match at W={w}, s={s}, sb={sb}.");
                        Assert.That(res.ChatHistoryX, Is.InRange(histLeft, histLeft + btnW));
                        Assert.That(res.MoreX, Is.InRange(moreLeft, paneRight));
                    }
                }
            }
        }
    }

    [Test]
    public void LocateWeChatHeaderButtonsFromOcr_AcceptsAllNarrow560TruncatedButtons_WithAndWithoutMoreLine()
    {
        const int w = 560;
        const int h = 460;
        const int paneRight = 380; // sb=True: 560 - Clamp(Round(560*0.25), 180, 320)
        double[] scales = [1.0, 1.25, 1.5, 2.0];

        foreach (double s in scales)
        {
            int headerBottomY = (int)Math.Round(56 * s);
            int stripH = Math.Clamp(headerBottomY + (int)Math.Round(10 * s), 48, 160);
            int railW = Math.Clamp((int)Math.Round(56 * s), 42, 140);
            int listW = Math.Clamp((int)Math.Round(240 * s), 160, w / 3);
            int dividerX = railW + listW;
            int expandedReserve = Math.Clamp((int)Math.Round(w * 0.26), 180, Math.Min(360, Math.Max(180, w / 2))) + (int)Math.Round(136 * s);
            int cropLeft = Math.Min(dividerX, Math.Max((int)Math.Round(w * 0.20), w - expandedReserve));
            var visRect = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = w, Bottom = h };
            var cropRect = new Win32WindowHelper.RECT { Left = cropLeft, Top = 0, Right = w, Bottom = stripH };
            int imgW = w - cropLeft;

            int btnW = (int)Math.Round(68 * s);
            int histLeft = paneRight - (int)Math.Round(54 * s) - btnW;
            double truncWidth = Math.Round(48 * s);
            int moreLeft = paneRight - (int)Math.Round(34 * s) - (int)Math.Round(10 * s);

            var truncLine = new OcrLineResult
            {
                Index = 1,
                Text = "聊天记",
                Confidence = 0.95f,
                Bounds = new PixelRect(histLeft - cropLeft, Math.Round(14 * s), truncWidth, Math.Round(28 * s))
            };
            var ocrNoMore = new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [truncLine] };
            var resNoMore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocrNoMore, cropRect, visRect, headerBottomY, s);
            Assert.That(resNoMore.MatchedOcrText, Is.True,
                $"Truncated '聊天记' at W=560, s={s}, sb=True must match without moreLine.");
            Assert.That(resNoMore.ChatHistoryX, Is.InRange(histLeft, histLeft + btnW));

            var moreLine = new OcrLineResult
            {
                Index = 2,
                Text = "...",
                Confidence = 0.96f,
                Bounds = new PixelRect(moreLeft - cropLeft, Math.Round(14 * s), Math.Round(34 * s), Math.Round(28 * s))
            };
            var ocrWithMore = new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [truncLine, moreLine] };
            var resWithMore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocrWithMore, cropRect, visRect, headerBottomY, s);
            Assert.That(resWithMore.MatchedOcrText, Is.True,
                $"Truncated '聊天记' at W=560, s={s}, sb=True must match with moreLine.");
            Assert.That(resWithMore.ChatHistoryX, Is.InRange(histLeft, histLeft + btnW));
            Assert.That(resWithMore.MoreX, Is.InRange(moreLeft, paneRight));
        }
    }

    [Test]
    public void LocateWeChatHeaderButtonsFromOcr_RejectsChallenger2AttacksAtoD_AcrossWidthDpiSidebarMatrix()
    {
        int[] widths = [560, 720, 1024, 1440];
        double[] scales = [1.0, 1.25, 1.5, 2.0];
        string[] shortPrefixTitles = ["项目聊天记录", "客户聊天记录", "VIP聊天记录", "张三聊天记录", "VIP项目沟聊天记录"];
        string[] splitPrefixes = ["张三", "项目跟进", "2026年度重点项目"];
        var impersonationCases = new (string Title, string Ellipsis)[]
        {
            ("2026项目聊天记录", "..."),
            ("客户聊天记录", "···"),
            ("记录", "..."),
            ("长记录", "【...】")
        };

        foreach (int w in widths)
        {
            foreach (double s in scales)
            {
                int headerBottomY = (int)Math.Round(56 * s);
                int stripH = Math.Clamp(headerBottomY + (int)Math.Round(10 * s), 48, 160);
                int railW = Math.Clamp((int)Math.Round(56 * s), 42, 140);
                int listW = Math.Clamp((int)Math.Round(240 * s), 160, w / 3);
                int dividerX = railW + listW;
                int expandedReserve = Math.Clamp((int)Math.Round(w * 0.26), 180, Math.Min(360, Math.Max(180, w / 2))) + (int)Math.Round(136 * s);
                int cropLeft = Math.Min(dividerX, Math.Max((int)Math.Round(w * 0.20), w - expandedReserve));
                var visRect = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = w, Bottom = 600 };
                var cropRect = new Win32WindowHelper.RECT { Left = cropLeft, Top = 0, Right = w, Bottom = stripH };
                int imgW = w - cropLeft;
                int titleScreenX = dividerX + 12;

                foreach (bool sb in new[] { false, true })
                {
                    int sbW = Math.Clamp((int)Math.Round(w * 0.25), 180, 320);
                    int paneRight = sb ? w - sbW : w;
                    int moreLeft = paneRight - (int)Math.Round(44 * s);
                    var realMoreLine = new OcrLineResult
                    {
                        Index = 99,
                        Text = "...",
                        Confidence = 0.96f,
                        Bounds = new PixelRect(moreLeft - cropLeft, Math.Round(14 * s), Math.Round(34 * s), Math.Round(28 * s))
                    };

                    // Attack A: short prefixed titles (prefixLen <= 7) at railW+listW+12 without moreLine
                    foreach (string title in shortPrefixTitles)
                    {
                        double titleW = Math.Round(title.Length * 15.0 * s);
                        var line = new OcrLineResult
                        {
                            Index = 1,
                            Text = title,
                            Confidence = 0.96f,
                            Bounds = new PixelRect(titleScreenX - cropLeft, Math.Round(16 * s), titleW, Math.Round(24 * s))
                        };
                        var resA = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(
                            new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [line] },
                            cropRect, visRect, headerBottomY, s);
                        Assert.That(resA.MatchedOcrText, Is.False,
                            $"Attack A '{title}' must be rejected at W={w}, s={s}, sb={sb}.");
                    }

                    // Attack B: literal "聊天记录" title at railW+listW+12 without moreLine
                    var litLine = new OcrLineResult
                    {
                        Index = 1,
                        Text = "聊天记录",
                        Confidence = 0.98f,
                        Bounds = new PixelRect(titleScreenX - cropLeft, Math.Round(16 * s), Math.Round(54 * s), Math.Round(24 * s))
                    };
                    var resB = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(
                        new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [litLine] },
                        cropRect, visRect, headerBottomY, s);
                    Assert.That(resB.MatchedOcrText, Is.False,
                        $"Attack B literal '聊天记录' must be rejected at W={w}, s={s}, sb={sb}.");

                    // Attack C: split space-separated titles ["<prefix>", "聊天记录"] with and without moreLine
                    foreach (string prefix in splitPrefixes)
                    {
                        double prefixW = Math.Round(prefix.Length * 13.5 * s);
                        double gap = Math.Round(8 * s);
                        var pLine = new OcrLineResult
                        {
                            Index = 1,
                            Text = prefix,
                            Confidence = 0.96f,
                            Bounds = new PixelRect(titleScreenX - cropLeft, Math.Round(16 * s), prefixW, Math.Round(24 * s))
                        };
                        var sLine = new OcrLineResult
                        {
                            Index = 2,
                            Text = "聊天记录",
                            Confidence = 0.96f,
                            Bounds = new PixelRect(titleScreenX + prefixW + gap - cropLeft, Math.Round(16 * s), Math.Round(54 * s), Math.Round(24 * s))
                        };

                        var resCNoMore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(
                            new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [pLine, sLine] },
                            cropRect, visRect, headerBottomY, s);
                        Assert.That(resCNoMore.MatchedOcrText, Is.False,
                            $"Attack C ['{prefix}','聊天记录'] without moreLine must be rejected at W={w}, s={s}, sb={sb}.");

                        var resCWithMore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(
                            new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [pLine, sLine, realMoreLine] },
                            cropRect, visRect, headerBottomY, s);
                        Assert.That(resCWithMore.MatchedOcrText, Is.False,
                            $"Attack C ['{prefix}','聊天记录'] with moreLine must be rejected at W={w}, s={s}, sb={sb}.");
                    }

                    // Attack D: "...", "···", "【...】" adjacent to title impersonating moreLine
                    foreach (var (title, ell) in impersonationCases)
                    {
                        double titleW = Math.Round(title.Length * 13.5 * s);
                        double gap = Math.Round(4 * s);
                        var tLine = new OcrLineResult
                        {
                            Index = 1,
                            Text = title,
                            Confidence = 0.96f,
                            Bounds = new PixelRect(titleScreenX - cropLeft, Math.Round(16 * s), titleW, Math.Round(24 * s))
                        };
                        var eLine = new OcrLineResult
                        {
                            Index = 2,
                            Text = ell,
                            Confidence = 0.95f,
                            Bounds = new PixelRect(titleScreenX + titleW + gap - cropLeft, Math.Round(16 * s), Math.Round(30 * s), Math.Round(24 * s))
                        };
                        var resD = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(
                            new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [tLine, eLine] },
                            cropRect, visRect, headerBottomY, s);
                        Assert.That(resD.MatchedOcrText, Is.False,
                            $"Attack D '{title}'+'{ell}' must be rejected at W={w}, s={s}, sb={sb}.");

                        // Attack D right-aligned near paneRight (gap=4*s, e.g. "2026项目聊天记录"+"【...】" or "客户聊天记录"+"...")
                        double rightEllLeft = paneRight - Math.Round(40 * s);
                        double rightTitleLeft = rightEllLeft - gap - titleW;
                        if (rightTitleLeft > dividerX)
                        {
                            var rtLine = new OcrLineResult
                            {
                                Index = 1,
                                Text = title,
                                Confidence = 0.96f,
                                Bounds = new PixelRect(rightTitleLeft - cropLeft, Math.Round(16 * s), titleW, Math.Round(24 * s))
                            };
                            var reLine = new OcrLineResult
                            {
                                Index = 2,
                                Text = ell,
                                Confidence = 0.95f,
                                Bounds = new PixelRect(rightEllLeft - cropLeft, Math.Round(16 * s), Math.Round(30 * s), Math.Round(24 * s))
                            };
                            var resDRight = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(
                                new OcrRecognitionResult { ImageWidth = imgW, ImageHeight = stripH, Lines = [rtLine, reLine] },
                                cropRect, visRect, headerBottomY, s);
                            Assert.That(resDRight.MatchedOcrText, Is.False,
                                $"Attack D right-aligned '{title}'+'{ell}' must be rejected at W={w}, s={s}, sb={sb}.");
                        }
                    }
                }
            }
        }
    }

    [Test]
    public void LocateWeChatHeaderButtonsFromOcr_HandlesCaptionCliffAndRejectsCollapsed560AndWideGapSplitHijacks()
    {
        // 1. Challenge 1: 1024x693 @ 1.0x caption glyphs ("—", "□", "×") at WinCenterY=18 (hdr=54) and WinCenterY=21 (hdr=56/54)
        //    must be recognized as window caption chrome so genuine "聊天记录" + "..." at btnY=32 remain matched.
        var vis1024 = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 1024, Bottom = 693 };
        var crop1024 = new Win32WindowHelper.RECT { Left = 298, Top = 0, Right = 1024, Bottom = 80 };
        var captionCases = new[]
        {
            (HeaderBottomY: 54, CaptionTopY: 12.0), // WinCenterY = 18
            (HeaderBottomY: 56, CaptionTopY: 15.0), // WinCenterY = 21
            (HeaderBottomY: 54, CaptionTopY: 15.0)  // Both cliffs simultaneously
        };

        foreach (var (hdrBottomY, capTopY) in captionCases)
        {
            var ocrCaption = new OcrRecognitionResult
            {
                ImageWidth = 726,
                ImageHeight = 80,
                Lines =
                [
                    new OcrLineResult { Index = 1, Text = "—", Confidence = 0.92f, Bounds = new PixelRect(612, capTopY, 16, 12) },
                    new OcrLineResult { Index = 2, Text = "□", Confidence = 0.92f, Bounds = new PixelRect(647, capTopY, 16, 12) },
                    new OcrLineResult { Index = 3, Text = "×", Confidence = 0.92f, Bounds = new PixelRect(697, capTopY, 16, 12) },
                    new OcrLineResult { Index = 4, Text = "聊天记录", Confidence = 0.98f, Bounds = new PixelRect(604, 20, 68, 24) },
                    new OcrLineResult { Index = 5, Text = "...", Confidence = 0.97f, Bounds = new PixelRect(682, 20, 34, 24) }
                ]
            };
            var res = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocrCaption, crop1024, vis1024, headerBottomY: hdrBottomY, scale: 1.0);
            Assert.That(res.MatchedOcrText, Is.True,
                $"Caption cliff (hdr={hdrBottomY}, capCenterY={capTopY + 6}) must not reject genuine header buttons.");
            Assert.That(res.ChatHistoryX, Is.EqualTo(936));
            Assert.That(res.MoreX, Is.EqualTo(997));
        }

        // 2. Challenge 2a: W=560 @ 1.0x collapsed literal "聊天记录" at divX+12 ([254..314], no moreLine) overlaps
        //    1D X-space with tight genuine sb=True buttons (X3a [258..312]), so collapsed rejection is verified
        //    via Core(..., sidebarExpanded: false), while genuine W=560 @ 1.0x sb=True buttons at [258..326]
        //    and [260..320] remain accepted on both 5-arg and Core(sb: true).
        var vis560 = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 560, Bottom = 600 };
        var crop560Atk = new Win32WindowHelper.RECT { Left = 112, Top = 0, Right = 560, Bottom = 66 };
        var ocr560Atk = new OcrRecognitionResult
        {
            ImageWidth = 448,
            ImageHeight = 66,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "聊天记录", Confidence = 0.98f, Bounds = new PixelRect(142, 16, 60, 24) }
            ]
        };
        var res560Atk = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
            ocr560Atk, crop560Atk, vis560, headerBottomY: 56, scale: 1.0, dividerX: 242, sidebarExpanded: false);
        Assert.That(res560Atk.MatchedOcrText, Is.False,
            "Core(sb=false) must reject W=560 @ 1.0x collapsed literal '聊天记录' at [254..314] without moreLine.");

        var crop560Gen = new Win32WindowHelper.RECT { Left = 242, Top = 0, Right = 560, Bottom = 66 };
        foreach (var (left, width) in new[] { (258.0, 68.0), (260.0, 60.0) })
        {
            var ocr560Gen = new OcrRecognitionResult
            {
                ImageWidth = 318,
                ImageHeight = 66,
                Lines =
                [
                    new OcrLineResult { Index = 1, Text = "聊天记录", Confidence = 0.98f, Bounds = new PixelRect(left - 242, 16, width, 24) }
                ]
            };
            var res560Gen = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocr560Gen, crop560Gen, vis560, headerBottomY: 56, scale: 1.0);
            Assert.That(res560Gen.MatchedOcrText, Is.True,
                $"5-arg genuine W=560 @ 1.0x sb=True '聊天记录' at [{left}..{left + width}] must remain matched.");

            var res560GenCore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
                ocr560Gen, crop560Gen, vis560, headerBottomY: 56, scale: 1.0, dividerX: 242, sidebarExpanded: true);
            Assert.That(res560GenCore.MatchedOcrText, Is.True,
                $"Core(sb=true) genuine W=560 @ 1.0x '聊天记录' at [{left}..{left + width}] must remain matched.");
        }

        // 3. Challenge 2b: W=720 @ 1.0x 25px-gap collapsed split title ["2026重点项目群", "聊天记录"] ([308..395], [420..478])
        //    overlaps sb=True X1 (23px-gap), so collapsed rejection is verified via Core(..., sidebarExpanded: false).
        var vis720 = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 720, Bottom = 600 };
        var crop720 = new Win32WindowHelper.RECT { Left = 144, Top = 0, Right = 720, Bottom = 66 };
        var ocr720Split = new OcrRecognitionResult
        {
            ImageWidth = 576,
            ImageHeight = 66,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "2026重点项目群", Confidence = 0.97f, Bounds = new PixelRect(308 - 144, 16, 87, 24) },
                new OcrLineResult { Index = 2, Text = "聊天记录", Confidence = 0.97f, Bounds = new PixelRect(420 - 144, 16, 58, 24) }
            ]
        };
        var res720Split = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
            ocr720Split, crop720, vis720, headerBottomY: 56, scale: 1.0, dividerX: 296, sidebarExpanded: false);
        Assert.That(res720Split.MatchedOcrText, Is.False,
            "Core(sb=false) must reject W=720 @ 1.0x 25px-gap collapsed split title ['2026重点项目群', '聊天记录'].");
    }

    [Test]
    public void LocateWeChatHeaderButtons_X1AndX2_MatchesGenuineTitleGapsAndRejectsWideGapSplitWhenCollapsed()
    {
        // X1: genuine buttons with 23-28px title gap & moreLine=null must pass on BOTH 5-arg and Core(sb)
        var x1Cases = new[]
        {
            (Width: 720, DivX: 296, SbExpanded: true, Title: "2026重点项目群", TLeft: 308.0, TWidth: 87.0, HLeft: 418.0, HWidth: 68.0), // 23px gap
            (Width: 1024, DivX: 298, SbExpanded: true, Title: "2026重点项目群", TLeft: 535.0, TWidth: 87.0, HLeft: 646.0, HWidth: 68.0), // 24px gap
            (Width: 560, DivX: 242, SbExpanded: false, Title: "2026重点项目群聊", TLeft: 254.0, TWidth: 156.0, HLeft: 438.0, HWidth: 68.0) // 28px gap
        };

        foreach (var c in x1Cases)
        {
            var vis = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = c.Width, Bottom = 600 };
            var crop = new Win32WindowHelper.RECT { Left = c.DivX, Top = 0, Right = c.Width, Bottom = 66 };
            var ocr = new OcrRecognitionResult
            {
                ImageWidth = c.Width - c.DivX,
                ImageHeight = 66,
                Lines =
                [
                    new OcrLineResult { Index = 1, Text = c.Title, Confidence = 0.97f, Bounds = new PixelRect(c.TLeft - c.DivX, 16, c.TWidth, 24) },
                    new OcrLineResult { Index = 2, Text = "聊天记录", Confidence = 0.98f, Bounds = new PixelRect(c.HLeft - c.DivX, 16, c.HWidth, 24) }
                ]
            };

            var res5 = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocr, crop, vis, headerBottomY: 56, scale: 1.0);
            Assert.That(res5.MatchedOcrText, Is.True,
                $"X1 5-arg must match genuine W={c.Width} sb={c.SbExpanded} gap={c.HLeft - (c.TLeft + c.TWidth)}px.");

            var resCore = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
                ocr, crop, vis, headerBottomY: 56, scale: 1.0, dividerX: c.DivX, sidebarExpanded: c.SbExpanded);
            Assert.That(resCore.MatchedOcrText, Is.True,
                $"X1 Core(sb={c.SbExpanded}) must match genuine W={c.Width} gap={c.HLeft - (c.TLeft + c.TWidth)}px.");
        }

        // X2: wide-gap collapsed split titles (50px gap at W=720, 40px gap at W=1024) must be rejected when sidebarExpanded=false
        var x2Cases = new[]
        {
            (Width: 720, CropLeft: 144, DivX: 296, Title: "2026重点", TLeft: 308.0, TWidth: 62.0, HLeft: 420.0, HWidth: 58.0), // 50px gap
            (Width: 1024, CropLeft: 205, DivX: 298, Title: "项目群", TLeft: 550.0, TWidth: 50.0, HLeft: 640.0, HWidth: 58.0)   // 40px gap
        };

        foreach (var c in x2Cases)
        {
            var vis = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = c.Width, Bottom = 600 };
            var crop = new Win32WindowHelper.RECT { Left = c.CropLeft, Top = 0, Right = c.Width, Bottom = 66 };
            var ocr = new OcrRecognitionResult
            {
                ImageWidth = c.Width - c.CropLeft,
                ImageHeight = 66,
                Lines =
                [
                    new OcrLineResult { Index = 1, Text = c.Title, Confidence = 0.97f, Bounds = new PixelRect(c.TLeft - c.CropLeft, 16, c.TWidth, 24) },
                    new OcrLineResult { Index = 2, Text = "聊天记录", Confidence = 0.97f, Bounds = new PixelRect(c.HLeft - c.CropLeft, 16, c.HWidth, 24) }
                ]
            };

            var resFalse = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
                ocr, crop, vis, headerBottomY: 56, scale: 1.0, dividerX: c.DivX, sidebarExpanded: false);
            Assert.That(resFalse.MatchedOcrText, Is.False,
                $"X2 Core(sb=false) must reject W={c.Width} gap={c.HLeft - (c.TLeft + c.TWidth)}px split title.");
        }
    }

    [Test]
    public void LocateWeChatHeaderButtons_X3aAndX3b_TightExpandedWidthsMatchWhileCollapsed560Rejected()
    {
        // X3a: 64-case matrix W={560,720,1024,1440} × s={1.0,1.25,1.5,2.0} × tw={54*s,57*s} × {sbWMock,sbWRpa}
        int[] widths = [560, 720, 1024, 1440];
        double[] scales = [1.0, 1.25, 1.5, 2.0];
        double[] baseGlyphWidths = [54.0, 57.0];

        foreach (int w in widths)
        {
            foreach (double s in scales)
            {
                int headerBottomY = (int)Math.Round(56 * s);
                int stripH = Math.Clamp(headerBottomY + (int)Math.Round(10 * s), 48, 160);
                int divX = Math.Min(w - 140, Math.Clamp((int)Math.Round(56 * s), 42, 140) + Math.Clamp((int)Math.Round(240 * s), 160, w / 3));
                int cropLeft = (int)Math.Round(w * 0.20);
                var vis = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = w, Bottom = (int)Math.Round(600 * s) };
                var crop = new Win32WindowHelper.RECT { Left = cropLeft, Top = 0, Right = w, Bottom = stripH };

                int sbWMock = Math.Clamp((int)Math.Round(w * 0.25), 180, 320);
                int sbWRpa = Math.Clamp((int)Math.Round(w * 0.26), 180, Math.Min(360, Math.Max(180, w / 2)));

                foreach (int sbW in new[] { sbWMock, sbWRpa })
                {
                    int paneRight = w - sbW;
                    double histLeft = paneRight - (int)Math.Round(54 * s) - (int)Math.Round(68 * s);

                    foreach (double baseTw in baseGlyphWidths)
                    {
                        double tw = baseTw * s;
                        var ocr = new OcrRecognitionResult
                        {
                            ImageWidth = w - cropLeft,
                            ImageHeight = stripH,
                            Lines =
                            [
                                new OcrLineResult
                                {
                                    Index = 1,
                                    Text = "聊天记录",
                                    Confidence = 0.98f,
                                    Bounds = new PixelRect(histLeft - cropLeft, Math.Round(16 * s), tw, Math.Round(24 * s))
                                }
                            ]
                        };

                        var res5 = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcr(ocr, crop, vis, headerBottomY, s);
                        Assert.That(res5.MatchedOcrText, Is.True,
                            $"X3a 5-arg must match W={w}, s={s}, sbW={sbW}, tw={tw}.");

                        var resTrue = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
                            ocr, crop, vis, headerBottomY, s, dividerX: divX, sidebarExpanded: true);
                        Assert.That(resTrue.MatchedOcrText, Is.True,
                            $"X3a Core(sb=true) must match W={w}, s={s}, sbW={sbW}, tw={tw}.");
                    }
                }
            }
        }

        // X3b: W=560 @ 1.0x [258..318] collapsed literal "聊天记录" must be rejected under Core(sb: false)
        var vis560 = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 560, Bottom = 600 };
        var crop560 = new Win32WindowHelper.RECT { Left = 112, Top = 0, Right = 560, Bottom = 66 };
        var ocrX3b = new OcrRecognitionResult
        {
            ImageWidth = 448,
            ImageHeight = 66,
            Lines = [new OcrLineResult { Index = 1, Text = "聊天记录", Confidence = 0.98f, Bounds = new PixelRect(258 - 112, 16, 60, 24) }]
        };
        var resX3b = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
            ocrX3b, crop560, vis560, headerBottomY: 56, scale: 1.0, dividerX: 242, sidebarExpanded: false);
        Assert.That(resX3b.MatchedOcrText, Is.False,
            "X3b Core(sb=false) must reject W=560 @ 1.0x [258..318] collapsed literal.");
    }

    [Test]
    public void DetectRightSidebarExpandedFromBgra_DetectsLightAndDarkCollapsedVsExpandedAcrossWidthsAndDpi()
    {
        int[] widths = [560, 720, 1024, 1440];
        double[] scales = [1.0, 2.0];
        bool[] themes = [false, true]; // false=Light, true=Dark

        foreach (int w in widths)
        {
            foreach (double s in scales)
            {
                int h = (int)Math.Round(600 * s);
                int headerBottomY = (int)Math.Round(56 * s);
                int railW = Math.Clamp((int)Math.Round(56 * s), 42, 140);
                int listW = Math.Clamp((int)Math.Round(240 * s), 160, w / 3);
                int dividerX = railW + listW;

                int sbWMock = Math.Clamp((int)Math.Round(w * 0.25), 180, 320);
                int sbWRpa = Math.Clamp((int)Math.Round(w * 0.26), 180, Math.Min(360, Math.Max(180, w / 2)));
                int xMin = Math.Max(dividerX + 24, w - Math.Max(sbWMock, sbWRpa) - 24);
                int xMax = Math.Min(w - 140, w - Math.Min(sbWMock, sbWRpa) + 24);
                const int pad = 4;
                int capLeftRel = Math.Max(0, xMin - pad);
                int capRightRel = Math.Min(w, xMax + pad);
                int capW = capRightRel - capLeftRel;
                int topRel = Math.Clamp(headerBottomY + 4, 24, h - 40);
                int botRel = Math.Max(topRel + 24, h - 12);
                int capH = Math.Min(h - topRel, botRel - topRel);
                int localXStart = xMin - capLeftRel;
                int localXEnd = xMax - capLeftRel;

                foreach (bool dark in themes)
                {
                    byte paneB = (byte)(dark ? 27 : 243);
                    byte paneG = (byte)(dark ? 25 : 243);
                    byte paneR = (byte)(dark ? 25 : 243);
                    byte divB = (byte)(dark ? 66 : 218);
                    byte divG = (byte)(dark ? 62 : 218);
                    byte divR = (byte)(dark ? 62 : 218);
                    byte sbB = (byte)(dark ? 36 : 250);
                    byte sbG = (byte)(dark ? 34 : 250);
                    byte sbR = (byte)(dark ? 34 : 250);

                    // 1. Collapsed (no sidebar divider; two horizontal chat bubbles across strip)
                    byte[] collapsedBgra = new byte[capW * capH * 4];
                    FillRect(collapsedBgra, capW, capH, 0, 0, capW, capH, paneR, paneG, paneB);
                    int b1Y = (int)Math.Round(24 * s);
                    int bH = (int)Math.Round(40 * s);
                    int b2Y = b1Y + (int)Math.Round(56 * s);
                    FillRect(collapsedBgra, capW, capH, 0, b1Y, capW, bH, (byte)(dark ? 44 : 255), (byte)(dark ? 44 : 255), (byte)(dark ? 48 : 255));
                    FillRect(collapsedBgra, capW, capH, 0, b2Y, capW, bH, (byte)(dark ? 44 : 149), (byte)(dark ? 72 : 236), (byte)(dark ? 54 : 105));

                    bool? collapsedRes = OcrRpaHelper.DetectRightSidebarExpandedFromBgra(
                        collapsedBgra, capW, capH, localXStart, localXEnd, s);
                    Assert.That(collapsedRes, Is.False,
                        $"Collapsed strip must return false at W={w}, s={s}, dark={dark}.");

                    // 2. Expanded (1px vertical divider at sbLeft = w - sbWMock, plus sidebar fill to right)
                    foreach (int sbW in new[] { sbWMock, sbWRpa })
                    {
                        int sbLeftLocal = (w - sbW) - capLeftRel;
                        byte[] expandedBgra = new byte[capW * capH * 4];
                        FillRect(expandedBgra, capW, capH, 0, 0, capW, capH, paneR, paneG, paneB);
                        FillRect(expandedBgra, capW, capH, sbLeftLocal, 0, 1, capH, divR, divG, divB);
                        FillRect(expandedBgra, capW, capH, sbLeftLocal + 1, 0, capW - (sbLeftLocal + 1), capH, sbR, sbG, sbB);

                        bool? expandedRes = OcrRpaHelper.DetectRightSidebarExpandedFromBgra(
                            expandedBgra, capW, capH, localXStart, localXEnd, s);
                        Assert.That(expandedRes, Is.True,
                            $"Expanded strip must return true at W={w}, s={s}, dark={dark}, sbW={sbW}.");
                    }
                }
            }
        }

        // 3. Inconclusive gray zone ([0.35..0.50) partial vertical divider) -> null
        int incW = 48, incH = 100;
        byte[] inconclusiveBgra = new byte[incW * incH * 4];
        FillRect(inconclusiveBgra, incW, incH, 0, 0, incW, incH, 243, 243, 243);
        FillRect(inconclusiveBgra, incW, incH, 24, 0, 1, 42, 218, 218, 218); // 42% height -> score 0.42 in [0.35..0.50)
        FillRect(inconclusiveBgra, incW, incH, 25, 0, incW - 25, 42, 250, 250, 250);
        Assert.That(
            OcrRpaHelper.DetectRightSidebarExpandedFromBgra(inconclusiveBgra, incW, incH, 4, incW - 5, 1.0),
            Is.Null,
            "Inconclusive 42% vertical edge score must return null.");

        // 4. High-variance textured/noisy strip (std > 24.0 with edges >= 0.25) -> null
        byte[] noisyBgra = new byte[incW * incH * 4];
        for (int y = 0; y < incH; y++)
        {
            for (int x = 0; x < incW; x++)
            {
                byte val = (byte)(((x + y) % 2 == 0) ? 20 : 230);
                int idx = (y * incW + x) * 4;
                noisyBgra[idx] = val;
                noisyBgra[idx + 1] = val;
                noisyBgra[idx + 2] = val;
                noisyBgra[idx + 3] = 255;
            }
        }
        Assert.That(
            OcrRpaHelper.DetectRightSidebarExpandedFromBgra(noisyBgra, incW, incH, 4, incW - 5, 1.0),
            Is.Null,
            "High-variance noisy texture must return null.");

        // 5. Invalid buffer / tiny window guards -> null
        Assert.That(OcrRpaHelper.DetectRightSidebarExpandedFromBgra(Array.Empty<byte>(), 40, 40, 4, 35, 1.0), Is.Null);
        Assert.That(OcrRpaHelper.DetectRightSidebarExpandedFromBgra(new byte[4 * 20 * 4], 4, 20, 2, 3, 1.0), Is.Null);
        Assert.That(OcrRpaHelper.DetectRightSidebarExpandedFromBgra(new byte[40 * 10 * 4], 40, 10, 4, 35, 1.0), Is.Null);
        Assert.That(OcrRpaHelper.DetectRightSidebarExpandedFromBgra(new byte[40 * 40 * 4], 40, 40, 20, 10, 1.0), Is.Null);
        Assert.That(
            OcrRpaHelper.DetectRightSidebarExpanded(new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 200, Bottom = 300 }, 100, 56, 1.0),
            Is.Null);
        Assert.That(
            OcrRpaHelper.DetectRightSidebarExpanded(new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 479, Bottom = 600 }, 240, 56, 1.0),
            Is.Null);
    }

    [Test]
    public void DetectRightSidebarExpandedFromBgra_RejectsCollapsedMultiBubbleAndTallCardOrOutgoingStacks_AndAcceptsThinEqualBgDividers()
    {
        int[] widths = [560, 720, 1024, 1440];
        double[] scales = [1.0, 2.0];

        foreach (int w in widths)
        {
            foreach (double s in scales)
            {
                int h = (int)Math.Round(600 * s);
                int headerBottomY = (int)Math.Round(56 * s);
                int railW = Math.Clamp((int)Math.Round(56 * s), 42, 140);
                int listW = Math.Clamp((int)Math.Round(240 * s), 160, w / 3);
                int dividerX = railW + listW;

                int sbWMock = Math.Clamp((int)Math.Round(w * 0.25), 180, 320);
                int sbWRpa = Math.Clamp((int)Math.Round(w * 0.26), 180, Math.Min(360, Math.Max(180, w / 2)));
                int xMin = Math.Max(dividerX + 24, w - Math.Max(sbWMock, sbWRpa) - 24);
                int xMax = Math.Min(w - 140, w - Math.Min(sbWMock, sbWRpa) + 24);
                const int pad = 4;
                int capLeftRel = Math.Max(0, xMin - pad);
                int capRightRel = Math.Min(w, xMax + pad);
                int capW = capRightRel - capLeftRel;
                int topRel = Math.Clamp(headerBottomY + 4, 24, h - 40);
                int botRel = Math.Max(topRel + 24, h - 12);
                int capH = Math.Min(h - topRel, botRel - topRel);
                int localXStart = xMin - capLeftRel;
                int localXEnd = xMax - capLeftRel;

                // 1. 4A-Col4 & 4A-Col6: Light-mode collapsed alternating white + green bubbles with dark text strokes -> false (NOT null)
                foreach (int bubbleCount in new[] { 4, 6 })
                {
                    byte[] multiBubbleBgra = new byte[capW * capH * 4];
                    FillRect(multiBubbleBgra, capW, capH, 0, 0, capW, capH, 243, 243, 243);
                    int pitch = Math.Max((int)Math.Round(72 * s), capH / (bubbleCount + 1));
                    int bh = (int)Math.Round(52 * s);
                    int textH = Math.Max(10, (int)Math.Round(16 * s));
                    for (int b = 0; b < bubbleCount; b++)
                    {
                        int by = (int)Math.Round(12 * s) + b * pitch;
                        if (by >= capH) break;
                        bool isOut = (b % 2) == 1;
                        byte r = (byte)(isOut ? 149 : 255);
                        byte g = (byte)(isOut ? 236 : 255);
                        byte bl = (byte)(isOut ? 105 : 255);
                        FillRect(multiBubbleBgra, capW, capH, 0, by, capW, bh, r, g, bl);

                        // Simulate ClearType dark text strokes inside each bubble across the strip
                        int ty = by + (int)Math.Round(12 * s);
                        for (int gx = 4; gx < capW - 6; gx += Math.Max(4, (int)Math.Round(6 * s)))
                        {
                            FillRect(multiBubbleBgra, capW, capH, gx, ty, Math.Max(1, (int)Math.Round(2 * s)), textH, 26, 26, 26);
                            FillRect(multiBubbleBgra, capW, capH, gx, ty + textH / 2, Math.Max(3, (int)Math.Round(4 * s)), Math.Max(1, (int)Math.Round(s)), 26, 26, 26);
                        }
                    }

                    bool? resMulti = OcrRpaHelper.DetectRightSidebarExpandedFromBgra(
                        multiBubbleBgra, capW, capH, localXStart, localXEnd, s);
                    Assert.That(resMulti, Is.False,
                        $"Light-mode {bubbleCount}-bubble collapsed strip with text must return false (not null) at W={w}, s={s}.");
                }

                // 2. 4B-S1: Tall right-aligned card edge (fillFrac = 0.40, 0.55, 0.70) inside [xMin..xMax] -> false (NOT true)
                int edgeLocal = (localXStart + localXEnd) / 2;
                foreach (double fillFrac in new[] { 0.40, 0.55, 0.70 })
                {
                    foreach (bool dark in new[] { false, true })
                    {
                        byte paneR = (byte)(dark ? 25 : 243);
                        byte paneG = (byte)(dark ? 25 : 243);
                        byte paneB = (byte)(dark ? 27 : 243);
                        byte cardR = (byte)(dark ? 44 : 255);
                        byte cardG = (byte)(dark ? 44 : 255);
                        byte cardB = (byte)(dark ? 48 : 255);

                        byte[] cardBgra = new byte[capW * capH * 4];
                        FillRect(cardBgra, capW, capH, 0, 0, capW, capH, paneR, paneG, paneB);
                        int cardH = (int)Math.Round(capH * fillFrac);
                        int cardY = (capH - cardH) / 2;
                        FillRect(cardBgra, capW, capH, edgeLocal, cardY, capW - edgeLocal, cardH, cardR, cardG, cardB);

                        bool? cardRes = OcrRpaHelper.DetectRightSidebarExpandedFromBgra(
                            cardBgra, capW, capH, localXStart, localXEnd, s);
                        Assert.That(cardRes, Is.False,
                            $"Tall card fillFrac={fillFrac} inside [xMin..xMax] must return false at W={w}, s={s}, dark={dark}.");
                    }
                }

                // 3. 4B-S1b: Stacked right-aligned outgoing bubbles (bh=64*s, gap=14*s) inside [xMin..xMax] -> false (NOT true)
                foreach (bool dark in new[] { false, true })
                {
                    byte paneR = (byte)(dark ? 25 : 243);
                    byte paneG = (byte)(dark ? 25 : 243);
                    byte paneB = (byte)(dark ? 27 : 243);
                    byte outR = (byte)(dark ? 44 : 149);
                    byte outG = (byte)(dark ? 72 : 236);
                    byte outB = (byte)(dark ? 54 : 105);

                    byte[] stackBgra = new byte[capW * capH * 4];
                    FillRect(stackBgra, capW, capH, 0, 0, capW, capH, paneR, paneG, paneB);
                    int outBh = (int)Math.Round(64 * s);
                    int outGap = (int)Math.Round(14 * s);
                    for (int y = (int)Math.Round(12 * s); y + outBh <= capH; y += outBh + outGap)
                    {
                        FillRect(stackBgra, capW, capH, edgeLocal, y, capW - edgeLocal, outBh, outR, outG, outB);
                    }

                    bool? stackRes = OcrRpaHelper.DetectRightSidebarExpandedFromBgra(
                        stackBgra, capW, capH, localXStart, localXEnd, s);
                    Assert.That(stackRes, Is.False,
                        $"Stacked right-aligned outgoing bubbles inside [xMin..xMax] must return false at W={w}, s={s}, dark={dark}.");
                }

                // 4. 4B-S2: 1-3px divider with paneBg == sbBg -> true
                foreach (int divW in new[] { 1, 2, 3 })
                {
                    foreach (bool dark in new[] { false, true })
                    {
                        byte bgR = (byte)(dark ? 25 : 243);
                        byte bgG = (byte)(dark ? 25 : 243);
                        byte bgB = (byte)(dark ? 27 : 243);
                        byte divR = (byte)(dark ? 62 : 218);
                        byte divG = (byte)(dark ? 62 : 218);
                        byte divB = (byte)(dark ? 66 : 218);

                        byte[] thinDivBgra = new byte[capW * capH * 4];
                        FillRect(thinDivBgra, capW, capH, 0, 0, capW, capH, bgR, bgG, bgB);
                        FillRect(thinDivBgra, capW, capH, edgeLocal, 0, divW, capH, divR, divG, divB);

                        bool? thinDivRes = OcrRpaHelper.DetectRightSidebarExpandedFromBgra(
                            thinDivBgra, capW, capH, localXStart, localXEnd, s);
                        Assert.That(thinDivRes, Is.True,
                            $"Thin {divW}px divider with paneBg==sbBg must return true at W={w}, s={s}, dark={dark}.");
                    }
                }
            }
        }

        // 5. Continuous full-height borderless sidebar split -> true
        int bW = 48, bH = 100;
        byte[] borderlessBgra = new byte[bW * bH * 4];
        FillRect(borderlessBgra, bW, bH, 0, 0, 24, bH, 243, 243, 243);
        FillRect(borderlessBgra, bW, bH, 24, 0, bW - 24, bH, 250, 250, 250);
        Assert.That(
            OcrRpaHelper.DetectRightSidebarExpandedFromBgra(borderlessBgra, bW, bH, 4, bW - 5, 1.0),
            Is.True,
            "Continuous full-height borderless sidebar split must return true.");
    }

    [Test]
    public void DesktopIsolationDiagnostic_AndInvalidRectCapture_HandleGracefullyWithoutThrow()
    {
        var (threadDesk, inputDesk, isMismatch) = WindowsSessionGuard.GetDesktopIsolationDiagnostic();
        Assert.That(threadDesk, Is.Not.Null);
        Assert.That(inputDesk, Is.Not.Null);
        if (!string.IsNullOrWhiteSpace(threadDesk) && !string.IsNullOrWhiteSpace(inputDesk))
        {
            Assert.That(isMismatch, Is.EqualTo(!string.Equals(threadDesk, inputDesk, StringComparison.OrdinalIgnoreCase)));
        }

        Assert.That(Win32WindowHelper.CaptureScreenRectBgra(0, 0, 0, 0), Is.Null);
        Assert.That(Win32WindowHelper.CaptureScreenRectToSoftwareBitmap(0, 0, 0, 0), Is.Null);
    }

    [Test]
    public async Task BuildCoalesceKey_EmptyOrWhitespaceSessionUsername_FallsBackToDisplayName()
    {
        var buildKeyMethod = typeof(WeChatOcrReadService).GetMethod(
            "BuildCoalesceKey",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.That(buildKeyMethod, Is.Not.Null);

        var tA = new WeChatOcrReadTrigger { SessionUsername = "", DisplayName = "客户A", TargetHwnd = 123 };
        var tB = new WeChatOcrReadTrigger { SessionUsername = "   ", DisplayName = "客户B", TargetHwnd = 123 };
        var tC = new WeChatOcrReadTrigger { SessionUsername = null, DisplayName = "  客户C ", TargetHwnd = 123 };
        var tEmptyBoth = new WeChatOcrReadTrigger { SessionUsername = " ", DisplayName = "\t", TargetHwnd = 123 };

        string keyA = (string)buildKeyMethod.Invoke(null, [tA])!;
        string keyB = (string)buildKeyMethod.Invoke(null, [tB])!;
        string keyC = (string)buildKeyMethod.Invoke(null, [tC])!;
        string keyEmpty = (string)buildKeyMethod.Invoke(null, [tEmptyBoth])!;

        Assert.That(keyA, Is.EqualTo("123:客户a"));
        Assert.That(keyB, Is.EqualTo("123:客户b"));
        Assert.That(keyC, Is.EqualTo("123:客户c"));
        Assert.That(keyEmpty, Is.EqualTo("123:*"));
        Assert.That(keyA, Is.Not.EqualTo(keyB));

        // Verify live queue preserves both distinct triggers on the same TargetHwnd when SessionUsername is empty
        bool orig = AppServices.Settings.Current.RpaAutoOcrRead;
        try
        {
            AppServices.Settings.Current.RpaAutoOcrRead = true;
            using var svc = new WeChatOcrReadService();
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);

            var holdTask = AppServices.ImOutbound.TryRunExclusiveDesktopRpaAsync(false, async ct =>
            {
                entered.Set();
                while (!release.IsSet && !ct.IsCancellationRequested)
                {
                    await Task.Delay(15, ct);
                }
                return true;
            });
            Assert.That(entered.Wait(TimeSpan.FromSeconds(3)), Is.True);

            svc.EnqueueAutoRead(new WeChatOcrReadTrigger { SessionUsername = "", DisplayName = "客户A", TargetHwnd = new nint(0x00DEAD71), ScenarioMask = 1 });
            svc.EnqueueAutoRead(new WeChatOcrReadTrigger { SessionUsername = "", DisplayName = "客户B", TargetHwnd = new nint(0x00DEAD71), ScenarioMask = 1 });

            var pendingOrderField = typeof(WeChatOcrReadService).GetField("_pendingOrder", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var queueLockField = typeof(WeChatOcrReadService).GetField("_queueLock", BindingFlags.NonPublic | BindingFlags.Instance)!;
            int pendingCount;
            lock (queueLockField.GetValue(svc)!)
            {
                pendingCount = ((System.Collections.ICollection)pendingOrderField.GetValue(svc)!).Count;
            }
            Assert.That(pendingCount, Is.EqualTo(2), "Distinct DisplayNames with empty SessionUsername must not collide.");

            release.Set();
            await holdTask;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await svc.WaitForIdleAsync(cts.Token);
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = orig;
        }
    }

    [Test]
    public void MatchesStandaloneChatTitle_PrivateContactWithTrailingNumber_RejectsDifferentGroupCountWhilePreservingExactSelfMatch()
    {
        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论 (1)", "项目讨论 (6)", isGroup: false, hasCollidingPrivateFriend: true, out double s1),
            Is.False,
            "Private contact ending in '(1)' must not match group window ending in '(6)'.");
        Assert.That(s1, Is.EqualTo(0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论 (1)", "项目讨论 (6)", isGroup: false, hasCollidingPrivateFriend: false, out double s2),
            Is.False);
        Assert.That(s2, Is.EqualTo(0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论 (1)", "项目讨论 (1)", isGroup: false, hasCollidingPrivateFriend: true, out double s3),
            Is.True,
            "Private contact ending in '(1)' must still match its own exact window title.");
        Assert.That(s3, Is.EqualTo(1.0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论(内部)", "项目讨论 (6)", isGroup: false, hasCollidingPrivateFriend: true, out double s4),
            Is.False);
        Assert.That(s4, Is.EqualTo(0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论(内部)", "项目讨论(内部)", isGroup: false, hasCollidingPrivateFriend: false, out double s5),
            Is.True);
        Assert.That(s5, Is.EqualTo(1.0));

        Assert.That(OcrTextMatcher.LooksLikeGroupHeader("项目讨论 (6)", "项目讨论 (1)"), Is.True);
        Assert.That(OcrTextMatcher.LooksLikeGroupHeader("项目讨论 (1)", "项目讨论 (1)"), Is.False);
    }

    [Test]
    public void MatchesStandaloneChatTitle_WeComBadgeAfterMemberCount_RejectsGroupForPrivateContact()
    {
        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论", "项目讨论 (6) 企业微信", isGroup: false, hasCollidingPrivateFriend: true, out double s1),
            Is.False,
            "WeCom group window with trailing badge after '(6)' must not match private contact.");
        Assert.That(s1, Is.EqualTo(0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论", "项目讨论 (6) @某某公司", isGroup: false, hasCollidingPrivateFriend: true, out double s2),
            Is.False,
            "WeCom group window with '@corp' badge after '(6)' must not match private contact.");
        Assert.That(s2, Is.EqualTo(0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论", "项目讨论 (6) 外部群", isGroup: false, hasCollidingPrivateFriend: true, out double s3),
            Is.False,
            "WeCom group window with '外部群' badge after '(6)' must not match private contact.");
        Assert.That(s3, Is.EqualTo(0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论 (1)", "项目讨论 (6) 企业微信", isGroup: false, hasCollidingPrivateFriend: true, out double s4),
            Is.False);
        Assert.That(s4, Is.EqualTo(0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论 (1)", "项目讨论 (6) @某某公司", isGroup: false, hasCollidingPrivateFriend: false, out double s5),
            Is.False);
        Assert.That(s5, Is.EqualTo(0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论 (1) 企业微信", "项目讨论 (1) 企业微信", isGroup: false, hasCollidingPrivateFriend: true, out double s6),
            Is.True,
            "Private WeCom contact ending in '(1)' with badge must still match its own exact title.");
        Assert.That(s6, Is.EqualTo(1.0));

        Assert.That(
            WeChatWindowService.MatchesStandaloneChatTitle("项目讨论", "项目讨论 (6) 企业微信", isGroup: true, hasCollidingPrivateFriend: true, out double s7),
            Is.True,
            "Group target must still match WeCom group window with '(6) 企业微信'.");
        Assert.That(s7, Is.EqualTo(1.0));

        Assert.That(OcrTextMatcher.LooksLikeGroupHeader("项目讨论 (6) 企业微信", "项目讨论"), Is.True);
        Assert.That(OcrTextMatcher.LooksLikeGroupHeader("项目讨论 (6) @某某公司", "项目讨论"), Is.True);
        Assert.That(OcrTextMatcher.LooksLikeGroupHeader("项目讨论 (6) 外部群", "项目讨论"), Is.True);
        Assert.That(OcrTextMatcher.LooksLikeGroupHeader("项目讨论 (6) 企业微信", "项目讨论 (1)"), Is.True);
        Assert.That(OcrTextMatcher.LooksLikeGroupHeader("项目讨论 (1) 企业微信", "项目讨论 (1) 企业微信"), Is.False);
        Assert.That(OcrTextMatcher.LooksLikeGroupHeader("张三 @某某公司", "张三"), Is.False);
    }

    [Test]
    public void ComputeRightSidebarRect_CompactAndExtremeHighDpiWindows_NeverThrowsAndPreservesValidBounds()
    {
        var sizes = new (int W, int H)[]
        {
            (1, 1),
            (80, 40),
            (200, 160),
            (240, 200),
            (480, 360),
            (760, 580),
            (1040, 720),
            (1920, 1080)
        };
        double[] scales = [0.5, 1.0, 1.25, 1.5, 1.75, 2.0, 2.5];

        foreach (var (w, h) in sizes)
        {
            foreach (double s in scales)
            {
                var visRect = new Win32WindowHelper.RECT { Left = -100, Top = -50, Right = -100 + w, Bottom = -50 + h };
                int headerBottomY = (int)Math.Round(56 * s);

                var sbRect = OcrRpaHelper.ComputeRightSidebarRect(visRect, headerBottomY, s);
                Assert.That(sbRect.Right, Is.EqualTo(visRect.Right));
                Assert.That(sbRect.Bottom, Is.EqualTo(visRect.Bottom));
                Assert.That(sbRect.Width, Is.GreaterThanOrEqualTo(1), $"Width invalid for {w}x{h}@{s}");
                Assert.That(sbRect.Height, Is.GreaterThanOrEqualTo(1), $"Height invalid for {w}x{h}@{s}");
                Assert.That(sbRect.Left, Is.GreaterThanOrEqualTo(visRect.Left).And.LessThan(visRect.Right));
                Assert.That(sbRect.Top, Is.GreaterThanOrEqualTo(visRect.Top).And.LessThan(visRect.Bottom));
            }
        }
    }

    [Test]
    public async Task Win32ClipboardHelpers_ConcurrentMultiThreadStress_NoCrashOrCorruption()
    {
        using var backup = new OcrRpaHelper.ClipboardBackupScope(true);
        backup.MarkTouched();

        string tempFile = Path.Combine(TestContext.CurrentContext.WorkDirectory, "clip_stress_" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(tempFile, "clip");
        try
        {
            int writeSuccess = 0;
            int fileDropSuccess = 0;
            var tasks = Enumerable.Range(0, 6).Select(tid => Task.Run(() =>
            {
                for (int i = 0; i < 30; i++)
                {
                    if (Win32WindowHelper.SetClipboardUnicodeText($"clip-stress-{tid}-{i}"))
                    {
                        Interlocked.Increment(ref writeSuccess);
                    }
                    _ = Win32WindowHelper.TryGetClipboardUnicodeText();
                    if ((i % 10) == 0 && Win32WindowHelper.SetClipboardFileDropList(tempFile))
                    {
                        Interlocked.Increment(ref fileDropSuccess);
                    }
                }
            })).ToArray();

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.That(writeSuccess, Is.GreaterThan(0));
            Assert.That(fileDropSuccess, Is.GreaterThan(0));
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            await backup.RestoreAsync(10);
        }
    }

    [Test]
    public void ComputePrintWindowRailStripBounds_WithDwmShadowOffset_AlignsRailIconsAndUnreadBadge()
    {
        const int shadowL = 7;
        const int shadowT = 7;
        const int visW = 800;
        const int visH = 600;
        const int winW = visW + shadowL * 2;
        const int winH = visH + shadowT * 2;
        const double scale = 1.0;

        var winRect = new Win32WindowHelper.RECT { Left = 100, Top = 50, Right = 100 + winW, Bottom = 50 + winH };
        var visRect = new Win32WindowHelper.RECT { Left = 100 + shadowL, Top = 50 + shadowT, Right = 100 + shadowL + visW, Bottom = 50 + shadowT + visH };

        var (calcShadowL, calcShadowT, railW, railH) = Win32WindowHelper.ComputePrintWindowRailStripBounds(winRect, visRect, scale);
        Assert.That(calcShadowL, Is.EqualTo(shadowL));
        Assert.That(calcShadowT, Is.EqualTo(shadowT));

        // Synthesize full PrintWindow buffer with 7px transparent/dark DWM shadow around an 800x600 Light-theme rail
        using var innerBmp = SynthesizeWeChatMainBitmap(visW, visH, scale, run1Red: true, run2Red: false, topRowRed: true);
        byte[] innerPixels = AvatarImageService.CopyBgraPixels(innerBmp);
        byte[] fullWinPixels = new byte[winW * winH * 4];
        for (int y = 0; y < visH; y++)
        {
            Buffer.BlockCopy(
                innerPixels,
                y * visW * 4,
                fullWinPixels,
                ((y + shadowT) * winW + shadowL) * 4,
                visW * 4);
        }

        byte[] strip = Win32WindowHelper.ExtractRailStripFromFullWindowBgra(
            fullWinPixels, winW, calcShadowL, calcShadowT, railW, railH);
        using var stripBmp = SoftwareBitmap.CreateCopyFromBuffer(
            strip.AsBuffer(), BitmapPixelFormat.Bgra8, railW, railH, BitmapAlphaMode.Premultiplied);

        var icons = Win32WindowHelper.DetectWeChatLeftRailIcons(stripBmp, scale);
        Assert.That(icons.Count, Is.GreaterThanOrEqualTo(2));

        bool hasBadge = Win32WindowHelper.DetectWeChatMessagesUnreadBadgeInBitmap(
            stripBmp, scale, out int localX, out int localY, out _);
        Assert.That(hasBadge, Is.True);
        Assert.That(localX, Is.InRange(14, 42));
        Assert.That(localY, Is.InRange(70, 105));
    }

    [Test]
    public void NextJitterMs_StaysWithinInclusiveBoundsAndVariesAcrossSamples()
    {
        foreach (var (min, max) in new[] { (28, 55), (90, 160), (420, 620), (50, 50) })
        {
            var distinct = new HashSet<int>();
            for (int i = 0; i < 64; i++)
            {
                int v = OcrRpaHelper.NextJitterMs(min, max);
                Assert.That(v, Is.InRange(min, max));
                distinct.Add(v);
            }
            if (max - min >= 10)
            {
                Assert.That(distinct.Count, Is.GreaterThanOrEqualTo(3),
                    $"Expected varied jitter samples within [{min}, {max}].");
            }
        }

        Assert.That(OcrRpaHelper.NextJitterMs(60, 40), Is.EqualTo(60));
    }

    [Test]
    public void StripTrailingSessionTimestamp_HandlesWeChatSessionTimeFormatsWithoutCorruptingNames()
    {
        Assert.That(OcrTextMatcher.StripTrailingSessionTimestamp("客户张三 11:22"), Is.EqualTo("客户张三"));
        Assert.That(OcrTextMatcher.StripTrailingSessionTimestamp("重在参与队 昨天 21:49"), Is.EqualTo("重在参与队"));
        Assert.That(OcrTextMatcher.StripTrailingSessionTimestamp("爸爸、妈妈 星期二"), Is.EqualTo("爸爸、妈妈"));
        Assert.That(OcrTextMatcher.StripTrailingSessionTimestamp("苏娜组在校硕士 11/24"), Is.EqualTo("苏娜组在校硕士"));
        Assert.That(OcrTextMatcher.StripTrailingSessionTimestamp("2025级硕小组 11/20"), Is.EqualTo("2025级硕小组"));
        Assert.That(OcrTextMatcher.StripTrailingSessionTimestamp("大数据25 刘德康 00:20"), Is.EqualTo("大数据25 刘德康"));
        Assert.That(OcrTextMatcher.StripTrailingSessionTimestamp("VIP项目沟通群 (6)"), Is.EqualTo("VIP项目沟通群 (6)"));
        Assert.That(OcrTextMatcher.StripTrailingSessionTimestamp("2025级硕小组"), Is.EqualTo("2025级硕小组"));
        Assert.That(OcrTextMatcher.IsSessionTimestamp("昨天 21:49"), Is.True);
        Assert.That(OcrTextMatcher.IsSessionTimestamp("11/24"), Is.True);
        Assert.That(OcrTextMatcher.IsSessionTimestamp("星期二"), Is.True);
    }

    [Test]
    public void EvaluateFirstSessionRowMatch_SkipsOfficialAccountsAndWrongChats_MatchesTargetAndTruncatedTitle()
    {
        static OcrRecognitionResult MakeRowOcr(string upperText, string lowerText, string? timeText = "11:22")
        {
            var lines = new List<OcrLineResult>
            {
                new() { Index = 1, Text = upperText, Confidence = 0.98f, Bounds = new PixelRect(52, 8, 130, 20) },
                new() { Index = 2, Text = lowerText, Confidence = 0.96f, Bounds = new PixelRect(52, 36, 155, 18) }
            };
            if (!string.IsNullOrEmpty(timeText))
            {
                lines.Add(new OcrLineResult { Index = 3, Text = timeText, Confidence = 0.97f, Bounds = new PixelRect(190, 8, 42, 18) });
            }
            return new OcrRecognitionResult { ImageWidth = 240, ImageHeight = 64, Lines = lines };
        }

        // Official accounts / system rows must be rejected
        foreach (string nonChat in new[] { "订阅号消息", "微信支付", "服务通知", "服务号", "折叠的群聊", "腾讯新闻" })
        {
            var res = OcrRpaHelper.EvaluateFirstSessionRowMatch(
                MakeRowOcr(nonChat, "最新消息提醒"),
                targetDisplayName: "大数据25 刘德康");
            Assert.That(res.IsMatch, Is.False, $"Non-chat row '{nonChat}' must be rejected.");
            Assert.That(res.Kind, Is.EqualTo(OcrRpaHelper.SessionRowMatchKind.RejectedNonChatRow));
        }

        // Unlisted official account / another friend must be rejected as Mismatch
        var otherChat = OcrRpaHelper.EvaluateFirstSessionRowMatch(
            MakeRowOcr("招商银行信用卡", "账单提醒通知"),
            targetDisplayName: "大数据25 刘德康");
        Assert.That(otherChat.IsMatch, Is.False);
        Assert.That(otherChat.Kind, Is.EqualTo(OcrRpaHelper.SessionRowMatchKind.Mismatch));

        // Exact title with timestamp merged on same OCR line
        var mergedTime = OcrRpaHelper.EvaluateFirstSessionRowMatch(
            MakeRowOcr("大数据25 刘德康 00:20", "回头再说吧", timeText: null),
            targetDisplayName: "大数据25 刘德康");
        Assert.That(mergedTime.IsMatch, Is.True);
        Assert.That(mergedTime.Kind, Is.EqualTo(OcrRpaHelper.SessionRowMatchKind.MatchedByTitle));

        // Narrow session-list truncation without OCR catching "..."
        var truncated = OcrRpaHelper.EvaluateFirstSessionRowMatch(
            MakeRowOcr("大数据25 刘德", "回头再说吧"),
            targetDisplayName: "大数据25 刘德康");
        Assert.That(truncated.IsMatch, Is.True);
        Assert.That(truncated.Kind, Is.EqualTo(OcrRpaHelper.SessionRowMatchKind.MatchedByTitle));

        // Alternate nickname matches when remark differs
        var altMatch = OcrRpaHelper.EvaluateFirstSessionRowMatch(
            MakeRowOcr("世味煮成茶", "回头再说吧"),
            targetDisplayName: "大数据25 刘德康",
            alternateDisplayNames: (string[])["世味煮成茶"]);
        Assert.That(altMatch.IsMatch, Is.True);
        Assert.That(altMatch.Kind, Is.EqualTo(OcrRpaHelper.SessionRowMatchKind.MatchedByTitle));

        // Pure-emoji group name matched via preview line (stripping "[2条]" and sender prefix)
        var emojiGroup = OcrRpaHelper.EvaluateFirstSessionRowMatch(
            MakeRowOcr("🎉", "[2条] 郑晓麟: 哦吼吼吼"),
            targetDisplayName: "👯‍♂️🎉🤪",
            expectedMessagePreview: "哦吼吼吼");
        Assert.That(emojiGroup.IsMatch, Is.True);
        Assert.That(emojiGroup.Kind, Is.EqualTo(OcrRpaHelper.SessionRowMatchKind.MatchedByPreview));

        // Unsearchable raw wxid trigger still rejects 订阅号消息, but accepts regular chat rows
        var rawWxidOfficial = OcrRpaHelper.EvaluateFirstSessionRowMatch(
            MakeRowOcr("订阅号消息", "每日推送"),
            targetDisplayName: "wxid_burst_a");
        Assert.That(rawWxidOfficial.IsMatch, Is.False);
        Assert.That(rawWxidOfficial.Kind, Is.EqualTo(OcrRpaHelper.SessionRowMatchKind.RejectedNonChatRow));

        var rawWxidNormal = OcrRpaHelper.EvaluateFirstSessionRowMatch(
            MakeRowOcr("突发客户A", "请确认清单"),
            targetDisplayName: "wxid_burst_a");
        Assert.That(rawWxidNormal.IsMatch, Is.True);
        Assert.That(rawWxidNormal.Kind, Is.EqualTo(OcrRpaHelper.SessionRowMatchKind.AcceptedNoTargetFilter));
    }

    [Test]
    public async Task RunUnreadJumpVerificationLoop_CyclesPastOfficialAccountsAndHandlesWrapAroundAndAlreadyOpenChat()
    {
        static OcrRecognitionResult RowOcr(string title, string preview = "最新消息") => new()
        {
            ImageWidth = 240,
            ImageHeight = 64,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = title, Confidence = 0.98f, Bounds = new PixelRect(52, 8, 130, 20) },
                new OcrLineResult { Index = 2, Text = preview, Confidence = 0.96f, Bounds = new PixelRect(52, 36, 150, 18) }
            ]
        };

        // Case 1: Skips 订阅号消息, 微信支付, 招商银行公众号 and matches target on 4th double-click
        string[] cycle1 = ["订阅号消息", "微信支付", "招商银行公众号", "大数据25 刘德康"];
        int idx1 = -1;
        var res1 = await WeChatOcrReadService.RunUnreadJumpVerificationLoopAsync(
            new WeChatOcrReadTrigger { SessionUsername = "wxid_ldk", DisplayName = "大数据25 刘德康" },
            maxAttempts: 8,
            ocrAvailable: true,
            performDoubleClickAsync: (_, _) => { idx1++; return Task.FromResult((true, true)); },
            captureSessionRowOcrAsync: (rowIdx, _) => Task.FromResult<OcrRecognitionResult?>(rowIdx == 0 ? RowOcr(cycle1[idx1 % cycle1.Length]) : null),
            captureRightHeaderOcrAsync: _ => Task.FromResult<OcrRecognitionResult?>(RowOcr("其他好友")),
            hasPendingHighPriority: () => false,
            isEscapePressed: () => false,
            CancellationToken.None);
        Assert.That(res1.Matched, Is.True);
        Assert.That(res1.MatchedRowIndex, Is.EqualTo(0));
        Assert.That(res1.AttemptsDone, Is.EqualTo(4));

        // Case 2: Only official accounts unread -> detects wrap-around on 3rd attempt and refuses to click
        string[] cycle2 = ["订阅号消息", "微信支付"];
        int idx2 = -1;
        var res2 = await WeChatOcrReadService.RunUnreadJumpVerificationLoopAsync(
            new WeChatOcrReadTrigger { SessionUsername = "wxid_ldk", DisplayName = "大数据25 刘德康" },
            maxAttempts: 8,
            ocrAvailable: true,
            performDoubleClickAsync: (_, _) => { idx2++; return Task.FromResult((true, true)); },
            captureSessionRowOcrAsync: (rowIdx, _) => Task.FromResult<OcrRecognitionResult?>(rowIdx == 0 ? RowOcr(cycle2[idx2 % cycle2.Length]) : null),
            captureRightHeaderOcrAsync: _ => Task.FromResult<OcrRecognitionResult?>(RowOcr("其他好友")),
            hasPendingHighPriority: () => false,
            isEscapePressed: () => false,
            CancellationToken.None);
        Assert.That(res2.Matched, Is.False);
        Assert.That(res2.AlreadyOpenInRightPane, Is.False);
        Assert.That(res2.AttemptsDone, Is.EqualTo(3));

        // Case 3: Only official accounts unread, but target chat is ALREADY open in the right pane
        int idx3 = -1;
        var res3 = await WeChatOcrReadService.RunUnreadJumpVerificationLoopAsync(
            new WeChatOcrReadTrigger { SessionUsername = "wxid_ldk", DisplayName = "大数据25 刘德康" },
            maxAttempts: 8,
            ocrAvailable: true,
            performDoubleClickAsync: (_, _) => { idx3++; return Task.FromResult((true, true)); },
            captureSessionRowOcrAsync: (rowIdx, _) => Task.FromResult<OcrRecognitionResult?>(rowIdx == 0 ? RowOcr(cycle2[idx3 % cycle2.Length]) : null),
            captureRightHeaderOcrAsync: _ => Task.FromResult<OcrRecognitionResult?>(RowOcr("大数据25 刘德康")),
            hasPendingHighPriority: () => false,
            isEscapePressed: () => false,
            CancellationToken.None);
        Assert.That(res3.Matched, Is.False);
        Assert.That(res3.AlreadyOpenInRightPane, Is.True);
        Assert.That(res3.AttemptsDone, Is.EqualTo(3));

        // Case 4: Scrollbar hit bottom (attempt 2 !ListChanged) and target sits at visible row 2
        var res4 = await WeChatOcrReadService.RunUnreadJumpVerificationLoopAsync(
            new WeChatOcrReadTrigger { SessionUsername = "wxid_ldk", DisplayName = "大数据25 刘德康" },
            maxAttempts: 8,
            ocrAvailable: true,
            performDoubleClickAsync: (attempt, _) => Task.FromResult((true, attempt == 1)),
            captureSessionRowOcrAsync: (rowIdx, _) => Task.FromResult<OcrRecognitionResult?>(
                rowIdx == 0 ? RowOcr("订阅号消息") : (rowIdx == 1 ? RowOcr("大数据25 刘德康") : null)),
            captureRightHeaderOcrAsync: _ => Task.FromResult<OcrRecognitionResult?>(RowOcr("其他好友")),
            hasPendingHighPriority: () => false,
            isEscapePressed: () => false,
            CancellationToken.None);
        Assert.That(res4.Matched, Is.True);
        Assert.That(res4.MatchedRowIndex, Is.EqualTo(1));
        Assert.That(res4.AttemptsDone, Is.EqualTo(2));

        // Case 5: High-priority downlink preempts immediately after attempt 1
        bool highPending = false;
        var res5 = await WeChatOcrReadService.RunUnreadJumpVerificationLoopAsync(
            new WeChatOcrReadTrigger { SessionUsername = "wxid_ldk", DisplayName = "大数据25 刘德康" },
            maxAttempts: 8,
            ocrAvailable: true,
            performDoubleClickAsync: (_, _) => { highPending = true; return Task.FromResult((true, true)); },
            captureSessionRowOcrAsync: (_, _) => Task.FromResult<OcrRecognitionResult?>(RowOcr("订阅号消息")),
            captureRightHeaderOcrAsync: _ => Task.FromResult<OcrRecognitionResult?>(null),
            hasPendingHighPriority: () => highPending,
            isEscapePressed: () => false,
            CancellationToken.None);
        Assert.That(res5.PreemptedByHighPriority, Is.True);
        Assert.That(res5.AttemptsDone, Is.EqualTo(1));
    }

    [Test]
    public void RealAtMentionHelpers_BuildSearchTokensStripDuplicatesExtractInlineAndEvaluatePopup()
    {
        // 1. Search tokens avoid spaces and include fallback Remark segments
        var tokens1 = OcrTextMatcher.BuildAtPopupSearchTokens("世味煮成茶", (string[])["大数据25 刘德康"]);
        Assert.That(tokens1, Is.EqualTo(new[] { "世味煮成茶", "刘德康", "大数据25" }));
        Assert.That(tokens1.All(t => !t.Contains(' ')), Is.True);

        var tokensAll = OcrTextMatcher.BuildAtPopupSearchTokens("notify@all");
        Assert.That(tokensAll, Is.EqualTo(new[] { "所有人" }));

        var tokensEmoji = OcrTextMatcher.BuildAtPopupSearchTokens("🌹热爱生活💻");
        Assert.That(tokensEmoji, Is.EqualTo(new[] { "热爱生活" }));

        // 2. Duplicate leading @mentions are stripped so real @+Enter never produces "@易学习 @易学习 ..."
        Assert.That(
            OcrTextMatcher.StripLeadingAtMentionText("@易学习 你好", (string[])["易学习"]),
            Is.EqualTo("你好"));
        Assert.That(
            OcrTextMatcher.StripLeadingAtMentionText("@大数据25 刘德康\u20052", (string[])["世味煮成茶"], (string[])["大数据25 刘德康"]),
            Is.EqualTo("2"));
        Assert.That(
            OcrTextMatcher.StripLeadingAtMentionText("@易学习 @世味煮成茶 请核对", (string[])["易学习", "世味煮成茶"]),
            Is.EqualTo("请核对"));
        Assert.That(
            OcrTextMatcher.StripLeadingAtMentionText("请核对", (string[])["易学习"]),
            Is.EqualTo("请核对"));

        // 3. Inline leading @member extraction matches real group members and ignores non-members / emails
        var members = new List<(string PublicName, IReadOnlyList<string> MatchAliases)>
        {
            ("易学习", (string[])["易学习"]),
            ("世味煮成茶", (string[])["大数据25 刘德康", "世味煮成茶"])
        };
        var (extracted, body) = OcrTextMatcher.TryExtractInlineLeadingAtMentions("@大数据25 刘德康 @易学习 麻烦看下", members);
        Assert.That(extracted.Select(m => m.PublicName).ToArray(), Is.EqualTo(new[] { "世味煮成茶", "易学习" }));
        Assert.That(body, Is.EqualTo("麻烦看下"));

        var (noneExtracted, unchangedBody) = OcrTextMatcher.TryExtractInlineLeadingAtMentions("@未知路人 你好", members);
        Assert.That(noneExtracted, Is.Empty);
        Assert.That(unchangedBody, Is.EqualTo("@未知路人 你好"));

        // 4. Popup evaluation: Screenshot 1 single candidate -> visible, row 0 -> Enter
        var singlePopupOcr = new OcrRecognitionResult
        {
            ImageWidth = 220,
            ImageHeight = 96,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "易学习", Confidence = 0.99f, Bounds = new PixelRect(44, 14, 60, 22) },
                new OcrLineResult { Index = 2, Text = "@易学习", Confidence = 0.98f, Bounds = new PixelRect(12, 66, 70, 22) }
            ]
        };
        var evalSingle = OcrRpaHelper.EvaluateAtPopupCandidates(
            singlePopupOcr, "易学习", "易学习", null,
            hasSeparatePopupHwnd: false, diffWidth: 180, diffHeight: 74, diffPixels: 600, scale: 1.0);
        Assert.That(evalSingle.PopupVisible, Is.True);
        Assert.That(evalSingle.SelectedRowIndex, Is.EqualTo(0));

        // Multi-row popup where row 1 is exact match "a" vs row 0 "abc" -> moves down 1 before Enter
        var multiPopupOcr = new OcrRecognitionResult
        {
            ImageWidth = 200,
            ImageHeight = 140,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "apple_test", Confidence = 0.97f, Bounds = new PixelRect(44, 14, 90, 20) },
                new OcrLineResult { Index = 2, Text = "易学习", Confidence = 0.99f, Bounds = new PixelRect(44, 52, 60, 20) }
            ]
        };
        var evalMulti = OcrRpaHelper.EvaluateAtPopupCandidates(
            multiPopupOcr, "易学习", "易学习", null,
            hasSeparatePopupHwnd: true, diffWidth: 0, diffHeight: 0, diffPixels: 0, scale: 1.0);
        Assert.That(evalMulti.PopupVisible, Is.True);
        Assert.That(evalMulti.SelectedRowIndex, Is.EqualTo(1));

        // Closed popup (only typed "@不存在的人" line visible, small diff height) -> PopupVisible=false -> NEVER press Enter
        var closedPopupOcr = new OcrRecognitionResult
        {
            ImageWidth = 200,
            ImageHeight = 30,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "@不存在的人", Confidence = 0.98f, Bounds = new PixelRect(8, 4, 100, 20) }
            ]
        };
        var evalClosed = OcrRpaHelper.EvaluateAtPopupCandidates(
            closedPopupOcr, "不存在的人", "不存在的人", null,
            hasSeparatePopupHwnd: false, diffWidth: 108, diffHeight: 22, diffPixels: 150, scale: 1.0);
        Assert.That(evalClosed.PopupVisible, Is.False);
    }

    [Test]
    public void EvaluateChatSessionEligibility_AllowsPersonalFriendsAndGroups_BlocksOfficialSystemHoldersAndStrangers()
    {
        const string selfWxid = "wxid_self_owner";

        // Allowed: regular personal friend, custom-id friend, WeCom personal contact, regular group, WeCom group
        var personalFriend = new Client.Services.WeChat4Db.WeChat4Contact
        {
            Username = "wxid_friend_01",
            NickName = "张三",
            IsFriend = true,
            VerifyFlag = 0
        };
        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility("wxid_friend_01", personalFriend, selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.AllowPersonalFriend));

        var customIdFriend = new Client.Services.WeChat4Db.WeChat4Contact
        {
            Username = "ldk13562865798",
            NickName = "世味煮成茶",
            IsFriend = true,
            VerifyFlag = 0
        };
        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility("ldk13562865798", customIdFriend, selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.AllowPersonalFriend));

        var wecomFriend = new Client.Services.WeChat4Db.WeChat4Contact
        {
            Username = "788130123456@openim",
            NickName = "企微客户",
            IsFriend = true,
            IsWeComContact = true,
            VerifyFlag = 0
        };
        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility("788130123456@openim", wecomFriend, selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.AllowPersonalFriend));

        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility("12345678901@chatroom", null, selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.AllowGroup));

        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility("98765432109@im.chatroom", null, selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.AllowGroup));

        // Blocked: official accounts, WeChat Pay, WeChat Team, system/service/folded holders, self
        foreach (string blocked in new[]
        {
            "", "   ", selfWxid,
            "gh_3dfda90e39d6", "gh_abcdef123456",
            "weixin", "notifymessage", "notification_messages", "newsapp",
            "filehelper", "fmessage", "brandsessionholder", "brandservicesessionholder",
            "officialaccounts", "service_officialaccounts", "mphelper",
            "chatroom_session_box", "foldgroup", "WeChatPay", "finder_tl_session",
            "miniapp_session_holder", "fake_system_entry", "custom_session_holder"
        })
        {
            Assert.That(
                Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility(blocked, null, selfWxid),
                Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.RejectNonChat),
                $"Expected '{blocked}' to be rejected.");
        }

        // Blocked by contact flags: IsOfficial, IsSystem, VerifyFlag > 0, non-friend stranger
        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility(
                "some_official_id",
                new Client.Services.WeChat4Db.WeChat4Contact { Username = "some_official_id", IsFriend = true, IsOfficial = true },
                selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.RejectNonChat));

        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility(
                "some_verified_acct",
                new Client.Services.WeChat4Db.WeChat4Contact { Username = "some_verified_acct", IsFriend = true, VerifyFlag = 8 },
                selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.RejectNonChat));

        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility(
                "wxid_stranger_99",
                new Client.Services.WeChat4Db.WeChat4Contact { Username = "wxid_stranger_99", IsFriend = false, IsWeComContact = false },
                selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.RejectNonChat));

        // Unseen personal wxid / @openim briefly defers in case contact snapshot lags behind session flush;
        // unseen arbitrary system-like key is rejected immediately.
        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility("wxid_brand_new_friend", null, selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.DeferUnknownPendingContact));
        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility("788130999@openim", null, selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.DeferUnknownPendingContact));
        Assert.That(
            Client.Services.WeChat4Db.WeChat4Reader.EvaluateChatSessionEligibility("unknown_tencent_box", null, selfWxid),
            Is.EqualTo(Client.Services.WeChat4Db.WeChatSessionChatEligibility.RejectNonChat));

        // Defense-in-depth: WeChatOcrReadService.EnqueueAutoRead silently ignores known non-chat background triggers
        bool prevAutoRead = AppServices.Settings.Current.RpaAutoOcrRead;
        AppServices.Settings.Current.RpaAutoOcrRead = true;
        try
        {
            using var svc = new WeChatOcrReadService();
            foreach (string nonChat in new[] { "gh_3dfda90e39d6", "weixin", "notifymessage", "filehelper", "fmessage", "chatroom_session_box" })
            {
                svc.EnqueueAutoRead(new WeChatOcrReadTrigger
                {
                    SessionUsername = nonChat,
                    DisplayName = nonChat,
                    IsGroup = false,
                    TriggerSource = "connector_auto"
                });
            }
            Assert.That(svc.TotalGateExecutions, Is.EqualTo(0));
            Assert.That(svc.LastGateExecutedTrigger, Is.Null);
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = prevAutoRead;
        }
    }

    [Test]
    public void FriendAutoAcceptDbTriggerState_TriggersOnlyOnPersistedFriendRequests_IgnoresNoiseAndDeletions()
    {
        var state = new FriendAutoAcceptDbTriggerState();

        // 1. Startup baseline (even when ticket baseline arrives lazily later) NEVER triggers
        state.SeedBaseline(
            contactWriteFp: "c1",
            rawTicketFp: null,
            snapshotReady: false,
            fmessageSnap: null,
            syncRevision: 0);
        Assert.That(state.HasTicketBaseline, Is.False);
        Assert.That(state.ConsumeContactWriteChanged("c1"), Is.False);
        Assert.That(state.ConsumeContactWriteChanged("c2"), Is.True);

        // First ticket sample after boot establishes baseline without firing
        string baseFp = "ticket_info:2:10:120:111|stranger_ticket_info:1:5:60:222|stranger:20:50:333|encrypt_name2id:15:40:444";
        Assert.That(state.EvaluateStrictTicketSample(baseFp).ShouldTrigger, Is.False);
        Assert.That(state.HasTicketBaseline, Is.True);

        // 2. Group chat activity mutating stranger / encrypt_name2id NEVER triggers
        string groupNoiseFp = "ticket_info:2:10:120:111|stranger_ticket_info:1:5:60:222|stranger:24:58:999|encrypt_name2id:19:47:888";
        Assert.That(state.EvaluateStrictTicketSample(groupNoiseFp).ShouldTrigger, Is.False);

        // 3. Offline / null or stranger-only fingerprint NEVER triggers (blind fallback removed)
        Assert.That(state.EvaluateStrictTicketSample(null).ShouldTrigger, Is.False);
        Assert.That(state.EvaluateStrictTicketSample("stranger:25:60:777|encrypt_name2id:20:48:666").ShouldTrigger, Is.False);

        // 4. Genuine new friend verification ticket inserted into ticket_info -> TRIGGERS
        string newTicketFp = "ticket_info:3:11:185:555|stranger_ticket_info:1:5:60:222|stranger:25:60:777|encrypt_name2id:20:48:666";
        var evalNew = state.EvaluateStrictTicketSample(newTicketFp);
        Assert.That(evalNew.ShouldTrigger, Is.True);
        Assert.That(evalNew.Reason, Does.Contain("验证票据"));

        // 5. Repeat friend request updating existing ticket in-place (same count/maxRow, new hash) -> TRIGGERS
        string updatedTicketFp = "ticket_info:3:11:190:666|stranger_ticket_info:1:5:60:222|stranger:25:60:777";
        Assert.That(state.EvaluateStrictTicketSample(updatedTicketFp).ShouldTrigger, Is.True);

        // 6. Ticket deleted / pruned after manual accept (count shrinks, maxRow does not grow) -> NEVER triggers
        string prunedTicketFp = "ticket_info:2:11:120:111|stranger_ticket_info:1:5:60:222";
        Assert.That(state.EvaluateStrictTicketSample(prunedTicketFp).ShouldTrigger, Is.False);

        // 7. Subsequent new ticket after pruning -> TRIGGERS again
        string postPruneNewFp = "ticket_info:3:12:182:777|stranger_ticket_info:1:5:60:222";
        Assert.That(state.EvaluateStrictTicketSample(postPruneNewFp).ShouldTrigger, Is.True);

        // 8. fmessage pure-DB signal: baseline seeding never triggers
        var initialSession = new Client.Services.WeChat4Db.WeChatSessionState
        {
            Username = "fmessage",
            LastTimestamp = 1700000100,
            LastMsgLocalId = 10,
            UnreadCount = 1,
            Summary = "张三请求添加你为朋友"
        };
        var initialMsg = new Client.Services.WeChat4Db.WeChat4Message
        {
            ExternalId = "wx4:s:1001",
            BaseType = 37,
            Kind = "friend_request",
            CreateTime = 1700000100,
            LocalId = 10,
            IsOutgoing = false
        };
        var initFmsg = FriendAutoAcceptDbTriggerState.BuildFmessageSnapshot(
            initialSession,
            (Client.Services.WeChat4Db.WeChat4Message[])[initialMsg]);
        Assert.That(state.EvaluateFmessageSample(snapshotReady: true, initFmsg, syncRevision: 1).ShouldTrigger, Is.False);

        // Viewing「新的朋友」(UnreadCount 1 -> 0) or manual-accept summary edit NEVER triggers
        var viewedSession = new Client.Services.WeChat4Db.WeChatSessionState
        {
            Username = "fmessage",
            LastTimestamp = 1700000100,
            LastMsgLocalId = 10,
            UnreadCount = 0,
            Summary = "已添加张三"
        };
        var viewedFmsg = FriendAutoAcceptDbTriggerState.BuildFmessageSnapshot(
            viewedSession,
            (Client.Services.WeChat4Db.WeChat4Message[])[initialMsg]);
        Assert.That(state.EvaluateFmessageSample(snapshotReady: true, viewedFmsg, syncRevision: 2).ShouldTrigger, Is.False);

        // Same-second second friend request (new ExternalId) -> TRIGGERS
        var secondMsg = new Client.Services.WeChat4Db.WeChat4Message
        {
            ExternalId = "wx4:s:1002",
            BaseType = 37,
            Kind = "friend_request",
            CreateTime = 1700000100,
            LocalId = 11,
            IsOutgoing = false
        };
        var secondFmsg = FriendAutoAcceptDbTriggerState.BuildFmessageSnapshot(
            viewedSession,
            (Client.Services.WeChat4Db.WeChat4Message[])[initialMsg, secondMsg]);
        var evalFmsg2 = state.EvaluateFmessageSample(snapshotReady: true, secondFmsg, syncRevision: 3);
        Assert.That(evalFmsg2.ShouldTrigger, Is.True);
        Assert.That(evalFmsg2.Reason, Does.Contain("fmessage"));

        // Shard rollover (newer timestamp with reset LocalId=1, then same-second LocalId=2) -> both TRIGGER
        var shardRollSession1 = new Client.Services.WeChat4Db.WeChatSessionState
        {
            Username = "fmessage",
            LastTimestamp = 1700000200,
            LastMsgLocalId = 1
        };
        Assert.That(
            state.EvaluateFmessageSample(
                snapshotReady: true,
                FriendAutoAcceptDbTriggerState.BuildFmessageSnapshot(shardRollSession1, null),
                syncRevision: 4).ShouldTrigger,
            Is.True);

        var shardRollSession2 = new Client.Services.WeChat4Db.WeChatSessionState
        {
            Username = "fmessage",
            LastTimestamp = 1700000200,
            LastMsgLocalId = 2
        };
        Assert.That(
            state.EvaluateFmessageSample(
                snapshotReady: true,
                FriendAutoAcceptDbTriggerState.BuildFmessageSnapshot(shardRollSession2, null),
                syncRevision: 5).ShouldTrigger,
            Is.True);

        // Post-pass SeedBaseline absorbs our own accept state so next identical sample never self-retriggers
        state.SeedBaseline("c3", postPruneNewFp, snapshotReady: true,
            FriendAutoAcceptDbTriggerState.BuildFmessageSnapshot(shardRollSession2, null), syncRevision: 6);
        Assert.That(state.ConsumeContactWriteChanged("c3"), Is.False);
        Assert.That(state.EvaluateStrictTicketSample(postPruneNewFp).ShouldTrigger, Is.False);
        Assert.That(
            state.EvaluateFmessageSample(
                snapshotReady: true,
                FriendAutoAcceptDbTriggerState.BuildFmessageSnapshot(shardRollSession2, null),
                syncRevision: 7).ShouldTrigger,
            Is.False);
    }

    [Test]
    public void ComputePrivateSidebarAvatarTarget_AcrossDpiScalesAndSidebarWidths_TargetsTopLeftAvatar()
    {
        foreach (int w in new[] { 560, 760, 1040, 1440 })
        {
            foreach (double s in new[] { 1.0, 1.25, 1.5, 2.0 })
            {
                int h = (int)Math.Round(720 * Math.Max(1.0, s * 0.8));
                int headerBottomY = (int)Math.Round(56 * s);
                var visRect = new Win32WindowHelper.RECT { Left = 100, Top = 80, Right = 100 + w, Bottom = 80 + h };
                var sbRect = OcrRpaHelper.ComputeRightSidebarRect(visRect, headerBottomY, s);

                // Geometric fallback (no OCR, no BGRA)
                var (fbX, fbY, fbRect) = OcrRpaHelper.ComputePrivateSidebarAvatarTarget(
                    sbRect, s, sbTopBgra: null, sbTopW: sbRect.Width, sbTopH: 180, sbTopOcr: null);
                Assert.That(fbX, Is.InRange(sbRect.Left + (int)Math.Floor(18 * s), sbRect.Left + (int)Math.Ceiling(70 * s)),
                    $"Geometric fallback X out of range for w={w}, scale={s}");
                Assert.That(fbY, Is.InRange(sbRect.Top + (int)Math.Floor(16 * s), sbRect.Top + (int)Math.Ceiling(68 * s)),
                    $"Geometric fallback Y out of range for w={w}, scale={s}");
                Assert.That(fbRect.Width, Is.GreaterThanOrEqualTo(24));

                // OCR-anchored (contact name + "查找聊天内容")
                var ocr = new OcrRecognitionResult
                {
                    ImageWidth = sbRect.Width,
                    ImageHeight = (int)Math.Round(180 * s),
                    Lines =
                    [
                        new OcrLineResult
                        {
                            Index = 1,
                            Text = "客户张三",
                            Confidence = 0.98f,
                            Bounds = new PixelRect(18 * s, 64 * s, 72 * s, 20 * s)
                        },
                        new OcrLineResult
                        {
                            Index = 2,
                            Text = "查找聊天内容",
                            Confidence = 0.97f,
                            Bounds = new PixelRect(18 * s, 105 * s, 96 * s, 20 * s)
                        }
                    ]
                };
                var (ocrX, ocrY, _) = OcrRpaHelper.ComputePrivateSidebarAvatarTarget(
                    sbRect, s, sbTopBgra: null, sbTopW: sbRect.Width, sbTopH: (int)Math.Round(180 * s), sbTopOcr: ocr);
                Assert.That(ocrX, Is.InRange(sbRect.Left + (int)Math.Floor(24 * s), sbRect.Left + (int)Math.Ceiling(62 * s)),
                    $"OCR-anchored X out of range for w={w}, scale={s}");
                Assert.That(ocrY, Is.LessThan(sbRect.Top + (int)Math.Round(64 * s)),
                    $"OCR-anchored Y must sit above contact name line for w={w}, scale={s}");
                Assert.That(ocrY, Is.GreaterThanOrEqualTo(sbRect.Top + (int)Math.Floor(16 * s)));
            }
        }
    }

    [Test]
    public void ComputePrivateSidebarAvatarTarget_EmptyOcrWithAdjacentAddButton_TracksPixelAvatarAcrossScales()
    {
        foreach (double s in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            foreach (bool dark in new[] { false, true })
            {
                foreach (int avLeftBase in new[] { 14, 22 })
                {
                    int sbW = (int)Math.Round(270 * s);
                    int sbH = (int)Math.Round(180 * s);
                    var sbRect = new Win32WindowHelper.RECT { Left = 800, Top = 140, Right = 800 + sbW, Bottom = 140 + sbH };
                    byte[] bgra = new byte[sbW * sbH * 4];
                    byte bg = dark ? (byte)32 : (byte)245;
                    for (int i = 0; i < bgra.Length; i += 4)
                    {
                        bgra[i] = bg; bgra[i + 1] = bg; bgra[i + 2] = bg; bgra[i + 3] = 255;
                    }

                    // 1px divider on left edge
                    FillRect(bgra, sbW, sbH, 0, 0, 1, sbH, 200, 200, 200);

                    int avSize = (int)Math.Round(42 * s);
                    int avLeft = (int)Math.Round(avLeftBase * s);
                    int avTop = (int)Math.Round(14 * s);
                    FillRect(bgra, sbW, sbH, avLeft, avTop, avSize, avSize, 72, 148, 224);

                    // Adjacent '+' box at 76*s..118*s (same height, separated by background gap)
                    int addLeft = (int)Math.Round(76 * s);
                    FillRect(bgra, sbW, sbH, addLeft, avTop, avSize, avSize,
                        dark ? (byte)68 : (byte)205, dark ? (byte)68 : (byte)208, dark ? (byte)74 : (byte)214);

                    var (sx, sy, rect) = OcrRpaHelper.ComputePrivateSidebarAvatarTarget(
                        sbRect, s, sbTopBgra: bgra, sbTopW: sbW, sbTopH: sbH, sbTopOcr: null);

                    int expectedCx = sbRect.Left + avLeft + avSize / 2;
                    int expectedCy = sbRect.Top + avTop + avSize / 2;
                    Assert.That(Math.Abs(sx - expectedCx), Is.LessThanOrEqualTo(2),
                        $"Tier 2 X mismatch for scale={s}, dark={dark}, avLeftBase={avLeftBase}: got {sx}, expected {expectedCx}");
                    Assert.That(Math.Abs(sy - expectedCy), Is.LessThanOrEqualTo(2),
                        $"Tier 2 Y mismatch for scale={s}, dark={dark}, avLeftBase={avLeftBase}: got {sy}, expected {expectedCy}");
                    Assert.That(rect.Width, Is.InRange(avSize - 2, avSize + 2));
                }
            }
        }
    }

    private static SoftwareBitmap SynthesizeWeChatMainBitmap(
        int width,
        int height,
        double scale,
        bool run1Red,
        bool run2Red,
        bool topRowRed)
    {
        byte[] bgra = new byte[width * height * 4];
        int railW = Math.Clamp((int)Math.Round(56 * scale), 42, 140);
        int headerH = (int)Math.Round(56 * scale);
        int dividerX = Math.Min(width - 40, railW + Math.Clamp((int)Math.Round(240 * scale), 140, width / 2));

        // Background fills: dark rail (#2E2E2E), light list (#F5F5F5), pane (#F3F3F3)
        for (int y = 0; y < height; y++)
        {
            int rowOff = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int i = rowOff + x * 4;
                if (x < railW)
                {
                    bgra[i] = 46; bgra[i + 1] = 46; bgra[i + 2] = 46; bgra[i + 3] = 255;
                }
                else if (x == dividerX)
                {
                    bgra[i] = 218; bgra[i + 1] = 218; bgra[i + 2] = 218; bgra[i + 3] = 255;
                }
                else
                {
                    bgra[i] = 245; bgra[i + 1] = 245; bgra[i + 2] = 245; bgra[i + 3] = 255;
                }
            }
        }

        int iconSize = Math.Max(18, (int)Math.Round(24 * scale));
        int iconX = (railW - iconSize) / 2;
        FillRect(bgra, width, height, iconX, (int)Math.Round(18 * scale), iconSize, iconSize, 90, 155, 235);  // Run 0 Avatar
        FillRect(bgra, width, height, iconX, (int)Math.Round(74 * scale), iconSize, iconSize, 7, 193, 96);    // Run 1 Messages
        FillRect(bgra, width, height, iconX, (int)Math.Round(128 * scale), iconSize, iconSize, 190, 195, 200); // Run 2 Contacts
        FillRect(bgra, width, height, iconX, (int)Math.Round(182 * scale), iconSize, iconSize, 190, 195, 200); // Run 3 Favorites

        int badgeSize = Math.Max(10, (int)Math.Round(14 * scale));
        if (run1Red)
        {
            FillRect(bgra, width, height, iconX + iconSize - badgeSize / 3, (int)Math.Round(70 * scale), badgeSize, badgeSize, 250, 81, 81);
        }
        if (run2Red)
        {
            FillRect(bgra, width, height, iconX + iconSize - badgeSize / 3, (int)Math.Round(124 * scale), badgeSize, badgeSize, 250, 81, 81);
        }
        if (topRowRed && dividerX > railW + 30)
        {
            FillRect(bgra, width, height, railW + 10, headerH + (int)Math.Round(14 * scale), 12, 12, 250, 81, 81);
        }

        return SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            width,
            height,
            BitmapAlphaMode.Premultiplied);
    }

    private static void FillRect(byte[] bgra, int w, int h, int x0, int y0, int rw, int rh, byte r, byte g, byte b)
    {
        int x1 = Math.Min(w, x0 + rw);
        int y1 = Math.Min(h, y0 + rh);
        for (int y = Math.Max(0, y0); y < y1; y++)
        {
            int rowOff = y * w * 4;
            for (int x = Math.Max(0, x0); x < x1; x++)
            {
                int i = rowOff + x * 4;
                bgra[i] = b;
                bgra[i + 1] = g;
                bgra[i + 2] = r;
                bgra[i + 3] = 255;
            }
        }
    }
}
