using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Client.Models;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Client.Services.ZhimeiConnector;
using ClientE2E.Tests.Helpers;
using NUnit.Framework;

namespace ClientE2E.Tests;

[TestFixture]
public sealed class Tier1FeatureTests
{
    // Minimal 1x1 PNG (67 bytes, >= 32 bytes required by WeChat4MediaDecoder.TryResolveSessionImage)
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private string _scratchDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _scratchDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "t1_scratch", Guid.NewGuid().ToString("N"));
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
    public async Task T1_F1_01_FirstAttemptDownlink_WatermarkMatcherAndLiveWsReceipt()
    {
        await using var server = await ServerHarness.StartAsync();
        var orgRes = await ZhimeiLicenseClient.VerifyOrgAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026");
        Assert.That(orgRes.Success, Is.True, orgRes.Message);

        var bindRes = await ZhimeiLicenseClient.BindAsync(
            server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试号", "");
        Assert.That(bindRes.Success, Is.True, bindRes.Message);

        await using var ws = await server.ConnectWsAsync(bindRes.ThirdAccountId, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f1-01");
        var auth = await ws.ExpectAuthAsync();
        Assert.That(auth.Success, Is.True, auth.Message);

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust1", "客户1");
        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var readerPre = db.OpenReader())
        {
            wm = readerPre.GetSessionDeliveryWatermark("wxid_cust1");
            Assert.That(wm.DbReady, Is.True);
        }

        var (sendStatus, sendJson) = await server.AdminSendAsync(
            "LIC_WX_DEMO_0001", "wxid_cust1", "person", "text", "不是打回来叫你改吗");
        Assert.That(sendStatus, Is.EqualTo(HttpStatusCode.OK));
        string downlinkMsgId = sendJson.RootElement.GetProperty("message_id").GetString()!;

        using var dlFrame = await ws.ExpectFrameTypeAsync("message");
        var parsed = ZhimeiImProtocol.TryParseDownlinkMessage(dlFrame.RootElement, dlFrame.RootElement.GetRawText());
        Assert.That(parsed, Is.Not.Null);
        Assert.That(parsed!.Content, Is.EqualTo("不是打回来叫你改吗"));

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_cust1", "wxid_self_agent", "不是打回来叫你改吗", localType: 1, serverId: 0, localId: 101, createTime: ts);

        using (var readerPost = db.OpenReader())
        {
            var msgs = readerPost.ReadMessages("wxid_cust1");
            Assert.That(msgs, Has.Count.EqualTo(1));
            Assert.That(msgs[0].ExternalId, Is.EqualTo($"wx4:l:0:101:{ts}"));
            Assert.That(msgs[0].IsOutgoing, Is.True);

            var matches = readerPost.TryFindRecentOutgoingMessageMatches("wxid_cust1", "不是打回来叫你改吗", ts - 5, expectedMediaBaseType: 0, watermark: wm);
            Assert.That(matches, Has.Count.EqualTo(1));
            Assert.That(matches[0].Shard, Is.EqualTo(0));
            Assert.That(matches[0].LocalId, Is.EqualTo(101));
        }

        byte[] receipt = ZhimeiImProtocol.BuildDownlinkReceipt(parsed.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId);
        ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(receipt).RootElement, "message_connector_sent");
        await ws.SendBytesAsync(receipt);

        using var sentMsg = await server.WaitForMessageStatusAsync(downlinkMsgId, "sent");
        Assert.That(sentMsg.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));
    }

    [Test]
    public void T1_F1_02_Wx4LocalToServerIdTransition_PreservesRowIdentity()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust2", "客户2");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_cust2", "wxid_self_agent", "你好", localType: 1, serverId: 0, localId: 102, createTime: ts);

        using (var r1 = db.OpenReader())
        {
            var m1 = r1.ReadMessages("wxid_cust2");
            Assert.That(m1, Has.Count.EqualTo(1));
            Assert.That(m1[0].ExternalId, Is.EqualTo($"wx4:l:0:102:{ts}"));
            Assert.That(m1[0].Shard, Is.EqualTo(0));
            Assert.That(m1[0].LocalId, Is.EqualTo(102));
        }

        db.UpdateMessageServerId("wxid_cust2", localId: 102, newServerId: 9000102);

        using (var r2 = db.OpenReader())
        {
            var m2 = r2.ReadMessages("wxid_cust2");
            Assert.That(m2, Has.Count.EqualTo(1));
            Assert.That(m2[0].ExternalId, Is.EqualTo("wx4:s:9000102"));
            Assert.That(m2[0].Shard, Is.EqualTo(0));
            Assert.That(m2[0].LocalId, Is.EqualTo(102));
        }
    }

    [Test]
    public async Task T1_F1_03_RetrySucceededDownlink_WatermarkBindsRetryRowAndRetryCount()
    {
        await using var server = await ServerHarness.StartAsync();
        var bindRes = await ZhimeiLicenseClient.BindAsync(
            server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试号", "");
        Assert.That(bindRes.Success, Is.True, bindRes.Message);

        await using var ws = await server.ConnectWsAsync(bindRes.ThirdAccountId, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f1-03");
        var auth = await ws.ExpectAuthAsync();
        Assert.That(auth.Success, Is.True);

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust3", "客户3");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_cust3", "wxid_self_agent", "历史记录", localType: 1, serverId: 9000100, localId: 100, sortSeq: 900, createTime: ts - 30);

        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var rPre = db.OpenReader())
        {
            wm = rPre.GetSessionDeliveryWatermark("wxid_cust3");
            Assert.That(wm.MaxLocalId, Is.EqualTo(100));
        }

        var (sendStatus, sendJson) = await server.AdminSendAsync(
            "LIC_WX_DEMO_0001", "wxid_cust3", "person", "text", "你吃饭了吗");
        Assert.That(sendStatus, Is.EqualTo(HttpStatusCode.OK));
        string downlinkMsgId = sendJson.RootElement.GetProperty("message_id").GetString()!;

        using var dl1 = await ws.ExpectFrameTypeAsync("message");
        var p1 = ZhimeiImProtocol.TryParseDownlinkMessage(dl1.RootElement, dl1.RootElement.GetRawText())!;
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p1.OriginalMessageId, false, "attempt1_timeout", auth.ConnectorId, auth.ThirdAccountId));
        using var retryingRec = await server.WaitForMessageStatusAsync(downlinkMsgId, "retrying");
        Assert.That(retryingRec.RootElement.GetProperty("status").GetString(), Is.EqualTo("retrying"));

        // Server auto-retries in ~2s with _r1_ dispatch ID and retry_count=1
        using var dl2 = await ws.ExpectFrameTypeAsync("message", TimeSpan.FromSeconds(6));
        var p2 = ZhimeiImProtocol.TryParseDownlinkMessage(dl2.RootElement, dl2.RootElement.GetRawText())!;
        Assert.That(p2.OriginalMessageId, Does.Contain("_r1_"));
        Assert.That(p2.OriginalMessageId, Is.Not.EqualTo(p1.OriginalMessageId));

        long retryTs = ts + 8;
        db.InsertMessage("wxid_cust3", "wxid_self_agent", "你吃饭了吗", localType: 1, serverId: 9000103, localId: 103, sortSeq: 1003, createTime: retryTs);

        using (var rPost = db.OpenReader())
        {
            var matches = rPost.TryFindRecentOutgoingMessageMatches("wxid_cust3", "你吃饭了吗", ts, expectedMediaBaseType: 0, watermark: wm);
            Assert.That(matches, Has.Count.EqualTo(1));
            Assert.That(matches[0].Shard, Is.EqualTo(0));
            Assert.That(matches[0].LocalId, Is.EqualTo(103));
        }

        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p2.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        using var sentRec = await server.WaitForMessageStatusAsync(downlinkMsgId, "sent");
        Assert.That(sentRec.RootElement.GetProperty("retry_count").GetInt32(), Is.EqualTo(1));
    }

    [Test]
    public void T1_F1_04_DelayedWalFlush_PreservesRowIdentityAcrossCreateTimeShift()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust4", "延迟落盘客户");
        long t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var r0 = db.OpenReader())
        {
            wm = r0.GetSessionDeliveryWatermark("wxid_cust4");
        }

        db.InsertMessage("wxid_cust4", "wxid_self_agent", "行", localType: 1, serverId: 0, localId: 104, sortSeq: 1004, createTime: t0);
        using (var r1 = db.OpenReader())
        {
            var m1 = r1.ReadMessages("wxid_cust4").Single();
            Assert.That(m1.ExternalId, Is.EqualTo($"wx4:l:0:104:{t0}"));
            var matched = r1.TryFindRecentOutgoingMessageMatches("wxid_cust4", "行", t0 - 5, expectedMediaBaseType: 0, watermark: wm);
            Assert.That(matched, Has.Count.EqualTo(1));
            Assert.That(matched[0].Shard, Is.EqualTo(0));
            Assert.That(matched[0].LocalId, Is.EqualTo(104));
        }

        // Simulate +60s WAL flush updating server_id and create_time in-place
        db.UpdateMessageServerId("wxid_cust4", localId: 104, newServerId: 9000104, newCreateTime: t0 + 60);
        using (var r2 = db.OpenReader())
        {
            var m2 = r2.ReadMessages("wxid_cust4").Single();
            Assert.That(m2.ExternalId, Is.EqualTo("wx4:s:9000104"));
            Assert.That(m2.Shard, Is.EqualTo(0));
            Assert.That(m2.LocalId, Is.EqualTo(104));

            var bySvr = r2.FindMessageByServerId("wxid_cust4", "9000104");
            Assert.That(bySvr, Is.Not.Null);
            Assert.That(bySvr!.LocalId, Is.EqualTo(104));
            Assert.That(bySvr.Shard, Is.EqualTo(0));
        }
    }

    [Test]
    public void T1_F1_05_WeChatEmojiNormalization_BracketsToUnicode()
    {
        Assert.That(WeChat4EmojiMap.FormatWeChatFaces("好的[微笑]"), Is.EqualTo("好的🙂"));
        Assert.That(WeChat4EmojiMap.FormatWeChatFaces("[捂脸]谢谢[玫瑰]"), Is.EqualTo("🤦谢谢🌹"));

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_emoji", "表情客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_emoji", "wxid_self_agent", "好的[微笑]", localType: 1, serverId: 9000105, localId: 105, createTime: ts);

        using var reader = db.OpenReader();
        var msgs = reader.ReadMessages("wxid_emoji");
        Assert.That(msgs, Has.Count.EqualTo(1));
        Assert.That(msgs[0].Content, Is.EqualTo("好的🙂"));
        Assert.That(msgs[0].LocalId, Is.EqualTo(105));
    }

    [Test]
    public async Task T1_F1_06_GroupChatAtMention_ProtocolWatermarkAndReaderContract()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f1-06");
        var auth = await ws.ExpectAuthAsync();
        Assert.That(auth.Success, Is.True);

        var (st, sendJson) = await server.AdminSendAsync(
            "LIC_WX_DEMO_0001", "12345@chatroom", "group", "text", "@张三 请查收", new[] { "wxid_zhangsan" });
        Assert.That(st, Is.EqualTo(HttpStatusCode.OK));
        string dlId = sendJson.RootElement.GetProperty("message_id").GetString()!;

        using var dlFrame = await ws.ExpectFrameTypeAsync("message");
        ProtocolSchemaValidator.AssertValidWsEnvelope(dlFrame.RootElement, "message");
        var parsed = ZhimeiImProtocol.TryParseDownlinkMessage(dlFrame.RootElement, dlFrame.RootElement.GetRawText());
        Assert.That(parsed, Is.Not.Null);
        Assert.That(parsed!.TargetType, Is.EqualTo("group"));
        Assert.That(parsed.AtList, Is.EqualTo(new[] { "wxid_zhangsan" }));

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("12345@chatroom", "测试群", isGroup: true);
        db.AddContact("wxid_zhangsan", "张三", isGroup: false);

        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var rPre = db.OpenReader())
        {
            wm = rPre.GetSessionDeliveryWatermark("12345@chatroom");
        }

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage(
            "12345@chatroom",
            "wxid_self_agent",
            "@张三 请查收",
            localType: 1,
            serverId: 9000106,
            localId: 106,
            createTime: ts,
            sourceXml: "<msgsource><atuserlist>wxid_zhangsan</atuserlist></msgsource>");

        using (var reader = db.OpenReader())
        {
            var msgs = reader.ReadMessages("12345@chatroom");
            Assert.That(msgs, Has.Count.EqualTo(1));
            Assert.That(msgs[0].IsOutgoing, Is.True);
            Assert.That(msgs[0].AtUsernames, Contains.Item("wxid_zhangsan"));

            var matches = reader.TryFindRecentOutgoingMessageMatches("12345@chatroom", "@张三 请查收", ts - 5, expectedMediaBaseType: 0, watermark: wm);
            Assert.That(matches, Has.Count.EqualTo(1));
            Assert.That(matches[0].LocalId, Is.EqualTo(106));
        }

        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(parsed.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        using var sentRec = await server.WaitForMessageStatusAsync(dlId, "sent");
        Assert.That(sentRec.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));
    }

    [Test]
    public async Task T1_F2_01_PhoneSentDistinctText_ReportsUpstreamAndAcked()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f2-01");
        var auth = await ws.ExpectAuthAsync();
        Assert.That(auth.Success, Is.True);

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust1", "客户1");
        db.InsertMessage("wxid_cust1", "wxid_self_agent", "手机发来的消息", localType: 1, serverId: 9000201, localId: 201);

        using var reader = db.OpenReader();
        var msg = reader.ReadMessages("wxid_cust1").Single();
        Assert.That(msg.IsOutgoing, Is.True);
        Assert.That(msg.ExternalId, Is.EqualTo("wx4:s:9000201"));

        byte[] upFrame = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_cust1", "person", msg.Content, "text", msg.ExternalId, "user", db.SelfWxid, null,
            msg.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
        ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(upFrame).RootElement, "message");
        await ws.SendBytesAsync(upFrame);

        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9000201"));

        using var summary = await server.GetSummaryAsync();
        var stored = summary.RootElement.GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("content").GetString() == "手机发来的消息");
        Assert.That(stored.GetProperty("direction").GetString(), Is.EqualTo("uplink"));
        Assert.That(stored.GetProperty("sender_type").GetString(), Is.EqualTo("user"));
    }

    [Test]
    public async Task T1_F2_02_IdenticalTextPhoneSentAfterDownlink_DistinctRowIdentity()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f2-02");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust1", "客户1");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_cust1", "wxid_self_agent", "吃啥", localType: 1, serverId: 9000202, localId: 202, sortSeq: 2002, createTime: ts);

        WeChat4Reader.WeChat4DeliveryWatermark wmAfterDownlink;
        using (var r1 = db.OpenReader())
        {
            wmAfterDownlink = r1.GetSessionDeliveryWatermark("wxid_cust1");
        }

        // Phone sends identical text 1s later -> distinct (Shard=0, LocalId=203)
        db.InsertMessage("wxid_cust1", "wxid_self_agent", "吃啥", localType: 1, serverId: 9000203, localId: 203, sortSeq: 2003, createTime: ts + 1);
        using var r2 = db.OpenReader();
        var all = r2.ReadMessages("wxid_cust1");
        Assert.That(all, Has.Count.EqualTo(2));
        Assert.That(all[0].LocalId, Is.EqualTo(202));
        Assert.That(all[1].LocalId, Is.EqualTo(203));
        Assert.That(r2.TryFindRecentOutgoingMessageMatches("wxid_cust1", "吃啥", ts, expectedMediaBaseType: 0, watermark: wmAfterDownlink).Count > 0, Is.True);

        byte[] phoneUp = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_cust1", "person", all[1].Content, "text", all[1].ExternalId, "user", db.SelfWxid, null,
            all[1].SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
        await ws.SendBytesAsync(phoneUp);
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9000203"));
    }

    [Test]
    public async Task T1_F2_03_PhoneSentLocalToServerIdTransition_PreservesIdentityAndWatermark()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f2-03");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust_l2s", "手机同步客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_cust_l2s", "wxid_self_agent", "手机先发后回填", localType: 1, serverId: 0, localId: 204, sortSeq: 2004, createTime: ts);

        using (var r1 = db.OpenReader())
        {
            var m1 = r1.ReadMessages("wxid_cust_l2s").Single();
            Assert.That(m1.ExternalId, Is.EqualTo($"wx4:l:0:204:{ts}"));
            Assert.That(m1.Shard, Is.EqualTo(0));
            Assert.That(m1.LocalId, Is.EqualTo(204));

            byte[] up = ZhimeiImProtocol.BuildUpstreamMessage(
                "wxid_cust_l2s", "person", m1.Content, "text", m1.ExternalId, "user", db.SelfWxid, null,
                m1.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
            await ws.SendBytesAsync(up);
            using var ack = await ws.ExpectFrameTypeAsync("message_sent");
            Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo(m1.ExternalId));
        }

        // In-place server_id assignment on local_id=204 preserves (Shard=0, LocalId=204)
        db.UpdateMessageServerId("wxid_cust_l2s", 204, 9000204);
        WeChat4Reader.WeChat4DeliveryWatermark wmAfter204;
        using (var r2 = db.OpenReader())
        {
            var m2 = r2.ReadMessages("wxid_cust_l2s").Single();
            Assert.That(m2.ExternalId, Is.EqualTo("wx4:s:9000204"));
            Assert.That(m2.Shard, Is.EqualTo(0));
            Assert.That(m2.LocalId, Is.EqualTo(204));
            wmAfter204 = r2.GetSessionDeliveryWatermark("wxid_cust_l2s");
        }

        // A genuinely newer row (local_id=205) is still distinct after wmAfter204
        db.InsertMessage("wxid_cust_l2s", "wxid_self_agent", "手机先发后回填", localType: 1, serverId: 9000205, localId: 205, sortSeq: 2005, createTime: ts + 2);
        using (var r3 = db.OpenReader())
        {
            var nextMatches = r3.TryFindRecentOutgoingMessageMatches("wxid_cust_l2s", "手机先发后回填", ts, expectedMediaBaseType: 0, watermark: wmAfter204);
            Assert.That(nextMatches, Has.Count.EqualTo(1));
            Assert.That(nextMatches[0].LocalId, Is.EqualTo(205));
        }
    }

    [Test]
    public async Task T1_F2_04_GroupPhoneSelfSent_UpstreamSync()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f2-04");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("998877@chatroom", "客户服务群", isGroup: true);
        db.InsertMessage("998877@chatroom", "wxid_self_agent", "群里手机补充说明", localType: 1, serverId: 9000204, localId: 204);

        using var reader = db.OpenReader();
        var msg = reader.ReadMessages("998877@chatroom").Single();
        Assert.That(msg.IsOutgoing, Is.True);

        byte[] upFrame = ZhimeiImProtocol.BuildUpstreamMessage(
            "998877@chatroom", "group", msg.Content, "text", msg.ExternalId, "user", db.SelfWxid, null,
            msg.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
        ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(upFrame).RootElement, "message");
        await ws.SendBytesAsync(upFrame);

        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("status").GetString(), Is.EqualTo("sent"));
    }

    [Test]
    public async Task T1_F2_05_SequentialIdenticalPhoneMessages_AllReported()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f2-05");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust1", "客户1");
        for (int i = 0; i < 3; i++)
        {
            db.InsertMessage("wxid_cust1", "wxid_self_agent", "收到", localType: 1, serverId: 9000205 + i, localId: 205 + i);
        }

        using var reader = db.OpenReader();
        var msgs = reader.ReadMessages("wxid_cust1");
        Assert.That(msgs, Has.Count.EqualTo(3));

        foreach (var m in msgs)
        {
            byte[] frame = ZhimeiImProtocol.BuildUpstreamMessage(
                "wxid_cust1", "person", m.Content, "text", m.ExternalId, "user", db.SelfWxid, null,
                m.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
            await ws.SendBytesAsync(frame);
            using var ack = await ws.ExpectFrameTypeAsync("message_sent");
            Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo(m.ExternalId));
        }

        using var summary = await server.GetSummaryAsync();
        int count = summary.RootElement.GetProperty("messages").EnumerateArray()
            .Count(m => m.GetProperty("content").GetString() == "收到" && m.GetProperty("sender_type").GetString() == "user");
        Assert.That(count, Is.EqualTo(3));
    }

    [Test]
    public async Task T1_F3_01_PersonalWeChatImage_MatcherDatDecodeAndDownlinkReceipt()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f3-01");
        var auth = await ws.ExpectAuthAsync();

        var imgUp = await server.UploadFileAsync(MinimalPngBytes, "img1.png", "image/png");
        Assert.That(imgUp.Success, Is.True);

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_img1", "图片客户");
        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var rPre = db.OpenReader())
        {
            wm = rPre.GetSessionDeliveryWatermark("wxid_img1");
        }

        var (st, sendJson) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_img1", "person", "image", imgUp.FileUrl);
        Assert.That(st, Is.EqualTo(HttpStatusCode.OK));
        string dlId = sendJson.RootElement.GetProperty("message_id").GetString()!;

        using var dl = await ws.ExpectFrameTypeAsync("message");
        var parsed = ZhimeiImProtocol.TryParseDownlinkMessage(dl.RootElement, dl.RootElement.GetRawText())!;
        Assert.That(parsed.ContentType, Is.EqualTo("image"));

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        const string imgMd5 = "0123456789abcdef0123456789abcdef";
        db.InsertImageMessage("wxid_img1", "wxid_self_agent", imgMd5, MinimalPngBytes, serverId: 0, localId: 301, createTime: ts);

        using (var rMid = db.OpenReader())
        {
            var m = rMid.ReadMessages("wxid_img1").Single();
            Assert.That(m.Kind, Is.EqualTo("image"));
            Assert.That(m.ExternalId, Is.EqualTo($"wx4:l:0:301:{ts}"));
            var matches = rMid.TryFindRecentOutgoingMessageMatches("wxid_img1", null, ts - 5, expectedMediaBaseType: 3, watermark: wm);
            Assert.That(matches, Has.Count.EqualTo(1));
            Assert.That(matches[0].LocalId, Is.EqualTo(301));

            byte[]? resolvedBytes = rMid.TryResolveMessageImageBytes("wxid_img1", m);
            Assert.That(resolvedBytes, Is.EqualTo(MinimalPngBytes));
        }

        db.UpdateMessageServerId("wxid_img1", 301, 9000301);
        using (var rPost = db.OpenReader())
        {
            var m2 = rPost.ReadMessages("wxid_img1").Single();
            Assert.That(m2.ExternalId, Is.EqualTo("wx4:s:9000301"));
            Assert.That(m2.LocalId, Is.EqualTo(301));
        }

        // Also verify XOR-encoded .dat decoding via WeChat4MediaDecoder.DecodeDat
        byte[] xorDat = MinimalPngBytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
        byte[]? decodedDat = WeChat4MediaDecoder.DecodeDat(xorDat);
        Assert.That(decodedDat, Is.EqualTo(MinimalPngBytes));

        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(parsed.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        using var sent = await server.WaitForMessageStatusAsync(dlId, "sent");
        Assert.That(sent.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));
    }

    [Test]
    public async Task T1_F3_02_PersonalWeChatFileAndVideo_MatcherAndAssetResolution()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f3-02");
        var auth = await ws.ExpectAuthAsync();

        byte[] docPayload = "报价单PDF内容"u8.ToArray();
        byte[] mp4Payload = [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2'];
        var fileUp = await server.UploadFileAsync(docPayload, "quote.pdf", "application/pdf");
        var vidUp = await server.UploadFileAsync(mp4Payload, "demo.mp4", "video/mp4");
        Assert.That(fileUp.Success && vidUp.Success, Is.True);

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_fv", "文件视频客户");
        WeChat4Reader.WeChat4DeliveryWatermark wm0;
        using (var r0 = db.OpenReader()) wm0 = r0.GetSessionDeliveryWatermark("wxid_fv");

        var (_, sFile) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_fv", "person", "file", fileUp.FileUrl);
        string fileDlId = sFile.RootElement.GetProperty("message_id").GetString()!;
        using var dlFile = await ws.ExpectFrameTypeAsync("message");
        var pFile = ZhimeiImProtocol.TryParseDownlinkMessage(dlFile.RootElement, dlFile.RootElement.GetRawText())!;

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertFileMessage("wxid_fv", "wxid_self_agent", "quote.pdf", docPayload.Length, docPayload, serverId: 9000302, localId: 302, sortSeq: 3002, createTime: ts);

        WeChat4Reader.WeChat4DeliveryWatermark wm1;
        using (var r1 = db.OpenReader())
        {
            var fileMatches = r1.TryFindRecentOutgoingMessageMatches("wxid_fv", null, ts - 5, expectedMediaBaseType: 49, watermark: wm0);
            Assert.That(fileMatches, Has.Count.EqualTo(1));
            Assert.That(fileMatches[0].LocalId, Is.EqualTo(302));

            var fileMsg = r1.ReadMessages("wxid_fv").Single();
            Assert.That(fileMsg.Kind, Is.EqualTo("file"));
            Assert.That(fileMsg.Content, Does.Contain("quote.pdf"));
            Assert.That(fileMsg.MediaHints, Contains.Item("quote.pdf"));
            string? resolvedFile = r1.TryResolveMessageFilePath(fileMsg);
            Assert.That(resolvedFile, Is.Not.Null.And.EndsWith("quote.pdf"));
            wm1 = r1.GetSessionDeliveryWatermark("wxid_fv");
        }
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(pFile.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        await server.WaitForMessageStatusAsync(fileDlId, "sent");

        var (_, sVid) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_fv", "person", "video", vidUp.FileUrl);
        string vidDlId = sVid.RootElement.GetProperty("message_id").GetString()!;
        using var dlVid = await ws.ExpectFrameTypeAsync("message");
        var pVid = ZhimeiImProtocol.TryParseDownlinkMessage(dlVid.RootElement, dlVid.RootElement.GetRawText())!;

        const string vidMd5 = "fedcba9876543210fedcba9876543210";
        db.InsertVideoMessage("wxid_fv", "wxid_self_agent", vidMd5, playLengthSeconds: 6, coverBytes: MinimalPngBytes, mp4Bytes: mp4Payload, serverId: 9000303, localId: 303, sortSeq: 3003, createTime: ts + 1);
        using (var r2 = db.OpenReader())
        {
            var vidMatches = r2.TryFindRecentOutgoingMessageMatches("wxid_fv", null, ts - 5, expectedMediaBaseType: 43, watermark: wm1);
            Assert.That(vidMatches, Has.Count.EqualTo(1));
            Assert.That(vidMatches[0].LocalId, Is.EqualTo(303));

            var vidMsg = r2.ReadMessages("wxid_fv").Last();
            Assert.That(vidMsg.Kind, Is.EqualTo("video"));
            var (cover, mp4Path) = r2.TryResolveVideoAssets(vidMsg);
            Assert.That(cover, Is.EqualTo(MinimalPngBytes));
            Assert.That(mp4Path, Is.Not.Null.And.EndsWith($"{vidMd5}.mp4"));
        }
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(pVid.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        await server.WaitForMessageStatusAsync(vidDlId, "sent");
    }

    [Test]
    public void T1_F3_03_PersonalWeChatNativeVoice_MultiChunkMatchAndSilkDecode()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        byte[] silkBytes = WavTestFixture.EncodeWavToSilkV3(speechWav, includeTencentPrefixByte: true);

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_voice1", "语音客户");
        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var r0 = db.OpenReader()) wm = r0.GetSessionDeliveryWatermark("wxid_voice1");

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_voice1", "wxid_self_agent", "<msg><voicemsg voicelength=\"3000\" /></msg>", localType: 34, serverId: 9000303, localId: 303, sortSeq: 3003, createTime: ts);
        db.InsertMessage("wxid_voice1", "wxid_self_agent", "<msg><voicemsg voicelength=\"2000\" /></msg>", localType: 34, serverId: 9000304, localId: 304, sortSeq: 3004, createTime: ts + 1);
        db.InsertVoiceInfo("wxid_voice1", 9000303, silkBytes);

        using var reader = db.OpenReader();
        var voiceMatches = reader.TryFindRecentOutgoingMessageMatches("wxid_voice1", null, ts - 5, expectedMediaBaseType: 34, watermark: wm);
        Assert.That(voiceMatches.Select(m => m.LocalId), Is.EqualTo(new long[] { 303, 304 }));

        var msgs = reader.ReadMessages("wxid_voice1");
        Assert.That(msgs, Has.Count.EqualTo(2));
        Assert.That(msgs[0].Kind, Is.EqualTo("voice"));

        byte[]? decodedWav = reader.TryResolveVoiceWavBytes("wxid_voice1", msgs[0]);
        Assert.That(decodedWav, Is.Not.Null);
        WavTestFixture.AssertStandardPcmWavHeader(decodedWav!, expectedSampleRate: 24000, expectedChannels: 1, expectedBits: 16);
    }

    [Test]
    public void T1_F3_04_PersonalWeChatVoiceToFileFallback_WildcardMediaMatch()
    {
        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_vfallback", "语音降级客户");
        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var r0 = db.OpenReader()) wm = r0.GetSessionDeliveryWatermark("wxid_vfallback");

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertFileMessage("wxid_vfallback", "wxid_self_agent", "voice_fallback.wav", 4096, serverId: 9000305, localId: 305, sortSeq: 3005, createTime: ts);

        using var reader = db.OpenReader();
        // Native voice type 34 won't match a fallback file (49), while wildcard -1 matches both 34 and 49/11002
        Assert.That(reader.TryFindRecentOutgoingMessageMatches("wxid_vfallback", null, ts - 5, expectedMediaBaseType: 34, watermark: wm), Is.Empty);
        var fallbackMatches = reader.TryFindRecentOutgoingMessageMatches("wxid_vfallback", null, ts - 5, expectedMediaBaseType: -1, watermark: wm);
        Assert.That(fallbackMatches, Has.Count.EqualTo(1));
        Assert.That(fallbackMatches[0].LocalId, Is.EqualTo(305));
    }

    [Test]
    public async Task T1_F3_05_WeComReaderAndCrossPlatformWs_TextAndImage()
    {
        using var wcDb = new WeComDbFixture(_scratchDir);
        string convId = wcDb.AddExternalCustomer("wm_ext_01", "企微客户甲");
        long m1 = wcDb.InsertTextMessage(convId, "wm_ext_01", "企微咨询消息", serverId: 7001);

        using (var wcReader = wcDb.OpenReader())
        {
            Assert.That(wcReader.GetLatestMessageId(), Is.EqualTo(m1));
            var afterZero = wcReader.ReadMessagesAfter(0);
            Assert.That(afterZero, Has.Count.EqualTo(1));
            Assert.That(afterZero[0].MessageId, Is.EqualTo(m1));
            Assert.That(afterZero[0].Content, Is.EqualTo("企微咨询消息"));
            Assert.That(afterZero[0].IsOutgoing, Is.False);
            Assert.That(wcReader.ReadMessagesAfter(m1), Is.Empty);
        }

        await using var server = await ServerHarness.StartAsync();
        var bindRes = await ZhimeiLicenseClient.BindAsync(
            server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WC_DEMO_0002", "wechat_work", wcDb.AccountId, "企微客服", "");
        Assert.That(bindRes.Success, Is.True, bindRes.Message);

        await using var ws = await server.ConnectWsAsync(bindRes.ThirdAccountId, "LIC_WC_DEMO_0002", wcDb.AccountId, "wechat_work", "inst-t1-f3-05");
        var auth = await ws.ExpectAuthAsync();
        Assert.That(auth.Success, Is.True);
        Assert.That(auth.Platform, Is.EqualTo("wechat_work"));

        var imgUp = await server.UploadFileAsync(MinimalPngBytes, "wecom_pic.png", "image/png");
        Assert.That(imgUp.Success, Is.True);

        var (stText, sendTextJson) = await server.AdminSendAsync("LIC_WC_DEMO_0002", "wm_ext_01", "person", "text", "企微下行回复");
        Assert.That(stText, Is.EqualTo(HttpStatusCode.OK));
        string dlTextId = sendTextJson.RootElement.GetProperty("message_id").GetString()!;

        using (var dlText = await ws.ExpectFrameTypeAsync("message"))
        {
            var pText = ZhimeiImProtocol.TryParseDownlinkMessage(dlText.RootElement, dlText.RootElement.GetRawText())!;
            Assert.That(pText.Content, Is.EqualTo("企微下行回复"));
            long mText = wcDb.InsertTextMessage(convId, wcDb.AccountId, "企微下行回复", serverId: 7002);
            using (var wcReader2 = wcDb.OpenReader())
            {
                Assert.That(wcReader2.HasRecentOutgoingMessageMatching(convId, "企微下行回复", 0, minExclusiveMessageId: m1), Is.True);
            }
            await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(pText.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
            await server.WaitForMessageStatusAsync(dlTextId, "sent");

            var (stImg, sendImgJson) = await server.AdminSendAsync("LIC_WC_DEMO_0002", "wm_ext_01", "person", "image", imgUp.FileUrl);
            Assert.That(stImg, Is.EqualTo(HttpStatusCode.OK));
            string dlImgId = sendImgJson.RootElement.GetProperty("message_id").GetString()!;

            using var dlImg = await ws.ExpectFrameTypeAsync("message");
            var pImg = ZhimeiImProtocol.TryParseDownlinkMessage(dlImg.RootElement, dlImg.RootElement.GetRawText())!;
            Assert.That(pImg.ContentType, Is.EqualTo("image"));
            wcDb.InsertImageMessage(convId, wcDb.AccountId, "wecom_pic.png", serverId: 7003);
            using (var wcReader3 = wcDb.OpenReader())
            {
                Assert.That(wcReader3.HasRecentOutgoingMessageMatching(convId, string.Empty, 0, minExclusiveMessageId: mText), Is.True);
            }
            await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(pImg.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
            await server.WaitForMessageStatusAsync(dlImgId, "sent");
        }
    }

    [Test]
    public async Task T1_F3_06_FailedDownlink_LeavesWatermarkForSubsequentPhoneSend()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t1-f3-06");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_fail_clean", "失败清理客户");
        WeChat4Reader.WeChat4DeliveryWatermark wm;
        using (var r0 = db.OpenReader()) wm = r0.GetSessionDeliveryWatermark("wxid_fail_clean");

        var (_, sendJson) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_fail_clean", "person", "text", "测试");
        string dlId = sendJson.RootElement.GetProperty("message_id").GetString()!;
        using var dl = await ws.ExpectFrameTypeAsync("message");
        var parsed = ZhimeiImProtocol.TryParseDownlinkMessage(dl.RootElement, dl.RootElement.GetRawText())!;

        // Downlink fails with non-retryable error before touching DB
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(parsed.OriginalMessageId, false, "找不到目标联系人", auth.ConnectorId, auth.ThirdAccountId));
        using var failedRec = await server.WaitForMessageStatusAsync(dlId, "failed");
        Assert.That(failedRec.RootElement.GetProperty("status").GetString(), Is.EqualTo("failed"));

        // Subsequent phone send "测试" arrives and matches post-watermark, then reports upstream
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        db.InsertMessage("wxid_fail_clean", "wxid_self_agent", "测试", localType: 1, serverId: 9000306, localId: 306, sortSeq: 3006, createTime: ts);

        using var r1 = db.OpenReader();
        var matches = r1.TryFindRecentOutgoingMessageMatches("wxid_fail_clean", "测试", ts - 5, expectedMediaBaseType: 0, watermark: wm);
        Assert.That(matches, Has.Count.EqualTo(1));
        Assert.That(matches[0].LocalId, Is.EqualTo(306));

        var msg = r1.ReadMessages("wxid_fail_clean").Single();
        byte[] upFrame = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_fail_clean", "person", msg.Content, "text", msg.ExternalId, "user", db.SelfWxid, null,
            msg.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
        await ws.SendBytesAsync(upFrame);
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9000306"));
    }

    [Test]
    public async Task T1_F5_01_VoiceTranscriptionService_ValidChineseSpeechWav()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        string wavPath = Path.Combine(_scratchDir, "valid_speech.wav");
        await File.WriteAllBytesAsync(wavPath, speechWav);

        var res = await VoiceTranscriptionService.TranscribeAsync(wavPath);
        Assert.That(res.Success, Is.True, res.ErrorMessage);
        Assert.That(res.Text, Is.Not.Empty);
        Assert.That(res.EngineLabel, Is.EqualTo("本机离线识别"));
    }

    [Test]
    public async Task T1_F5_02_VoiceTranscriptionService_RepairsLegacy42ByteBrokenWavHeader()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        byte[] broken42 = WavTestFixture.BuildLegacy42ByteBrokenWav(speechWav);
        Assert.That(broken42[15], Is.EqualTo(0x00));
        Assert.That(Encoding.ASCII.GetString(broken42, 34, 4), Is.EqualTo("data"));

        string brokenPath = Path.Combine(_scratchDir, "legacy_42.wav");
        await File.WriteAllBytesAsync(brokenPath, broken42);

        var res = await VoiceTranscriptionService.TranscribeAsync(brokenPath);
        Assert.That(res.Success, Is.True, "Legacy 42-byte WAV repair should transcribe cleanly: " + res.ErrorMessage);
        Assert.That(res.Text, Is.Not.Empty);
    }

    [Test]
    public async Task T1_F5_03_SilkV3DecodeToWavAndTranscribePipeline()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        byte[] tencentSilk = WavTestFixture.EncodeWavToSilkV3(speechWav, includeTencentPrefixByte: true);
        byte[] stdSilk = WavTestFixture.EncodeWavToSilkV3(speechWav, includeTencentPrefixByte: false);

        byte[]? decoded1 = WeChat4MediaDecoder.DecodeSilkToWav(tencentSilk);
        byte[]? decoded2 = WeChat4MediaDecoder.DecodeSilkToWav(stdSilk);
        Assert.That(decoded1, Is.Not.Null);
        Assert.That(decoded2, Is.Not.Null);

        WavTestFixture.AssertStandardPcmWavHeader(decoded1!, 24000, 1, 16);
        WavTestFixture.AssertStandardPcmWavHeader(decoded2!, 24000, 1, 16);

        string wavPath = Path.Combine(_scratchDir, "decoded_silk.wav");
        await File.WriteAllBytesAsync(wavPath, decoded1!);

        var res = await VoiceTranscriptionService.TranscribeAsync(wavPath);
        Assert.That(res.Success, Is.True, res.ErrorMessage);
        Assert.That(res.Text, Is.Not.Empty);
    }

    [Test]
    public void T1_F5_04_TranscriptContentMergeExtractRoundTrip()
    {
        string merged = VoiceTranscriptionService.MergeTranscriptIntoContent("🎤 [语音 3\"]", "你好\r\n请问多少钱");
        Assert.That(merged, Is.EqualTo("🎤 [语音 3\"]\n你好\n请问多少钱"));
        Assert.That(VoiceTranscriptionService.HasSavedTranscript(merged), Is.True);
        Assert.That(VoiceTranscriptionService.TryExtractTranscript(merged), Is.EqualTo("你好\n请问多少钱"));
    }

    [Test]
    public async Task T1_F5_05_ChatPageSharedHelper_TranscribeVoiceBubblePersistsMergedContent()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        string wavPath = Path.Combine(_scratchDir, "bubble_voice.wav");
        await File.WriteAllBytesAsync(wavPath, speechWav);

        var bubble = new ChatBubbleItem
        {
            Id = 42,
            AudioUrl = wavPath,
            Content = "🎤 [语音 4\"]"
        };

        string? persistedContent = null;
        int persistCalls = 0;
        string status = await ChatPageSharedHelper.TranscribeVoiceBubbleAsync(bubble, content =>
        {
            persistCalls++;
            persistedContent = content;
            return Task.FromResult((true, string.Empty));
        });

        Assert.That(persistCalls, Is.EqualTo(1));
        Assert.That(persistedContent, Is.Not.Null.And.StartsWith("🎤 [语音 4\"]\n"));
        Assert.That(bubble.Content, Is.EqualTo(persistedContent));
        Assert.That(status, Does.StartWith("✓ 语音转文字已完成并永久保存"));
    }

    [Test]
    public async Task T1_F5_06_VoiceTranscriptionService_ZeroOrphanedTempWavFiles()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        string wavPath = Path.Combine(_scratchDir, "temp_cleanup.wav");
        await File.WriteAllBytesAsync(wavPath, speechWav);

        string sttDir = VoiceTranscriptionService.GetTempSttDirectory();
        var before = Directory.Exists(sttDir)
            ? Directory.GetFiles(sttDir, "wx_stt_*").ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var res = await VoiceTranscriptionService.TranscribeAsync(wavPath);
        Assert.That(res.Success, Is.True, res.ErrorMessage);

        Assert.That(Directory.Exists(sttDir), Is.True, "Expected VoiceTranscriptionService.GetTempSttDirectory() to exist after TranscribeAsync");
        var after = Directory.GetFiles(sttDir, "wx_stt_*")
            .Where(p => !before.Contains(p))
            .ToList();
        Assert.That(after, Is.Empty, "Orphaned wx_stt_* files remained in GetTempSttDirectory() after TranscribeAsync");
    }

    [Test]
    public async Task T1_F6_07_ImOutboundGateContention_WeComReaderAndLicenseHttpLifecycle()
    {
        // 1. ImOutboundService busy-lock contention & high-priority waiter signaling
        var outbound = new ImOutboundService();
        Assert.That(outbound.IsDesktopRpaBusy, Is.False);

        var enteredGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holderTask = outbound.TryRunExclusiveDesktopRpaAsync<int>(
            mutatesWeChatUi: true,
            async _ =>
            {
                enteredGate.TrySetResult();
                await releaseGate.Task;
                return 7;
            });

        await enteredGate.Task;
        Assert.That(outbound.IsDesktopRpaBusy, Is.True);
        Assert.That(outbound.CurrentWeChatUiEpoch, Is.GreaterThanOrEqualTo(1));

        // Second immediate exclusive entry must fail while held
        var (secondAcquired, _) = await outbound.TryRunExclusiveDesktopRpaAsync(false, _ => Task.FromResult(99));
        Assert.That(secondAcquired, Is.False);

        // Speculative pre-warm must also skip immediately when busy
        Assert.That(await outbound.TryPreWarmWeChatTargetAsync("wxid_any", false), Is.False);

        if (WindowsSessionGuard.CheckInteractiveStatus().IsInteractive)
        {
            using var highCts = new CancellationTokenSource();
            var highWaitTask = outbound.SendAsync(new ImOutboundRequest
            {
                Platform = ImPlatform.WeChat,
                TargetId = "wxid_any",
                Text = "hi",
                Priority = ImOutboundPriority.High
            }, highCts.Token);

            // Wait briefly for SendAsync to register in _high queue
            var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
            while (!outbound.HasPendingHighPriority && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
            Assert.That(outbound.HasPendingHighPriority, Is.True);

            highCts.Cancel();
            try
            {
                var res = await highWaitTask;
                Assert.That(res.Success, Is.False);
            }
            catch (OperationCanceledException)
            {
                // Expected when WaitAsync is cancelled prior to acquiring the gate
            }
            Assert.That(outbound.HasPendingHighPriority, Is.False);
        }

        releaseGate.TrySetResult();
        var (holderOk, holderVal) = await holderTask;
        Assert.That(holderOk, Is.True);
        Assert.That(holderVal, Is.EqualTo(7));
        Assert.That(outbound.IsDesktopRpaBusy, Is.False);

        // 2. WeComReader cursor boundary
        using var wcDb = new WeComDbFixture(_scratchDir);
        string convId = wcDb.AddExternalCustomer("wm_cust_cur", "客户游标");
        long initialId = wcDb.InsertTextMessage(convId, "wm_cust_cur", "第一条");

        long cursor;
        using (var r1 = wcDb.OpenReader())
        {
            cursor = r1.GetLatestMessageId();
            Assert.That(cursor, Is.EqualTo(initialId));
        }

        long newId = wcDb.InsertTextMessage(convId, "wm_cust_cur", "增量消息");
        using (var r2 = wcDb.OpenReader())
        {
            var newMsgs = r2.ReadMessagesAfter(cursor);
            Assert.That(newMsgs, Has.Count.EqualTo(1));
            Assert.That(newMsgs[0].MessageId, Is.EqualTo(newId));
            Assert.That(newMsgs[0].Content, Is.EqualTo("增量消息"));
        }

        // 3. Two-level License HTTP lifecycle via ZhimeiLicenseClient
        await using var server = await ServerHarness.StartAsync();
        var (_, createLic) = await server.CreateLicenseAsync("ORG_ZHIMEI_TEST_2026", "LIC_TEST_01", 1099, "E2E测试授权");
        Assert.That(createLic.RootElement.GetProperty("success").GetBoolean(), Is.True);

        var orgVerify = await ZhimeiLicenseClient.VerifyOrgAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026");
        Assert.That(orgVerify.Success, Is.True);
        Assert.That(orgVerify.ErrorCode, Is.EqualTo(0));

        var statusBefore = await ZhimeiLicenseClient.InspectStatusAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_TEST_01");
        Assert.That(statusBefore.Success, Is.True);
        Assert.That(statusBefore.Bound, Is.False);

        var bind = await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_TEST_01", "wechat", "wxid_u1", "用户1", "");
        Assert.That(bind.Success, Is.True);
        Assert.That(bind.Bound, Is.True);
        Assert.That(bind.Platform, Is.EqualTo("wechat"));
        Assert.That(bind.BoundUserId, Is.EqualTo("wxid_u1"));

        var statusBound = await ZhimeiLicenseClient.InspectStatusAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_TEST_01");
        Assert.That(statusBound.Success, Is.True);
        Assert.That(statusBound.Bound, Is.True);
        Assert.That(statusBound.BoundUserId, Is.EqualTo("wxid_u1"));

        var (_, resetJson) = await server.LicenseActionAsync("LIC_TEST_01", "reset_binding");
        Assert.That(resetJson.RootElement.GetProperty("success").GetBoolean(), Is.True);

        var statusAfterReset = await ZhimeiLicenseClient.InspectStatusAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_TEST_01");
        Assert.That(statusAfterReset.Success, Is.True);
        Assert.That(statusAfterReset.Bound, Is.False);
    }

    [Test]
    public void T1_F7_02_ZhimeiImProtocol_All6OutboundFramesStrictSchema()
    {
        var frames = new (string ExpectedType, byte[] Payload)[]
        {
            ("message", ZhimeiImProtocol.BuildUpstreamMessage(
                "wxid_cust1", "person", "你好", "text", "wx4:s:1001", "customer", "wxid_cust1",
                null, DateTimeOffset.UtcNow, null, null, null, "conn_1", 1001)),
            ("message", ZhimeiImProtocol.BuildUpstreamMessage(
                "123@chatroom", "group", "@张三 你好", "text", "wx4:s:1002", "user", "wxid_self",
                new[] { "wxid_zhangsan" }, DateTimeOffset.UtcNow, null, null, null, "conn_1", 1001)),
            ("contact_update", ZhimeiImProtocol.BuildContactUpdate(
                "wxid_cust1", "张女士", "张总", "VIP", "", "13800000000", "wx_alias", "", 2, null, "conn_1", 1001)),
            ("platform_event", ZhimeiImProtocol.BuildWeChatReadyChanged(true, null, "wxid_self", "conn_1", 1001)),
            ("ping", ZhimeiImProtocol.BuildPing("wxid_self", "conn_1", 1001)),
            ("pong", ZhimeiImProtocol.BuildPong("conn_1", 1001)),
            ("message_connector_sent", ZhimeiImProtocol.BuildDownlinkReceipt("dl_1", true, null, "conn_1", 1001)),
            ("message_connector_failed", ZhimeiImProtocol.BuildDownlinkReceipt("dl_2", false, "发送失败", "conn_1", 1001))
        };

        foreach (var (expectedType, payload) in frames)
        {
            using var doc = JsonDocument.Parse(payload);
            ProtocolSchemaValidator.AssertValidWsEnvelope(doc.RootElement, expectedType);
        }
    }

    [Test]
    public void T1_F7_04_RepoIntegrity_PrivateDocsUntouchedInGitStatus()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        string[] privateDocs =
        [
            "doc/接口文档.md",
            "doc/智美AI微信连接器_开发现状与任务说明.md",
            "doc/需求介绍.png"
        ];

        AssertGitCleanForPaths(repoRoot, privateDocs);
    }

    internal static void AssertGitCleanForPaths(string repoRoot, string[] paths)
    {
        string quoted = string.Join(" ", paths.Select(p => $"\"{p}\""));

        foreach (string args in new[]
        {
            $"diff --cached --name-only -- {quoted}",
            $"diff --name-only -- {quoted}"
        })
        {
            var (code, stdout, stderr) = RunGit(repoRoot, args);
            Assert.That(code, Is.EqualTo(0), $"git {args} failed: {stderr}");
            Assert.That(stdout.Trim(), Is.Empty, $"Unexpected staged/working modifications in private docs ({args}): {stdout}");
        }

        var (stCode, stOut, stErr) = RunGit(repoRoot, $"status --porcelain -- {quoted}");
        Assert.That(stCode, Is.EqualTo(0), $"git status failed: {stErr}");
        foreach (string line in stOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Assert.That(line.StartsWith("?? ", StringComparison.Ordinal), Is.True,
                $"Private doc has unexpected git status entry: {line}");
        }
    }

    internal static (int ExitCode, string Stdout, string Stderr) RunGit(string workingDir, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = arguments,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(15_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"git {arguments} timed out after 15s");
        }
        return (proc.ExitCode, stdout, stderr);
    }
}
