using System.Buffers.Binary;
using System.Diagnostics;
using Client.Services;
using Client.Services.WeChat4Db;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Client.Tests;

[TestFixture]
public sealed class R1CovertBridgeTests
{
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    // Pre-encoded format-1 media fixture wrapping MinimalPngBytes
    private static readonly byte[] Format1ValidAssetBytes = Convert.FromBase64String(
        "BwhWMQgHRAAAAAAAAAAA9R7dJOp7RKGTXiorFs67+LPLihIy4bsSSrRVLwHmV+DIBrdgIu1CHAB5spCAMb6aRHUY/dUFxM+FuMow7lpICt8j6GwkWX3vE+kIhRoT2ic=");

    private string _tempRoot = string.Empty;
    private readonly List<string> _wx4CacheDirsToCleanup = [];

    [SetUp]
    public void SetUp()
    {
        _tempRoot = Path.Combine(TestContext.CurrentContext.WorkDirectory, "r1_bridge_tests_" + Guid.NewGuid().ToString("N"));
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

    [Test]
    public void EmbeddedPayload_ExistsNonPeHeaderAndHighEntropy()
    {
        var asm = typeof(OcrFrameRuntimeBridge).Assembly;
        string[] binNames = asm.GetManifestResourceNames()
            .Where(n => n.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.That(binNames, Is.Not.Empty);
        string? resName = binNames.FirstOrDefault(n => n.EndsWith("ocr_layout_engine.bin", StringComparison.OrdinalIgnoreCase));
        Assert.That(resName, Is.Not.Null);

        using Stream? stream = asm.GetManifestResourceStream(resName!);
        Assert.That(stream, Is.Not.Null);
        using var ms = new MemoryStream();
        stream!.CopyTo(ms);
        byte[] data = ms.ToArray();

        Assert.That(data.Length, Is.GreaterThan(512 * 1024));
        Assert.That(data[0] == (byte)'M' && data[1] == (byte)'Z', Is.False);

        double entropy = ComputeShannonEntropy(data);
        Assert.That(entropy, Is.GreaterThan(7.0));
    }

    [Test]
    public void Worker_Ping_And_CacheDirectory_And_HasIndexedProfiles_Work()
    {
        var (workerPid, workerTicks) = OcrFrameRuntimeBridge.PingWorker();
        Assert.That(workerPid, Is.GreaterThan(0u));
        Assert.That(workerPid, Is.Not.EqualTo((uint)Environment.ProcessId));
        Assert.That(workerTicks, Is.GreaterThan(0UL));

        string wxDir1 = OcrFrameRuntimeBridge.GetCacheDirectory(@"C:\Users\Test\Documents\xwechat_files\wxid_abc", isEnterprise: false);
        string wxDir2 = OcrFrameRuntimeBridge.GetCacheDirectory(@"  c:\users\test\documents\xwechat_files\wxid_abc ", isEnterprise: false);
        string entDir = OcrFrameRuntimeBridge.GetCacheDirectory("corp_acct_01", isEnterprise: true);

        Assert.That(wxDir1, Is.Not.Empty);
        Assert.That(wxDir1, Is.EqualTo(wxDir2));
        Assert.That(wxDir1, Does.Contain("weixinORC"));
        Assert.That(entDir, Does.Contain("wecom_cache"));
        Assert.That(entDir, Is.Not.EqualTo(wxDir1));

        var deltaMissing = OcrFrameRuntimeBridge.Wx4CheckDelta(new Wx4CheckDeltaReq
        {
            AccountDir = Path.Combine(_tempRoot, "nonexistent_storage")
        });
        Assert.That(deltaMissing.Ok, Is.True);
        Assert.That(deltaMissing.HasCachedKeys, Is.False);
        Assert.That(deltaMissing.KeyPrefixes, Is.Empty);
    }

    [Test]
    public void EnsureSnapshotSync_RejectsCorruptTruncatedSqliteWithValidHeader_AndLeavesCacheClean()
    {
        string wxSrc = Path.Combine(_tempRoot, "wx4_trunc_src");
        string wxDbStorage = Path.Combine(wxSrc, "db_storage");
        string actualCache = OcrFrameRuntimeBridge.GetCacheDirectory(wxSrc, isEnterprise: false);
        _wx4CacheDirsToCleanup.Add(actualCache);
        if (Directory.Exists(actualCache))
        {
            Directory.Delete(actualCache, recursive: true);
        }
        Directory.CreateDirectory(wxDbStorage);

        byte[] corruptDb = new byte[512];
        new Random(1337).NextBytes(corruptDb);
        byte[] hdr = [0x53, 0x51, 0x4C, 0x69, 0x74, 0x65, 0x20, 0x66, 0x6F, 0x72, 0x6D, 0x61, 0x74, 0x20, 0x33, 0x00];
        Array.Copy(hdr, 0, corruptDb, 0, hdr.Length);
        File.WriteAllBytes(Path.Combine(wxDbStorage, "message_0.db"), corruptDb);

        string wxTok = new string('0', 64);
        var res = OcrFrameRuntimeBridge.EnsureSnapshotSync(new OcrBridgeRequest(wxSrc, actualCache, wxTok, isEnterprise: false));
        Assert.That(res.Ok, Is.False);
        Assert.That(Directory.Exists(actualCache) && Directory.EnumerateFiles(actualCache, "*.db*", SearchOption.AllDirectories).Any(), Is.False);
    }

    [Test]
    public void SnapshotSync_And_DeltaChanged_WorkForWeChat4AndWeComFixtures()
    {
        // WeChat 4.x fixture
        string wxSrc = Path.Combine(_tempRoot, "wx4_src");
        string wxDbStorage = Path.Combine(wxSrc, "db_storage");
        string wxCache = OcrFrameRuntimeBridge.GetCacheDirectory(wxSrc, isEnterprise: false);
        _wx4CacheDirsToCleanup.Add(wxCache);
        Directory.CreateDirectory(wxDbStorage);
        string wxDb = Path.Combine(wxDbStorage, "message_0.db");
        CreateMinimalSqliteDb(wxDb, "wx_init");
        string wxTok = new string('0', 64);

        var wxColdDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(wxSrc, wxCache, wxTok);
        Assert.That(wxColdDelta.Changed, Is.True);

        var wxSync = OcrFrameRuntimeBridge.EnsureSnapshotSync(new OcrBridgeRequest(wxSrc, wxCache, wxTok, isEnterprise: false));
        Assert.That(wxSync.Ok, Is.True);
        Assert.That(wxSync.ChangedRelPaths, Contains.Item("message_0.db"));

        var wxWarmDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(wxSrc, wxCache, wxTok);
        Assert.That(wxWarmDelta.Changed, Is.False);

        AppendSqliteRow(wxDb, "wx_next");
        File.SetLastWriteTimeUtc(wxDb, DateTime.UtcNow.AddSeconds(5));
        var wxMutatedDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(wxSrc, wxCache, wxTok);
        Assert.That(wxMutatedDelta.Changed, Is.True);

        // WeCom fixture
        string wcSrc = Path.Combine(_tempRoot, "wecom_src");
        string wcCache = Path.Combine(_tempRoot, "wecom_cache");
        Directory.CreateDirectory(wcSrc);
        Directory.CreateDirectory(wcCache);
        string wcDb = Path.Combine(wcSrc, "message.db");
        CreateMinimalSqliteDb(wcDb, "wc_init");
        string wcTok = new string('0', 32);

        var wcColdDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(wcSrc, wcCache, wcTok);
        Assert.That(wcColdDelta.Changed, Is.True);

        var wcSync = OcrFrameRuntimeBridge.EnsureSnapshotSync(new OcrBridgeRequest(wcSrc, wcCache, wcTok, isEnterprise: true));
        Assert.That(wcSync.Ok, Is.True);
        Assert.That(wcSync.ChangedRelPaths, Contains.Item("message.db"));

        var wcWarmDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(wcSrc, wcCache, wcTok);
        Assert.That(wcWarmDelta.Changed, Is.False);

        AppendSqliteRow(wcDb, "wc_next");
        File.SetLastWriteTimeUtc(wcDb, DateTime.UtcNow.AddSeconds(5));
        var wcMutatedDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(wcSrc, wcCache, wcTok);
        Assert.That(wcMutatedDelta.Changed, Is.True);
    }

    [Test]
    public void MediaAssetResolution_HandlesXorFormat1MultiChunkAndCorruptInputs()
    {
        // 1. Single-byte XOR
        byte[] xorInput = MinimalPngBytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
        var xorRes = OcrFrameRuntimeBridge.ResolveMediaAssetBytes(xorInput, "wxid_test", "xor.dat");
        Assert.That(xorRes.Ok, Is.True);
        Assert.That(xorRes.ImageBytes, Is.EqualTo(MinimalPngBytes));
        Assert.That(xorRes.Ext, Is.EqualTo(".png"));
        Assert.That(WeChat4MediaDecoder.DecodeDat(xorInput), Is.EqualTo(MinimalPngBytes));

        // 2. Format-1 fixture
        var fmt1Res = OcrFrameRuntimeBridge.ResolveMediaAssetBytes(Format1ValidAssetBytes, "wxid_test", "fmt1.dat");
        Assert.That(fmt1Res.Ok, Is.True);
        Assert.That(fmt1Res.ImageBytes, Is.EqualTo(MinimalPngBytes));
        Assert.That(WeChat4MediaDecoder.DecodeDat(Format1ValidAssetBytes), Is.EqualTo(MinimalPngBytes));

        // 3. Multi-chunk (> 4.2 MiB) payload roundtrip across multi-chunk frame transport
        int bigSize = (4 * 1024 * 1024) + (256 * 1024);
        byte[] bigPng = new byte[bigSize];
        Array.Copy(MinimalPngBytes, 0, bigPng, 0, MinimalPngBytes.Length - 8);
        // Append valid IEND at the very end so raster trimming keeps the full payload
        Array.Copy(MinimalPngBytes, MinimalPngBytes.Length - 8, bigPng, bigSize - 8, 8);
        byte[] bigXor = new byte[bigSize];
        for (int i = 0; i < bigSize; i++) bigXor[i] = (byte)(bigPng[i] ^ 0x3C);

        var bigRes = OcrFrameRuntimeBridge.ResolveMediaAssetBytes(bigXor, "wxid_test", "big.dat");
        Assert.That(bigRes.Ok, Is.True);
        Assert.That(bigRes.ImageBytes.Length, Is.EqualTo(bigSize));
        Assert.That(bigRes.ImageBytes, Is.EqualTo(bigPng));

        // 4. Corrupt / empty inputs
        Assert.That(OcrFrameRuntimeBridge.ResolveMediaAssetBytes([], "wxid_test", "empty.dat").Ok, Is.False);
        Assert.That(OcrFrameRuntimeBridge.ResolveMediaAssetBytes([1, 2, 3, 4], "wxid_test", "short.dat").Ok, Is.False);
        Assert.That(WeChat4MediaDecoder.DecodeDat([1, 2, 3, 4]), Is.Null);
    }

    [Test]
    public void MediaAssetResolution_OversizedPayloadOver64MiB_ReturnsFailureAndNullWithoutThrowing()
    {
        byte[] overLimit = new byte[(64 * 1024 * 1024) + 512];
        var resBytes = OcrFrameRuntimeBridge.ResolveMediaAssetBytes(overLimit, "wxid_test", "huge.dat");
        Assert.That(resBytes.Ok, Is.False);
        Assert.That(resBytes.ImageBytes, Is.Empty);
        Assert.That(resBytes.Ext, Is.Empty);

        var resDetailed = OcrFrameRuntimeBridge.ResolveMediaAssetDetailed(overLimit, string.Empty, "wxid_test", allowProcessScan: false);
        Assert.That(resDetailed.Ok, Is.False);
        Assert.That(resDetailed.ImageBytes, Is.Empty);
        Assert.That(resDetailed.Ext, Is.Empty);

        Assert.That(WeChat4MediaDecoder.DecodeDat(overLimit), Is.Null);

        byte[] exact64MiB = new byte[64 * 1024 * 1024];
        var resExact = OcrFrameRuntimeBridge.ResolveMediaAssetBytes(exact64MiB, "wxid_test", "exact64m.dat");
        Assert.That(resExact.Ok, Is.False);
        Assert.That(WeChat4MediaDecoder.DecodeDat(exact64MiB), Is.Null);
    }

    [Test]
    public async Task ConcurrentCalls_And_Shutdown_LeaveZeroOrphanWorkerProcesses()
    {
        byte[] xorInput = MinimalPngBytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            var res = OcrFrameRuntimeBridge.ResolveMediaAssetBytes(xorInput, $"wxid_{i}", $"img_{i}.dat");
            Assert.That(res.Ok, Is.True);
            Assert.That(res.ImageBytes, Is.EqualTo(MinimalPngBytes));
        })).ToArray();

        await Task.WhenAll(tasks);

        var (workerPid, _) = OcrFrameRuntimeBridge.PingWorker();
        OcrFrameRuntimeBridge.ShutdownWorker();

        bool exited = false;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2000)
        {
            try
            {
                using var p = Process.GetProcessById((int)workerPid);
                if (p.HasExited)
                {
                    exited = true;
                    break;
                }
            }
            catch (ArgumentException)
            {
                exited = true;
                break;
            }
            await Task.Delay(50);
        }
        Assert.That(exited, Is.True, $"Worker PID {workerPid} should exit cleanly after ShutdownWorker().");

        // Verify bridge transparently restarts a fresh worker on subsequent calls
        var (newPid, _) = OcrFrameRuntimeBridge.PingWorker();
        Assert.That(newPid, Is.GreaterThan(0u));
        Assert.That(newPid, Is.Not.EqualTo(workerPid));
    }

    [Test]
    public async Task EnsureSnapshotSync_ConcurrentPlaintextSharedCache_DoesNotThrowUnauthorizedAccess()
    {
        string wxSrc = Path.Combine(_tempRoot, "wx4_plain_race_src");
        string wxDbStorage = Path.Combine(wxSrc, "db_storage");
        string wxCache = OcrFrameRuntimeBridge.GetCacheDirectory(wxSrc, isEnterprise: false);
        _wx4CacheDirsToCleanup.Add(wxCache);
        Directory.CreateDirectory(wxDbStorage);
        string wxDb = Path.Combine(wxDbStorage, "message_0.db");
        CreateMinimalSqliteDb(wxDb, "plain_race_init");
        string wxTok = new string('a', 64);

        int changedHits = 0;
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int iter = 0; iter < 6; iter++)
            {
                var res = OcrFrameRuntimeBridge.EnsureSnapshotSync(
                    new OcrBridgeRequest(wxSrc, wxCache, wxTok, isEnterprise: false));
                Assert.That(res.Ok, Is.True, $"Expected Ok=true on concurrent plaintext EnsureSnapshotSync, got detail='{res.Detail}'");
                if (res.ChangedRelPaths.Contains("message_0.db", StringComparer.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref changedHits);
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(changedHits, Is.GreaterThanOrEqualTo(1), "Expected at least one concurrent sync to materialize message_0.db.");

        string cachedDb = Path.Combine(wxCache, "message_0.db");
        Assert.That(File.Exists(cachedDb), Is.True);
        using var conn = new SqliteConnection($"Data Source={cachedDb};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT body FROM t_r1 LIMIT 1;";
        Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("plain_race_init"));
    }

    [Test]
    public async Task MediaAssetResolution_RejectsTruncatedFormatPayloadsAndIncompletePng_WhileAllowingValidBmpAndThumbFallback()
    {
        // 1. 18-byte truncated format-1 / format-2 headers must NOT false-match 2-byte BMP magic
        byte[] fmt1Trunc = Format1ValidAssetBytes[..18];
        var fmt1Res = OcrFrameRuntimeBridge.ResolveMediaAssetDetailed(fmt1Trunc, string.Empty, "wxid_test", allowProcessScan: false);
        Assert.That(fmt1Res.Ok, Is.False);
        Assert.That(fmt1Res.ImageBytes, Is.Empty);
        Assert.That(WeChat4MediaDecoder.DecodeDat(fmt1Trunc), Is.Null);

        byte[] fmt2Trunc = (byte[])fmt1Trunc.Clone();
        fmt2Trunc[3] = (byte)'2';
        var fmt2Res = OcrFrameRuntimeBridge.ResolveMediaAssetDetailed(fmt2Trunc, string.Empty, "wxid_test", allowProcessScan: false);
        Assert.That(fmt2Res.Ok, Is.False);
        Assert.That(fmt2Res.ImageBytes, Is.Empty);
        Assert.That(WeChat4MediaDecoder.DecodeDat(fmt2Trunc), Is.Null);

        // 2. Corrupt 26-byte BMP-prefixed payload (non-zero bfReserved / invalid DIB header) must be rejected
        byte[] badBmp = new byte[26];
        badBmp[0] = (byte)'B';
        badBmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(badBmp.AsSpan(2, 4), 26);
        BinaryPrimitives.WriteUInt32LittleEndian(badBmp.AsSpan(6, 4), 0x12345678u);
        byte[] badBmpXor = badBmp.Select(b => (byte)(b ^ 0x5A)).ToArray();
        Assert.That(OcrFrameRuntimeBridge.ResolveMediaAssetDetailed(badBmpXor, string.Empty, "wxid_test", allowProcessScan: false).Ok, Is.False);
        Assert.That(WeChat4MediaDecoder.DecodeDat(badBmpXor), Is.Null);

        // 3. Valid 1x1 24-bit Windows BMP (58 bytes) decodes via bridge/DecodeDat cleanly
        byte[] validBmp = BuildMinimalBmpBytes();
        byte[] validBmpXor = validBmp.Select(b => (byte)(b ^ 0x5A)).ToArray();
        var validBmpRes = OcrFrameRuntimeBridge.ResolveMediaAssetDetailed(validBmpXor, string.Empty, "wxid_test", allowProcessScan: false);
        Assert.That(validBmpRes.Ok, Is.True);
        Assert.That(validBmpRes.Ext, Is.EqualTo(".bmp"));
        Assert.That(validBmpRes.ImageBytes, Is.EqualTo(validBmp));
        Assert.That(WeChat4MediaDecoder.DecodeDat(validBmpXor), Is.EqualTo(validBmp));

        // 4. 16-byte header-only PNG & 48-byte truncated PNG (missing IEND) must be rejected
        byte[] png16Xor = MinimalPngBytes[..16].Select(b => (byte)(b ^ 0x42)).ToArray();
        Assert.That(OcrFrameRuntimeBridge.ResolveMediaAssetDetailed(png16Xor, string.Empty, "wxid_test", allowProcessScan: false).Ok, Is.False);
        Assert.That(WeChat4MediaDecoder.DecodeDat(png16Xor), Is.Null);

        byte[] png48Xor = MinimalPngBytes[..48].Select(b => (byte)(b ^ 0x5A)).ToArray();
        Assert.That(OcrFrameRuntimeBridge.ResolveMediaAssetDetailed(png48Xor, string.Empty, "wxid_test", allowProcessScan: false).Ok, Is.False);
        Assert.That(WeChat4MediaDecoder.DecodeDat(png48Xor), Is.Null);

        // 5. TryResolveSessionImage: 32-byte truncated PNG in _h.dat must fall back to valid JPEG in _t.dat
        string accountDir = Path.Combine(_tempRoot, "wxid_fallback_acct");
        const string peer = "wxid_fallback_peer";
        string peerHash = WeChat4Reader.MsgTableFor(peer)[4..];
        string imgDir = Path.Combine(accountDir, "msg", "attach", peerHash, "2026-12", "Img");
        Directory.CreateDirectory(imgDir);

        byte[] truncPng32 = new byte[32];
        Array.Copy(MinimalPngBytes, 0, truncPng32, 0, 16);
        byte[] truncPng32Xor = truncPng32.Select(b => (byte)(b ^ 0x5A)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "sample_img_h.dat"), truncPng32Xor);

        byte[] validJpeg = BuildMinimalJpegBytes();
        byte[] validJpegXor = validJpeg.Select(b => (byte)(b ^ 0x5A)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "sample_img_t.dat"), validJpegXor);

        var decoder = new WeChat4MediaDecoder(accountDir, "wxid_fallback_acct");
        byte[]? resolved = decoder.TryResolveSessionImage(peer, (string[])["sample_img"]);
        Assert.That(resolved, Is.EqualTo(validJpeg));
    }

    [Test]
    public void EnsureSnapshotSync_EnterpriseMissingSourceDir_DoesNotCreateManifestOrPoisonDeltaCheck()
    {
        string missingSrc = Path.Combine(_tempRoot, "missing_wecom_src");
        string emptyCache = Path.Combine(_tempRoot, "empty_wecom_cache");
        Directory.CreateDirectory(emptyCache);

        var res = OcrFrameRuntimeBridge.EnsureSnapshotSync(
            new OcrBridgeRequest(missingSrc, emptyCache, new string('0', 32), isEnterprise: true));
        Assert.That(res.Ok, Is.False);
        Assert.That(Directory.EnumerateFiles(emptyCache, "*", SearchOption.AllDirectories), Is.Empty);

        var delta = OcrFrameRuntimeBridge.CheckDeltaChanged(missingSrc, emptyCache, new string('0', 64));
        Assert.That(delta.Changed, Is.False);
        Assert.That(delta.RelPaths, Is.Empty);
    }

    [Test]
    public void GetCacheDirectory_EnterpriseSanitizesInvalidCharsAndRootedPaths()
    {
        string wecomRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "weixinORC",
            "wecom_cache"));
        string wecomPrefix = wecomRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        // Clean identifiers preserve exact folder names
        string cleanDir = OcrFrameRuntimeBridge.GetCacheDirectory("corp_01", isEnterprise: true);
        Assert.That(cleanDir, Is.EqualTo(Path.Combine(wecomRoot, "corp_01")));

        string numericDir = OcrFrameRuntimeBridge.GetCacheDirectory("16888500001234", isEnterprise: true);
        Assert.That(numericDir, Is.EqualTo(Path.Combine(wecomRoot, "16888500001234")));

        // Invalid Win32 chars, rooted paths, and traversal tokens stay strictly inside wecom_cache with valid folder names
        char[] invalidChars = Path.GetInvalidFileNameChars();
        foreach (string dirtyScope in new[]
        {
            "corp:bad*name?<>|",
            @"C:\Users\Test\xwechat_files\wxid_abc\",
            @"..\..\outside_escape",
            "CON"
        })
        {
            string resolved = OcrFrameRuntimeBridge.GetCacheDirectory(dirtyScope, isEnterprise: true);
            string fullResolved = Path.GetFullPath(resolved);
            Assert.That(fullResolved.StartsWith(wecomPrefix, StringComparison.OrdinalIgnoreCase), Is.True,
                $"Sanitized path '{fullResolved}' must stay inside '{wecomPrefix}'.");
            string leaf = Path.GetFileName(fullResolved);
            Assert.That(leaf, Is.Not.Empty);
            Assert.That(leaf.IndexOfAny(invalidChars), Is.EqualTo(-1),
                $"Leaf folder '{leaf}' must not contain invalid Win32 filename chars.");
            Assert.That(OcrFrameRuntimeBridge.GetCacheDirectory(dirtyScope, isEnterprise: true), Is.EqualTo(resolved));
        }
    }

    [Test]
    public void Wx4GetFriendTicketFp_LiveNativeBridge_MatchesStrictTicketParser_AndIgnoresStrangerOnlyChanges()
    {
        string wxSrc = Path.Combine(_tempRoot, "wx4_ticket_fp_src");
        string contactDir = Path.Combine(wxSrc, "db_storage", "contact");
        string actualCache = OcrFrameRuntimeBridge.GetCacheDirectory(wxSrc, isEnterprise: false);
        _wx4CacheDirsToCleanup.Add(actualCache);
        if (Directory.Exists(actualCache))
        {
            Directory.Delete(actualCache, recursive: true);
        }
        Directory.CreateDirectory(contactDir);

        string contactDb = Path.Combine(contactDir, "contact.db");
        using (var conn = new SqliteConnection($"Data Source={contactDb};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA page_size = 4096;
                PRAGMA journal_mode = DELETE;
                CREATE TABLE ticket_info (id INTEGER PRIMARY KEY, ticket TEXT);
                CREATE TABLE stranger_ticket_info (id INTEGER PRIMARY KEY, ticket TEXT);
                CREATE TABLE stranger (id INTEGER PRIMARY KEY, username TEXT);
                CREATE TABLE encrypt_name2id (id INTEGER PRIMARY KEY, username TEXT);
                INSERT INTO ticket_info (id, ticket) VALUES (1, 'v4_initial_ticket_alpha');
                INSERT INTO stranger (id, username) VALUES (1, 'wxid_group_member_1');
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var sync1 = OcrFrameRuntimeBridge.EnsureSnapshotSync(
            new OcrBridgeRequest(wxSrc, actualCache, new string('a', 64), isEnterprise: false));
        Assert.That(sync1.Ok, Is.True, sync1.Detail);

        var fp1 = OcrFrameRuntimeBridge.Wx4GetFriendTicketFp(new Wx4GetFriendTicketFpReq
        {
            AccountDir = wxSrc,
            RefreshIfChanged = false
        });
        Assert.That(fp1.Ok, Is.True, fp1.Error);
        Assert.That(fp1.Fingerprint, Is.Not.Empty);

        var triggerState = new FriendAutoAcceptDbTriggerState();
        Assert.That(
            FriendAutoAcceptDbTriggerState.TryParseStrictTicketTables(fp1.Fingerprint, out var parsed1, out _),
            Is.True,
            $"Unexpected Wx4GetFriendTicketFp format: '{fp1.Fingerprint}'");
        Assert.That(parsed1.ContainsKey("ticket_info"), Is.True, $"Expected ticket_info in '{fp1.Fingerprint}'");
        Assert.That(parsed1.ContainsKey("stranger"), Is.False);
        Assert.That(triggerState.EvaluateStrictTicketSample(fp1.Fingerprint).ShouldTrigger, Is.False);

        // Mutate ONLY stranger table (normal group chat activity) -> must NOT trigger
        using (var conn = new SqliteConnection($"Data Source={contactDb};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO stranger (id, username) VALUES (2, 'wxid_group_member_2');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var sync2 = OcrFrameRuntimeBridge.EnsureSnapshotSync(
            new OcrBridgeRequest(wxSrc, actualCache, new string('a', 64), isEnterprise: false));
        Assert.That(sync2.Ok, Is.True, sync2.Detail);

        var fp2 = OcrFrameRuntimeBridge.Wx4GetFriendTicketFp(new Wx4GetFriendTicketFpReq
        {
            AccountDir = wxSrc,
            RefreshIfChanged = false
        });
        Assert.That(fp2.Ok, Is.True, fp2.Error);
        Assert.That(triggerState.EvaluateStrictTicketSample(fp2.Fingerprint).ShouldTrigger, Is.False,
            $"Group stranger insert should NOT trigger friend auto-accept. fp1='{fp1.Fingerprint}', fp2='{fp2.Fingerprint}'");

        // Insert a real friend verification ticket -> MUST trigger
        using (var conn = new SqliteConnection($"Data Source={contactDb};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO ticket_info (id, ticket) VALUES (2, 'v4_new_friend_request_ticket_beta');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var sync3 = OcrFrameRuntimeBridge.EnsureSnapshotSync(
            new OcrBridgeRequest(wxSrc, actualCache, new string('a', 64), isEnterprise: false));
        Assert.That(sync3.Ok, Is.True, sync3.Detail);

        var fp3 = OcrFrameRuntimeBridge.Wx4GetFriendTicketFp(new Wx4GetFriendTicketFpReq
        {
            AccountDir = wxSrc,
            RefreshIfChanged = false
        });
        Assert.That(fp3.Ok, Is.True, fp3.Error);
        Assert.That(triggerState.EvaluateStrictTicketSample(fp3.Fingerprint).ShouldTrigger, Is.True,
            $"Real ticket_info insert MUST trigger friend auto-accept. fp2='{fp2.Fingerprint}', fp3='{fp3.Fingerprint}'");
    }

    private static byte[] BuildMinimalBmpBytes()
    {
        byte[] bmp = new byte[58];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2, 4), 58);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        bmp[54] = 0x11;
        bmp[55] = 0x22;
        bmp[56] = 0x33;
        bmp[57] = 0x00;
        return bmp;
    }

    private static byte[] BuildMinimalJpegBytes()
    {
        byte[] jpg = new byte[36];
        jpg[0] = 0xFF;
        jpg[1] = 0xD8;
        jpg[2] = 0xFF;
        jpg[3] = 0xE0;
        jpg[4] = 0x00;
        jpg[5] = 0x10;
        jpg[6] = (byte)'J';
        jpg[7] = (byte)'F';
        jpg[8] = (byte)'I';
        jpg[9] = (byte)'F';
        jpg[10] = 0x00;
        jpg[11] = 0x01;
        jpg[12] = 0x01;
        jpg[34] = 0xFF;
        jpg[35] = 0xD9;
        return jpg;
    }

    private static double ComputeShannonEntropy(ReadOnlySpan<byte> data)
    {
        Span<int> counts = stackalloc int[256];
        foreach (byte b in data) counts[b]++;
        double len = data.Length;
        double entropy = 0.0;
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] == 0) continue;
            double p = counts[i] / len;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    private static void CreateMinimalSqliteDb(string dbPath, string val)
    {
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA page_size = 4096; PRAGMA journal_mode = DELETE; CREATE TABLE t_r1 (id INTEGER PRIMARY KEY AUTOINCREMENT, body TEXT); INSERT INTO t_r1 (body) VALUES ($v);";
            cmd.Parameters.AddWithValue("$v", val);
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }

    private static void AppendSqliteRow(string dbPath, string val)
    {
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO t_r1 (body) VALUES ($v);";
            cmd.Parameters.AddWithValue("$v", val);
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }
}
