using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Client.Models;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.ZhimeiConnector;
using ClientE2E.Tests.Helpers;
using NUnit.Framework;

namespace ClientE2E.Tests;

[TestFixture]
public sealed class Tier2BoundaryTests
{
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private string _scratchDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _scratchDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "t2_scratch", Guid.NewGuid().ToString("N"));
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
            // ignore
        }
    }

    [Test]
    public void T2_F1_01_ShortTextUnder5Chars_WatermarkStrictMatch()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_short", "短消息客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        db.InsertMessage("wxid_short", "wxid_self_agent", "1", localType: 1, serverId: 9000501, localId: 501, sortSeq: 1001, createTime: ts - 2);
        using (var r1 = db.OpenReader())
        {
            var wm = r1.GetSessionDeliveryWatermark("wxid_short");
            r1.Dispose();

            // A genuine "11" arrives after watermark: must NOT falsely confirm an expected "1"
            db.InsertMessage("wxid_short", "wxid_self_agent", "11", localType: 1, serverId: 9000502, localId: 502, sortSeq: 1002, createTime: ts);
            using var r2 = db.OpenReader();
            Assert.That(r2.TryFindRecentOutgoingMessageMatches("wxid_short", "1", ts - 5, expectedMediaBaseType: 0, watermark: wm).Count > 0, Is.False);
            Assert.That(r2.TryFindRecentOutgoingMessageMatches("wxid_short", "11", ts - 5, expectedMediaBaseType: 0, watermark: wm).Count > 0, Is.True);
        }
    }

    [Test]
    public void T2_F1_02_MultiLineWhitespaceDifference_NormalizedDeliveryMatch()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_ws", "换行客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_ws", "wxid_self_agent", "第一行\n第二行", localType: 1, serverId: 9000503, localId: 503, createTime: ts);

        using var reader = db.OpenReader();
        Assert.That(reader.TryFindRecentOutgoingMessageMatches("wxid_ws", "第一行\r\n第二行  ", ts - 5, expectedMediaBaseType: 0).Count > 0, Is.True);
    }

    [Test]
    public async Task T2_F1_03_RapidRetry_PostWatermarkMatchAndServerResend()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f1-03");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_retry", "重发客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_retry", "wxid_self_agent", "重发测试", localType: 1, serverId: 9000500, localId: 500, sortSeq: 1000, createTime: ts - 10);

        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var r0 = db.OpenReader()) wm = r0.GetSessionDeliveryWatermark("wxid_retry");

        var (_, sJson) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_retry", "person", "text", "重发测试");
        string dlId = sJson.RootElement.GetProperty("message_id").GetString()!;

        using var dl1 = await ws.ExpectFrameTypeAsync("message");
        var p1 = ZhimeiImProtocol.TryParseDownlinkMessage(dl1.RootElement, dl1.RootElement.GetRawText())!;
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p1.OriginalMessageId, false, "aborted_attempt_1", auth.ConnectorId, auth.ThirdAccountId));
        await server.WaitForMessageStatusAsync(dlId, "retrying");

        using var dl2 = await ws.ExpectFrameTypeAsync("message", TimeSpan.FromSeconds(6));
        var p2 = ZhimeiImProtocol.TryParseDownlinkMessage(dl2.RootElement, dl2.RootElement.GetRawText())!;
        Assert.That(p2.OriginalMessageId, Does.Contain("_r1_"));

        db.InsertMessage("wxid_retry", "wxid_self_agent", "重发测试", localType: 1, serverId: 9000504, localId: 504, sortSeq: 1004, createTime: ts);
        using (var r1 = db.OpenReader())
        {
            var matches = r1.TryFindRecentOutgoingMessageMatches("wxid_retry", "重发测试", ts - 5, expectedMediaBaseType: 0, watermark: wm);
            Assert.That(matches, Has.Count.EqualTo(1));
            Assert.That(matches[0].LocalId, Is.EqualTo(504));
        }

        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p2.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        using var sentRec = await server.WaitForMessageStatusAsync(dlId, "sent");
        Assert.That(sentRec.RootElement.GetProperty("retry_count").GetInt32(), Is.EqualTo(1));
    }

    [Test]
    public void T2_F1_04_LargeTextPayloadOver4000Chars_ZstdAndPlainMatch()
    {
        string largeText = string.Concat(Enumerable.Repeat("智美测试长消息🙂https://example.com/a?x=1&y=2 ", 110));
        Assert.That(largeText.Length, Is.GreaterThan(4000));

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_large", "长文本客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_large", "wxid_self_agent", largeText, localType: 1, serverId: 9000505, localId: 505, createTime: ts, zstdCompress: true);

        using var reader = db.OpenReader();
        var msgs = reader.ReadMessages("wxid_large");
        Assert.That(msgs, Has.Count.EqualTo(1));
        Assert.That(msgs[0].Content, Is.EqualTo(largeText));
        Assert.That(reader.TryFindRecentOutgoingMessageMatches("wxid_large", largeText, ts - 5, expectedMediaBaseType: 0).Count > 0, Is.True);
    }

    [Test]
    public async Task T2_F1_05_SameTextDifferentContacts_IsolatedDeliveryAndUpstream()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f1-05");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_A", "联系人A");
        db.AddContact("wxid_B", "联系人B");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        db.InsertMessage("wxid_A", "wxid_self_agent", "你好", localType: 1, serverId: 9000509, localId: 509, sortSeq: 1000, createTime: ts - 10);
        WeChat4Reader.WeChat4DeliveryWatermark wmA;
        WeChat4Reader.WeChat4DeliveryWatermark wmB;
        using (var r0 = db.OpenReader())
        {
            wmA = r0.GetSessionDeliveryWatermark("wxid_A");
            wmB = r0.GetSessionDeliveryWatermark("wxid_B");
        }

        // Connector row arrives on A; phone row arrives on B
        db.InsertMessage("wxid_A", "wxid_self_agent", "你好", localType: 1, serverId: 9000510, localId: 510, sortSeq: 1001, createTime: ts);
        db.InsertMessage("wxid_B", "wxid_self_agent", "你好", localType: 1, serverId: 9000511, localId: 511, sortSeq: 1002, createTime: ts + 1);

        using var reader = db.OpenReader();
        var matchA = reader.TryFindRecentOutgoingMessageMatches("wxid_A", "你好", ts - 5, expectedMediaBaseType: 0, watermark: wmA);
        var matchB = reader.TryFindRecentOutgoingMessageMatches("wxid_B", "你好", ts - 5, expectedMediaBaseType: 0, watermark: wmB);
        Assert.That(matchA.Single().LocalId, Is.EqualTo(510));
        Assert.That(matchB.Single().LocalId, Is.EqualTo(511));

        var msgsB = reader.ReadMessages("wxid_B");
        Assert.That(msgsB, Has.Count.EqualTo(1));
        Assert.That(msgsB[0].IsOutgoing, Is.True);

        // Phone message on Contact B reports upstream cleanly
        byte[] upB = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_B", "person", msgsB[0].Content, "text", msgsB[0].ExternalId, "user", db.SelfWxid, null,
            msgsB[0].SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
        await ws.SendBytesAsync(upB);
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9000511"));

        using var summary = await server.GetSummaryAsync();
        var rec = summary.RootElement.GetProperty("messages").EnumerateArray().Single();
        Assert.That(rec.GetProperty("external_id").GetString(), Is.EqualTo("wxid_B"));
    }

    [Test]
    public void T2_F1_06_MultiShardRollover_AndHotReloadPolicy()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_shard", "分片迁移客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_shard", "wxid_self_agent", "旧分片消息", localType: 1, serverId: 9000505, localId: 505, sortSeq: 500, createTime: ts - 20, shardIndex: 0);

        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var r0 = db.OpenReader())
        {
            wm = r0.GetSessionDeliveryWatermark("wxid_shard");
            Assert.That(wm.ShardIndex, Is.EqualTo(0));
            Assert.That(r0.GetMessageShardRelPath(0), Is.EqualTo("message_0.db"));
        }

        // New message lands on rolled-over shard 1 (message_1.db)
        db.InsertMessage("wxid_shard", "wxid_self_agent", "跨分片确认文本", localType: 1, serverId: 9000506, localId: 1, sortSeq: 1, createTime: ts, shardIndex: 1);

        using var r1 = db.OpenReader();
        Assert.That(r1.GetMessageShardRelPath(1), Is.EqualTo("message_1.db"));
        var matches = r1.TryFindRecentOutgoingMessageMatches("wxid_shard", "跨分片确认文本", ts - 5, expectedMediaBaseType: 0, watermark: wm);
        Assert.That(matches, Has.Count.EqualTo(1));
        Assert.That(matches[0].Shard, Is.EqualTo(1));
        Assert.That(matches[0].LocalId, Is.EqualTo(1));

        Assert.That(WeChat4Reader.CanHotReloadRelPaths(new[] { "message_1.db" }), Is.True);
        Assert.That(WeChat4Reader.CanHotReloadRelPaths(new[] { "message_1.db", "contact.db" }), Is.False);
    }

    [Test]
    public void T2_F1_07_UnmappedSenderIncomingRow_NeverConfirmsOutgoing()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        const string roomWxid = "room_unmapped_t2@chatroom";
        db.AddContact(roomWxid, "未映射发送者群", isGroup: true);
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        long lid = db.InsertImageMessage(
            roomWxid,
            "wxid_other_member",
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            MinimalPngBytes,
            serverId: 9000599,
            localId: 599,
            sortSeq: 5000,
            createTime: ts);

        // Clear real_sender_id to an unmapped ID absent from Name2Id (simulates real_sender_id=0 or unmapped sender)
        string msgDbPath = Path.Combine(db.DecryptedDir, "message_0.db");
        string table = WeChat4Reader.MsgTableFor(roomWxid);
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={msgDbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"UPDATE ""{table}"" SET real_sender_id = 999 WHERE local_id = @lid";
            cmd.Parameters.AddWithValue("@lid", lid);
            Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
        }

        using var reader = db.OpenReader();
        var msgs = reader.ReadMessages(roomWxid);
        Assert.That(msgs, Has.Count.EqualTo(1));
        Assert.That(msgs[0].IsOutgoing, Is.False);
        Assert.That(reader.TryFindRecentOutgoingMessageMatches(roomWxid, null, ts - 10, expectedMediaBaseType: 3), Is.Empty);
    }

    [Test]
    public async Task T2_F2_01_SameSecondConnectorAndPhoneRows_OrderedSelection()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f2-01");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_samesec", "同秒客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var r0 = db.OpenReader()) wm = r0.GetSessionDeliveryWatermark("wxid_samesec");

        // Same create_time = ts: connector row 601 (sort_seq=1001) and phone row 602 (sort_seq=1002)
        db.InsertMessage("wxid_samesec", "wxid_self_agent", "好的", localType: 1, serverId: 9000601, localId: 601, sortSeq: 1001, createTime: ts);
        db.InsertMessage("wxid_samesec", "wxid_self_agent", "好的", localType: 1, serverId: 9000602, localId: 602, sortSeq: 1002, createTime: ts);

        using var reader = db.OpenReader();
        var connectorMatches = reader.TryFindRecentOutgoingMessageMatches("wxid_samesec", "好的", ts - 1, expectedMediaBaseType: 0, watermark: wm);
        Assert.That(connectorMatches, Has.Count.EqualTo(1));
        Assert.That(connectorMatches[0].LocalId, Is.EqualTo(601), "Connector matcher must pick earliest (Shard, SortSeq, LocalId) row 601");

        var rows = reader.ReadMessages("wxid_samesec");
        Assert.That(rows.Select(r => r.LocalId), Is.EqualTo(new long[] { 601, 602 }));

        // Phone row 602 uploads upstream distinctly
        byte[] upFrame = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_samesec", "person", rows[1].Content, "text", rows[1].ExternalId, "user", db.SelfWxid, null,
            rows[1].SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
        await ws.SendBytesAsync(upFrame);
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9000602"));
    }

    [Test]
    public void T2_F2_02_PhoneSentZeroServerIdThenUpdated_SingleRowIdentity()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_slow", "慢确认客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_slow", "wxid_self_agent", "慢确认手机消息", localType: 1, serverId: 0, localId: 603, createTime: ts);

        using (var r1 = db.OpenReader())
        {
            var m1 = r1.ReadMessages("wxid_slow").Single();
            Assert.That(m1.ExternalId, Is.EqualTo($"wx4:l:0:603:{ts}"));
            Assert.That(m1.IsOutgoing, Is.True);
        }

        db.UpdateMessageServerId("wxid_slow", localId: 603, newServerId: 9000603);
        using (var r2 = db.OpenReader())
        {
            var m2 = r2.ReadMessages("wxid_slow").Single();
            Assert.That(m2.ExternalId, Is.EqualTo("wx4:s:9000603"));
            Assert.That(m2.LocalId, Is.EqualTo(603));
            Assert.That(m2.Shard, Is.EqualTo(0));
        }
    }

    [Test]
    public void T2_F2_03_HistoricalSelfSentBeforeBaseline_FilteredByTimestamp()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_hist", "历史消息客户");
        long baseline = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        for (int i = 0; i < 50; i++)
        {
            db.InsertMessage("wxid_hist", "wxid_self_agent", $"历史消息{i}", localType: 1, serverId: 8000000 + i, localId: 10 + i, createTime: baseline - 3600 + i);
        }
        db.InsertMessage("wxid_hist", "wxid_self_agent", "上线后新消息", localType: 1, serverId: 9000999, localId: 999, createTime: baseline + 5);

        using var reader = db.OpenReader();
        var all = reader.ReadMessages("wxid_hist", maxCount: 100);
        Assert.That(all, Has.Count.EqualTo(51));
        var postBaseline = all.Where(m => m.CreateTime >= baseline).ToList();
        Assert.That(postBaseline, Has.Count.EqualTo(1));
        Assert.That(postBaseline[0].Content, Is.EqualTo("上线后新消息"));
    }

    [Test]
    public async Task T2_F2_04_CustomerVsSelfSentIdenticalText_DistinctSenderTypes()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f2-04");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust", "客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_cust", "wxid_cust", "在吗", localType: 1, serverId: 9100001, localId: 701, createTime: ts);
        db.InsertMessage("wxid_cust", "wxid_self_agent", "在吗", localType: 1, serverId: 9100002, localId: 702, createTime: ts + 1);

        using var reader = db.OpenReader();
        var msgs = reader.ReadMessages("wxid_cust");
        Assert.That(msgs, Has.Count.EqualTo(2));
        Assert.That(msgs[0].IsOutgoing, Is.False);
        Assert.That(msgs[1].IsOutgoing, Is.True);

        foreach (var m in msgs)
        {
            string st = m.IsOutgoing ? "user" : "customer";
            byte[] frame = ZhimeiImProtocol.BuildUpstreamMessage(
                "wxid_cust", "person", m.Content, "text", m.ExternalId, st, m.IsOutgoing ? db.SelfWxid : "wxid_cust", null,
                m.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
            await ws.SendBytesAsync(frame);
            using var ack = await ws.ExpectFrameTypeAsync("message_sent");
            Assert.That(ack.RootElement.GetProperty("data").GetProperty("status").GetString(), Is.EqualTo("sent"));
        }

        using var summary = await server.GetSummaryAsync();
        var senderTypes = summary.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("sender_type").GetString())
            .ToList();
        Assert.That(senderTypes, Is.EquivalentTo(new[] { "customer", "user" }));
    }

    [Test]
    public async Task T2_F2_05_SpecialCharsXssQuotesZeroWidth_RoundTripCorruptionFree()
    {
        const string payload = "{\"a\":1}\n<script>alert(1)</script>\u200B";
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f2-05");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_xss", "特殊字符客户");
        db.InsertMessage("wxid_xss", "wxid_self_agent", payload, localType: 1, serverId: 9100005, localId: 705);

        using var reader = db.OpenReader();
        var msg = reader.ReadMessages("wxid_xss").Single();
        Assert.That(msg.Content, Is.EqualTo(payload));

        byte[] frame = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_xss", "person", msg.Content, "text", msg.ExternalId, "user", db.SelfWxid, null,
            msg.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
        await ws.SendBytesAsync(frame);
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");

        using var summary = await server.GetSummaryAsync();
        var stored = summary.RootElement.GetProperty("messages").EnumerateArray().Single();
        Assert.That(stored.GetProperty("content").GetString(), Is.EqualTo(payload));
    }

    [Test]
    public async Task T2_F3_01_ConsecutiveConnectorImagesAndPhoneImage_DistinctSelection()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f3-01");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_imgs", "连发图片客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        WeChat4Reader.WeChat4DeliveryWatermark wm0;
        using (var r0 = db.OpenReader()) wm0 = r0.GetSessionDeliveryWatermark("wxid_imgs");

        db.InsertImageMessage("wxid_imgs", "wxid_self_agent", "11111111111111111111111111111111", MinimalPngBytes, serverId: 9000701, localId: 701, sortSeq: 2001, createTime: ts);
        WeChat4Reader.WeChat4DeliveryWatermark wm1;
        using (var r1 = db.OpenReader())
        {
            var m1 = r1.TryFindRecentOutgoingMessageMatches("wxid_imgs", null, ts - 5, expectedMediaBaseType: 3, watermark: wm0);
            Assert.That(m1.Single().LocalId, Is.EqualTo(701));
            wm1 = r1.GetSessionDeliveryWatermark("wxid_imgs");
        }

        db.InsertImageMessage("wxid_imgs", "wxid_self_agent", "22222222222222222222222222222222", MinimalPngBytes, serverId: 9000702, localId: 702, sortSeq: 2002, createTime: ts + 1);
        WeChat4Reader.WeChat4DeliveryWatermark wm2;
        using (var r2 = db.OpenReader())
        {
            var m2 = r2.TryFindRecentOutgoingMessageMatches("wxid_imgs", null, ts - 5, expectedMediaBaseType: 3, watermark: wm1);
            Assert.That(m2.Single().LocalId, Is.EqualTo(702));
            wm2 = r2.GetSessionDeliveryWatermark("wxid_imgs");
        }

        // Phone image 703 arrives after wm2 -> uploads & ACKs
        db.InsertImageMessage("wxid_imgs", "wxid_self_agent", "33333333333333333333333333333333", MinimalPngBytes, serverId: 9000703, localId: 703, sortSeq: 2003, createTime: ts + 2);
        using (var r3 = db.OpenReader())
        {
            var m3 = r3.TryFindRecentOutgoingMessageMatches("wxid_imgs", null, ts - 5, expectedMediaBaseType: 3, watermark: wm2);
            Assert.That(m3.Single().LocalId, Is.EqualTo(703));
            var phoneImg = r3.ReadMessages("wxid_imgs").Last();
            Assert.That(phoneImg.ExternalId, Is.EqualTo("wx4:s:9000703"));
            byte[]? imgBytes = r3.TryResolveMessageImageBytes("wxid_imgs", phoneImg);
            Assert.That(imgBytes, Is.EqualTo(MinimalPngBytes));

            var up = await server.UploadFileAsync(imgBytes!, "phone_img3.png", "image/png");
            Assert.That(up.Success, Is.True);
            byte[] upFrame = ZhimeiImProtocol.BuildUpstreamMessage(
                "wxid_imgs", "person", up.FileUrl, "image", phoneImg.ExternalId, "user", db.SelfWxid, null,
                phoneImg.SentAtUtc, null, w => ZhimeiImProtocol.WriteMediaContentAttributes(w, up), null, auth.ConnectorId, auth.ThirdAccountId);
            await ws.SendBytesAsync(upFrame);
            using var ack = await ws.ExpectFrameTypeAsync("message_sent");
            Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9000703"));
        }
    }

    [Test]
    public async Task T2_F3_02_FailedVoiceDownlink_FollowedByPhoneSentFile()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f3-02");
        var auth = await ws.ExpectAuthAsync();

        var wavUp = await server.UploadFileAsync(WavTestFixture.BuildSilentPcmWav(1), "v.wav", "audio/wav");
        var (_, sendJson) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_vf", "person", "audio", wavUp.FileUrl);
        string dlId = sendJson.RootElement.GetProperty("message_id").GetString()!;

        using var dl = await ws.ExpectFrameTypeAsync("message");
        var parsed = ZhimeiImProtocol.TryParseDownlinkMessage(dl.RootElement, dl.RootElement.GetRawText())!;
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(parsed.OriginalMessageId, false, "找不到目标联系人", auth.ConnectorId, auth.ThirdAccountId));
        await server.WaitForMessageStatusAsync(dlId, "failed");

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_vf", "文件客户");
        byte[] fileData = "合同正文"u8.ToArray();
        db.InsertFileMessage("wxid_vf", "wxid_self_agent", "report.pdf", fileData.Length, fileData, serverId: 9000704, localId: 704);

        using var reader = db.OpenReader();
        var fileMsg = reader.ReadMessages("wxid_vf").Single();
        Assert.That(fileMsg.Kind, Is.EqualTo("file"));
        Assert.That(fileMsg.Content, Does.Contain("report.pdf"));
        Assert.That(reader.TryResolveMessageFilePath(fileMsg), Is.Not.Null.And.EndsWith("report.pdf"));

        var upFile = await server.UploadFileAsync(fileData, "report.pdf", "application/pdf");
        Assert.That(upFile.Success, Is.True);
        byte[] upFrame = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_vf", "person", upFile.FileUrl, "file", fileMsg.ExternalId, "user", db.SelfWxid, null,
            fileMsg.SentAtUtc, null, w => ZhimeiImProtocol.WriteMediaContentAttributes(w, upFile), null, auth.ConnectorId, auth.ThirdAccountId);
        await ws.SendBytesAsync(upFrame);
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9000704"));
    }

    [Test]
    public void T2_F3_03_MultiCorpWeCom_IsolatedConversationAndMatching()
    {
        using var corpA = new WeComDbFixture(_scratchDir, accountId: "16888500000001", corpId: "19703250000001");
        using var corpB = new WeComDbFixture(_scratchDir, accountId: "16888500000002", corpId: "19703250000002");

        string convA = corpA.AddExternalCustomer("wm_shared_peer", "共同外部联系人");
        string convB = corpB.AddExternalCustomer("wm_shared_peer", "共同外部联系人");
        Assert.That(convA, Is.Not.EqualTo(convB));

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long aBase = corpA.InsertTextMessage(convA, "wm_shared_peer", "询价", serverId: 1001, sendTime: ts - 10);
        long bBase = corpB.InsertTextMessage(convB, "wm_shared_peer", "询价", serverId: 2001, sendTime: ts - 10);

        // Downlink "报备" arrives only on Corp A
        corpA.InsertTextMessage(convA, corpA.AccountId, "报备", serverId: 1002, sendTime: ts);

        using (var readerA = corpA.OpenReader())
        using (var readerB = corpB.OpenReader())
        {
            Assert.That(readerA.BuildSingleConversationId("wm_shared_peer"), Is.EqualTo(convA));
            Assert.That(readerB.BuildSingleConversationId("wm_shared_peer"), Is.EqualTo(convB));
            Assert.That(readerA.HasRecentOutgoingMessageMatching(convA, "报备", ts - 5, minExclusiveMessageId: aBase), Is.True);
            Assert.That(readerB.HasRecentOutgoingMessageMatching(convB, "报备", ts - 5, minExclusiveMessageId: bBase), Is.False);
        }

        // Self-sent "报备" arrives on Corp B and stays isolated
        long bSelf = corpB.InsertTextMessage(convB, corpB.AccountId, "报备", serverId: 2002, sendTime: ts + 1);
        using var readerB2 = corpB.OpenReader();
        var deltaB = readerB2.ReadMessagesAfter(bBase);
        Assert.That(deltaB, Has.Count.EqualTo(1));
        Assert.That(deltaB[0].MessageId, Is.EqualTo(bSelf));
        Assert.That(deltaB[0].IsOutgoing, Is.True);
    }

    [Test]
    public void T2_F3_04_DownlinkLocalAndFtpSchemes_Rejected()
    {
        foreach (string badUrl in new[] { "file:///C:/secret.txt", "ftp://example.com/payload.png" })
        {
            string rawJson = JsonSerializer.Serialize(new
            {
                type = "message",
                message_id = "dl_bad_scheme",
                timestamp = "2026-12-01T12:00:00",
                data = new
                {
                    external_id = "wxid_cust1",
                    target_type = "person",
                    content_type = "image",
                    content = badUrl,
                    at_list = Array.Empty<string>()
                }
            });
            using var doc = JsonDocument.Parse(rawJson);
            var parsed = ZhimeiImProtocol.TryParseDownlinkMessage(doc.RootElement, rawJson);
            Assert.That(parsed, Is.Not.Null);
            Assert.That(parsed!.FileUrl, Is.Empty, $"Non-HTTP scheme '{badUrl}' must never populate FileUrl");
        }
    }

    [Test]
    public async Task T2_F3_05_DuplicateDownlinkMessageIdAndSrvFallback_ProtocolContract()
    {
        string srvFallbackJson = JsonSerializer.Serialize(new
        {
            type = "message",
            message_id = "srv_wrapper_001",
            timestamp = "2026-12-01T12:00:00",
            data = new
            {
                external_id = "wxid_cust1",
                target_type = "person",
                content_type = "text",
                content = "你好",
                original_message_id = "dl_real_999",
                at_list = Array.Empty<string>()
            }
        });
        using (var d1 = JsonDocument.Parse(srvFallbackJson))
        {
            var p = ZhimeiImProtocol.TryParseDownlinkMessage(d1.RootElement, srvFallbackJson);
            Assert.That(p, Is.Not.Null);
            Assert.That(p!.OriginalMessageId, Is.EqualTo("dl_real_999"));
        }

        string directIdJson = JsonSerializer.Serialize(new
        {
            type = "message",
            message_id = "dl_dup_1",
            timestamp = "2026-12-01T12:00:00",
            data = new
            {
                external_id = "wxid_cust1",
                target_type = "person",
                content_type = "text",
                content = "你好",
                original_message_id = "dl_ignored",
                at_list = Array.Empty<string>()
            }
        });
        using (var d2 = JsonDocument.Parse(directIdJson))
        {
            var p = ZhimeiImProtocol.TryParseDownlinkMessage(d2.RootElement, directIdJson);
            Assert.That(p, Is.Not.Null);
            Assert.That(p!.OriginalMessageId, Is.EqualTo("dl_dup_1"));
        }

        // Verify Server ActiveDispatchID mutates across resend so stale IDs differ
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f3-05");
        var auth = await ws.ExpectAuthAsync();

        var (_, sJson) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_cust1", "person", "text", "幂等校验");
        string msgId = sJson.RootElement.GetProperty("message_id").GetString()!;
        using var dl1 = await ws.ExpectFrameTypeAsync("message");
        string dispatch1 = ZhimeiImProtocol.TryParseDownlinkMessage(dl1.RootElement, dl1.RootElement.GetRawText())!.OriginalMessageId;

        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(dispatch1, false, "找不到目标联系人", auth.ConnectorId, auth.ThirdAccountId));
        await server.WaitForMessageStatusAsync(msgId, "failed");

        await server.AdminResendAsync(msgId);
        using var dl2 = await ws.ExpectFrameTypeAsync("message");
        string dispatch2 = ZhimeiImProtocol.TryParseDownlinkMessage(dl2.RootElement, dl2.RootElement.GetRawText())!.OriginalMessageId;
        Assert.That(dispatch2, Is.Not.EqualTo(dispatch1));
    }

    [Test]
    public void T2_F3_06_ProtocolAndReaderFilenameMimeHelpers()
    {
        Assert.That(WeChat4Reader.MsgTableFor("wxid_test"), Does.StartWith("Msg_"));
        Assert.That(WeChat4Reader.IsGroupUsername("12345@chatroom"), Is.True);
        Assert.That(WeChat4Reader.CanHotReloadRelPaths((string[])["message_0.db"]), Is.True);

        Assert.That(ZhimeiImProtocol.GuessExtensionFromMime("image/png; charset=utf-8", "image"), Is.EqualTo(".png"));
        Assert.That(ZhimeiImProtocol.GuessExtensionFromMime("audio/x-wav", "audio"), Is.EqualTo(".wav"));
        Assert.That(ZhimeiImProtocol.GuessExtensionFromMime(null, "video"), Is.EqualTo(".mp4"));

        Assert.That(ZhimeiImProtocol.GuessFileCategory("photo.webp", "application/octet-stream"), Is.EqualTo("image"));
        Assert.That(ZhimeiImProtocol.GuessFileCategory("voice.silk", null), Is.EqualTo("audio"));
        Assert.That(ZhimeiImProtocol.GuessFileCategory("doc.pdf", "application/pdf"), Is.EqualTo("file"));

        string masked = ZhimeiImProtocol.MaskAuthUrlForLog(
            "ws://127.0.0.1:9000/platform/ws?connector_key=SECRET_KEY_987654&org_license=ORG_SECRET_1234&platform=wechat");
        Assert.That(masked, Does.Not.Contain("SECRET_KEY_987654"));
        Assert.That(masked, Does.Not.Contain("ORG_SECRET_1234"));
        Assert.That(masked, Does.Contain("platform=wechat"));
    }

    [Test]
    public async Task T2_F5_01_EmptyOrWhitespaceAudioUrl_ImmediateFailure()
    {
        // Warm up static ctor once
        _ = await VoiceTranscriptionService.TranscribeAsync("");

        var sw = Stopwatch.StartNew();
        var r1 = await VoiceTranscriptionService.TranscribeAsync("");
        var r2 = await VoiceTranscriptionService.TranscribeAsync("   ");
        sw.Stop();

        Assert.That(r1.Success, Is.False);
        Assert.That(r2.Success, Is.False);
        Assert.That(r1.ErrorMessage, Is.EqualTo("该条语音音频尚未落盘，请稍候自动同步完成后再试。"));
        Assert.That(r2.ErrorMessage, Is.EqualTo("该条语音音频尚未落盘，请稍候自动同步完成后再试。"));
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(200));
    }

    [Test]
    public async Task T2_F5_02_CorruptOrNonWavGarbageBytes_FastRejection()
    {
        string shortPath = Path.Combine(_scratchDir, "short10.wav");
        await File.WriteAllBytesAsync(shortPath, new byte[10]);

        string garbagePath = Path.Combine(_scratchDir, "garbage200.wav");
        byte[] garbage = new byte[200];
        new Random(42).NextBytes(garbage);
        garbage[0] = (byte)'X';
        await File.WriteAllBytesAsync(garbagePath, garbage);

        var sw = Stopwatch.StartNew();
        var rShort = await VoiceTranscriptionService.TranscribeAsync(shortPath);
        var rGarbage = await VoiceTranscriptionService.TranscribeAsync(garbagePath);
        sw.Stop();

        Assert.That(rShort.Success, Is.False);
        Assert.That(rGarbage.Success, Is.False);
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(5000));
    }

    [Test]
    public async Task T2_F5_03_SilentWav_CleanExitNoHang()
    {
        byte[] silent = WavTestFixture.BuildSilentPcmWav(durationSeconds: 3);
        string silentPath = Path.Combine(_scratchDir, "silent_3s.wav");
        await File.WriteAllBytesAsync(silentPath, silent);

        var sw = Stopwatch.StartNew();
        var res = await VoiceTranscriptionService.TranscribeAsync(silentPath);
        sw.Stop();

        Assert.That(res.Success, Is.False);
        Assert.That(res.ErrorMessage, Is.Not.Empty);
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(12000));
    }

    [Test]
    public async Task T2_F5_04_CancellationTokenMidTranscription_KillsChildProcessAndDeletesTempWav()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        string wavPath = Path.Combine(_scratchDir, "cancel_target.wav");
        await File.WriteAllBytesAsync(wavPath, speechWav);

        string sttDir = VoiceTranscriptionService.GetTempSttDirectory();
        var tempBefore = Directory.Exists(sttDir)
            ? Directory.GetFiles(sttDir, "wx_stt_*").ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var psBefore = ProcessTreeHelper.GetDirectChildProcessIds(Environment.ProcessId, "powershell").ToHashSet();

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var sw = Stopwatch.StartNew();
        var res = await VoiceTranscriptionService.TranscribeAsync(wavPath, cts.Token);
        sw.Stop();

        Assert.That(res.Success, Is.False);
        Assert.That(res.ErrorMessage, Is.EqualTo("已取消语音转文字。"));
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(4000));

        var survivingPs = await ProcessTreeHelper.WaitForDirectChildrenExitAsync(
            Environment.ProcessId, "powershell", TimeSpan.FromMilliseconds(1500), psBefore);
        Assert.That(survivingPs, Is.Empty, "Spawned child powershell.exe process was not terminated on cancellation");

        List<string> tempAfter = [];
        var deleteDeadline = DateTimeOffset.UtcNow.AddMilliseconds(1000);
        while (true)
        {
            tempAfter = Directory.Exists(sttDir)
                ? Directory.GetFiles(sttDir, "wx_stt_*")
                    .Where(p => !tempBefore.Contains(p))
                    .ToList()
                : [];
            if (tempAfter.Count == 0 || DateTimeOffset.UtcNow >= deleteDeadline)
            {
                break;
            }
            await Task.Delay(25);
        }
        Assert.That(tempAfter, Is.Empty, "Temp wx_stt_* file leaked in GetTempSttDirectory() after cancellation");
    }

    [Test]
    public async Task T2_F5_05_ChatPageSharedHelper_PersistenceFailurePropagated()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        string wavPath = Path.Combine(_scratchDir, "persist_fail.wav");
        await File.WriteAllBytesAsync(wavPath, speechWav);

        var bubble = new ChatBubbleItem
        {
            Id = 77,
            AudioUrl = wavPath,
            Content = "🎤 [语音 4\"]"
        };

        string status = await ChatPageSharedHelper.TranscribeVoiceBubbleAsync(
            bubble,
            _ => Task.FromResult((false, "磁盘已满")));

        Assert.That(status, Is.EqualTo("已识别文字，但本地持久化保存失败：磁盘已满"));
        Assert.That(VoiceTranscriptionService.HasSavedTranscript(bubble.Content), Is.True);
    }

    [Test]
    public void T2_F5_06_TryExtractAndMergeTranscript_MalformedAndOverwrite()
    {
        Assert.That(VoiceTranscriptionService.TryExtractTranscript(null), Is.EqualTo(string.Empty));
        Assert.That(VoiceTranscriptionService.TryExtractTranscript("普通文本"), Is.EqualTo(string.Empty));
        Assert.That(VoiceTranscriptionService.HasSavedTranscript("🎤 [语音 5\"]"), Is.False);

        string overwritten = VoiceTranscriptionService.MergeTranscriptIntoContent("🎤 [语音 5\"]\n旧结果", "  新结果  ");
        Assert.That(overwritten, Is.EqualTo("🎤 [语音 5\"]\n新结果"));
    }

    [Test]
    public async Task T2_F6_07_ImOutboundService_CancellationAndWeComBoundary()
    {
        var outbound = new ImOutboundService();
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();

        var (acquired, result) = await outbound.TryRunExclusiveDesktopRpaAsync(
            mutatesWeChatUi: false,
            _ => Task.FromResult(123),
            cancelledCts.Token);
        Assert.That(acquired, Is.False);
        Assert.That(result, Is.EqualTo(0));
        Assert.That(outbound.IsDesktopRpaBusy, Is.False);

        // Subsequent non-cancelled call acquires normally (no leaked semaphore / deadlock)
        var (recovered, val) = await outbound.TryRunExclusiveDesktopRpaAsync(false, _ => Task.FromResult(456));
        Assert.That(recovered, Is.True);
        Assert.That(val, Is.EqualTo(456));
        Assert.That(outbound.IsDesktopRpaBusy, Is.False);

        using var wcDb = new WeComDbFixture(_scratchDir);
        string convId = wcDb.AddExternalCustomer("wm_bound", "边界客户");
        long mid = wcDb.InsertTextMessage(convId, "wm_bound", "仅一条");
        using var reader = wcDb.OpenReader();
        Assert.That(reader.ReadMessagesAfter(mid), Is.Empty);
        Assert.That(reader.BuildSingleConversationId("wm_bound"), Is.EqualTo(convId));
    }

    [Test]
    public async Task T2_F7_04_ProtocolZeroCustomWireFields_ClientAndServerFrames()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t2-f7-04");
        var auth = await ws.ExpectAuthAsync();
        Assert.That(auth.Success, Is.True);

        byte[] ping = ZhimeiImProtocol.BuildPing("wxid_self_agent", auth.ConnectorId, auth.ThirdAccountId);
        ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(ping).RootElement, "ping");
        await ws.SendBytesAsync(ping);
        using var pong = await ws.ExpectFrameTypeAsync("pong");
        Assert.That(pong.RootElement.GetProperty("type").GetString(), Is.EqualTo("pong"));

        await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_cust1", "person", "text", "协议校验");
        using var dl = await ws.ExpectFrameTypeAsync("message");
        ProtocolSchemaValidator.AssertValidWsEnvelope(dl.RootElement, "message");
    }

    [Test]
    public void T2_F7_05_RepoArtifactHygiene_NoTrackedBuildOrDataOutputs()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        Tier1FeatureTests.AssertGitCleanForPaths(repoRoot,
        [
            "doc/接口文档.md",
            "doc/智美AI微信连接器_开发现状与任务说明.md",
            "doc/需求介绍.png"
        ]);

        var (code, stdout, stderr) = Tier1FeatureTests.RunGit(repoRoot, "ls-files Server/bin Server/data Client/bin Client/obj");
        Assert.That(code, Is.EqualTo(0), stderr);
        Assert.That(stdout.Trim(), Is.Empty, "Build/data artifacts must not be tracked in git index: " + stdout);
    }
}
