using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Client.Models;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Konata.Codec.Audio;
using Konata.Codec.Audio.Codecs;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Client.Tests;

[TestFixture]
public sealed class Tier5AdversarialTests
{
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private string _tempRoot = string.Empty;
    private readonly List<string> _wx4CacheDirsToCleanup = [];

    [SetUp]
    public void SetUp()
    {
        _tempRoot = Path.Combine(TestContext.CurrentContext.WorkDirectory, "tier5_adv_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _wx4CacheDirsToCleanup.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        foreach (string dir in _wx4CacheDirsToCleanup)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch { }
        }
        _wx4CacheDirsToCleanup.Clear();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    // =========================================================================
    // Finding 1: SILK v3 frame stream validation before native codec invocation
    // =========================================================================

    [Test]
    public void DecodeSilkToWav_TruncatedOrOversizedFrameHeader_ReturnsNullWithoutCrash()
    {
        byte[] stxHdr = [0x02, (byte)'#', (byte)'!', (byte)'S', (byte)'I', (byte)'L', (byte)'K', (byte)'_', (byte)'V', (byte)'3'];
        byte[] stdHdr = [(byte)'#', (byte)'!', (byte)'S', (byte)'I', (byte)'L', (byte)'K', (byte)'_', (byte)'V', (byte)'3'];

        // 1. Truncated frame length (declares 50 bytes, only 2 bytes present)
        byte[] trunc50 = [.. stxHdr, 0x32, 0x00, 0x01, 0x02];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(trunc50), Is.Null);

        // 2. Oversized frame length (0x7FFF > 1024)
        byte[] oversized = [.. stxHdr, 0xFF, 0x7F, 0x01, 0x02];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(oversized), Is.Null);

        // 3. Zero frame length
        byte[] zeroLen = [.. stxHdr, 0x00, 0x00, 0x01, 0x02];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(zeroLen), Is.Null);

        // 4. Terminator 0xFFFF with zero parsed frames
        byte[] termOnly = [.. stxHdr, 0xFF, 0xFF];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(termOnly), Is.Null);

        // 5. One valid frame followed by truncated 1-byte header
        byte[] trailingTrunc = [.. stxHdr, 0x02, 0x00, 0xAA, 0xBB, 0xFF];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(trailingTrunc), Is.Null);

        // 6. Standard header (#!SILK_V3 without 0x02) with truncated frame
        byte[] stdTrunc = [.. stdHdr, 0x32, 0x00, 0x01, 0x02];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(stdTrunc), Is.Null);

        // 7. Single-frame (frameCount == 1) streams must return null without invoking native SilkDecode (0xC0000409 / 0xC0000005 guard)
        byte[] oneFrameBoundary1024Term = [.. stxHdr, 0x00, 0x04, .. Enumerable.Repeat((byte)0xAA, 1024), 0xFF, 0xFF];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(oneFrameBoundary1024Term), Is.Null);

        byte[] oneFrameBoundary1024NoTerm = [.. stxHdr, 0x00, 0x04, .. Enumerable.Repeat((byte)0xAA, 1024)];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(oneFrameBoundary1024NoTerm), Is.Null);

        byte[] oneFrameWithTermAndTrailing = [.. stxHdr, 0x02, 0x00, 0x11, 0x22, 0xFF, 0xFF, 0x99, 0x88];
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(oneFrameWithTermAndTrailing), Is.Null);

        byte[] oneFrame20msSilkStx = EncodeSilk(BuildSinePcm(24000, 1, 16, 20), prependStx: true);
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(oneFrame20msSilkStx), Is.Null);

        byte[] oneFrame20msSilkStd = EncodeSilk(BuildSinePcm(24000, 1, 16, 20), prependStx: false);
        Assert.That(WeChat4MediaDecoder.DecodeSilkToWav(oneFrame20msSilkStd), Is.Null);

        // 8. Multi-frame (>= 2 frames) with 0xFFFF terminator + trailing garbage must not crash
        byte[] twoFrameGarbageTerm = [.. stxHdr, 0x02, 0x00, 0xAA, 0xBB, 0x02, 0x00, 0xCC, 0xDD, 0xFF, 0xFF, 0x99, 0x88];
        Assert.DoesNotThrow(() => WeChat4MediaDecoder.DecodeSilkToWav(twoFrameGarbageTerm));

        // 9. Valid SILK >= 40ms (>= 2 frames) control (both Tencent 0x02-prefixed and standard #!SILK_V3) must still decode cleanly
        byte[] pcm40ms = BuildSinePcm(24000, 1, 16, 40);
        byte[] valid40msSilk = EncodeSilk(pcm40ms, prependStx: true);
        byte[]? wav40ms = WeChat4MediaDecoder.DecodeSilkToWav(valid40msSilk);
        Assert.That(wav40ms, Is.Not.Null);
        Assert.That(wav40ms!.Length, Is.GreaterThan(44));
        Assert.That(wav40ms.AsSpan(0, 4).SequenceEqual("RIFF"u8), Is.True);
        Assert.That(wav40ms.AsSpan(8, 4).SequenceEqual("WAVE"u8), Is.True);

        byte[] pcm = BuildSinePcm(24000, 1, 16, 120);
        byte[] validTencentSilk = EncodeSilk(pcm, prependStx: true);
        byte[]? wav1 = WeChat4MediaDecoder.DecodeSilkToWav(validTencentSilk);
        Assert.That(wav1, Is.Not.Null);
        Assert.That(wav1!.Length, Is.GreaterThan(44));
        Assert.That(wav1.AsSpan(0, 4).SequenceEqual("RIFF"u8), Is.True);

        byte[] validStdSilk = EncodeSilk(pcm, prependStx: false);
        byte[]? wav2 = WeChat4MediaDecoder.DecodeSilkToWav(validStdSilk);
        Assert.That(wav2, Is.Not.Null);
        Assert.That(wav2!.Length, Is.GreaterThan(44));
        Assert.That(wav2.AsSpan(0, 4).SequenceEqual("RIFF"u8), Is.True);
    }

    // =========================================================================
    // Finding 2: Session image & XML media hint path-traversal containment
    // =========================================================================

    [Test]
    public void TryResolveSessionImage_And_ReaderXmlHints_RejectParentTraversal_AndAllowValidInAccountImage()
    {
        const string selfWxid = "wxid_self_t5_path";
        const string peerWxid = "wxid_peer_t5_path";
        string acctDir = Path.Combine(_tempRoot, "acct", selfWxid);
        string inAcctSubDir = Path.Combine(acctDir, "msg", "sub");
        Directory.CreateDirectory(inAcctSubDir);

        // Stage a valid PNG outside _accountDir (in parent _tempRoot) and one inside _accountDir
        string outsidePngPath = Path.Combine(_tempRoot, "outside_secret.png");
        File.WriteAllBytes(outsidePngPath, MinimalPngBytes);

        string insidePngPath = Path.Combine(inAcctSubDir, "inside.png");
        File.WriteAllBytes(insidePngPath, MinimalPngBytes);

        var decoder = new WeChat4MediaDecoder(acctDir, selfWxid);

        // Direct traversal attempts must all return null
        Assert.That(decoder.TryResolveSessionImage(peerWxid, (string[])["../outside_secret.png"]), Is.Null);
        Assert.That(decoder.TryResolveSessionImage(peerWxid, (string[])["..\\outside_secret.png"]), Is.Null);
        Assert.That(decoder.TryResolveSessionImage(peerWxid, (string[])["msg/../../outside_secret.png"]), Is.Null);
        Assert.That(decoder.TryResolveSessionImage(peerWxid, (string[])["/../outside_secret.png"]), Is.Null);
        Assert.That(decoder.TryResolveSessionImage(peerWxid, (string[])[outsidePngPath]), Is.Null);

        // Legitimate in-account relative path still resolves cleanly
        byte[]? validDirect = decoder.TryResolveSessionImage(peerWxid, (string[])["msg/sub/inside.png"]);
        Assert.That(validDirect, Is.EqualTo(MinimalPngBytes));

        // End-to-end WeChat4Reader XML MediaHints filtering + resolution
        string dbDir = Path.Combine(acctDir, "db_storage");
        Directory.CreateDirectory(dbDir);
        string msgTable = WeChat4Reader.MsgTableFor(peerWxid);
        CreateMinimalWeChat4ImageDb(dbDir, selfWxid, peerWxid, msgTable);

        _wx4CacheDirsToCleanup.Add(OcrFrameRuntimeBridge.GetCacheDirectory(acctDir, isEnterprise: false));
        var syncResp = OcrFrameRuntimeBridge.Wx4Sync(new Wx4SyncReq { AccountDir = acctDir, Mode = 0 });
        Assert.That(syncResp.Ok, Is.True, syncResp.Detail);

        using var reader = new WeChat4Reader(acctDir, selfWxid);
        var msgs = reader.ReadMessages(peerWxid);
        Assert.That(msgs, Has.Count.EqualTo(2));

        var traversalMsg = msgs.Single(m => m.LocalId == 1);
        Assert.That(traversalMsg.MediaHints.Any(h => h.Contains("..", StringComparison.Ordinal)), Is.False);
        Assert.That(reader.TryResolveMessageImageBytes(peerWxid, traversalMsg), Is.Null);

        var safeMsg = msgs.Single(m => m.LocalId == 2);
        Assert.That(safeMsg.MediaHints, Contains.Item("msg/sub/inside.png"));
        Assert.That(reader.TryResolveMessageImageBytes(peerWxid, safeMsg), Is.EqualTo(MinimalPngBytes));
    }

    // =========================================================================
    // Finding 3: Plaintext WAL passthrough materialization & delta consistency
    // =========================================================================

    [Test]
    public void EnsureSnapshotSync_PlaintextWalPassthrough_PreservesUncheckpointedWalRows()
    {
        string srcDir = Path.Combine(_tempRoot, "wx4_wal_src");
        string dbStorageDir = Path.Combine(srcDir, "db_storage");
        string cacheDir = OcrFrameRuntimeBridge.GetCacheDirectory(srcDir, isEnterprise: false);
        _wx4CacheDirsToCleanup.Add(cacheDir);
        Directory.CreateDirectory(dbStorageDir);

        string srcDb = Path.Combine(dbStorageDir, "message_0.db");
        using (var initConn = new SqliteConnection($"Data Source={srcDb};Pooling=False"))
        {
            initConn.Open();
            using var cmd = initConn.CreateCommand();
            cmd.CommandText = @"
                PRAGMA page_size = 4096;
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;
                CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT);
                INSERT INTO t VALUES (1, 'BEFORE_WAL');
                PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }

        // Hold an active DEFERRED read transaction so row 2 stays uncheckpointed inside -wal only
        using var readMarkConn = new SqliteConnection($"Data Source={srcDb};Mode=ReadOnly;Pooling=False");
        readMarkConn.Open();
        using (var beginRead = readMarkConn.CreateCommand())
        {
            beginRead.CommandText = "BEGIN DEFERRED; SELECT count(*) FROM t;";
            Assert.That(Convert.ToInt32(beginRead.ExecuteScalar()), Is.EqualTo(1));
        }

        using (var writeConn = new SqliteConnection($"Data Source={srcDb};Pooling=False"))
        {
            writeConn.Open();
            using (var wCmd = writeConn.CreateCommand())
            {
                wCmd.CommandText = "PRAGMA wal_autocheckpoint = 0; INSERT INTO t VALUES (2, 'IN_WAL_ONLY');";
                wCmd.ExecuteNonQuery();
            }

            string walPath = srcDb + "-wal";
            Assert.That(File.Exists(walPath), Is.True);
            Assert.That(new FileInfo(walPath).Length, Is.GreaterThan(0));

            string tok = new string('0', 64);
            var syncRes = OcrFrameRuntimeBridge.EnsureSnapshotSync(new OcrBridgeRequest(srcDir, cacheDir, tok, isEnterprise: false));
            Assert.That(syncRes.Ok, Is.True, syncRes.Detail);
            Assert.That(syncRes.Changed, Is.True);
            Assert.That(syncRes.ChangedRelPaths, Contains.Item("message_0.db"));

            // Verify cached snapshot contains BOTH rows materialized into a clean standalone DB
            string cachedDb = Path.Combine(cacheDir, "message_0.db");
            Assert.That(File.Exists(cachedDb), Is.True);
            var cachedRows = ReadAllTestRows(cachedDb);
            Assert.That(cachedRows, Is.EqualTo((string[])["1:BEFORE_WAL", "2:IN_WAL_ONLY"]));

            // Subsequent delta check with unchanged source + -wal must be False
            var warmDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(srcDir, cacheDir, tok);
            Assert.That(warmDelta.Changed, Is.False);

            // Append row 3 to -wal while still uncheckpointed -> delta check must detect change
            using (var wCmd2 = writeConn.CreateCommand())
            {
                wCmd2.CommandText = "PRAGMA wal_autocheckpoint = 0; INSERT INTO t VALUES (3, 'IN_WAL_NEXT');";
                wCmd2.ExecuteNonQuery();
            }
            File.SetLastWriteTimeUtc(walPath, DateTime.UtcNow.AddSeconds(5));

            var hotDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(srcDir, cacheDir, tok);
            Assert.That(hotDelta.Changed, Is.True);

            var syncRes2 = OcrFrameRuntimeBridge.EnsureSnapshotSync(new OcrBridgeRequest(srcDir, cacheDir, tok, isEnterprise: false));
            Assert.That(syncRes2.Ok, Is.True, syncRes2.Detail);
            Assert.That(ReadAllTestRows(cachedDb), Is.EqualTo((string[])["1:BEFORE_WAL", "2:IN_WAL_ONLY", "3:IN_WAL_NEXT"]));
        }

        using (var endRead = readMarkConn.CreateCommand())
        {
            endRead.CommandText = "ROLLBACK;";
            endRead.ExecuteNonQuery();
        }
    }

    // =========================================================================
    // Finding 4: Icon-only header fallback ignores left-pane & out-of-range tokens
    // =========================================================================

    [Test]
    public void LocateWeChatHeaderButtonsFromOcrCore_IconOnlyFallback_IgnoresLeftPaneAndOutOfRangeTokens()
    {
        var visRect = new Win32WindowHelper.RECT { Left = 0, Top = 0, Right = 720, Bottom = 600 };
        var cropRect = new Win32WindowHelper.RECT { Left = 100, Top = 0, Right = 720, Bottom = 64 };
        const int dividerX = 280;
        const int headerBottomY = 64;

        // Case 4a: Left-pane token at winLeft=120, winCenterY=30 before right-pane title at winLeft=310, winCenterY=44
        var ocrLeftPane = new OcrRecognitionResult
        {
            ImageWidth = 620,
            ImageHeight = 64,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "搜索", Confidence = 0.95f, Bounds = new PixelRect(20, 22, 40, 16) },
                new OcrLineResult { Index = 2, Text = "产品群(12)", Confidence = 0.97f, Bounds = new PixelRect(210, 34, 90, 20) }
            ]
        };
        var res4a = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
            ocrLeftPane, cropRect, visRect, headerBottomY, scale: 1.0, dividerX: dividerX, sidebarExpanded: false);
        Assert.That(res4a.MatchedOcrText, Is.False);
        Assert.That(res4a.ChatHistoryY, Is.EqualTo(44));
        Assert.That(res4a.MoreY, Is.EqualTo(44));

        // Case 4b: Out-of-range top tokens (winCenterY=15 < 22) in left pane and right pane before right-pane title at Y=44
        var ocrOutOfRange = new OcrRecognitionResult
        {
            ImageWidth = 620,
            ImageHeight = 64,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "微信", Confidence = 0.92f, Bounds = new PixelRect(20, 10, 30, 10) },
                new OcrLineResult { Index = 2, Text = "置顶", Confidence = 0.91f, Bounds = new PixelRect(200, 10, 30, 10) },
                new OcrLineResult { Index = 3, Text = "产品群(12)", Confidence = 0.97f, Bounds = new PixelRect(210, 34, 90, 20) }
            ]
        };
        var res4b = OcrRpaHelper.LocateWeChatHeaderButtonsFromOcrCore(
            ocrOutOfRange, cropRect, visRect, headerBottomY, scale: 1.0, dividerX: dividerX, sidebarExpanded: false);
        Assert.That(res4b.MatchedOcrText, Is.False);
        Assert.That(res4b.ChatHistoryY, Is.EqualTo(44));
        Assert.That(res4b.MoreY, Is.EqualTo(44));
    }

    // =========================================================================
    // Finding 5: CancelPending() + immediate re-EnqueueAutoRead(sameKey) race
    // =========================================================================

    [Test]
    public async Task WeChatOcrReadService_CancelPendingThenImmediateReEnqueueSameKey_QueuesUnderNewGeneration()
    {
        bool orig = AppServices.Settings.Current.RpaAutoOcrRead;
        try
        {
            AppServices.Settings.Current.RpaAutoOcrRead = true;
            using var svc = new WeChatOcrReadService();

            var queueLockField = typeof(WeChatOcrReadService).GetField("_queueLock", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var pendingOrderField = typeof(WeChatOcrReadService).GetField("_pendingOrder", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var pendingByKeyField = typeof(WeChatOcrReadService).GetField("_pendingByKey", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var activeKeyField = typeof(WeChatOcrReadService).GetField("_activeKey", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var workerRunningField = typeof(WeChatOcrReadService).GetField("_workerRunning", BindingFlags.NonPublic | BindingFlags.Instance)!;
            object queueLock = queueLockField.GetValue(svc)!;

            using var gateEntered = new ManualResetEventSlim(false);
            using var gateRelease = new ManualResetEventSlim(false);
            var holdTask = AppServices.ImOutbound.TryRunExclusiveDesktopRpaAsync(false, async ct =>
            {
                gateEntered.Set();
                while (!gateRelease.IsSet && !ct.IsCancellationRequested)
                {
                    await Task.Delay(15, ct);
                }
                return true;
            });
            Assert.That(gateEntered.Wait(TimeSpan.FromSeconds(3)), Is.True);

            var targetHwnd = new nint(0x00123456);
            svc.EnqueueAutoRead(new WeChatOcrReadTrigger
            {
                SessionUsername = "wxid_race",
                DisplayName = "Initial",
                IsGroup = false,
                TriggerSource = "e2e_test",
                TargetHwnd = targetHwnd,
                ScenarioMask = 1
            });

            // Wait until DrainQueueAsync has dequeued the initial trigger as _activeKey and is waiting at _desktopRpaGate
            var waitDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < waitDeadline)
            {
                lock (queueLock)
                {
                    if (activeKeyField.GetValue(svc) is string ak && ak.Contains("wxid_race", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
                await Task.Delay(10);
            }

            lock (queueLock)
            {
                Assert.That(activeKeyField.GetValue(svc) as string, Does.Contain("wxid_race"));
            }

            // Cancel while DrainQueueAsync is blocked at gate, then immediately re-enqueue the SAME key
            svc.CancelPending();
            svc.EnqueueAutoRead(new WeChatOcrReadTrigger
            {
                SessionUsername = "wxid_race",
                DisplayName = "ReEnqueued",
                IsGroup = false,
                TriggerSource = "e2e_test",
                TargetHwnd = targetHwnd,
                ScenarioMask = 1
            });

            lock (queueLock)
            {
                var pendingOrder = (Queue<string>)pendingOrderField.GetValue(svc)!;
                var pendingByKey = (Dictionary<string, WeChatOcrReadTrigger>)pendingByKeyField.GetValue(svc)!;
                Assert.That(pendingOrder, Has.Count.EqualTo(1), "Re-enqueued same key must be queued into _pendingOrder under the new generation.");
                string queuedKey = pendingOrder.Peek();
                Assert.That(pendingByKey[queuedKey].DisplayName, Is.EqualTo("ReEnqueued"));
            }

            gateRelease.Set();
            await holdTask.WaitAsync(TimeSpan.FromSeconds(5));

            using var idleCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await svc.WaitForIdleAsync(idleCts.Token);

            lock (queueLock)
            {
                Assert.That((Queue<string>)pendingOrderField.GetValue(svc)!, Is.Empty);
                Assert.That((bool)workerRunningField.GetValue(svc)!, Is.False);
                Assert.That(activeKeyField.GetValue(svc), Is.Null);
            }

            Assert.That(svc.TotalGateExecutions, Is.EqualTo(1));
            Assert.That(svc.LastGateExecutedTrigger?.DisplayName, Is.EqualTo("ReEnqueued"));
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = orig;
        }
    }

    // =========================================================================
    // Finding 6: BMP frame validation rejects 0-pixel and truncated BI_RGB payloads
    // =========================================================================

    [Test]
    public void IsValidBmpFrame_RejectsZeroPixelAndTruncatedBiRgbPayloads_AndAcceptsValidMinimalBmp()
    {
        // 1. 26-byte BITMAPCOREHEADER with bfSize == bfOffBits (0 pixel bytes) -> false
        byte[] zeroPixelCore = new byte[26];
        zeroPixelCore[0] = (byte)'B';
        zeroPixelCore[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(zeroPixelCore.AsSpan(2, 4), 26u);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroPixelCore.AsSpan(10, 4), 26u);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroPixelCore.AsSpan(14, 4), 12u);
        BinaryPrimitives.WriteUInt16LittleEndian(zeroPixelCore.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(zeroPixelCore.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(zeroPixelCore.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(zeroPixelCore.AsSpan(24, 2), 24);
        Assert.That(OcrFrameRuntimeBridge.IsValidBmpFrame(zeroPixelCore), Is.False);

        // 2. 54-byte BITMAPINFOHEADER with bfSize == bfOffBits (0 pixel bytes) -> false
        byte[] zeroPixelInfo = BuildBiRgbBmp(width: 1, height: 1, bpp: 24, totalPayloadBytes: 0);
        Assert.That(zeroPixelInfo.Length, Is.EqualTo(54));
        Assert.That(OcrFrameRuntimeBridge.IsValidBmpFrame(zeroPixelInfo), Is.False);

        // 3. 58-byte 100x100x24bpp BI_RGB truncated pixel payload (needs 30,000 bytes, has 4) -> false
        byte[] truncated100x100 = BuildBiRgbBmp(width: 100, height: 100, bpp: 24, totalPayloadBytes: 4);
        Assert.That(truncated100x100.Length, Is.EqualTo(58));
        Assert.That(OcrFrameRuntimeBridge.IsValidBmpFrame(truncated100x100), Is.False);

        // 4. Overflow-safe extreme negative height (int.MinValue) -> false without throwing
        byte[] extremeHeight = BuildBiRgbBmp(width: 1, height: int.MinValue, bpp: 24, totalPayloadBytes: 4);
        Assert.That(OcrFrameRuntimeBridge.IsValidBmpFrame(extremeHeight), Is.False);

        // 5. Invalid bpp (3) -> false
        byte[] badBpp = BuildBiRgbBmp(width: 1, height: 1, bpp: 3, totalPayloadBytes: 4);
        Assert.That(OcrFrameRuntimeBridge.IsValidBmpFrame(badBpp), Is.False);

        // 6. Valid minimal 1x1x24bpp BI_RGB BMP (54 + 4 padded pixel bytes = 58 bytes) -> true
        byte[] validMinimal = BuildBiRgbBmp(width: 1, height: 1, bpp: 24, totalPayloadBytes: 4);
        Assert.That(OcrFrameRuntimeBridge.IsValidBmpFrame(validMinimal), Is.True);

        // 7. Valid minimal 1x1x24bpp BITMAPCOREHEADER BMP (26 + 4 = 30 bytes) -> true
        byte[] validCore = new byte[30];
        Array.Copy(zeroPixelCore, validCore, 26);
        BinaryPrimitives.WriteUInt32LittleEndian(validCore.AsSpan(2, 4), 30u);
        Assert.That(OcrFrameRuntimeBridge.IsValidBmpFrame(validCore), Is.True);
    }

    [Test]
    public void WeChat4Reader_And_MediaDecoder_RejectFileTraversalSeparatorsAndDots_WithoutPollutingMediaHints()
    {
        const string selfWxid = "wxid_self_file_sec";
        const string peerWxid = "wxid_peer_file_sec";
        string acctDir = Path.Combine(_tempRoot, "wx4_file_sec", selfWxid);
        string dbDir = Path.Combine(acctDir, "db_storage");
        string fileDir = Path.Combine(acctDir, "msg", "file", "2026-12");
        string subDir = Path.Combine(fileDir, "sub");
        Directory.CreateDirectory(dbDir);
        Directory.CreateDirectory(subDir);

        File.WriteAllText(Path.Combine(fileDir, "report.pdf"), "ok-report");
        File.WriteAllText(Path.Combine(fileDir, "合同.docx"), "ok-contract");
        File.WriteAllText(Path.Combine(fileDir, "evil.pdf"), "decoy-evil");
        File.WriteAllText(Path.Combine(fileDir, "win.ini"), "decoy-win-ini");
        File.WriteAllText(Path.Combine(subDir, "evil.pdf"), "sub-evil");

        var decoder = new WeChat4MediaDecoder(acctDir, selfWxid);
        Assert.That(decoder.TryResolveFileAttachmentPath("report.pdf"), Is.Not.Null.And.EndsWith("report.pdf"));
        Assert.That(decoder.TryResolveFileAttachmentPath("合同.docx"), Is.Not.Null.And.EndsWith("合同.docx"));

        foreach (string unsafeName in new[]
        {
            "sub/evil.pdf",
            @"sub\evil.pdf",
            @"..\..\..\Windows\win.ini",
            "../evil.pdf",
            @"C:\evil.pdf",
            ".",
            "..",
            "bad\0evil.pdf"
        })
        {
            Assert.That(decoder.TryResolveFileAttachmentPath(unsafeName), Is.Null, $"Expected null for '{unsafeName}'");
        }

        string msgTable = WeChat4Reader.MsgTableFor(peerWxid);
        CreateMinimalWeChat4ImageDb(dbDir, selfWxid, peerWxid, msgTable);
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "message_0.db")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                DELETE FROM ""{msgTable}"";
                INSERT INTO ""{msgTable}"" VALUES (1, 2001, 49, 2001, 2, 1760000200, 2, '<msg><appmsg><title>sub/evil.pdf</title><type>6</type><appattach><totallen>10</totallen></appattach></appmsg></msg>', NULL, '');
                INSERT INTO ""{msgTable}"" VALUES (2, 2002, 49, 2002, 2, 1760000201, 2, '<msg><appmsg><title>..\..\..\Windows\win.ini</title><type>6</type><appattach><totallen>10</totallen></appattach></appmsg></msg>', NULL, '');
                INSERT INTO ""{msgTable}"" VALUES (3, 2003, 49, 2003, 2, 1760000202, 2, '<msg><appmsg><title>report.pdf</title><type>6</type><appattach><totallen>12</totallen></appattach></appmsg></msg>', NULL, '');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        _wx4CacheDirsToCleanup.Add(OcrFrameRuntimeBridge.GetCacheDirectory(acctDir, isEnterprise: false));
        var syncResp = OcrFrameRuntimeBridge.Wx4Sync(new Wx4SyncReq { AccountDir = acctDir, Mode = 0 });
        Assert.That(syncResp.Ok, Is.True, syncResp.Detail);

        using var reader = new WeChat4Reader(acctDir, selfWxid);
        Assert.That(reader.TryResolveMessageFilePath(new WeChat4Message { Kind = "file", Content = "📎 [文件] sub/evil.pdf" }), Is.Null);
        Assert.That(reader.TryResolveMessageFilePath(new WeChat4Message { Kind = "file", Content = @"📎 [文件] ..\..\..\Windows\win.ini (10 B)" }), Is.Null);
        Assert.That(reader.TryResolveMessageFilePath(new WeChat4Message { Kind = "file", MediaHints = ["sub/evil.pdf"] }), Is.Null);
        Assert.That(reader.TryResolveMessageFilePath(new WeChat4Message { Kind = "file", MediaHints = [".."] }), Is.Null);
        Assert.That(reader.TryResolveMessageFilePath(new WeChat4Message { Kind = "file", MediaHints = ["."] }), Is.Null);

        Assert.That(reader.TryResolveMessageFilePath(new WeChat4Message { Kind = "file", Content = "📎 [文件] report.pdf (12 B)" }), Is.Not.Null.And.EndsWith("report.pdf"));
        Assert.That(reader.TryResolveMessageFilePath(new WeChat4Message { Kind = "file", Content = "[文件] 合同.docx" }), Is.Not.Null.And.EndsWith("合同.docx"));

        var msgs = reader.ReadMessages(peerWxid);
        var msgSub = msgs.Single(m => m.LocalId == 1);
        Assert.That(msgSub.MediaHints, Is.Empty);
        Assert.That(reader.TryResolveMessageFilePath(msgSub), Is.Null);

        var msgTrav = msgs.Single(m => m.LocalId == 2);
        Assert.That(msgTrav.MediaHints, Is.Empty);
        Assert.That(reader.TryResolveMessageFilePath(msgTrav), Is.Null);

        var msgSafe = msgs.Single(m => m.LocalId == 3);
        Assert.That(msgSafe.MediaHints, Contains.Item("report.pdf"));
        Assert.That(reader.TryResolveMessageFilePath(msgSafe), Is.Not.Null.And.EndsWith("report.pdf"));
    }

    [Test]
    public void VoiceTranscriptionService_TryResolveLocalAudioFilePath_RejectsUncPaths()
    {
        string localWav = Path.Combine(_tempRoot, "voice_ok.wav");
        File.WriteAllBytes(localWav, WeChat4MediaDecoder.BuildStandardPcmWav(new byte[320], 16000, 1, 16));

        Assert.That(VoiceTranscriptionService.TryResolveLocalAudioFilePath(localWav, out string resolvedLocal), Is.True);
        Assert.That(resolvedLocal, Is.EqualTo(localWav));

        string fileUri = new Uri(localWav).AbsoluteUri;
        Assert.That(VoiceTranscriptionService.TryResolveLocalAudioFilePath(fileUri, out string resolvedUri), Is.True);
        Assert.That(resolvedUri, Is.EqualTo(localWav));

        foreach (string unsafePath in new[]
        {
            @"\\127.0.0.1\c$\voice.wav",
            @"\\attacker.invalid\share\voice.wav",
            "//attacker.invalid/share/voice.wav",
            "file://attacker.invalid/share/voice.wav",
            "/local-media/audio/abc.wav",
            "relative_voice.wav"
        })
        {
            Assert.That(VoiceTranscriptionService.TryResolveLocalAudioFilePath(unsafePath, out _), Is.False, $"Expected false for '{unsafePath}'");
        }
    }

    [Test]
    public void WeComReader_ReadMessagesAfter_SupportsZeroAndBoundaryIds()
    {
        string dataDir = Path.Combine(_tempRoot, "wecom_after0_data");
        string acctDir = Path.Combine(_tempRoot, "wecom_after0_acct");
        string cacheDir = Path.Combine(_tempRoot, "wecom_after0_cache");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(acctDir);
        Directory.CreateDirectory(cacheDir);

        const string accountId = "168885000999";
        const string peerId = "wm_peer_999";
        string convId = $"S:{accountId}_{peerId}";

        using (var uConn = new SqliteConnection($"Data Source={Path.Combine(dataDir, "user.db")};Pooling=False"))
        {
            uConn.Open();
            using var cmd = uConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE user_table (id TEXT PRIMARY KEY, name TEXT, remark TEXT, acctid TEXT, corp_id TEXT);
                INSERT INTO user_table VALUES (@self, 'Self', '', 'self', 'c1');
                INSERT INTO user_table VALUES (@peer, 'Peer', '', 'peer', 'c2');
                """;
            cmd.Parameters.AddWithValue("@self", accountId);
            cmd.Parameters.AddWithValue("@peer", peerId);
            cmd.ExecuteNonQuery();
        }

        using (var sConn = new SqliteConnection($"Data Source={Path.Combine(dataDir, "session.db")};Pooling=False"))
        {
            sConn.Open();
            using var cmd = sConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE conversation_table (id TEXT PRIMARY KEY, name TEXT, create_time INTEGER, last_message_time INTEGER);
                INSERT INTO conversation_table VALUES (@conv, 'Peer', 1760000000, 1760000003);
                """;
            cmd.Parameters.AddWithValue("@conv", convId);
            cmd.ExecuteNonQuery();
        }

        using (var mConn = new SqliteConnection($"Data Source={Path.Combine(dataDir, "message.db")};Pooling=False"))
        {
            mConn.Open();
            using var cmd = mConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE message_table (
                    message_id INTEGER PRIMARY KEY,
                    server_id INTEGER,
                    sequence INTEGER,
                    sender_id TEXT,
                    conversation_id TEXT,
                    content_type INTEGER,
                    send_time INTEGER,
                    content BLOB,
                    extra_content BLOB
                );
                """;
            cmd.ExecuteNonQuery();

            for (long id = 1; id <= 5; id++)
            {
                byte[] textBytes = Encoding.UTF8.GetBytes($"msg_{id}");
                byte[] inner = [0x08, 0x00, 0x12, (byte)textBytes.Length, .. textBytes];
                byte[] outer = [0x0A, (byte)inner.Length, .. inner];

                using var ins = mConn.CreateCommand();
                ins.CommandText = "INSERT INTO message_table VALUES (@id, @sid, @id, @peer, @conv, 0, @ts, @blob, NULL);";
                ins.Parameters.AddWithValue("@id", id);
                ins.Parameters.AddWithValue("@sid", 9000 + id);
                ins.Parameters.AddWithValue("@peer", peerId);
                ins.Parameters.AddWithValue("@conv", convId);
                ins.Parameters.AddWithValue("@ts", 1760000000 + id);
                ins.Parameters.AddWithValue("@blob", outer);
                ins.ExecuteNonQuery();
            }
        }
        SqliteConnection.ClearAllPools();

        var syncResp = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
        {
            Accounts = [new WeComSyncAcctReq { AccountId = accountId, DataDir = dataDir, CacheDir = cacheDir }],
            UseKeyCache = false,
            IncludeSnapshot = true,
            RawKey16Base64 = Convert.ToBase64String(new byte[16]),
        });
        Assert.That(syncResp.Ok, Is.True, syncResp.Error);
        Assert.That(syncResp.Results, Has.Count.EqualTo(1));
        Assert.That(syncResp.Results[0].Ok, Is.True, syncResp.Results[0].Detail);

        using var reader = new WeComReader(syncResp.Results[0], accountId, acctDir, dataDir);
        Assert.That(reader.ReadMessagesAfter(1, limit: 1).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 2 }));
        Assert.That(reader.ReadMessagesAfter(2, limit: 1).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 3 }));
        Assert.That(reader.ReadMessagesAfter(1, limit: 2).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 2, 3 }));
        Assert.That(reader.ReadMessagesAfter(0, limit: 2).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 1, 2 }));
        Assert.That(reader.ReadMessagesAfter(0, limit: 1).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 1 }));
        Assert.That(reader.ReadMessagesAfter(0, limit: 200).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 1, 2, 3, 4, 5 }));
        Assert.That(reader.ReadMessagesAfter(-5).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 1, 2, 3, 4, 5 }));
        Assert.That(reader.ReadMessagesAfter(4).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 5 }));
        Assert.That(reader.ReadMessagesAfter(5), Is.Empty);
        Assert.That(reader.ReadMessagesAfter(0, limit: 0), Is.Empty);
    }

    [Test]
    public void WeComReader_ReadMessagesAfter_MultiConversationAndLargeHistoryPagination()
    {
        string dataDir = Path.Combine(_tempRoot, "wecom_multi_data");
        string acctDir = Path.Combine(_tempRoot, "wecom_multi_acct");
        string cacheDir = Path.Combine(_tempRoot, "wecom_multi_cache");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(acctDir);
        Directory.CreateDirectory(cacheDir);

        const string accountId = "168885000888";
        const string peerId = "wm_peer_888";
        string c2cConvId = $"S:{accountId}_{peerId}";
        const string groupConvId = "R:room_888";

        using (var uConn = new SqliteConnection($"Data Source={Path.Combine(dataDir, "user.db")};Pooling=False"))
        {
            uConn.Open();
            using var cmd = uConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE user_table (id TEXT PRIMARY KEY, name TEXT, remark TEXT, acctid TEXT, corp_id TEXT);
                INSERT INTO user_table VALUES (@self, 'Self', '', 'self', 'c1');
                INSERT INTO user_table VALUES (@peer, 'Peer', '', 'peer', 'c2');
                """;
            cmd.Parameters.AddWithValue("@self", accountId);
            cmd.Parameters.AddWithValue("@peer", peerId);
            cmd.ExecuteNonQuery();
        }

        using (var sConn = new SqliteConnection($"Data Source={Path.Combine(dataDir, "session.db")};Pooling=False"))
        {
            sConn.Open();
            using var cmd = sConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE conversation_table (id TEXT PRIMARY KEY, name TEXT, create_time INTEGER, last_message_time INTEGER);
                INSERT INTO conversation_table VALUES (@c2c, 'Peer', 1760000000, 1760002005);
                INSERT INTO conversation_table VALUES (@grp, 'Room', 1760000000, 1760002004);
                """;
            cmd.Parameters.AddWithValue("@c2c", c2cConvId);
            cmd.Parameters.AddWithValue("@grp", groupConvId);
            cmd.ExecuteNonQuery();
        }

        using (var mConn = new SqliteConnection($"Data Source={Path.Combine(dataDir, "message.db")};Pooling=False"))
        {
            mConn.Open();
            using var cmd = mConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE message_table (
                    message_id INTEGER PRIMARY KEY,
                    server_id INTEGER,
                    sequence INTEGER,
                    sender_id TEXT,
                    conversation_id TEXT,
                    content_type INTEGER,
                    send_time INTEGER,
                    content BLOB,
                    extra_content BLOB
                );
                """;
            cmd.ExecuteNonQuery();

            using var tx = mConn.BeginTransaction();
            using var ins = mConn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO message_table VALUES (@id, @sid, @id, @peer, @conv, 0, @ts, @blob, NULL);";
            var pId = ins.Parameters.Add("@id", SqliteType.Integer);
            var pSid = ins.Parameters.Add("@sid", SqliteType.Integer);
            var pPeer = ins.Parameters.Add("@peer", SqliteType.Text);
            var pConv = ins.Parameters.Add("@conv", SqliteType.Text);
            var pTs = ins.Parameters.Add("@ts", SqliteType.Integer);
            var pBlob = ins.Parameters.Add("@blob", SqliteType.Blob);

            for (long id = 1; id <= 2005; id++)
            {
                byte[] textBytes = Encoding.UTF8.GetBytes($"m_{id}");
                byte[] inner = [0x08, 0x00, 0x12, (byte)textBytes.Length, .. textBytes];
                byte[] outer = [0x0A, (byte)inner.Length, .. inner];

                pId.Value = id;
                pSid.Value = 10000 + id;
                pPeer.Value = peerId;
                pConv.Value = (id == 2 || id == 2004) ? groupConvId : c2cConvId;
                pTs.Value = 1760000000 + id;
                pBlob.Value = outer;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();

        var syncResp = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
        {
            Accounts = [new WeComSyncAcctReq { AccountId = accountId, DataDir = dataDir, CacheDir = cacheDir }],
            UseKeyCache = false,
            IncludeSnapshot = true,
            RawKey16Base64 = Convert.ToBase64String(new byte[16]),
        });
        Assert.That(syncResp.Ok, Is.True, syncResp.Error);
        Assert.That(syncResp.Results, Has.Count.EqualTo(1));
        Assert.That(syncResp.Results[0].Ok, Is.True, syncResp.Results[0].Detail);

        using var reader = new WeComReader(syncResp.Results[0], accountId, acctDir, dataDir);
        Assert.That(reader.ReadMessagesAfter(0, limit: 3).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 1, 2, 3 }));
        Assert.That(reader.ReadMessagesAfter(2001, limit: 2).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 2002, 2003 }));
        Assert.That(reader.ReadMessagesAfter(2002, limit: 3).Select(m => m.MessageId).ToArray(), Is.EqualTo(new long[] { 2003, 2004, 2005 }));
        Assert.That(reader.ReadMessagesAfter(2005, limit: 10), Is.Empty);
    }

    [Test]
    public void EnsureSnapshotSync_EnterpriseAccountPath_AlignsWithGetCacheDirectory()
    {
        string wcSrc = Path.Combine(_tempRoot, "wecom_align_src");
        Directory.CreateDirectory(wcSrc);
        string wcDb = Path.Combine(wcSrc, "message.db");
        using (var conn = new SqliteConnection($"Data Source={wcDb};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode = DELETE; CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT); INSERT INTO t VALUES (1, 'ok');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        string keyHex = new string('0', 32);

        // Adversarial / non-existent AccountPaths must resolve identically to GetCacheDirectory(scope, true)
        foreach (string scope in new[] { @"..\escape", @"C:\evil\path", "a:b*c?d<e>f|g", @"C:\" })
        {
            string expectedCacheDir = OcrFrameRuntimeBridge.GetCacheDirectory(scope, isEnterprise: true);
            _wx4CacheDirsToCleanup.Add(expectedCacheDir);
            if (Directory.Exists(expectedCacheDir)) Directory.Delete(expectedCacheDir, recursive: true);

            var res = OcrFrameRuntimeBridge.EnsureSnapshotSync(
                new OcrBridgeRequest(wcSrc, cacheDir: string.Empty, keyHex, isEnterprise: true, accountPath: scope));
            Assert.That(res.Ok, Is.True, $"EnsureSnapshotSync failed for '{scope}': {res.Detail}");
            Assert.That(File.Exists(Path.Combine(expectedCacheDir, "_manifest.json")), Is.True,
                $"Expected _manifest.json inside GetCacheDirectory('{scope}') = {expectedCacheDir}");
        }

        // Real existing directory extracts leaf accountId
        string realAcctDir = Path.Combine(_tempRoot, "WXWork", "Data", "1688856123");
        Directory.CreateDirectory(realAcctDir);
        string realExpectedCache = OcrFrameRuntimeBridge.GetCacheDirectory("1688856123", isEnterprise: true);
        _wx4CacheDirsToCleanup.Add(realExpectedCache);
        if (Directory.Exists(realExpectedCache)) Directory.Delete(realExpectedCache, recursive: true);

        var realRes = OcrFrameRuntimeBridge.EnsureSnapshotSync(
            new OcrBridgeRequest(wcSrc, cacheDir: string.Empty, keyHex, isEnterprise: true, accountPath: realAcctDir));
        Assert.That(realRes.Ok, Is.True, realRes.Detail);
        Assert.That(File.Exists(Path.Combine(realExpectedCache, "_manifest.json")), Is.True);
    }

    // ---- Helpers ----

    private static byte[] BuildBiRgbBmp(int width, int height, ushort bpp, int totalPayloadBytes)
    {
        int totalSize = 54 + totalPayloadBytes;
        byte[] bmp = new byte[totalSize];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10, 4), 54u);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14, 4), 40u);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(30, 4), 0u); // BI_RGB
        return bmp;
    }

    private static byte[] BuildSinePcm(int sampleRate, int channels, int bitsPerSample, int durationMs)
    {
        int samples = sampleRate * durationMs / 1000;
        byte[] pcm = new byte[samples * channels * (bitsPerSample / 8)];
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(Math.Sin(2 * Math.PI * 440.0 * i / sampleRate) * 8000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), s);
        }
        return pcm;
    }

    private static byte[] EncodeSilk(byte[] pcm, bool prependStx)
    {
        using var pcmStream = new MemoryStream(pcm, writable: false);
        using var silkStream = new MemoryStream();
        using var pipeline = new AudioPipeline
        {
            pcmStream,
            new SilkV3Codec.Encoder(),
            silkStream
        };
        bool ok = pipeline.Start().GetAwaiter().GetResult();
        Assert.That(ok, Is.True, "SilkV3Codec.Encoder failed");
        byte[] raw = silkStream.ToArray();
        if (prependStx && raw.AsSpan().StartsWith("#!SILK_V3"u8))
        {
            return [0x02, .. raw];
        }
        return raw;
    }

    private static List<string> ReadAllTestRows(string dbPath)
    {
        var rows = new List<string>();
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, body FROM t ORDER BY id ASC;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add($"{r.GetInt64(0)}:{r.GetString(1)}");
        }
        return rows;
    }

    private static void CreateMinimalWeChat4ImageDb(string dbDir, string selfWxid, string peerWxid, string peerMsgTable)
    {
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "contact.db")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE contact (id INTEGER PRIMARY KEY, username TEXT, alias TEXT, nick_name TEXT, remark TEXT, local_type INTEGER);
                CREATE TABLE chat_room (id INTEGER PRIMARY KEY, username TEXT, owner TEXT);
                INSERT INTO contact (id, username, nick_name, local_type) VALUES (1, @self, 'Self', 1);
                INSERT INTO contact (id, username, nick_name, local_type) VALUES (2, @peer, 'Peer', 1);";
            cmd.Parameters.AddWithValue("@self", selfWxid);
            cmd.Parameters.AddWithValue("@peer", peerWxid);
            cmd.ExecuteNonQuery();
        }

        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "session.db")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE SessionTable (username TEXT PRIMARY KEY, type INTEGER, unread_count INTEGER, summary TEXT, last_timestamp INTEGER, sort_timestamp INTEGER, is_hidden INTEGER);
                INSERT INTO SessionTable VALUES (@peer, 1, 0, '[图片]', 1760000100, 1760000100, 0);";
            cmd.Parameters.AddWithValue("@peer", peerWxid);
            cmd.ExecuteNonQuery();
        }

        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "head_image.db")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE head_image (username TEXT PRIMARY KEY, md5 TEXT, image_buffer BLOB, update_time INTEGER);";
            cmd.ExecuteNonQuery();
        }

        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "message_0.db")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                CREATE TABLE Name2Id (rowid INTEGER PRIMARY KEY, user_name TEXT);
                INSERT INTO Name2Id (rowid, user_name) VALUES (1, @self);
                INSERT INTO Name2Id (rowid, user_name) VALUES (2, @peer);
                CREATE TABLE ""{peerMsgTable}"" (
                    local_id INTEGER PRIMARY KEY,
                    server_id INTEGER,
                    local_type INTEGER,
                    sort_seq INTEGER,
                    real_sender_id INTEGER,
                    create_time INTEGER,
                    status INTEGER,
                    message_content TEXT,
                    compress_content BLOB,
                    source TEXT
                );
                INSERT INTO ""{peerMsgTable}"" VALUES (1, 1001, 3, 1001, 2, 1760000100, 2, '<msg><img datname=""../outside_secret.png"" filename=""../outside_secret.png"" /></msg>', NULL, '');
                INSERT INTO ""{peerMsgTable}"" VALUES (2, 1002, 3, 1002, 2, 1760000101, 2, '<msg><img datname=""msg/sub/inside.png"" /></msg>', NULL, '');";
            cmd.Parameters.AddWithValue("@self", selfWxid);
            cmd.Parameters.AddWithValue("@peer", peerWxid);
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }
}
