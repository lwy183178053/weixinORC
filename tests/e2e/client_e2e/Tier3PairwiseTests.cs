using System.Net;
using System.Text.Json;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.ZhimeiConnector;
using ClientE2E.Tests.Helpers;
using NUnit.Framework;

namespace ClientE2E.Tests;

[TestFixture]
public sealed class Tier3PairwiseTests
{
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private string _scratchDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _scratchDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "t3_scratch", Guid.NewGuid().ToString("N"));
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
    public async Task T3_01_F1_Plus_F2_InterleavedDownlinkRetryAndIdenticalPhoneSync()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "测试", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t3-01");
        var auth = await ws.ExpectAuthAsync();

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        db.AddContact("wxid_cust1", "客户1");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        WeChat4Reader.WeChat4DeliveryWatermark wm0;
        using (var r0 = db.OpenReader()) wm0 = r0.GetSessionDeliveryWatermark("wxid_cust1");

        // 1) Downlink #1 succeeds first try (local_id=801)
        var (_, s1) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_cust1", "person", "text", "今天有优惠");
        string id1 = s1.RootElement.GetProperty("message_id").GetString()!;
        using var dl1 = await ws.ExpectFrameTypeAsync("message");
        var p1 = ZhimeiImProtocol.TryParseDownlinkMessage(dl1.RootElement, dl1.RootElement.GetRawText())!;
        db.InsertMessage("wxid_cust1", "wxid_self_agent", "今天有优惠", localType: 1, serverId: 0, localId: 801, sortSeq: 3001, createTime: ts);

        WeChat4Reader.WeChat4DeliveryWatermark wm1;
        using (var r1 = db.OpenReader())
        {
            var m1 = r1.TryFindRecentOutgoingMessageMatches("wxid_cust1", "今天有优惠", ts - 5, expectedMediaBaseType: 0, watermark: wm0);
            Assert.That(m1.Single().LocalId, Is.EqualTo(801));
            wm1 = r1.GetSessionDeliveryWatermark("wxid_cust1");
        }
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p1.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        await server.WaitForMessageStatusAsync(id1, "sent");

        // 2) Downlink #2 fails #1 then succeeds via resend (local_id=802)
        var (_, s2) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_cust1", "person", "text", "预约确认");
        string id2 = s2.RootElement.GetProperty("message_id").GetString()!;
        using var dl2a = await ws.ExpectFrameTypeAsync("message");
        var p2a = ZhimeiImProtocol.TryParseDownlinkMessage(dl2a.RootElement, dl2a.RootElement.GetRawText())!;
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p2a.OriginalMessageId, false, "找不到目标联系人", auth.ConnectorId, auth.ThirdAccountId));
        await server.WaitForMessageStatusAsync(id2, "failed");

        var (reSt, _) = await server.AdminResendAsync(id2);
        Assert.That(reSt, Is.EqualTo(HttpStatusCode.OK));
        using var dl2b = await ws.ExpectFrameTypeAsync("message");
        var p2b = ZhimeiImProtocol.TryParseDownlinkMessage(dl2b.RootElement, dl2b.RootElement.GetRawText())!;
        Assert.That(p2b.OriginalMessageId, Is.Not.EqualTo(p2a.OriginalMessageId));
        db.InsertMessage("wxid_cust1", "wxid_self_agent", "预约确认", localType: 1, serverId: 0, localId: 802, sortSeq: 3002, createTime: ts + 1);

        WeChat4Reader.WeChat4DeliveryWatermark wm2;
        using (var r2 = db.OpenReader())
        {
            var m2 = r2.TryFindRecentOutgoingMessageMatches("wxid_cust1", "预约确认", ts - 5, expectedMediaBaseType: 0, watermark: wm1);
            Assert.That(m2.Single().LocalId, Is.EqualTo(802));
            wm2 = r2.GetSessionDeliveryWatermark("wxid_cust1");
        }
        await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p2b.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        await server.WaitForMessageStatusAsync(id2, "sent");

        // 3) Phone sends identical text "今天有优惠" (local_id=803), while 801/802 transition l: -> s:
        db.InsertMessage("wxid_cust1", "wxid_self_agent", "今天有优惠", localType: 1, serverId: 9000803, localId: 803, sortSeq: 3003, createTime: ts + 2);
        db.UpdateMessageServerId("wxid_cust1", 801, 9000801);
        db.UpdateMessageServerId("wxid_cust1", 802, 9000802);

        using var reader = db.OpenReader();
        var m3 = reader.TryFindRecentOutgoingMessageMatches("wxid_cust1", "今天有优惠", ts - 5, expectedMediaBaseType: 0, watermark: wm2);
        Assert.That(m3.Single().LocalId, Is.EqualTo(803));

        var rows = reader.ReadMessages("wxid_cust1");
        Assert.That(rows.Select(r => r.LocalId), Is.EqualTo(new long[] { 801, 802, 803 }));
        Assert.That(rows[0].ExternalId, Is.EqualTo("wx4:s:9000801"));
        Assert.That(rows[1].ExternalId, Is.EqualTo("wx4:s:9000802"));
        Assert.That(rows[2].ExternalId, Is.EqualTo("wx4:s:9000803"));

        await ws.SendBytesAsync(ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_cust1", "person", rows[2].Content, "text", rows[2].ExternalId, "user", db.SelfWxid, null,
            rows[2].SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId));
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9000803"));

        using var summary = await server.GetSummaryAsync();
        var messages = summary.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.That(messages.Single(m => m.GetProperty("id").GetString() == id1).GetProperty("status").GetString(), Is.EqualTo("sent"));
        Assert.That(messages.Single(m => m.GetProperty("id").GetString() == id2).GetProperty("status").GetString(), Is.EqualTo("sent"));
    }

    [Test]
    public async Task T3_02_F1_Plus_F3_MixedBurstWeChatAndWeCom()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "个微", "");
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WC_DEMO_0002", "wechat_work", "16888500001234", "企微", "");

        await using var wsWx = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t3-02-wx");
        var authWx = await wsWx.ExpectAuthAsync();
        await using var wsWc = await server.ConnectWsAsync(1002, "LIC_WC_DEMO_0002", "16888500001234", "wechat_work", "inst-t3-02-wc");
        var authWc = await wsWc.ExpectAuthAsync();

        var imgUp = await server.UploadFileAsync(MinimalPngBytes, "pic.png", "image/png");
        Assert.That(imgUp.Success, Is.True);
        var wavUp = await server.UploadFileAsync(WavTestFixture.BuildSilentPcmWav(1), "voice.wav", "audio/wav");
        Assert.That(wavUp.Success, Is.True);

        var (_, j1) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_c1", "person", "text", "图文如下");
        var (_, j2) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_c1", "person", "image", imgUp.FileUrl);
        var (_, j3) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_c1", "person", "audio", wavUp.FileUrl);
        var (_, j4) = await server.AdminSendAsync("LIC_WC_DEMO_0002", "wm_c1", "person", "text", "企微同步");
        string[] dlIds =
        [
            j1.RootElement.GetProperty("message_id").GetString()!,
            j2.RootElement.GetProperty("message_id").GetString()!,
            j3.RootElement.GetProperty("message_id").GetString()!,
            j4.RootElement.GetProperty("message_id").GetString()!
        ];

        using var wxDb = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        wxDb.AddContact("wxid_c1", "混合客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        wxDb.InsertMessage("wxid_c1", "wxid_self_agent", "图文如下", localType: 1, serverId: 9000810, localId: 810, sortSeq: 4001, createTime: ts);
        wxDb.InsertImageMessage("wxid_c1", "wxid_self_agent", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", MinimalPngBytes, serverId: 9000811, localId: 811, sortSeq: 4002, createTime: ts + 1);
        wxDb.InsertMessage("wxid_c1", "wxid_self_agent", "<msg><voicemsg voicelength=\"1000\" /></msg>", localType: 34, serverId: 9000812, localId: 812, sortSeq: 4003, createTime: ts + 2);

        using (var wxReader = wxDb.OpenReader())
        {
            Assert.That(wxReader.TryFindRecentOutgoingMessageMatches("wxid_c1", "图文如下", ts - 5, expectedMediaBaseType: 0).Single().LocalId, Is.EqualTo(810));
            Assert.That(wxReader.TryFindRecentOutgoingMessageMatches("wxid_c1", null, ts - 5, expectedMediaBaseType: 3).Single().LocalId, Is.EqualTo(811));
            Assert.That(wxReader.TryFindRecentOutgoingMessageMatches("wxid_c1", null, ts - 5, expectedMediaBaseType: 34).Single().LocalId, Is.EqualTo(812));
        }

        using var wcDb = new WeComDbFixture(_scratchDir);
        string convId = wcDb.AddExternalCustomer("wm_c1", "企微混合客户");
        wcDb.InsertTextMessage(convId, wcDb.AccountId, "企微同步", serverId: 8801, sendTime: ts);
        using (var wcReader = wcDb.OpenReader())
        {
            Assert.That(wcReader.HasRecentOutgoingMessageMatching(convId, "企微同步", ts - 5), Is.True);
        }

        for (int i = 0; i < 3; i++)
        {
            using var dl = await wsWx.ExpectFrameTypeAsync("message");
            var p = ZhimeiImProtocol.TryParseDownlinkMessage(dl.RootElement, dl.RootElement.GetRawText())!;
            await wsWx.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p.OriginalMessageId, true, null, authWx.ConnectorId, authWx.ThirdAccountId));
        }

        using (var dlWc = await wsWc.ExpectFrameTypeAsync("message"))
        {
            var pWc = ZhimeiImProtocol.TryParseDownlinkMessage(dlWc.RootElement, dlWc.RootElement.GetRawText())!;
            await wsWc.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(pWc.OriginalMessageId, true, null, authWc.ConnectorId, authWc.ThirdAccountId));
        }

        foreach (string id in dlIds)
        {
            using var rec = await server.WaitForMessageStatusAsync(id, "sent");
            Assert.That(rec.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));
        }
    }

    [Test]
    public async Task T3_03_F1_Plus_F7_GroupAtListNullNormalizedAndReceiptConformance()
    {
        await using var server = await ServerHarness.StartAsync();
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "个微", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t3-03");
        var auth = await ws.ExpectAuthAsync();

        var (_, sendJson) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "888@chatroom", "group", "text", "群通知", atList: null);
        string msgId = sendJson.RootElement.GetProperty("message_id").GetString()!;

        using var dl = await ws.ExpectFrameTypeAsync("message");
        ProtocolSchemaValidator.AssertValidWsEnvelope(dl.RootElement, "message");

        var atProp = dl.RootElement.GetProperty("data").GetProperty("at_list");
        Assert.That(atProp.ValueKind, Is.EqualTo(JsonValueKind.Array));
        Assert.That(atProp.GetArrayLength(), Is.EqualTo(0));

        var parsed = ZhimeiImProtocol.TryParseDownlinkMessage(dl.RootElement, dl.RootElement.GetRawText())!;
        byte[] receipt = ZhimeiImProtocol.BuildDownlinkReceipt(parsed.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId);
        ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(receipt).RootElement, "message_connector_sent");
        await ws.SendBytesAsync(receipt);

        using var sentRec = await server.WaitForMessageStatusAsync(msgId, "sent");
        Assert.That(sentRec.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));
    }

    [Test]
    public async Task T3_05_F5_Plus_F7_SilkDecodeUploadTranscriptionAndUpstreamAudio()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        byte[] silk = WavTestFixture.EncodeWavToSilkV3(speechWav, includeTencentPrefixByte: true);
        byte[] decodedWav = WeChat4MediaDecoder.DecodeSilkToWav(silk)!;
        Assert.That(decodedWav, Is.Not.Null);
        WavTestFixture.AssertStandardPcmWavHeader(decodedWav, 24000, 1, 16);

        string wavPath = Path.Combine(_scratchDir, "t3_voice.wav");
        await File.WriteAllBytesAsync(wavPath, decodedWav);
        var sttRes = await VoiceTranscriptionService.TranscribeAsync(wavPath);
        Assert.That(sttRes.Success, Is.True, sttRes.ErrorMessage);

        await using var server = await ServerHarness.StartAsync();
        var (upStatus, upBody) = await server.UploadFileRawAsync(decodedWav, "voice_24k.wav", "audio/wav");
        Assert.That(upStatus, Is.EqualTo(HttpStatusCode.OK));
        using (var upDoc = JsonDocument.Parse(upBody))
        {
            ProtocolSchemaValidator.AssertValidUploadResponse(upDoc.RootElement);
        }

        var uploaded = ZhimeiImProtocol.ParseUploadResponse(upBody, 200);
        Assert.That(uploaded.Success, Is.True);

        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "个微", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t3-05");
        var auth = await ws.ExpectAuthAsync();

        byte[] upFrame = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_cust1",
            "person",
            uploaded.FileUrl,
            "audio",
            "wx4:s:95001",
            "customer",
            "wxid_cust1",
            null,
            DateTimeOffset.UtcNow,
            null,
            w => ZhimeiImProtocol.WriteMediaContentAttributes(w, uploaded, durationSeconds: 3, originalMsgType: 34),
            null,
            auth.ConnectorId,
            auth.ThirdAccountId);

        ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(upFrame).RootElement, "message");
        await ws.SendBytesAsync(upFrame);
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:95001"));
    }

    [Test]
    public async Task T3_09_F2_Plus_F3_PhoneImageUploadAndWeComCursorInvariance()
    {
        await using var server = await ServerHarness.StartAsync();
        var up = await server.UploadFileAsync(MinimalPngBytes, "phone_photo.png", "image/png");
        Assert.That(up.Success, Is.True);

        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "个微", "");
        await using var ws = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t3-09");
        var auth = await ws.ExpectAuthAsync();

        byte[] upImg = ZhimeiImProtocol.BuildUpstreamMessage(
            "wxid_cust1", "person", up.FileUrl, "image", "wx4:s:96001", "user", "wxid_self_agent", null,
            DateTimeOffset.UtcNow, null, w => ZhimeiImProtocol.WriteMediaContentAttributes(w, up), null, auth.ConnectorId, auth.ThirdAccountId);
        await ws.SendBytesAsync(upImg);
        using var ack = await ws.ExpectFrameTypeAsync("message_sent");
        Assert.That(ack.RootElement.GetProperty("data").GetProperty("status").GetString(), Is.EqualTo("sent"));

        // Simultaneously verify WeCom cursor invariance
        using var wcDb = new WeComDbFixture(_scratchDir);
        string convId = wcDb.AddExternalCustomer("wm_cust9", "企微客户9");
        long c0 = wcDb.InsertTextMessage(convId, "wm_cust9", "基线");
        long cursor;
        using (var r1 = wcDb.OpenReader()) cursor = r1.GetLatestMessageId();
        Assert.That(cursor, Is.EqualTo(c0));

        long c1 = wcDb.InsertTextMessage(convId, "wm_cust9", "静默探测后新消息");
        using var r2 = wcDb.OpenReader();
        var delta = r2.ReadMessagesAfter(cursor);
        Assert.That(delta, Has.Count.EqualTo(1));
        Assert.That(delta[0].MessageId, Is.EqualTo(c1));
    }

    [Test]
    public async Task T3_10_F4_Plus_F6_Plus_F7_TransientSttConfigOverviewAndPrivateDocs()
    {
        await using var server = await ServerHarness.StartAsync();
        var (_, saveRes) = await server.SaveAgentConfigAsync(new
        {
            stt_enabled = true,
            stt_provider_mode = "windows_local",
            stt_api_key = ""
        });
        Assert.That(saveRes.RootElement.GetProperty("success").GetBoolean(), Is.True);

        var (sttStatus, sttJson) = await server.TestSttAsync("", new
        {
            stt_enabled = true,
            stt_provider_mode = "openai_api",
            stt_base_url = "https://api.openai.com/v1",
            stt_api_key = ""
        });
        Assert.That(sttStatus, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(sttJson.RootElement.GetProperty("success").GetBoolean(), Is.False);
        string msg = sttJson.RootElement.GetProperty("message").GetString() ?? "";
        Assert.That(msg, Does.Not.Contain("HTTP 401"));
        Assert.That(msg, Does.Not.Contain("You didn't provide an API key"));

        // Persisted config must remain windows_local (no silent mutation by test-stt)
        using var cfgDoc = await server.GetAgentConfigAsync();
        Assert.That(cfgDoc.RootElement.GetProperty("config").GetProperty("stt_provider_mode").GetString(), Is.EqualTo("windows_local"));

        using var ovDoc = await server.GetOverviewAsync();
        Assert.That(ovDoc.RootElement.TryGetProperty("orgs", out _), Is.True);

        Tier1FeatureTests.AssertGitCleanForPaths(server.RepoRoot,
        [
            "doc/接口文档.md",
            "doc/智美AI微信连接器_开发现状与任务说明.md",
            "doc/需求介绍.png"
        ]);
    }
}
