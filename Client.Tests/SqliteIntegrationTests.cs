using System.Text;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Client.Services.ZhimeiConnector;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Client.Tests;

[TestFixture]
public sealed class SqliteIntegrationTests
{
    private string _tempRoot = string.Empty;
    private readonly List<string> _cacheDirsToCleanup = [];

    [SetUp]
    public void SetUp()
    {
        _tempRoot = Path.Combine(TestContext.CurrentContext.WorkDirectory, "test_dbs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _cacheDirsToCleanup.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        foreach (string dir in _cacheDirsToCleanup)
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
        _cacheDirsToCleanup.Clear();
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

    private Wx4SyncResp SyncWeChat4Account(string acctDir, IReadOnlyCollection<string>? onlyScopes = null)
    {
        _cacheDirsToCleanup.Add(OcrFrameRuntimeBridge.GetCacheDirectory(acctDir, isEnterprise: false));
        var resp = OcrFrameRuntimeBridge.Wx4Sync(new Wx4SyncReq
        {
            AccountDir = acctDir,
            Mode = 0,
            OnlyScopes = onlyScopes is { Count: > 0 } ? [.. onlyScopes] : null,
        });
        Assert.That(resp.Ok, Is.True, $"Wx4Sync failed for {acctDir}: {resp.Detail} {resp.Error}");
        return resp;
    }

    private WeComReader CreateAndSyncWeComReader(string dataDir, string accountId, string acctDir, string cacheDir)
    {
        Directory.CreateDirectory(cacheDir);
        _cacheDirsToCleanup.Add(cacheDir);
        var syncResp = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
        {
            Accounts =
            [
                new WeComSyncAcctReq
                {
                    AccountId = accountId,
                    DataDir = dataDir,
                    CacheDir = cacheDir,
                }
            ],
            UseKeyCache = false,
            IncludeSnapshot = true,
            RawKey16Base64 = Convert.ToBase64String(new byte[16]),
        });
        Assert.That(syncResp.Ok, Is.True, $"WeComSync failed: {syncResp.Error}");
        Assert.That(syncResp.Results, Has.Count.EqualTo(1));
        Assert.That(syncResp.Results[0].Ok, Is.True, $"WeComSync account failed: {syncResp.Results[0].Detail}");
        return new WeComReader(syncResp.Results[0], accountId, acctDir, dataDir);
    }

    [Test]
    public void WeChat4Reader_ReadMessages_ExposesSortSeq_FormatsFaces_AndTransitionsLocalToServerId()
    {
        const string selfWxid = "wxid_self_001";
        const string peerWxid = "wxid_peer_001";
        string acctDir = Path.Combine(_tempRoot, "wx4_case1", selfWxid);
        string dbDir = Path.Combine(acctDir, "db_storage");
        Directory.CreateDirectory(dbDir);

        string table = WeChat4Reader.MsgTableFor(peerWxid);

        CreateWeChat4ContactDb(Path.Combine(dbDir, "contact.db"), selfWxid, peerWxid);
        CreateWeChat4SessionDb(Path.Combine(dbDir, "session.db"), peerWxid, 1_760_000_010, 100);
        string msgDbPath = Path.Combine(dbDir, "message_0.db");
        CreateWeChat4MessageDb(msgDbPath, table, selfWxid, peerWxid);

        // Insert connector-sent row initially with server_id = 0
        InsertWeChat4Msg(msgDbPath, table, localId: 100, serverId: 0, localType: 1, sortSeq: 1000, realSenderId: 1, createTime: 1_760_000_010, content: "你好 [微笑]");
        SqliteConnection.ClearAllPools();
        SyncWeChat4Account(acctDir);

        var tracker = new OutboundEchoTracker();
        long ticketId = tracker.ArmTicket("wechat", (string[])[peerWxid], (string[])["text"], "你好 [微笑]", hasAtMentions: false, "dl_wx4_1");

        // Pass 1: ReadMessages sees wx4:l:0:100:... and formatted face emoji
        using (var reader1 = new WeChat4Reader(acctDir, selfWxid))
        {
            var msgs1 = reader1.ReadMessages(peerWxid, maxCount: 20);
            Assert.That(msgs1, Has.Count.EqualTo(1));
            Assert.That(msgs1[0].ExternalId, Does.StartWith("wx4:l:0:100:"));
            Assert.That(msgs1[0].Shard, Is.EqualTo(0));
            Assert.That(msgs1[0].LocalId, Is.EqualTo(100));
            Assert.That(msgs1[0].SortSeq, Is.EqualTo(1000));
            Assert.That(msgs1[0].IsOutgoing, Is.True);
            Assert.That(msgs1[0].Content, Is.EqualTo("你好 🙂"));

            // Confirm delivery with exact DB row identity
            var matches = reader1.TryFindRecentOutgoingMessageMatches(peerWxid, "你好 [微笑]", 1_760_000_000, expectedMediaBaseType: 0);
            Assert.That(matches, Has.Count.EqualTo(1));
            Assert.That(matches[0].LocalId, Is.EqualTo(100));

            tracker.ConfirmDelivery(ticketId, "wechat", (string[])[peerWxid], ((int, long)[])[(matches[0].Shard, matches[0].LocalId)], "你好 [微笑]");

            Assert.That(
                tracker.TrySuppressIncomingObservation("wechat", peerWxid, msgs1[0].Shard, msgs1[0].LocalId, "text", msgs1[0].Content),
                Is.True);
        }

        // WeChat receives server ACK: updates SAME row in-place to server_id != 0 and newer create_time/sort_seq
        UpdateWeChat4ServerAck(msgDbPath, table, localId: 100, serverId: 9988776655, newCreateTime: 1_760_000_011, newSortSeq: 1005);
        // Phone sends identical text right after as a DIFFERENT row (local_id = 101)
        InsertWeChat4Msg(msgDbPath, table, localId: 101, serverId: 9988776656, localType: 1, sortSeq: 1010, realSenderId: 1, createTime: 1_760_000_012, content: "你好 [微笑]");
        SqliteConnection.ClearAllPools();
        File.SetLastWriteTimeUtc(msgDbPath, DateTime.UtcNow.AddSeconds(5));
        SyncWeChat4Account(acctDir);

        using (var reader2 = new WeChat4Reader(acctDir, selfWxid))
        {
            var msgs2 = reader2.ReadMessages(peerWxid, maxCount: 20);
            Assert.That(msgs2, Has.Count.EqualTo(2));
            Assert.That(msgs2[0].ExternalId, Is.EqualTo("wx4:s:9988776655"));
            Assert.That(msgs2[0].LocalId, Is.EqualTo(100));
            Assert.That(msgs2[1].ExternalId, Is.EqualTo("wx4:s:9988776656"));
            Assert.That(msgs2[1].LocalId, Is.EqualTo(101));

            // Pass 2 on row 100 (wx4:s:9988776655) MUST still be suppressed
            Assert.That(
                tracker.TrySuppressIncomingObservation("wechat", peerWxid, msgs2[0].Shard, msgs2[0].LocalId, "text", msgs2[0].Content),
                Is.True);

            // Genuine phone self-sent row 101 with identical text MUST NOT be suppressed
            Assert.That(
                tracker.TrySuppressIncomingObservation("wechat", peerWxid, msgs2[1].Shard, msgs2[1].LocalId, "text", msgs2[1].Content),
                Is.False);
        }
    }

    [Test]
    public void WeChat4Reader_TryFindRecentOutgoingMessageMatches_SelectsAscendingEarliestRowAfterWatermark()
    {
        const string selfWxid = "wxid_self_002";
        const string peerWxid = "wxid_peer_002";
        string acctDir = Path.Combine(_tempRoot, "wx4_case2", selfWxid);
        string dbDir = Path.Combine(acctDir, "db_storage");
        Directory.CreateDirectory(dbDir);

        string table = WeChat4Reader.MsgTableFor(peerWxid);

        CreateWeChat4ContactDb(Path.Combine(dbDir, "contact.db"), selfWxid, peerWxid);
        CreateWeChat4SessionDb(Path.Combine(dbDir, "session.db"), peerWxid, 1_760_000_100, 100);
        string msgDbPath = Path.Combine(dbDir, "message_0.db");
        CreateWeChat4MessageDb(msgDbPath, table, selfWxid, peerWxid);

        // Pre-watermark row (local_id=100) + connector row (101) + later identical phone row (102) + partial-match row (103)
        InsertWeChat4Msg(msgDbPath, table, localId: 100, serverId: 1000, localType: 1, sortSeq: 1000, realSenderId: 1, createTime: 1_760_000_050, content: "行");
        InsertWeChat4Msg(msgDbPath, table, localId: 101, serverId: 0, localType: 1, sortSeq: 1010, realSenderId: 1, createTime: 1_760_000_100, content: "行");
        InsertWeChat4Msg(msgDbPath, table, localId: 102, serverId: 1002, localType: 1, sortSeq: 1020, realSenderId: 1, createTime: 1_760_000_101, content: "行");
        InsertWeChat4Msg(msgDbPath, table, localId: 103, serverId: 1003, localType: 1, sortSeq: 1030, realSenderId: 1, createTime: 1_760_000_102, content: "不行啊");

        // Multi-chunk native voice rows (local_type = 34)
        InsertWeChat4Msg(msgDbPath, table, localId: 201, serverId: 0, localType: 34, sortSeq: 2010, realSenderId: 1, createTime: 1_760_000_110, content: "<msg><voicemsg length=\"1000\" /></msg>");
        InsertWeChat4Msg(msgDbPath, table, localId: 202, serverId: 0, localType: 34, sortSeq: 2020, realSenderId: 1, createTime: 1_760_000_111, content: "<msg><voicemsg length=\"1000\" /></msg>");
        SqliteConnection.ClearAllPools();
        SyncWeChat4Account(acctDir);

        using var reader = new WeChat4Reader(acctDir, selfWxid);
        var wm = new WeChat4Reader.WeChat4DeliveryWatermark(DbReady: true, ShardIndex: 0, MaxSortSeq: 1000, MaxLocalId: 100);

        // Must pick earliest matching row after watermark (101, NOT 102)
        var textMatches = reader.TryFindRecentOutgoingMessageMatches(peerWxid, "行", 1_760_000_090, expectedMediaBaseType: 0, watermark: wm);
        Assert.That(textMatches, Has.Count.EqualTo(1));
        Assert.That(textMatches[0].LocalId, Is.EqualTo(101));
        Assert.That(textMatches[0].SortSeq, Is.EqualTo(1010));

        // < 5 char exact equality check: "不行" must NOT match "不行啊"
        var shortNoMatch = reader.TryFindRecentOutgoingMessageMatches(peerWxid, "不行", 1_760_000_090, expectedMediaBaseType: 0, watermark: wm);
        Assert.That(shortNoMatch, Is.Empty);

        // Native voice (34) returns ALL matching chunks in ascending order
        var voiceMatches = reader.TryFindRecentOutgoingMessageMatches(peerWxid, null, 1_760_000_090, expectedMediaBaseType: 34, watermark: wm);
        Assert.That(voiceMatches, Has.Count.EqualTo(2));
        Assert.That(voiceMatches[0].LocalId, Is.EqualTo(201));
        Assert.That(voiceMatches[1].LocalId, Is.EqualTo(202));
    }

    [Test]
    public void WeComSyncService_EmitIncrementalChanges_PreservesCursorWhenEmitFalse_AndSuppressesDualTargetEcho()
    {
        string accountDir = Path.Combine(_tempRoot, "wecom_acc");
        string cacheDir = Path.Combine(_tempRoot, "wecom_acc_cache");
        Directory.CreateDirectory(accountDir);
        const string accountId = "168885000001";
        const string peerId = "788130000002";
        const string convId = $"S:{peerId}_{accountId}";

        CreateWeComDbs(accountDir, accountId, peerId);
        string msgDbPath = Path.Combine(accountDir, "message.db");

        // Initial baseline message_id = 10
        InsertWeComTextMsg(msgDbPath, messageId: 10, serverId: 5010, senderId: peerId, convId: convId, sendTime: 1_760_000_000, text: "历史消息");
        SqliteConnection.ClearAllPools();

        using var syncService = new WeComSyncService();
        var emittedEvents = new List<WeComEvent>();
        syncService.EventDetected += ev => emittedEvents.Add(ev);

        using (var reader0 = CreateAndSyncWeComReader(accountDir, accountId, _tempRoot, cacheDir))
        {
            Assert.That(reader0.GetLatestMessageId(), Is.EqualTo(10));
            // Initialize baseline with emitEvents: false
            syncService.EmitIncrementalChangesForReader(accountId, reader0, emitEvents: false);
            Assert.That(emittedEvents, Is.Empty);
        }

        // Insert connector-sent outgoing message (11), incoming customer message (12), and phone-sent identical outgoing (13)
        InsertWeComTextMsg(msgDbPath, messageId: 11, serverId: 5011, senderId: accountId, convId: convId, sendTime: 1_760_000_010, text: "收到");
        InsertWeComTextMsg(msgDbPath, messageId: 12, serverId: 5012, senderId: peerId, convId: convId, sendTime: 1_760_000_011, text: "在吗");
        InsertWeComTextMsg(msgDbPath, messageId: 13, serverId: 5013, senderId: accountId, convId: convId, sendTime: 1_760_000_012, text: "收到");
        SqliteConnection.ClearAllPools();
        File.SetLastWriteTimeUtc(msgDbPath, DateTime.UtcNow.AddSeconds(5));

        // Silent refresh (emitEvents: false) MUST NOT advance _lastObservedMessageIdByAccount (§7 invariant)
        using (var reader1 = CreateAndSyncWeComReader(accountDir, accountId, _tempRoot, cacheDir))
        {
            syncService.EmitIncrementalChangesForReader(accountId, reader1, emitEvents: false);
            Assert.That(emittedEvents, Is.Empty);
        }

        // Live event pass (emitEvents: true) MUST emit all 3 messages (11, 12, 13)
        using (var reader2 = CreateAndSyncWeComReader(accountDir, accountId, _tempRoot, cacheDir))
        {
            syncService.EmitIncrementalChangesForReader(accountId, reader2, emitEvents: true);
        }

        Assert.That(emittedEvents, Has.Count.EqualTo(3));
        Assert.That(emittedEvents.Select(e => e.Message!.MessageId).ToList(), Is.EqualTo(new long[] { 11, 12, 13 }));

        // Verify OutboundEchoTracker integration with ZhimeiPlatformChannel headless construction
        using var channel = new ZhimeiPlatformChannel("wechat_work", new Client.Services.ZhimeiConnector.ConnectorConfigService());
        _ = channel.EchoTracker.ArmTicket("wechat_work", (string[])[peerId, convId], (string[])["text"], "收到", hasAtMentions: false, "dl_wecom_1");

        var forwarded = new List<long>();
        foreach (var ev in emittedEvents)
        {
            var m = ev.Message!;
            string extId = m.IsGroup ? m.ConversationId : m.PeerId;
            if (m.IsOutgoing &&
                channel.EchoTracker.TrySuppressIncomingObservation("wechat_work", m.ConversationId, 0, m.MessageId, m.Kind, m.Content, secondaryTargetId: extId))
            {
                continue;
            }
            forwarded.Add(m.MessageId);
        }

        // Connector message 11 is suppressed, customer message 12 and genuine phone self-sent 13 are forwarded!
        Assert.That(forwarded, Is.EqualTo(new long[] { 12, 13 }));
    }

    [Test]
    public void WeCom_MediaVerification_IgnoresSystemAndUnknownRows_AndScopesByAccountId()
    {
        string accADir = Path.Combine(_tempRoot, "wecom_accA");
        string accBDir = Path.Combine(_tempRoot, "wecom_accB");
        string cacheA = Path.Combine(_tempRoot, "wecom_cacheA");
        string cacheB = Path.Combine(_tempRoot, "wecom_cacheB");
        Directory.CreateDirectory(accADir);
        Directory.CreateDirectory(accBDir);

        const string accountA = "168885000010";
        const string accountB = "168885000020";
        const string peerId = "788130000099";
        const string sharedRoom = "R:shared_room_100";

        CreateWeComDbs(accADir, accountA, peerId);
        CreateWeComDbs(accBDir, accountB, peerId);
        string msgDbA = Path.Combine(accADir, "message.db");
        string msgDbB = Path.Combine(accBDir, "message.db");

        // Pre-send baseline: Account A at message_id=10, Account B at message_id=999 in the same R: room
        InsertWeComTextMsg(msgDbA, messageId: 10, serverId: 6010, senderId: accountA, convId: sharedRoom, sendTime: 1_760_000_000, text: "历史A");
        InsertWeComTextMsg(msgDbB, messageId: 999, serverId: 7999, senderId: accountB, convId: sharedRoom, sendTime: 1_760_000_000, text: "历史B");

        // Insert outgoing system row (content_type=1006) and unknown row (content_type=9999) into Account A after message_id=10
        InsertWeComRawMsg(msgDbA, messageId: 11, serverId: 6011, senderId: accountA, convId: sharedRoom, contentType: 1006, sendTime: 1_760_000_010, contentBlob: Encoding.UTF8.GetBytes("你撤回了一条消息"));
        InsertWeComRawMsg(msgDbA, messageId: 12, serverId: 6012, senderId: accountA, convId: sharedRoom, contentType: 9999, sendTime: 1_760_000_011, contentBlob: Encoding.UTF8.GetBytes("unknown_payload"));
        SqliteConnection.ClearAllPools();

        using var readerA1 = CreateAndSyncWeComReader(accADir, accountA, _tempRoot, cacheA);
        using var readerB1 = CreateAndSyncWeComReader(accBDir, accountB, _tempRoot, cacheB);

        // P7: Empty expectedText (media send) MUST NOT match outgoing system (1006) or unknown (9999) rows
        Assert.That(readerA1.HasRecentOutgoingMessageMatching(sharedRoom, string.Empty, 1_760_000_005, minExclusiveMessageId: 10), Is.False);

        using var syncService = new WeComSyncService();
        syncService.UpsertSnapshot(new WeComAccountDir { AccountId = accountA, AccountPath = _tempRoot, DataPath = accADir, CachePath = cacheA }, readerA1, isPrimary: false);
        syncService.UpsertSnapshot(new WeComAccountDir { AccountId = accountB, AccountPath = _tempRoot, DataPath = accBDir, CachePath = cacheB }, readerB1, isPrimary: true);

        // Multi-account scoping: Account A watermark must be 12, NOT poisoned by Account B's 999
        var (readyA, maxIdA) = syncService.CaptureWatermarkFromLoadedAccounts(sharedRoom, accountA);
        Assert.That(readyA, Is.True);
        Assert.That(maxIdA, Is.EqualTo(12));

        // Even with syncService, system/unknown rows after watermark 10 must NOT match media send
        var (matchedSys, _) = syncService.TryMatchOutgoingInLoadedAccounts(sharedRoom, string.Empty, 1_760_000_005, minExclusiveMessageId: 10, accountId: accountA);
        Assert.That(matchedSys, Is.False);
        Assert.That(syncService.ConsumeLastVerifiedOutgoingRow(sharedRoom), Is.Null);

        // Now insert a real outgoing image row (content_type=14) into Account A (message_id=13) and outgoing text into Account B (message_id=1000)
        InsertWeComRawMsg(msgDbA, messageId: 13, serverId: 6013, senderId: accountA, convId: sharedRoom, contentType: 14, sendTime: 1_760_000_012, contentBlob: []);
        InsertWeComTextMsg(msgDbB, messageId: 1000, serverId: 8000, senderId: accountB, convId: sharedRoom, sendTime: 1_760_000_012, text: "收到");
        SqliteConnection.ClearAllPools();
        File.SetLastWriteTimeUtc(msgDbA, DateTime.UtcNow.AddSeconds(5));

        using var readerA2 = CreateAndSyncWeComReader(accADir, accountA, _tempRoot, cacheA);
        syncService.UpsertSnapshot(new WeComAccountDir { AccountId = accountA, AccountPath = _tempRoot, DataPath = accADir, CachePath = cacheA }, readerA2, isPrimary: false);

        Assert.That(readerA2.HasRecentOutgoingMessageMatching(sharedRoom, string.Empty, 1_760_000_005, minExclusiveMessageId: 10), Is.True);
        var (matchedImg, _) = syncService.TryMatchOutgoingInLoadedAccounts(sharedRoom, string.Empty, 1_760_000_005, minExclusiveMessageId: 10, accountId: accountA);
        Assert.That(matchedImg, Is.True);

        // Must bind real image row 13 (NOT system row 11 or unknown row 12)
        var verified = syncService.ConsumeLastVerifiedOutgoingRow(sharedRoom);
        Assert.That(verified, Is.Not.Null);
        Assert.That(verified!.Value.MessageId, Is.EqualTo(13));
    }

    [Test]
    public void WeChat4SyncService_IncrementalAndSingleShardHotReload_DetectsShardRollover()
    {
        const string selfWxid = "wxid_self_rollover";
        const string peerWxid = "wxid_peer_rollover";
        string acctDir = Path.Combine(_tempRoot, "wx4_rollover", selfWxid);
        string dbStorage = Path.Combine(acctDir, "db_storage");
        Directory.CreateDirectory(dbStorage);

        string table = WeChat4Reader.MsgTableFor(peerWxid);

        CreateWeChat4ContactDb(Path.Combine(dbStorage, "contact.db"), selfWxid, peerWxid);
        CreateWeChat4SessionDb(Path.Combine(dbStorage, "session.db"), peerWxid, 1_760_000_010, 100);
        CreateWeChat4MessageDb(Path.Combine(dbStorage, "message_0.db"), table, selfWxid, peerWxid);
        InsertWeChat4Msg(Path.Combine(dbStorage, "message_0.db"), table, localId: 1, serverId: 1001, localType: 1, sortSeq: 100, realSenderId: 1, createTime: 1_760_000_010, content: "shard0");
        SqliteConnection.ClearAllPools();
        var sync1 = SyncWeChat4Account(acctDir);

        string actualCacheDir = OcrFrameRuntimeBridge.GetCacheDirectory(acctDir, isEnterprise: false);
        Assert.That(File.Exists(Path.Combine(actualCacheDir, "manifest.json")), Is.True);

        using (var reader1 = new WeChat4Reader(acctDir, selfWxid))
        {
            Assert.That(reader1.MessageShardCount, Is.EqualTo(1));
            Assert.That(reader1.GetMessageShardRelPath(0), Is.EqualTo("message_0.db"));
            Assert.That(reader1.GetMessageShardRelPath(1), Is.Null);

            var cleanDelta = OcrFrameRuntimeBridge.Wx4CheckDelta(new Wx4CheckDeltaReq
            {
                AccountDir = acctDir,
                OnlyMessageShards = false,
                ShardTokens = sync1.KeyPrefixes
            });
            Assert.That(cleanDelta.Ok, Is.True);
            Assert.That(cleanDelta.AnyChanged, Is.False);

            // Simulate shard rollover on disk: message_1.db appears on disk while activeReader still has 1 shard
            CreateWeChat4MessageDb(Path.Combine(dbStorage, "message_1.db"), table, selfWxid, peerWxid);
            InsertWeChat4Msg(Path.Combine(dbStorage, "message_1.db"), table, localId: 1, serverId: 1002, localType: 1, sortSeq: 200, realSenderId: 1, createTime: 1_760_000_020, content: "shard1");
            SqliteConnection.ClearAllPools();

            var rolloverDelta = OcrFrameRuntimeBridge.CheckDeltaChanged(acctDir, actualCacheDir, new string('0', 64));
            Assert.That(rolloverDelta.Changed, Is.True);
            Assert.That(rolloverDelta.RelPaths, Contains.Item("message_1.db"));
            Assert.That(WeChat4Reader.CanHotReloadRelPaths(rolloverDelta.RelPaths), Is.True);

            // Full sync picks up newly rolled-over message_1.db shard into ReaderPool and hot-reloads reader1
            SyncWeChat4Account(acctDir);
            reader1.RefreshSessionsFromSnapshot();
            Assert.That(reader1.MessageShardCount, Is.EqualTo(2));
            Assert.That(reader1.GetMessageShardRelPath(1), Is.EqualTo("message_1.db"));
            Assert.That(reader1.ReadMessages(peerWxid, maxCount: 20), Has.Count.EqualTo(2));
        }

        Assert.That(WeChat4Reader.CanHotReloadRelPaths((string[])["message_1.db"]), Is.True);
        Assert.That(WeChat4Reader.CanHotReloadRelPaths((string[])["message_1.db", "contact.db"]), Is.False);
    }

    private static void CreateWeChat4ContactDb(string path, string selfWxid, string peerWxid)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE contact (
                username TEXT PRIMARY KEY,
                local_type INTEGER,
                alias TEXT,
                remark TEXT,
                nick_name TEXT
            );
            INSERT INTO contact (username, local_type, alias, remark, nick_name) VALUES (@self, 1, 'self_alias', '', '我');
            INSERT INTO contact (username, local_type, alias, remark, nick_name) VALUES (@peer, 1, 'peer_alias', '客户A', '客户A昵称');
            """;
        cmd.Parameters.AddWithValue("@self", selfWxid);
        cmd.Parameters.AddWithValue("@peer", peerWxid);
        cmd.ExecuteNonQuery();
    }

    private static void CreateWeChat4SessionDb(string path, string peerWxid, long lastTs, long lastLocalId)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE SessionTable (
                username TEXT PRIMARY KEY,
                summary TEXT,
                draft TEXT,
                unread_count INTEGER,
                unread_first_msg_srv_id INTEGER,
                is_hidden INTEGER,
                last_timestamp INTEGER,
                sort_timestamp INTEGER,
                last_msg_locald_id INTEGER,
                is_top INTEGER
            );
            INSERT INTO SessionTable VALUES (@peer, '', '', 0, 0, 0, @ts, @ts, @lid, 0);
            """;
        cmd.Parameters.AddWithValue("@peer", peerWxid);
        cmd.Parameters.AddWithValue("@ts", lastTs);
        cmd.Parameters.AddWithValue("@lid", lastLocalId);
        cmd.ExecuteNonQuery();
    }

    private static void CreateWeChat4MessageDb(string path, string tableName, string selfWxid, string peerWxid)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE Name2Id (user_name TEXT);
            INSERT INTO Name2Id (rowid, user_name) VALUES (1, @self);
            INSERT INTO Name2Id (rowid, user_name) VALUES (2, @peer);
            CREATE TABLE "{tableName}" (
                local_id INTEGER PRIMARY KEY,
                server_id INTEGER,
                local_type INTEGER,
                sort_seq INTEGER,
                real_sender_id INTEGER,
                create_time INTEGER,
                message_content TEXT,
                compress_content BLOB,
                packed_info_data BLOB,
                source TEXT
            );
            """;
        cmd.Parameters.AddWithValue("@self", selfWxid);
        cmd.Parameters.AddWithValue("@peer", peerWxid);
        cmd.ExecuteNonQuery();
    }

    private static void InsertWeChat4Msg(
        string path,
        string tableName,
        long localId,
        long serverId,
        long localType,
        long sortSeq,
        long realSenderId,
        long createTime,
        string content)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO "{tableName}" (local_id, server_id, local_type, sort_seq, real_sender_id, create_time, message_content)
            VALUES (@lid, @sid, @lt, @seq, @rsid, @ct, @content);
            """;
        cmd.Parameters.AddWithValue("@lid", localId);
        cmd.Parameters.AddWithValue("@sid", serverId);
        cmd.Parameters.AddWithValue("@lt", localType);
        cmd.Parameters.AddWithValue("@seq", sortSeq);
        cmd.Parameters.AddWithValue("@rsid", realSenderId);
        cmd.Parameters.AddWithValue("@ct", createTime);
        cmd.Parameters.AddWithValue("@content", content);
        cmd.ExecuteNonQuery();
    }

    private static void UpdateWeChat4ServerAck(string path, string tableName, long localId, long serverId, long newCreateTime, long newSortSeq)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE "{tableName}"
            SET server_id = @sid, create_time = @ct, sort_seq = @seq
            WHERE local_id = @lid;
            """;
        cmd.Parameters.AddWithValue("@sid", serverId);
        cmd.Parameters.AddWithValue("@ct", newCreateTime);
        cmd.Parameters.AddWithValue("@seq", newSortSeq);
        cmd.Parameters.AddWithValue("@lid", localId);
        cmd.ExecuteNonQuery();
    }

    private static void CreateWeComDbs(string dir, string accountId, string peerId)
    {
        using (var uConn = new SqliteConnection($"Data Source={Path.Combine(dir, "user.db")};Pooling=False"))
        {
            uConn.Open();
            using var cmd = uConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE user_table (
                    id TEXT PRIMARY KEY,
                    name TEXT,
                    remark TEXT,
                    corp_id TEXT
                );
                INSERT INTO user_table VALUES (@self, '我', '', 'corp_1');
                INSERT INTO user_table VALUES (@peer, '客户B', '', 'corp_2');
                """;
            cmd.Parameters.AddWithValue("@self", accountId);
            cmd.Parameters.AddWithValue("@peer", peerId);
            cmd.ExecuteNonQuery();
        }

        using (var mConn = new SqliteConnection($"Data Source={Path.Combine(dir, "message.db")};Pooling=False"))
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
        }
    }

    private static void InsertWeComTextMsg(
        string msgDbPath,
        long messageId,
        long serverId,
        string senderId,
        string convId,
        long sendTime,
        string text)
    {
        byte[] textBytes = Encoding.UTF8.GetBytes(text);
        // Protobuf: field 1 (wire 2) -> inner { field 1 (varint 0 = text), field 2 (bytes = textBytes) }
        byte[] inner = [0x08, 0x00, 0x12, (byte)textBytes.Length, .. textBytes];
        byte[] outer = [0x0A, (byte)inner.Length, .. inner];

        InsertWeComRawMsg(msgDbPath, messageId, serverId, senderId, convId, contentType: 0, sendTime, outer);
    }

    private static void InsertWeComRawMsg(
        string msgDbPath,
        long messageId,
        long serverId,
        string senderId,
        string convId,
        int contentType,
        long sendTime,
        byte[] contentBlob)
    {
        using var conn = new SqliteConnection($"Data Source={msgDbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO message_table (message_id, server_id, sequence, sender_id, conversation_id, content_type, send_time, content)
            VALUES (@mid, @sid, @mid, @sender, @conv, @ct, @ts, @blob);
            """;
        cmd.Parameters.AddWithValue("@mid", messageId);
        cmd.Parameters.AddWithValue("@sid", serverId);
        cmd.Parameters.AddWithValue("@sender", senderId);
        cmd.Parameters.AddWithValue("@conv", convId);
        cmd.Parameters.AddWithValue("@ct", contentType);
        cmd.Parameters.AddWithValue("@ts", sendTime);
        cmd.Parameters.AddWithValue("@blob", contentBlob);
        cmd.ExecuteNonQuery();
    }
}
