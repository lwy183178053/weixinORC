using System.Reflection;
using System.Text;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using ClientE2E.Tests.Helpers;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace ClientE2E.Tests;

[TestFixture]
[Category("R1")]
public sealed class R1CovertIsolationE2ETests
{
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    // Pre-encoded format-1 media fixture wrapping MinimalPngBytes (generated out-of-band; zero logic here).
    private static readonly byte[] Format1ValidDatBytes = Convert.FromBase64String(
        "BwhWMQgHRAAAAAAAAAAA9R7dJOp7RKGTXiorFs67+LPLihIy4bsSSrRVLwHmV+DIBrdgIu1CHAB5spCAMb6aRHUY/dUFxM+FuMow7lpICt8j6GwkWX3vE+kIhRoT2ic=");

    private string _scratchDir = string.Empty;
    private readonly List<string> _wx4CacheDirsToCleanup = [];

    [SetUp]
    public void SetUp()
    {
        _scratchDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "r1_scratch", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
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
    public void T1_R1_01_StaticAudit_ZeroPlaintextTokensOrRemovedFilesInDeliveredSource()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        var report = R1StaticAuditHelper.ScanRepositorySource(repoRoot);

        Assert.That(report.FilesScanned, Is.GreaterThan(20), "Expected source scan to inspect Client, Client.Tests, and tests/e2e files.");
        Assert.That(
            report.ForbiddenFiles,
            Is.Empty,
            "Removed source modules must not exist in delivered repo: " + string.Join(", ", report.ForbiddenFiles));
        Assert.That(
            report.TokenHits,
            Is.Empty,
            "Sensitive isolation tokens must not appear in delivered source: " + string.Join("; ", report.TokenHits.Take(20)));

        var forbiddenCoreTypes = R1StaticAuditHelper.FindForbiddenTypesInAssembly(typeof(AppServices).Assembly);
        var forbiddenClientTypes = R1StaticAuditHelper.FindForbiddenTypesInAssembly(typeof(Client.App).Assembly);
        var forbiddenTypes = forbiddenCoreTypes.Concat(forbiddenClientTypes).ToList();
        Assert.That(
            forbiddenTypes,
            Is.Empty,
            "Removed types must not be compiled into Client.Core.dll / Client.dll: " + string.Join(", ", forbiddenTypes));
    }

    [Test]
    [Category("Tier1")]
    public void T1_R1_02_EmbeddedMaskedPayload_PresentNonPeHeaderAndHighEntropy()
    {
        var resources = R1StaticAuditHelper.InspectEmbeddedResources(typeof(AppServices).Assembly);
        var binPayloads = resources
            .Where(r => r.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) && r.Length >= 512 * 1024)
            .ToList();

        Assert.That(
            binPayloads,
            Is.Not.Empty,
            "Client.Core.dll must embed at least one masked binary payload >= 512 KB. Found: " +
            string.Join(", ", resources.Select(r => $"{r.Name}({r.Length})")));

        foreach (var payload in binPayloads)
        {
            Assert.That(R1StaticAuditHelper.NameContainsForbiddenKeyword(payload.Name), Is.False,
                $"Embedded resource name {payload.Name} must use an innocuous domain identifier.");
            Assert.That(payload.HasPeHeader, Is.False,
                $"Embedded resource {payload.Name} must be masked at rest (must not start with raw PE header).");
            Assert.That(payload.ShannonEntropy, Is.GreaterThan(7.0),
                $"Embedded resource {payload.Name} entropy {payload.ShannonEntropy:F2} is too low; expected high-entropy masked payload.");
        }
    }

    [Test]
    [Category("Tier1")]
    public async Task T1_R1_03_MediaDecoder_XorDatResolvedViaCovertBridgeAndNoWorkerLeak()
    {
        var baselinePids = R1StaticAuditHelper.GetAllDirectChildPids(Environment.ProcessId);

        string accountDir = Path.Combine(_scratchDir, "wxid_self_r1");
        string peer = "wxid_peer_r1";
        string peerHash = ComputeLowerMd5Hex(peer);
        string imgDir = Path.Combine(accountDir, "msg", "attach", peerHash, "2026-12", "Img");
        Directory.CreateDirectory(imgDir);

        byte[] xorDat = MinimalPngBytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "sample_xor.dat"), xorDat);

        var decoder = new WeChat4MediaDecoder(accountDir, "wxid_self_r1");
        byte[]? resolved = decoder.TryResolveSessionImage(peer, (string[])["sample_xor"]);
        Assert.That(resolved, Is.EqualTo(MinimalPngBytes));

        // Verify SILK voice decoder in C# continues working alongside covert image resolution
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] wav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        byte[] silk = WavTestFixture.EncodeWavToSilkV3(wav, includeTencentPrefixByte: true);
        byte[]? decodedWav = WeChat4MediaDecoder.DecodeSilkToWav(silk);
        Assert.That(decodedWav, Is.Not.Null);
        WavTestFixture.AssertStandardPcmWavHeader(decodedWav!, 24000, 1, 16);

        var remaining = await R1StaticAuditHelper.WaitForNewDirectChildrenExitAsync(
            Environment.ProcessId, baselinePids, TimeSpan.FromMilliseconds(800));
        Assert.That(remaining.Count, Is.LessThanOrEqualTo(1),
            $"At most 1 pooled native helper may remain during test host lifetime; leaked PIDs: {string.Join(",", remaining)}");
    }

    [Test]
    [Category("Tier1")]
    public void T1_R1_04_CovertBridge_RequiredContractsAndDeterministicCacheDirectory()
    {
        var bridge = R1StaticAuditHelper.TryFindCovertBridge(typeof(AppServices).Assembly);
        Assert.That(bridge, Is.Not.Null, "Client.dll must provide the internal covert runtime bridge matching PROJECT.md contracts.");
        Assert.That(bridge!.EnsureSnapshotSync, Is.Not.Null, "Covert bridge missing EnsureSnapshotSync.");
        Assert.That(bridge.CheckDeltaChanged, Is.Not.Null, "Covert bridge missing CheckDeltaChanged.");
        Assert.That(bridge.GetCacheDirectory, Is.Not.Null, "Covert bridge missing GetCacheDirectory.");
        Assert.That(bridge.ResolveMediaAssetBytes, Is.Not.Null, "Covert bridge missing ResolveMediaAssetBytes.");

        var ps = bridge.GetCacheDirectory!.GetParameters();
        Assert.That(ps.Length, Is.GreaterThanOrEqualTo(2), "GetCacheDirectory must accept (scopeKey, isEnterprise).");

        string? wxDir1 = bridge.GetCacheDirectory.Invoke(null, ["acct_e2e_scope", false]) as string;
        string? wxDir2 = bridge.GetCacheDirectory.Invoke(null, ["acct_e2e_scope", false]) as string;
        string? wcDir = bridge.GetCacheDirectory.Invoke(null, ["acct_e2e_scope", true]) as string;

        Assert.That(wxDir1, Is.Not.Null.And.Not.Empty);
        Assert.That(wxDir1, Is.EqualTo(wxDir2), "Cache directory resolution must be deterministic.");
        Assert.That(wcDir, Is.Not.Null.And.Not.Empty.And.Not.EqualTo(wxDir1));
        Assert.That(wxDir1!, Does.Contain("weixinORC").IgnoreCase);
    }

    [Test]
    [Category("Tier1")]
    public void T1_R1_05_ReaderAndSyncServices_ConstructibleAndPublicApiIntact()
    {
        using var wxSync = new WeChat4SyncService();
        using var wcSync = new WeComSyncService();
        Assert.That(wxSync.HasLoadedSnapshot, Is.False);
        Assert.That(wcSync.LoadedAccounts, Is.Empty);

        using var wxDb = new WeChat4DbFixture(_scratchDir, "wxid_r1_sync");
        wxDb.AddContact("wxid_cust_r1", "客户R1");
        wxDb.InsertMessage("wxid_cust_r1", "wxid_cust_r1", "核对R1读取正常", localType: 1, serverId: 88001, localId: 1);
        using (var reader = wxDb.OpenReader())
        {
            var msgs = reader.ReadMessages("wxid_cust_r1");
            Assert.That(msgs, Has.Count.EqualTo(1));
            Assert.That(msgs[0].Content, Is.EqualTo("核对R1读取正常"));
        }

        using var wcDb = new WeComDbFixture(_scratchDir);
        string convId = wcDb.AddExternalCustomer("wm_cust_r1", "企微客户R1");
        wcDb.InsertTextMessage(convId, "wm_cust_r1", "企微R1读取正常");
        using (var wcReader = wcDb.OpenReader())
        {
            var msgs = wcReader.ReadConversationMessages(convId);
            Assert.That(msgs, Has.Count.EqualTo(1));
            Assert.That(msgs[0].Content, Is.EqualTo("企微R1读取正常"));
        }
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R1_01_MediaDecoder_ZeroByteTruncatedAndOversizedCorruptDatHandledCleanly()
    {
        string accountDir = Path.Combine(_scratchDir, "wxid_bad_dat");
        string peer = "wxid_peer_bad";
        string imgDir = Path.Combine(accountDir, "msg", "attach", ComputeLowerMd5Hex(peer), "2026-12", "Img");
        Directory.CreateDirectory(imgDir);

        await File.WriteAllBytesAsync(Path.Combine(imgDir, "zero.dat"), []);
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "short6.dat"), Format1ValidDatBytes[..6]);
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "short31.dat"), Enumerable.Repeat((byte)0xAB, 31).ToArray());

        byte[] noise = new byte[512];
        new Random(42).NextBytes(noise);
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "noise512.dat"), noise);

        byte[] oversized = new byte[9 * 1024 * 1024];
        new Random(99).NextBytes(oversized);
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "huge9mb.dat"), oversized);

        var decoder = new WeChat4MediaDecoder(accountDir, "wxid_bad_dat");
        foreach (string hint in new[] { "zero", "short6", "short31", "noise512", "huge9mb" })
        {
            byte[]? result = decoder.TryResolveSessionImage(peer, (string[])[hint]);
            Assert.That(result, Is.Null, $"Corrupt payload '{hint}' must return null cleanly.");
        }
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R1_02_MediaDecoder_Format1FixtureDecodesAndCorruptFormat2ReturnsNull()
    {
        string accountDir = Path.Combine(_scratchDir, "wxid_fmt_dat");
        string peer = "wxid_peer_fmt";
        string imgDir = Path.Combine(accountDir, "msg", "attach", ComputeLowerMd5Hex(peer), "2026-12", "Img");
        Directory.CreateDirectory(imgDir);

        await File.WriteAllBytesAsync(Path.Combine(imgDir, "fmt1_ok.dat"), Format1ValidDatBytes);

        byte[] fmt2Corrupt = (byte[])Format1ValidDatBytes.Clone();
        fmt2Corrupt[3] = (byte)'2';
        fmt2Corrupt[16] ^= 0xFF;
        fmt2Corrupt[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(Path.Combine(imgDir, "fmt2_bad.dat"), fmt2Corrupt);

        var decoder = new WeChat4MediaDecoder(accountDir, "wxid_fmt_dat");
        byte[]? okBytes = decoder.TryResolveSessionImage(peer, (string[])["fmt1_ok"]);
        Assert.That(okBytes, Is.EqualTo(MinimalPngBytes), "Format-1 encoded media fixture must resolve to original PNG bytes.");

        byte[]? badBytes = decoder.TryResolveSessionImage(peer, (string[])["fmt2_bad"]);
        Assert.That(badBytes, Is.Null, "Format-2 payload without matching runtime key must return null cleanly.");
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R1_03_CovertBridge_MissingEmptyAndCorruptSourceDirReturnsFailureWithoutOrphans()
    {
        var bridge = R1StaticAuditHelper.TryFindCovertBridge(typeof(AppServices).Assembly);
        Assert.That(bridge?.EnsureSnapshotSync, Is.Not.Null, "Covert bridge EnsureSnapshotSync must exist.");

        var baselinePids = R1StaticAuditHelper.GetAllDirectChildPids(Environment.ProcessId);

        string missingDir = Path.Combine(_scratchDir, "does_not_exist");
        string emptyDir = Path.Combine(_scratchDir, "empty_src");
        string corruptDir = Path.Combine(_scratchDir, "corrupt_src");
        Directory.CreateDirectory(emptyDir);
        Directory.CreateDirectory(corruptDir);
        await File.WriteAllBytesAsync(Path.Combine(corruptDir, "message_0.db"), Encoding.UTF8.GetBytes("NOT_A_VALID_DB_PAYLOAD"));

        foreach (var (dir, key) in new[]
        {
            (missingDir, new string('a', 64)),
            (emptyDir, new string('a', 64)),
            (corruptDir, new string('b', 64)),
            (corruptDir, string.Empty),
            (corruptDir, new string('c', 63))
        })
        {
            object req = BuildBridgeRequest(bridge!.EnsureSnapshotSync!, dir, Path.Combine(_scratchDir, "cache_out"), key, false);
            object? ret = bridge!.EnsureSnapshotSync!.Invoke(null, [req]);
            bool ok = ExtractTupleBool(ret, "ok", "Item1");
            Assert.That(ok, Is.False, $"Invalid source '{dir}' / key len {key.Length} must return ok=false.");
        }

        var remaining = await R1StaticAuditHelper.WaitForNewDirectChildrenExitAsync(
            Environment.ProcessId, baselinePids, TimeSpan.FromMilliseconds(800));
        Assert.That(remaining.Count, Is.LessThanOrEqualTo(1));
    }

    [Test]
    [Category("Tier2")]
    public void T2_R1_04_CovertBridge_ResolveMediaAssetBytes_EmptyAndInvalidPayloadBoundary()
    {
        var bridge = R1StaticAuditHelper.TryFindCovertBridge(typeof(AppServices).Assembly);
        Assert.That(bridge?.ResolveMediaAssetBytes, Is.Not.Null, "Covert bridge ResolveMediaAssetBytes must exist.");

        byte[][] invalidInputs =
        [
            [],
            [0x01, 0x02, 0x03, 0x04],
            Enumerable.Range(0, 64).Select(i => (byte)(i * 7 + 3)).ToArray()
        ];

        foreach (byte[] raw in invalidInputs)
        {
            object? ret = bridge!.ResolveMediaAssetBytes!.Invoke(null, [raw, "wxid_boundary", "test.dat"]);
            bool ok = ExtractTupleBool(ret, "ok", "Item1");
            Assert.That(ok, Is.False, $"Invalid payload length {raw.Length} must return ok=false cleanly.");
        }
    }

    [Test]
    [Category("Tier2")]
    public async Task T2_R1_05_CovertBridge_ConcurrentBurstCallsNoDeadlockOrOrphanProcess()
    {
        var bridge = R1StaticAuditHelper.TryFindCovertBridge(typeof(AppServices).Assembly);
        Assert.That(bridge?.ResolveMediaAssetBytes, Is.Not.Null, "Covert bridge ResolveMediaAssetBytes must exist.");

        var baselinePids = R1StaticAuditHelper.GetAllDirectChildPids(Environment.ProcessId);
        byte[] xorDat = MinimalPngBytes.Select(b => (byte)(b ^ 0x5A)).ToArray();

        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            object? ret = bridge!.ResolveMediaAssetBytes!.Invoke(null, [xorDat, $"wxid_burst_{i}", $"img_{i}.dat"]);
            bool ok = ExtractTupleBool(ret, "ok", "Item1");
            Assert.That(ok, Is.True, $"Concurrent covert media resolution #{i} failed.");
        })).ToArray();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Task.WhenAll(tasks).WaitAsync(cts.Token);

        var remaining = await R1StaticAuditHelper.WaitForNewDirectChildrenExitAsync(
            Environment.ProcessId, baselinePids, TimeSpan.FromMilliseconds(800));
        Assert.That(remaining.Count, Is.LessThanOrEqualTo(1),
            $"Concurrent covert calls leaked multiple child processes: {string.Join(",", remaining)}");
    }

    [Test]
    [Category("Tier3")]
    public void T3_R1_01_Pairwise_PlatformXCacheStateXSourceMutation()
    {
        var bridge = R1StaticAuditHelper.TryFindCovertBridge(typeof(AppServices).Assembly);
        Assert.That(bridge?.EnsureSnapshotSync, Is.Not.Null, "Covert bridge EnsureSnapshotSync must exist.");
        Assert.That(bridge?.CheckDeltaChanged, Is.Not.Null, "Covert bridge CheckDeltaChanged must exist.");
        Assert.That(bridge?.GetCacheDirectory, Is.Not.Null, "Covert bridge GetCacheDirectory must exist.");

        var pairwiseCases = new[]
        {
            (Platform: "wechat", WarmCache: false, Mutated: false),
            (Platform: "wechat", WarmCache: true, Mutated: true),
            (Platform: "wecom", WarmCache: false, Mutated: true),
            (Platform: "wecom", WarmCache: true, Mutated: false)
        };

        foreach (var (platform, warmCache, mutated) in pairwiseCases)
        {
            string caseDir = Path.Combine(_scratchDir, $"{platform}_{warmCache}_{mutated}");
            string srcDir = Path.Combine(caseDir, "src");
            string cacheDir = Path.Combine(caseDir, "cache");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(cacheDir);

            bool isEnterprise = platform == "wecom";
            string keyHex = isEnterprise ? new string('0', 32) : new string('0', 64);
            string dbDir = isEnterprise ? srcDir : Path.Combine(srcDir, "db_storage");
            Directory.CreateDirectory(dbDir);
            if (!isEnterprise)
            {
                if (bridge!.GetCacheDirectory!.Invoke(null, [srcDir, false]) is string wxCache)
                {
                    _wx4CacheDirsToCleanup.Add(wxCache);
                }
            }
            string dbFile = Path.Combine(dbDir, isEnterprise ? "message.db" : "message_0.db");
            CreateMinimalSqliteDb(dbFile, "baseline_row");

            if (warmCache)
            {
                object syncReq = BuildBridgeRequest(bridge!.EnsureSnapshotSync!, srcDir, cacheDir, keyHex, isEnterprise);
                object? syncRet = bridge.EnsureSnapshotSync!.Invoke(null, [syncReq]);
                bool syncOk = ExtractTupleBool(syncRet, "ok", "Item1");
                Assert.That(syncOk, Is.True, $"Expected warm-cache EnsureSnapshotSync to succeed for ({platform}).");

                if (mutated)
                {
                    MutateMinimalSqliteDb(dbFile, "mutated_row_" + new string('x', 512));
                    File.SetLastWriteTimeUtc(dbFile, DateTime.UtcNow.AddSeconds(10));
                    File.WriteAllBytes(dbFile + "-wal", Enumerable.Repeat((byte)0x77, 1024).ToArray());
                    File.SetLastWriteTimeUtc(dbFile + "-wal", DateTime.UtcNow.AddSeconds(10));
                }
            }

            object? ret = bridge!.CheckDeltaChanged!.Invoke(null, [srcDir, cacheDir, keyHex]);
            bool changed = ExtractTupleBool(ret, "changed", "Item1");
            if (!warmCache || mutated)
            {
                Assert.That(changed, Is.True, $"Expected changed=true for ({platform}, warm={warmCache}, mutated={mutated}).");
            }
            else
            {
                Assert.That(changed, Is.False, $"Expected changed=false for unchanged warm cache ({platform}, warm={warmCache}, mutated={mutated}).");
            }
        }
    }

    private static void CreateMinimalSqliteDb(string dbPath, string initialValue)
    {
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA page_size = 4096; PRAGMA journal_mode = DELETE; CREATE TABLE t_e2e (id INTEGER PRIMARY KEY AUTOINCREMENT, body TEXT); INSERT INTO t_e2e (body) VALUES ($v);";
            cmd.Parameters.AddWithValue("$v", initialValue);
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }

    private static void MutateMinimalSqliteDb(string dbPath, string value)
    {
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO t_e2e (body) VALUES ($v);";
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }

    private static string ComputeLowerMd5Hex(string text) => WeChat4Reader.MsgTableFor(text)[4..];

    private static object BuildBridgeRequest(MethodInfo ensureMethod, string sourceDir, string cacheDir, string keyHex, bool isEnterprise)
    {
        Type reqType = ensureMethod.GetParameters()[0].ParameterType;
        var ctors = reqType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var defaultCtor = ctors.FirstOrDefault(c => c.GetParameters().Length == 0);
        if (defaultCtor is not null)
        {
            object inst = defaultCtor.Invoke(null);
            TrySetMember(inst, "SourceDir", sourceDir);
            TrySetMember(inst, "CacheDir", cacheDir);
            TrySetMember(inst, "KeyHex", keyHex);
            TrySetMember(inst, "IsEnterprise", isEnterprise);
            return inst;
        }

        var paramCtor = ctors.OrderByDescending(c => c.GetParameters().Length).First();
        var ps = paramCtor.GetParameters();
        var args = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            string n = (ps[i].Name ?? string.Empty).ToLowerInvariant();
            Type pt = ps[i].ParameterType;
            args[i] = n switch
            {
                "sourcedir" or "source" or "dbdir" => sourceDir,
                "cachedir" or "targetdir" or "outputdir" => cacheDir,
                "keyhex" or "key" => keyHex,
                "isenterprise" or "iswecom" => isEnterprise,
                _ => ps[i].HasDefaultValue ? ps[i].DefaultValue : (pt.IsValueType ? Activator.CreateInstance(pt) : null)
            };
        }
        return paramCtor.Invoke(args);
    }

    private static void TrySetMember(object target, string name, object value)
    {
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var p = target.GetType().GetProperty(name, flags);
        if (p is not null && p.CanWrite) { p.SetValue(target, value); return; }
        var f = target.GetType().GetField(name, flags);
        if (f is not null) f.SetValue(target, value);
    }

    private static bool ExtractTupleBool(object? result, string propName, string fallbackField)
    {
        Assert.That(result, Is.Not.Null, "Bridge method returned null result.");
        Type t = result!.GetType();
        var p = t.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (p is not null) return (bool)p.GetValue(result)!;
        var f = t.GetField(propName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
            ?? t.GetField(fallbackField, BindingFlags.Public | BindingFlags.Instance);
        Assert.That(f, Is.Not.Null, $"Result type {t.FullName} missing bool field '{propName}'/'{fallbackField}'.");
        return (bool)f!.GetValue(result)!;
    }
}
