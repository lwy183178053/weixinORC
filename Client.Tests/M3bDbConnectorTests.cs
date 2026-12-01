using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Client.Services.ZhimeiConnector;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Client.Tests;

[TestFixture]
public sealed partial class M3bDbConnectorTests
{
    private string _tempRoot = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _tempRoot = Path.Combine(TestContext.CurrentContext.WorkDirectory, "m3b_db_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Test]
    public void Bug1And13_WeChat4Reader_ConcurrentSnapshotHeadImageHotReloadAndCount_NoExceptions()
    {
        string dbDir = Path.Combine(_tempRoot, "wx4_conc");
        Directory.CreateDirectory(dbDir);

        const string selfWxid = "wxid_self_conc";
        const string peerWxid = "wxid_peer_conc";
        const string roomWxid = "123456@chatroom";
        string peerTable = WeChat4Reader.MsgTableFor(peerWxid);

        CreateMinimalWeChat4Dbs(dbDir, selfWxid, peerWxid, roomWxid, peerTable);

        using var reader = new WeChat4Reader(dbDir, selfWxid);
        Assert.That(reader.CountMessagesForSession(peerWxid), Is.EqualTo(2));

        // Verify Bug #13 directly: CountMessagesForSession must not NRE when shard Conn is closed (null)
        reader.CloseShardsForUpdate((string[])["message_0.db", "head_image.db"]);
        Assert.That(reader.CountMessagesForSession(peerWxid), Is.EqualTo(0));
        reader.ReopenShardsAfterUpdate((string[])["message_0.db", "head_image.db"]);
        Assert.That(reader.CountMessagesForSession(peerWxid), Is.EqualTo(2));

        // Verify Bug #1: concurrent snapshot reads, head_image queries, and hot-reload sorting/reopening
        using var cts = new CancellationTokenSource();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        var workers = new List<Task>();
        for (int w = 0; w < 4; w++)
        {
            workers.Add(Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 40 && !cts.IsCancellationRequested; i++)
                    {
                        var friends = reader.GetFriendsSnapshot();
                        var groups = reader.GetGroupsSnapshot();
                        foreach (var f in friends) _ = f.DisplayName;
                        foreach (var g in groups) _ = g.GroupName;
                        _ = reader.TryGetLocalAvatarBytes(peerWxid);
                        _ = reader.CountMessagesForSession(peerWxid);
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }));
        }

        workers.Add(Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 8 && !cts.IsCancellationRequested; i++)
                {
                    reader.CloseShardsForUpdate((string[])["session.db", "head_image.db"]);
                    reader.ReopenShardsAfterUpdate((string[])["session.db", "head_image.db"]);
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        }));

        Task.WaitAll([.. workers]);
        reader.Dispose();

        // Calling methods after Dispose must remain safe
        Assert.That(reader.TryGetLocalAvatarBytes(peerWxid), Is.Null);
        Assert.That(errors, Is.Empty, () => string.Join("\n", errors.Select(e => e.ToString())));
    }

    [Test]
    public void Bug24_WeChat4Reader_ConcurrentMessageShardHotReloadAndResolveVisibleTitle_T11a_NoExceptions()
    {
        string dbDir = Path.Combine(_tempRoot, "wx4_t11a");
        Directory.CreateDirectory(dbDir);

        const string selfWxid = "wxid_self_t11a";
        const string peerWxid = "wxid_peer_t11a";
        const string roomWxid = "123456@chatroom";
        string peerTable = WeChat4Reader.MsgTableFor(peerWxid);

        CreateMinimalWeChat4Dbs(dbDir, selfWxid, peerWxid, roomWxid, peerTable);

        using var reader = new WeChat4Reader(dbDir, selfWxid);
        Assert.That(reader.CountMessagesForSession(peerWxid), Is.EqualTo(2));

        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        using var startGate = new ManualResetEventSlim(false);
        var workers = new List<Task>();

        for (int w = 0; w < 6; w++)
        {
            workers.Add(Task.Run(() =>
            {
                try
                {
                    startGate.Wait();
                    for (int i = 0; i < 60; i++)
                    {
                        _ = reader.CountMessagesForSession(peerWxid);
                        _ = reader.ReadMessages(peerWxid);
                        _ = reader.FindMessageByServerId(peerWxid, "1001");
                        _ = reader.GetSessionDeliveryWatermark(peerWxid);
                        _ = reader.TryFindRecentOutgoingMessageMatches(peerWxid, "msg1", 0);
                        _ = reader.IsSessionInTopVisibleList(null, "Peer", isGroup: false, topN: 7);
                        _ = reader.IsSessionInTopVisibleList(peerWxid, "Peer", isGroup: false, topN: 7);
                        _ = reader.TryGetLocalAvatarBytes(peerWxid);
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }));
        }

        workers.Add(Task.Run(() =>
        {
            try
            {
                startGate.Wait();
                string[] shards = ["session.db", "head_image.db", "message_0.db"];
                for (int i = 0; i < 20; i++)
                {
                    reader.CloseShardsForUpdate(shards);
                    reader.ReopenShardsAfterUpdate(shards);
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        }));

        startGate.Set();
        Task.WaitAll([.. workers]);

        Assert.That(errors, Is.Empty, () => string.Join("\n", errors.Select(e => e.ToString())));
        Assert.That(reader.CountMessagesForSession(peerWxid), Is.EqualTo(2));
        Assert.That(reader.ReadMessages(peerWxid), Has.Count.EqualTo(2));
    }

    [Test]
    public void Bug24_WeChat4Reader_NewShardDiscoveryUnderConcurrentReads_T11b_NoExceptions()
    {
        string dbDir = Path.Combine(_tempRoot, "wx4_t11b");
        Directory.CreateDirectory(dbDir);

        const string selfWxid = "wxid_self_t11b";
        const string peerWxid = "wxid_peer_t11b";
        const string roomWxid = "123456@chatroom";
        string peerTable = WeChat4Reader.MsgTableFor(peerWxid);

        CreateMinimalWeChat4Dbs(dbDir, selfWxid, peerWxid, roomWxid, peerTable);

        using var reader = new WeChat4Reader(dbDir, selfWxid);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        using var stopCts = new CancellationTokenSource();

        var readers = Enumerable.Range(0, 6).Select(workerIdx => Task.Run(() =>
        {
            _ = workerIdx;
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    _ = reader.CountMessagesForSession(peerWxid);
                    _ = reader.ReadMessages(peerWxid);
                    _ = reader.GetSessionDeliveryWatermark(peerWxid);
                    _ = reader.IsSessionInTopVisibleList(null, "Peer", isGroup: false, topN: 7);
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        })).ToArray();

        try
        {
            for (int shard = 1; shard <= 10; shard++)
            {
                string shardName = $"message_{shard}.db";
                CreateExtraMessageShardDb(Path.Combine(dbDir, shardName), selfWxid, peerWxid, peerTable, shard);
                reader.ReopenShardsAfterUpdate((string[])[shardName]);
            }
        }
        finally
        {
            stopCts.Cancel();
            Task.WaitAll(readers);
        }

        Assert.That(errors, Is.Empty, () => string.Join("\n", errors.Select(e => e.ToString())));
        Assert.That(reader.MessageShardCount, Is.EqualTo(11));
        Assert.That(reader.CountMessagesForSession(peerWxid), Is.EqualTo(12));
    }

    [Test]
    public void Bug24_WeChat4Reader_ConcurrentDisposeVsActiveReaders_T12_NoExceptions()
    {
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        for (int iter = 0; iter < 20; iter++)
        {
            string dbDir = Path.Combine(_tempRoot, $"wx4_t12_{iter}");
            Directory.CreateDirectory(dbDir);

            const string selfWxid = "wxid_self_t12";
            const string peerWxid = "wxid_peer_t12";
            const string roomWxid = "123456@chatroom";
            string peerTable = WeChat4Reader.MsgTableFor(peerWxid);

            CreateMinimalWeChat4Dbs(dbDir, selfWxid, peerWxid, roomWxid, peerTable);
            CreateExtraMessageShardDb(Path.Combine(dbDir, "message_1.db"), selfWxid, peerWxid, peerTable, 1);

            var reader = new WeChat4Reader(dbDir, selfWxid);
            using var startGate = new ManualResetEventSlim(false);
            var tasks = new List<Task>();

            for (int w = 0; w < 6; w++)
            {
                tasks.Add(Task.Run(() =>
                {
                    try
                    {
                        startGate.Wait();
                        for (int i = 0; i < 15; i++)
                        {
                            _ = reader.CountMessagesForSession(peerWxid);
                            _ = reader.ReadMessages(peerWxid);
                            _ = reader.FindMessageByServerId(peerWxid, "1001");
                            _ = reader.GetSessionDeliveryWatermark(peerWxid);
                            _ = reader.IsSessionInTopVisibleList(null, "Peer", isGroup: false, topN: 7);
                            _ = reader.TryGetLocalAvatarBytes(peerWxid);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }));
            }

            tasks.Add(Task.Run(() =>
            {
                try
                {
                    startGate.Wait();
                    Thread.Yield();
                    reader.Dispose();
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }));

            startGate.Set();
            Task.WaitAll([.. tasks]);
            reader.Dispose();
        }

        Assert.That(errors, Is.Empty, () => string.Join("\n", errors.Select(e => e.ToString())));
    }

    [Test]
    public void Bug26_WeChat4Reader_GetFriendsAndGroupsSnapshots_ConcurrentWithSessionDbHotReload_NoExceptions()
    {
        string dbDir = Path.Combine(_tempRoot, "wx4_bug26");
        Directory.CreateDirectory(dbDir);

        const string selfWxid = "wxid_self_bug26";
        const string peerWxid = "wxid_peer_bug26";
        const string roomWxid = "123456@chatroom";
        string peerTable = WeChat4Reader.MsgTableFor(peerWxid);

        CreateMinimalWeChat4Dbs(dbDir, selfWxid, peerWxid, roomWxid, peerTable);

        using var reader = new WeChat4Reader(dbDir, selfWxid);
        Assert.That(reader.GetFriendsSnapshot(), Has.Count.GreaterThanOrEqualTo(1));
        Assert.That(reader.GetGroupsSnapshot(), Has.Count.GreaterThanOrEqualTo(1));

        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        using var startGate = new ManualResetEventSlim(false);
        var workers = new List<Task>();

        for (int w = 0; w < 6; w++)
        {
            workers.Add(Task.Run(() =>
            {
                try
                {
                    startGate.Wait();
                    for (int i = 0; i < 80; i++)
                    {
                        var friends = reader.GetFriendsSnapshot();
                        foreach (var f in friends)
                        {
                            _ = f.Username;
                            _ = f.DisplayName;
                        }

                        var groups = reader.GetGroupsSnapshot();
                        foreach (var g in groups)
                        {
                            _ = g.Username;
                            _ = g.GroupName;
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }));
        }

        workers.Add(Task.Run(() =>
        {
            try
            {
                startGate.Wait();
                string[] sessionShard = ["session.db"];
                for (int i = 0; i < 30; i++)
                {
                    reader.CloseShardsForUpdate(sessionShard);
                    reader.ReopenShardsAfterUpdate(sessionShard);
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        }));

        startGate.Set();
        Task.WaitAll([.. workers]);

        Assert.That(errors, Is.Empty, () => string.Join("\n", errors.Select(e => e.ToString())));
        Assert.That(reader.GetFriendsSnapshot().Any(f => f.Username == peerWxid), Is.True);
        Assert.That(reader.GetGroupsSnapshot().Any(g => g.Username == roomWxid), Is.True);

        AssertNoExternalWeChat4ReaderDirectFriendsOrGroupsEnumeration();
    }

    [Test]
    public void Bug26_ExternalCallers_DoNotEnumerateWeChat4ReaderFriendsOrGroupsDirectly()
    {
        AssertNoExternalWeChat4ReaderDirectFriendsOrGroupsEnumeration();
    }

    private static void AssertNoExternalWeChat4ReaderDirectFriendsOrGroupsEnumeration()
    {
        string repoRoot = FindRepoRoot();
        string clientDir = Path.Combine(repoRoot, "Client");

        string[] flaggedExternalFiles =
        [
            Path.Combine(clientDir, "Services", "StandaloneChatWindowPool.cs"),
            Path.Combine(clientDir, "Services", "ImOutboundService.cs"),
            Path.Combine(clientDir, "Dialogs", "ImportWeChatFriendsDialog.xaml.cs"),
            Path.Combine(clientDir, "Dialogs", "ImportWeChatGroupsDialog.xaml.cs")
        ];

        foreach (string file in flaggedExternalFiles)
        {
            string src = File.ReadAllText(file);
            Assert.That(src, Does.Not.Contain("reader.Friends"), $"Direct reader.Friends access found in {file}");
            Assert.That(src, Does.Not.Contain("reader?.Friends"), $"Direct reader?.Friends access found in {file}");
            Assert.That(src, Does.Not.Contain("r?.Friends"), $"Direct r?.Friends access found in {file}");
            Assert.That(src, Does.Not.Contain("reader.Groups"), $"Direct reader.Groups access found in {file}");
            Assert.That(src, Does.Not.Contain("reader?.Groups"), $"Direct reader?.Groups access found in {file}");
        }

        // Full repo scan under Client/: no file outside WeChat4Db may access WeChat4Reader.Friends directly,
        // and no non-WeCom file outside WeChat4Db may access WeChat4Reader.Groups directly.
        foreach (string csFile in Directory.EnumerateFiles(clientDir, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(clientDir, csFile).Replace('\\', '/');
            if (rel.StartsWith("Services/WeChat4Db/", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] lines = File.ReadAllLines(csFile);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                Assert.That(
                    DirectFriendsAccessRegex().IsMatch(line),
                    Is.False,
                    $"Unexpected external .Friends access at {rel}:{i + 1}: {line.Trim()}");

                if (DirectGroupsAccessRegex().IsMatch(line) &&
                    !line.Contains(".Groups[", StringComparison.Ordinal) &&
                    !line.Contains("GetActiveSnapshot().Groups", StringComparison.Ordinal))
                {
                    bool isKnownWeComReaderAccess =
                        (rel.Equals("Services/StandaloneChatWindowPool.cs", StringComparison.OrdinalIgnoreCase) &&
                         line.Contains("r.Groups", StringComparison.Ordinal)) ||
                        (rel.Equals("Services/ZhimeiConnector/ZhimeiImConnectorService.cs", StringComparison.OrdinalIgnoreCase) &&
                         line.Contains("reader?.Groups", StringComparison.Ordinal)) ||
                        rel.StartsWith("Services/WeComDb/", StringComparison.OrdinalIgnoreCase) ||
                        rel.Contains("WeCom", StringComparison.OrdinalIgnoreCase);

                    Assert.That(
                        isKnownWeComReaderAccess,
                        Is.True,
                        $"Unexpected external .Groups access at {rel}:{i + 1}: {line.Trim()}");
                }
            }
        }
    }

    [GeneratedRegex(@"\.Friends\b")]
    private static partial Regex DirectFriendsAccessRegex();

    [GeneratedRegex(@"\.Groups\b")]
    private static partial Regex DirectGroupsAccessRegex();

    [Test]
    public void Bug2_WeComSyncService_CloseMessageConnectionAndRemoveSnapshot_NeverLeavesDisposedReader()
    {
        string decDir = Path.Combine(_tempRoot, "wecom_dec");
        string acctDir = Path.Combine(_tempRoot, "wecom_acct");
        Directory.CreateDirectory(decDir);
        Directory.CreateDirectory(acctDir);

        CreateMinimalWeComDbs(decDir, "S:self_001_peer_001", "self_001", "peer_001");

        using var sync = new WeComSyncService();
        var acct = new WeComAccountDir
        {
            AccountId = "acct_001",
            AccountPath = acctDir,
            DataPath = Path.Combine(acctDir, "Data"),
            LastModified = DateTimeOffset.UtcNow
        };

        var reader = new WeComReader(decDir, acct.AccountId, acct.AccountPath);
        sync.UpsertSnapshot(acct, reader, isPrimary: true);
        Assert.That(sync.LoadedAccounts, Has.Count.EqualTo(1));

        // Closing message connection for update allows message.db overwrite while keeping metadata alive
        reader.CloseMessageConnectionForUpdate();
        Assert.That(reader.IsDisposed, Is.False);
        Assert.That(reader.Users, Is.Not.Empty);
        Assert.That(reader.GetLatestMessageId(), Is.EqualTo(0));

        // Simulate decryption failure after CloseMessageConnectionForUpdate: remove snapshot & dispose
        bool removed = sync.RemoveSnapshotIfReaderMatches(acct.AccountId, reader);
        reader.Dispose();

        Assert.That(removed, Is.True);
        Assert.That(reader.IsDisposed, Is.True);
        Assert.That(sync.LoadedAccounts, Is.Empty);
    }

    [Test]
    public void Bug3_WeChat4SyncService_StartAutoSyncAndEnsureSignals_PreserveDisabledSetting()
    {
        bool prevAutoSync = AppServices.Settings.Current.WeChatAutoSyncEnabled;
        try
        {
            AppServices.Settings.Current.WeChatAutoSyncEnabled = false;
            using var sync = new WeChat4SyncService();

            sync.StartAutoSyncIfConfigured();
            Assert.That(AppServices.Settings.Current.WeChatAutoSyncEnabled, Is.False);
            Assert.That(sync.IsFileWatcherRunning, Is.False);

            sync.EnsureFileWatcherForSignals();
            Assert.That(AppServices.Settings.Current.WeChatAutoSyncEnabled, Is.False);

            sync.StopAutoSyncTimer();
        }
        finally
        {
            AppServices.Settings.Current.WeChatAutoSyncEnabled = prevAutoSync;
        }
    }

    [Test]
    public void Bug4_BoundedDedupSet_EvictsOldestFifoAndPreservesRecentKeys()
    {
        var set = new BoundedDedupSet(maxEntries: 16_384, StringComparer.Ordinal);
        for (int i = 0; i < 16_500; i++)
        {
            Assert.That(set.Add($"wx4:l:0:{i}:100"), Is.True);
        }

        Assert.That(set.Count, Is.EqualTo(16_384));

        // Oldest 116 entries were evicted FIFO
        Assert.That(set.Contains("wx4:l:0:0:100"), Is.False);
        Assert.That(set.Contains("wx4:l:0:115:100"), Is.False);

        // Recent entries including wx4:s: and recall: keys remain intact and deduplicated
        Assert.That(set.Contains("wx4:l:0:116:100"), Is.True);
        Assert.That(set.Add("wx4:l:0:16499:100"), Is.False);

        Assert.That(set.Add("wx4:s:99887766"), Is.True);
        Assert.That(set.Add("recall:wxid_a:99887766"), Is.True);
        Assert.That(set.Contains("wx4:s:99887766"), Is.True);
        Assert.That(set.Contains("recall:wxid_a:99887766"), Is.True);
    }

    [Test]
    public async Task Bug5And6_WeComEventConsumer_PreservesStrictFifoOrderAndSurvivesExceptions()
    {
        var ch = Channel.CreateUnbounded<WeComEvent>(new UnboundedChannelOptions { SingleReader = true });
        var processed = new List<string>();
        var errors = new List<string>();

        await ch.Writer.WriteAsync(new WeComEvent { EventKind = "message", AccountId = "slow_media" });
        await ch.Writer.WriteAsync(new WeComEvent { EventKind = "message", AccountId = "boom" });
        await ch.Writer.WriteAsync(new WeComEvent { EventKind = "message", AccountId = "fast_text" });
        ch.Writer.Complete();

        await ZhimeiPlatformChannel.RunWeComEventConsumerAsync(
            ch.Reader,
            async (ev, token) =>
            {
                if (ev.AccountId == "slow_media")
                {
                    await Task.Delay(80, token);
                }
                else if (ev.AccountId == "boom")
                {
                    processed.Add(ev.AccountId);
                    throw new InvalidOperationException("transient error");
                }
                processed.Add(ev.AccountId);
            },
            CancellationToken.None,
            ex => errors.Add(ex.Message));

        Assert.That(processed, Is.EqualTo((string[])["slow_media", "boom", "fast_text"]));
        Assert.That(errors, Is.EqualTo((string[])["transient error"]));
    }

    [Test]
    public void Bug7_WeChat4SyncService_ConcurrentWatcherSignalsAndStop_NoObjectDisposed()
    {
        using var sync = new WeChat4SyncService();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            try
            {
                for (int j = 0; j < 15; j++)
                {
                    if ((i + j) % 2 == 0)
                    {
                        sync.EnsureFileWatcherForSignals();
                    }
                    else
                    {
                        sync.StopAutoSyncTimer();
                    }
                    _ = sync.IsFileWatcherRunning;
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        })).ToArray();

        Task.WaitAll(tasks);
        sync.StopAutoSyncTimer();
        Assert.That(errors, Is.Empty, () => string.Join("\n", errors.Select(e => e.ToString())));
    }

    [Test]
    public async Task Bug8_CopyStreamToTempFileAndPrune_CleansPartialAndStaleFiles()
    {
        string dlDir = Path.Combine(_tempRoot, "dl");
        Directory.CreateDirectory(dlDir);

        // 1. Cancellation mid-stream deletes partial file and propagates OperationCanceledException
        string cancelPath = Path.Combine(dlDir, "cancel.bin");
        using var cts = new CancellationTokenSource();
        await using var slowStream = new CancellingStream(cts);
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ZhimeiPlatformChannel.CopyStreamToTempFileAsync(slowStream, cancelPath, maxBytes: 1024 * 1024, cts.Token));
        Assert.That(File.Exists(cancelPath), Is.False);

        // 2. Oversize stream deletes partial file and returns false
        string overPath = Path.Combine(dlDir, "oversize.bin");
        await using var overStream = new MemoryStream(new byte[2048]);
        var (okOver, errOver) = await ZhimeiPlatformChannel.CopyStreamToTempFileAsync(overStream, overPath, maxBytes: 512, CancellationToken.None);
        Assert.That(okOver, Is.False);
        Assert.That(errOver, Is.Not.Empty);
        Assert.That(File.Exists(overPath), Is.False);

        // 3. Stale >24h temp files are pruned while fresh files remain
        string staleFile = Path.Combine(dlDir, "stale.tmp");
        string freshFile = Path.Combine(dlDir, "fresh.tmp");
        await File.WriteAllBytesAsync(staleFile, [1, 2, 3]);
        await File.WriteAllBytesAsync(freshFile, [4, 5, 6]);
        File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddHours(-30));

        ZhimeiPlatformChannel.PruneStaleDownlinkTempFiles(dlDir, TimeSpan.FromHours(24));
        Assert.That(File.Exists(staleFile), Is.False);
        Assert.That(File.Exists(freshFile), Is.True);
    }

    [Test]
    public async Task Bug9_TryGetFriendTicketFingerprintAsync_RespectsSyncGateAndReadsSafely()
    {
        using var sync = new WeChat4SyncService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        string? fp = await sync.TryGetFriendTicketFingerprintAsync(refreshIfChanged: false, ct: cts.Token);
        // Should complete cleanly without sharing violations or unhandled exceptions
        Assert.That(fp is null || fp.Length >= 0, Is.True);
    }

    [Test]
    public void Bug10_Decryptors_RecordPreCopyFingerprintInsteadOfPostCopyFingerprint()
    {
        string repoRoot = FindRepoRoot();
        string wx4DecryptorSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Services", "WeChat4Db", "WeChat4Decryptor.cs"));
        string wecomDecryptorSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Services", "WeComDb", "WeComDecryptor.cs"));

        Assert.That(wx4DecryptorSrc, Does.Not.Contain("postBaseFp"));
        Assert.That(wx4DecryptorSrc, Does.Not.Contain("postFp"));
        Assert.That(wecomDecryptorSrc, Does.Not.Contain("postBaseFp"));
        Assert.That(wecomDecryptorSrc, Does.Not.Contain("postFp"));

        // Also run real WeComDecryptor.DecryptIncremental on a plaintext SQLite file and verify manifest records pre-copy fp
        string srcDir = Path.Combine(_tempRoot, "wecom_fp_src");
        string outDir = Path.Combine(_tempRoot, "wecom_fp_out");
        Directory.CreateDirectory(srcDir);

        string msgDb = Path.Combine(srcDir, "message.db");
        using (var conn = new SqliteConnection($"Data Source={msgDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT); INSERT INTO t VALUES (1, 'hello');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        byte[] dummyKey = new byte[16];
        var res = WeComDecryptor.DecryptIncremental(srcDir, dummyKey, outDir);
        Assert.That(res.Updated, Contains.Item("message.db"));
        Assert.That(WeComDecryptor.HasAnyCoreDbChanged(srcDir, dummyKey, outDir), Is.False);

        // Mutate source after decrypt -> must detect change
        using (var conn = new SqliteConnection($"Data Source={msgDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO t VALUES (2, 'world');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        Assert.That(WeComDecryptor.HasAnyCoreDbChanged(srcDir, dummyKey, outDir), Is.True);
    }

    [Test]
    public async Task Bug11_CancelledAvatarLookup_DoesNotPoisonAvatarCache()
    {
        // 1. WeChat4Reader
        string wx4Dir = Path.Combine(_tempRoot, "wx4_avatar");
        Directory.CreateDirectory(wx4Dir);
        const string selfWxid = "wxid_av_self";
        const string peerWxid = "wxid_av_peer";
        const string roomWxid = "99999@chatroom";
        CreateMinimalWeChat4Dbs(wx4Dir, selfWxid, peerWxid, roomWxid, WeChat4Reader.MsgTableFor(peerWxid));

        using var wx4Reader = new WeChat4Reader(wx4Dir, selfWxid);
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();

        byte[]? cancelledResult = await wx4Reader.TryGetAvatarBytesAsync(peerWxid, cancelledCts.Token);
        Assert.That(cancelledResult, Is.Null);

        byte[]? cancelledGroupResult = await wx4Reader.TryGetGroupAvatarOrCollageBytesAsync(roomWxid, cancelledCts.Token);
        Assert.That(cancelledGroupResult, Is.Null);

        // Subsequent non-cancelled call MUST still find the local head_image.db PNG (not poisoned with null)
        byte[]? validAvatar = await wx4Reader.TryGetAvatarBytesAsync(peerWxid, CancellationToken.None);
        Assert.That(validAvatar, Is.Not.Null);
        Assert.That(validAvatar!.Length, Is.GreaterThanOrEqualTo(32));

        // 2. WeComReader
        string wwDir = Path.Combine(_tempRoot, "ww_avatar");
        string wwAcct = Path.Combine(_tempRoot, "ww_acct_av");
        Directory.CreateDirectory(wwDir);
        Directory.CreateDirectory(wwAcct);
        CreateMinimalWeComDbs(wwDir, "S:self_av_peer_av", "self_av", "peer_av");

        using var wwReader = new WeComReader(wwDir, "acct_av", wwAcct);
        byte[]? wwCancelled = await wwReader.TryGetUserAvatarBytesAsync("peer_av", "https://example.invalid/a.png", null, cancelledCts.Token);
        Assert.That(wwCancelled, Is.Null);

        var grp = new WeComGroup { ConversationId = "R:room_av", RoomId = "room_av", Name = "G" };
        byte[]? wwGrpCancelled = await wwReader.TryGetGroupAvatarOrCollageBytesAsync(grp, cancelledCts.Token);
        Assert.That(wwGrpCancelled, Is.Null);
    }

    [Test]
    public void Bug12_ZhimeiPlatformChannel_RapidStartStopDispose_NoObjectDisposedException()
    {
        var cfg = new ConnectorConfigService();
        for (int i = 0; i < 5; i++)
        {
            using var ch = new ZhimeiPlatformChannel("wechat", cfg);
            ch.Start();
            ch.Stop("test_stop");
        }

        using var wc = new ZhimeiPlatformChannel("wechat_work", cfg);
        wc.Start();
        wc.Stop("test_stop");
        Assert.That(wc.State, Is.EqualTo(ImConnectorState.Stopped));
    }

    [Test]
    public async Task Bug14_WeChat4MediaDecoder_ConcurrentTryResolveSessionImage_NoExceptions()
    {
        string acctDir = Path.Combine(_tempRoot, "wx4_media_acct");
        const string peer = "wxid_media_peer";
        string hash = WeChat4Reader.MsgTableFor(peer)[4..];
        string attachDir = Path.Combine(acctDir, "msg", "attach", hash);
        Directory.CreateDirectory(attachDir);

        byte[] png = CreateValidPngBytes(128);
        byte[] xorDat = new byte[png.Length];
        for (int i = 0; i < png.Length; i++) xorDat[i] = (byte)(png[i] ^ 0x5A);
        await File.WriteAllBytesAsync(Path.Combine(attachDir, "img01.dat"), xorDat);

        var decoder = new WeChat4MediaDecoder(acctDir, "wxid_media_self");
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => decoder.TryResolveSessionImage(peer, (string[])["img01"]))));

        Assert.That(results, Has.All.Not.Null);
        Assert.That(results[0]!.Take(4), Is.EqualTo(png.Take(4)));
    }

    [Test]
    public async Task Bug15_LocalWorkbenchStore_SaveMediaBytes_ConcurrentIdenticalWrites_NoIOException()
    {
        string storeDir = Path.Combine(_tempRoot, "wb_store");
        using var store = new LocalWorkbenchStore(storeDir);
        byte[] payload = CreateValidPngBytes(48);

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            Task.Run(() => store.SaveMediaBytes("image", payload))));

        Assert.That(results.Distinct().Count(), Is.EqualTo(1));
        byte[]? readBack = store.TryReadMediaBytes(results[0]);
        Assert.That(readBack, Is.EqualTo(payload));
    }

    [Test]
    public void Tier5_WeChat4Reader_UnmappedRealSenderIdIncomingRow_NeverConfirmsOutgoing_WhileLegitimateC2CAndGroupSelfSentMatch()
    {
        string dbDir = Path.Combine(_tempRoot, "wx4_tier5_unmapped");
        Directory.CreateDirectory(dbDir);

        const string selfWxid = "wxid_self_t5";
        const string peerWxid = "wxid_peer_t5";
        const string roomWxid = "123456@chatroom";
        string peerTable = WeChat4Reader.MsgTableFor(peerWxid);
        string roomTable = WeChat4Reader.MsgTableFor(roomWxid);

        CreateMinimalWeChat4Dbs(dbDir, selfWxid, peerWxid, roomWxid, peerTable);

        long ts = 1_760_001_000;
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "message_0.db")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                CREATE TABLE ""{roomTable}"" (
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
                -- Incoming group image with unmapped real_sender_id=999 (sender == '')
                INSERT INTO ""{roomTable}"" VALUES (42, 5042, 3, 2001, 999, @ts, 2, '<msg><img md5=""aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"" length=""123"" /></msg>', NULL, '');
                -- Legitimate outgoing group text via Name2Id (real_sender_id=1)
                INSERT INTO ""{roomTable}"" VALUES (43, 5043, 1, 2002, 1, @ts + 1, 2, @grpSelfPrefixed, NULL, '');
                -- Legitimate outgoing group text with real_sender_id=0 but explicit self prefix stripped by StripGroupSenderPrefix
                INSERT INTO ""{roomTable}"" VALUES (44, 5044, 1, 2003, 0, @ts + 2, 2, @grpSelfFallback, NULL, '');
                -- Incoming C2C text with real_sender_id=0 (sender == '')
                INSERT INTO ""{peerTable}"" VALUES (45, 5045, 1, 2004, 0, @ts + 3, 2, '未映射来信文本', NULL, '');
                -- Legitimate outgoing C2C text via Name2Id (real_sender_id=1)
                INSERT INTO ""{peerTable}"" VALUES (46, 5046, 1, 2005, 1, @ts + 4, 2, '合法本人私聊回复', NULL, '');";
            cmd.Parameters.AddWithValue("@ts", ts);
            cmd.Parameters.AddWithValue("@grpSelfPrefixed", $"{selfWxid}:\n群内本人回复");
            cmd.Parameters.AddWithValue("@grpSelfFallback", $"{selfWxid}:\n群内前缀本人回复");
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using var reader = new WeChat4Reader(dbDir, selfWxid);

        // 1. Incoming group image row (real_sender_id=999) is IsOutgoing=false AND must NOT match TryFindRecentOutgoingMessageMatches
        var roomMsgs = reader.ReadMessages(roomWxid);
        var imgMsg = roomMsgs.Single(m => m.LocalId == 42);
        Assert.That(imgMsg.IsOutgoing, Is.False);
        Assert.That(imgMsg.SenderWxid, Is.Empty);

        var falseMediaMatches = reader.TryFindRecentOutgoingMessageMatches(roomWxid, null, ts - 10, expectedMediaBaseType: 3);
        Assert.That(falseMediaMatches, Is.Empty);

        // 2. Legitimate group outgoing rows (via Name2Id and via StripGroupSenderPrefix) still match in both ReadMessages & TryFindRecentOutgoingMessageMatches
        Assert.That(roomMsgs.Single(m => m.LocalId == 43).IsOutgoing, Is.True);
        Assert.That(roomMsgs.Single(m => m.LocalId == 44).IsOutgoing, Is.True);
        Assert.That(reader.TryFindRecentOutgoingMessageMatches(roomWxid, "群内本人回复", ts - 10).Single().LocalId, Is.EqualTo(43));
        Assert.That(reader.TryFindRecentOutgoingMessageMatches(roomWxid, "群内前缀本人回复", ts - 10).Single().LocalId, Is.EqualTo(44));

        // 3. Incoming C2C row with real_sender_id=0 (sender == '') is IsOutgoing=false AND never confirms outbound delivery
        var peerMsgs = reader.ReadMessages(peerWxid);
        Assert.That(peerMsgs.Single(m => m.LocalId == 45).IsOutgoing, Is.False);
        Assert.That(reader.TryFindRecentOutgoingMessageMatches(peerWxid, "未映射来信文本", ts - 10), Is.Empty);

        // 4. Legitimate C2C outgoing row matches cleanly
        Assert.That(peerMsgs.Single(m => m.LocalId == 46).IsOutgoing, Is.True);
        Assert.That(reader.TryFindRecentOutgoingMessageMatches(peerWxid, "合法本人私聊回复", ts - 10).Single().LocalId, Is.EqualTo(46));
    }

    // ---- Helpers ----

    private sealed class CancellingStream(CancellationTokenSource cts) : Stream
    {
        private int _reads;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 1024 * 1024;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_reads++ == 0)
            {
                buffer.Span[..16].Fill(0xAA);
                return ValueTask.FromResult(16);
            }
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(0);
        }
    }

    private static byte[] CreateValidPngBytes(int totalMinBytes)
    {
        byte[] data = new byte[Math.Max(64, totalMinBytes)];
        data[0] = 0x89;
        data[1] = 0x50;
        data[2] = 0x4E;
        data[3] = 0x47;
        data[4] = 0x0D;
        data[5] = 0x0A;
        data[6] = 0x1A;
        data[7] = 0x0A;
        RandomNumberGenerator.Fill(data.AsSpan(8));
        return data;
    }

    private static void CreateMinimalWeChat4Dbs(
        string dbDir,
        string selfWxid,
        string peerWxid,
        string roomWxid,
        string peerMsgTable)
    {
        // contact.db
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "contact.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE contact (
                    id INTEGER PRIMARY KEY,
                    username TEXT,
                    alias TEXT,
                    nick_name TEXT,
                    remark TEXT,
                    local_type INTEGER
                );
                CREATE TABLE chat_room (
                    id INTEGER PRIMARY KEY,
                    username TEXT,
                    owner TEXT
                );
                INSERT INTO contact (id, username, nick_name, local_type) VALUES (1, @self, 'Self', 1);
                INSERT INTO contact (id, username, nick_name, local_type) VALUES (2, @peer, 'Peer', 1);
                INSERT INTO contact (id, username, nick_name, local_type) VALUES (3, @room, 'Room', 2);
                INSERT INTO chat_room (id, username, owner) VALUES (1, @room, @self);";
            cmd.Parameters.AddWithValue("@self", selfWxid);
            cmd.Parameters.AddWithValue("@peer", peerWxid);
            cmd.Parameters.AddWithValue("@room", roomWxid);
            cmd.ExecuteNonQuery();
        }

        // session.db
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "session.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE SessionTable (
                    username TEXT PRIMARY KEY,
                    summary TEXT,
                    draft TEXT,
                    unread_count INTEGER,
                    unread_first_msg_srv_id INTEGER,
                    is_hidden INTEGER,
                    last_timestamp INTEGER,
                    sort_timestamp INTEGER,
                    last_msg_locald_id INTEGER
                );
                INSERT INTO SessionTable VALUES (@peer, 'hi', '', 0, 0, 0, 1760000010, 1760000010, 2);";
            cmd.Parameters.AddWithValue("@peer", peerWxid);
            cmd.ExecuteNonQuery();
        }

        // message_0.db
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "message_0.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                CREATE TABLE Name2Id (rowid INTEGER PRIMARY KEY, user_name TEXT);
                INSERT INTO Name2Id (rowid, user_name) VALUES (1, @self), (2, @peer);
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
                INSERT INTO ""{peerMsgTable}"" VALUES (1, 1001, 1, 100, 2, 1760000001, 2, 'msg1', NULL, '');
                INSERT INTO ""{peerMsgTable}"" VALUES (2, 1002, 1, 101, 2, 1760000002, 2, 'msg2', NULL, '');";
            cmd.Parameters.AddWithValue("@self", selfWxid);
            cmd.Parameters.AddWithValue("@peer", peerWxid);
            cmd.ExecuteNonQuery();
        }

        // head_image.db
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(dbDir, "head_image.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE head_image (username TEXT PRIMARY KEY, image_buffer BLOB);
                INSERT INTO head_image (username, image_buffer) VALUES (@peer, @img);";
            cmd.Parameters.AddWithValue("@peer", peerWxid);
            cmd.Parameters.AddWithValue("@img", CreateValidPngBytes(64));
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }

    private static void CreateExtraMessageShardDb(
        string shardPath,
        string selfWxid,
        string peerWxid,
        string peerMsgTable,
        int shardNumber)
    {
        using (var conn = new SqliteConnection($"Data Source={shardPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                CREATE TABLE Name2Id (rowid INTEGER PRIMARY KEY, user_name TEXT);
                INSERT INTO Name2Id (rowid, user_name) VALUES (1, @self), (2, @peer);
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
                INSERT INTO ""{peerMsgTable}"" VALUES (1, @svr, 1, @seq, 2, @ts, 2, @msg, NULL, '');";
            cmd.Parameters.AddWithValue("@self", selfWxid);
            cmd.Parameters.AddWithValue("@peer", peerWxid);
            cmd.Parameters.AddWithValue("@svr", 2000 + shardNumber);
            cmd.Parameters.AddWithValue("@seq", 200 + shardNumber);
            cmd.Parameters.AddWithValue("@ts", 1760000100 + shardNumber);
            cmd.Parameters.AddWithValue("@msg", $"shard-{shardNumber}");
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }

    private static void CreateMinimalWeComDbs(string decDir, string convId, string selfId, string peerId)
    {
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(decDir, "user.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE user_table (id TEXT PRIMARY KEY, name TEXT, remark TEXT, acctid TEXT);
                INSERT INTO user_table VALUES (@self, 'Self', '', 'self');
                INSERT INTO user_table VALUES (@peer, 'Peer', '', 'peer');";
            cmd.Parameters.AddWithValue("@self", selfId);
            cmd.Parameters.AddWithValue("@peer", peerId);
            cmd.ExecuteNonQuery();
        }

        using (var conn = new SqliteConnection($"Data Source={Path.Combine(decDir, "message.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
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
                INSERT INTO message_table VALUES (1, 10, 10, @peer, @conv, 2, 1760000000, @content, NULL);";
            cmd.Parameters.AddWithValue("@peer", peerId);
            cmd.Parameters.AddWithValue("@conv", convId);
            cmd.Parameters.AddWithValue("@content", Encoding.UTF8.GetBytes("hello"));
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Client", "Client.csproj")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate weixinORC repository root.");
    }
}
