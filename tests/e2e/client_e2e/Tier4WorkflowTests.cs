using System.Net;
using System.Text.Json;
using Client.Models;
using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.ZhimeiConnector;
using ClientE2E.Tests.Helpers;
using NUnit.Framework;

namespace ClientE2E.Tests;

[TestFixture]
public sealed class Tier4WorkflowTests
{
    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private string _scratchDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _scratchDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "t4_scratch", Guid.NewGuid().ToString("N"));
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
    public async Task T4_01_FullPersonalWeChatDownlinkRetryDelayedTransitionAndPhoneSync()
    {
        await using var server = await ServerHarness.StartAsync();
        await server.SaveAgentConfigAsync(new { enabled = false });

        // 1. Org verify + Bind + WS auth
        var org = await ZhimeiLicenseClient.VerifyOrgAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026");
        Assert.That(org.Success, Is.True);
        var bind = await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_vip_agent", "客服号", "");
        Assert.That(bind.Success, Is.True);

        await using var ws = await server.ConnectWsAsync(bind.ThirdAccountId, "LIC_WX_DEMO_0001", "wxid_vip_agent", "wechat", "inst-t4-01");
        var auth = await ws.ExpectAuthAsync();
        Assert.That(auth.Success, Is.True);

        using var db = new WeChat4DbFixture(_scratchDir, "wxid_vip_agent");
        db.AddContact("wxid_vip01", "VIP客户01");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // 2. Customer sends "请问今天营业吗" upstream
        db.InsertMessage("wxid_vip01", "wxid_vip01", "请问今天营业吗", localType: 1, serverId: 9001001, localId: 900, sortSeq: 5000, createTime: ts);
        WeChat4Reader.WeChat4DeliveryWatermark wm0;
        using (var r0 = db.OpenReader())
        {
            var custMsg = r0.ReadMessages("wxid_vip01").Single();
            byte[] custFrame = ZhimeiImProtocol.BuildUpstreamMessage(
                "wxid_vip01", "person", custMsg.Content, "text", custMsg.ExternalId, "customer", "wxid_vip01", null,
                custMsg.SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
            ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(custFrame).RootElement, "message");
            await ws.SendBytesAsync(custFrame);
            using var ack = await ws.ExpectFrameTypeAsync("message_sent");
            Assert.That(ack.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9001001"));
            wm0 = r0.GetSessionDeliveryWatermark("wxid_vip01");
        }

        // 3. Downlink #1 "今天营业到21点[微笑]" -> local_id=901 -> server_id=9901
        Assert.That(WeChat4EmojiMap.FormatWeChatFaces("今天营业到21点[微笑]"), Is.EqualTo("今天营业到21点🙂"));
        var (_, s1) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_vip01", "person", "text", "今天营业到21点[微笑]");
        string dlId1 = s1.RootElement.GetProperty("message_id").GetString()!;
        WeChat4Reader.WeChat4DeliveryWatermark wm1;
        using (var dl1 = await ws.ExpectFrameTypeAsync("message"))
        {
            ProtocolSchemaValidator.AssertValidWsEnvelope(dl1.RootElement, "message");
            var p1 = ZhimeiImProtocol.TryParseDownlinkMessage(dl1.RootElement, dl1.RootElement.GetRawText())!;
            db.InsertMessage("wxid_vip01", "wxid_vip_agent", "今天营业到21点[微笑]", localType: 1, serverId: 0, localId: 901, sortSeq: 5001, createTime: ts + 1);
            using (var r1 = db.OpenReader())
            {
                var m1 = r1.TryFindRecentOutgoingMessageMatches("wxid_vip01", "今天营业到21点[微笑]", ts - 5, expectedMediaBaseType: 0, watermark: wm0);
                Assert.That(m1.Single().LocalId, Is.EqualTo(901));
                wm1 = r1.GetSessionDeliveryWatermark("wxid_vip01");
            }
            await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p1.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        }
        db.UpdateMessageServerId("wxid_vip01", 901, 9901);

        // 4. Downlink #2 "需要预约吗" -> attempt #1 fails -> server auto-retries in ~2s (_r1) -> attempt #2 succeeds (local_id=902 -> server_id=9902)
        var (_, s2) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_vip01", "person", "text", "需要预约吗");
        string dlId2 = s2.RootElement.GetProperty("message_id").GetString()!;
        using (var dl2a = await ws.ExpectFrameTypeAsync("message"))
        {
            var p2a = ZhimeiImProtocol.TryParseDownlinkMessage(dl2a.RootElement, dl2a.RootElement.GetRawText())!;
            await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p2a.OriginalMessageId, false, "rpa_timeout", auth.ConnectorId, auth.ThirdAccountId));
        }
        WeChat4Reader.WeChat4DeliveryWatermark wm2;
        using (var dl2b = await ws.ExpectFrameTypeAsync("message", TimeSpan.FromSeconds(6)))
        {
            var p2b = ZhimeiImProtocol.TryParseDownlinkMessage(dl2b.RootElement, dl2b.RootElement.GetRawText())!;
            Assert.That(p2b.OriginalMessageId, Does.Contain("_r1_"));
            db.InsertMessage("wxid_vip01", "wxid_vip_agent", "需要预约吗", localType: 1, serverId: 0, localId: 902, sortSeq: 5002, createTime: ts + 2);
            using (var r2 = db.OpenReader())
            {
                var m2 = r2.TryFindRecentOutgoingMessageMatches("wxid_vip01", "需要预约吗", ts - 5, expectedMediaBaseType: 0, watermark: wm1);
                Assert.That(m2.Single().LocalId, Is.EqualTo(902));
                wm2 = r2.GetSessionDeliveryWatermark("wxid_vip01");
            }
            await ws.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p2b.OriginalMessageId, true, null, auth.ConnectorId, auth.ThirdAccountId));
        }
        db.UpdateMessageServerId("wxid_vip01", 902, 9902);

        // 5. Phone sends identical "需要预约吗" (local_id=903, server_id=9903)
        db.InsertMessage("wxid_vip01", "wxid_vip_agent", "需要预约吗", localType: 1, serverId: 9903, localId: 903, sortSeq: 5003, createTime: ts + 3);
        using (var rFinal = db.OpenReader())
        {
            var m3 = rFinal.TryFindRecentOutgoingMessageMatches("wxid_vip01", "需要预约吗", ts - 5, expectedMediaBaseType: 0, watermark: wm2);
            Assert.That(m3.Single().LocalId, Is.EqualTo(903));

            var rows = rFinal.ReadMessages("wxid_vip01");
            Assert.That(rows, Has.Count.EqualTo(4));
            Assert.That(rows[1].Content, Is.EqualTo("今天营业到21点🙂"));
            Assert.That(rows[1].ExternalId, Is.EqualTo("wx4:s:9901"));
            Assert.That(rows[2].ExternalId, Is.EqualTo("wx4:s:9902"));
            Assert.That(rows[3].LocalId, Is.EqualTo(903));
            Assert.That(rows[3].ExternalId, Is.EqualTo("wx4:s:9903"));

            byte[] phoneFrame = ZhimeiImProtocol.BuildUpstreamMessage(
                "wxid_vip01", "person", rows[3].Content, "text", rows[3].ExternalId, "user", db.SelfWxid, null,
                rows[3].SentAtUtc, null, null, null, auth.ConnectorId, auth.ThirdAccountId);
            ProtocolSchemaValidator.AssertValidWsEnvelope(JsonDocument.Parse(phoneFrame).RootElement, "message");
            await ws.SendBytesAsync(phoneFrame);
            using var ackPhone = await ws.ExpectFrameTypeAsync("message_sent");
            Assert.That(ackPhone.RootElement.GetProperty("data").GetProperty("original_message_id").GetString(), Is.EqualTo("wx4:s:9903"));
        }

        using var rec1 = await server.WaitForMessageStatusAsync(dlId1, "sent");
        Assert.That(rec1.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));
        using var rec2 = await server.WaitForMessageStatusAsync(dlId2, "sent");
        Assert.That(rec2.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));
        Assert.That(rec2.RootElement.GetProperty("retry_count").GetInt32(), Is.EqualTo(1));
    }

    [Test]
    public async Task T4_03_ClientVoiceSilkDecodeOfflineTranscriptionPersistenceAndCancellation()
    {
        string repoRoot = ServerHarness.FindRepoRoot();
        byte[] speechWav = WavTestFixture.GetOrGenerateChineseSpeechWav(repoRoot);
        byte[] silk = WavTestFixture.EncodeWavToSilkV3(speechWav, includeTencentPrefixByte: true);

        byte[]? decodedWav = WeChat4MediaDecoder.DecodeSilkToWav(silk);
        Assert.That(decodedWav, Is.Not.Null);
        WavTestFixture.AssertStandardPcmWavHeader(decodedWav!, 24000, 1, 16);

        string wavPath = Path.Combine(_scratchDir, "t4_voice.wav");
        await File.WriteAllBytesAsync(wavPath, decodedWav!);

        var bubble = new ChatBubbleItem { Id = 88, AudioUrl = wavPath, Content = "🎤 [语音 3\"]" };
        string persisted = string.Empty;
        string status = await ChatPageSharedHelper.TranscribeVoiceBubbleAsync(bubble, content =>
        {
            persisted = content;
            return Task.FromResult((true, string.Empty));
        });

        Assert.That(status, Does.StartWith("✓ 语音转文字已完成并永久保存"));
        Assert.That(VoiceTranscriptionService.HasSavedTranscript(persisted), Is.True);
        Assert.That(VoiceTranscriptionService.TryExtractTranscript(persisted), Is.Not.Empty);

        // Step 4: trigger second transcription and cancel at 150ms
        string sttDir = VoiceTranscriptionService.GetTempSttDirectory();
        var tempBefore = Directory.Exists(sttDir)
            ? Directory.GetFiles(sttDir, "wx_stt_*").ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var psBefore = ProcessTreeHelper.GetDirectChildProcessIds(Environment.ProcessId, "powershell").ToHashSet();

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var cancelRes = await VoiceTranscriptionService.TranscribeAsync(wavPath, cts.Token);
        Assert.That(cancelRes.Success, Is.False);
        Assert.That(cancelRes.ErrorMessage, Is.EqualTo("已取消语音转文字。"));

        var leakedPs = await ProcessTreeHelper.WaitForDirectChildrenExitAsync(
            Environment.ProcessId, "powershell", TimeSpan.FromMilliseconds(1500), psBefore);
        Assert.That(leakedPs, Is.Empty);
        var tempAfter = Directory.Exists(sttDir)
            ? Directory.GetFiles(sttDir, "wx_stt_*").Where(p => !tempBefore.Contains(p)).ToList()
            : [];
        Assert.That(tempAfter, Is.Empty, "Temp wx_stt_* file leaked in GetTempSttDirectory() after cancellation");
    }

    [Test]
    public async Task T4_04_CrossPlatformMediaUploadXssGuardsAndWeComCursorInvariance()
    {
        await using var server = await ServerHarness.StartAsync();

        // 1. Valid PNG & WAV upload + >10MB 413 rejection
        var pngUp = await server.UploadFileAsync(MinimalPngBytes, "valid.png", "image/png");
        Assert.That(pngUp.Success, Is.True);

        var wavUp = await server.UploadFileAsync(WavTestFixture.BuildSilentPcmWav(1), "valid.wav", "audio/wav");
        Assert.That(wavUp.Success, Is.True);

        byte[] oversized = new byte[10 * 1024 * 1024 + 1];
        var (overStatus, _) = await server.UploadFileRawAsync(oversized, "too_big.bin", "application/octet-stream");
        Assert.That(overStatus, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));

        // 2. XSS guards on .svg + traversal 404 (encoded, directory, AND raw unnormalized TCP request)
        var svgUp = await server.UploadFileAsync("<svg onload=alert(1)/>"u8.ToArray(), "xss.svg", "image/svg+xml");
        Assert.That(svgUp.Success, Is.True);
        var (svgSt, _, svgHeaders, svgContentHeaders) = await server.GetAsync(new Uri(svgUp.FileUrl).AbsolutePath);
        Assert.That(svgSt, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(svgHeaders.GetValues("X-Content-Type-Options"), Contains.Item("nosniff"));
        Assert.That(svgContentHeaders.ContentType?.MediaType, Is.EqualTo("application/octet-stream"));
        Assert.That(svgContentHeaders.ContentDisposition?.DispositionType, Is.EqualTo("attachment"));

        foreach (string travPath in new[] { "/files/..%2fstate.json", "/files/%2e%2e%2fstate.json", "/files/" })
        {
            var (travStatus, _, _, _) = await server.GetAsync(travPath);
            Assert.That(travStatus, Is.EqualTo(HttpStatusCode.NotFound), $"Expected 404 for {travPath}");
        }
        var (rawTravStatus, rawTravBody) = await server.GetRawOverTcpAsync("/files/../../state.json");
        Assert.That(
            rawTravStatus is HttpStatusCode.NotFound or HttpStatusCode.RedirectKeepVerb or HttpStatusCode.MovedPermanently,
            Is.True,
            $"Raw TCP traversal must never return 200 or leak files (got {rawTravStatus}, body: {rawTravBody})");
        Assert.That(rawTravBody, Does.Not.Contain("personal_licenses"));
        if (rawTravStatus is HttpStatusCode.RedirectKeepVerb or HttpStatusCode.MovedPermanently)
        {
            var (followSt, _, _, _) = await server.GetAsync("/state.json");
            Assert.That(followSt, Is.EqualTo(HttpStatusCode.NotFound));
        }

        // 3. Cross-platform downlinks (WeChat + WeCom) & DB row matching / WeCom cursor invariance
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WX_DEMO_0001", "wechat", "wxid_self_agent", "个微", "");
        await ZhimeiLicenseClient.BindAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026", "LIC_WC_DEMO_0002", "wechat_work", "16888500001234", "企微", "");
        await using var wsWx = await server.ConnectWsAsync(1001, "LIC_WX_DEMO_0001", "wxid_self_agent", "wechat", "inst-t4-04-wx");
        var authWx = await wsWx.ExpectAuthAsync();
        await using var wsWc = await server.ConnectWsAsync(1002, "LIC_WC_DEMO_0002", "16888500001234", "wechat_work", "inst-t4-04-wc");
        var authWc = await wsWc.ExpectAuthAsync();

        var (_, j1) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_cust1", "person", "image", pngUp.FileUrl);
        var (_, j2) = await server.AdminSendAsync("LIC_WX_DEMO_0001", "wxid_cust1", "person", "audio", wavUp.FileUrl);
        var (_, j3) = await server.AdminSendAsync("LIC_WC_DEMO_0002", "wm_cust1", "person", "text", "企微文本");
        var (_, j4) = await server.AdminSendAsync("LIC_WC_DEMO_0002", "wm_cust1", "person", "image", pngUp.FileUrl);
        string[] dlIds =
        [
            j1.RootElement.GetProperty("message_id").GetString()!,
            j2.RootElement.GetProperty("message_id").GetString()!,
            j3.RootElement.GetProperty("message_id").GetString()!,
            j4.RootElement.GetProperty("message_id").GetString()!
        ];

        using var wxDb = new WeChat4DbFixture(_scratchDir, "wxid_self_agent");
        wxDb.AddContact("wxid_cust1", "媒体客户");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        wxDb.InsertImageMessage("wxid_cust1", "wxid_self_agent", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", MinimalPngBytes, serverId: 9000951, localId: 951, sortSeq: 6001, createTime: ts);
        wxDb.InsertMessage("wxid_cust1", "wxid_self_agent", "<msg><voicemsg voicelength=\"1000\" /></msg>", localType: 34, serverId: 9000952, localId: 952, sortSeq: 6002, createTime: ts + 1);
        using (var wxReader = wxDb.OpenReader())
        {
            Assert.That(wxReader.TryFindRecentOutgoingMessageMatches("wxid_cust1", null, ts - 5, expectedMediaBaseType: 3).Single().LocalId, Is.EqualTo(951));
            Assert.That(wxReader.TryFindRecentOutgoingMessageMatches("wxid_cust1", null, ts - 5, expectedMediaBaseType: 34).Single().LocalId, Is.EqualTo(952));
        }

        for (int i = 0; i < 2; i++)
        {
            using var dl = await wsWx.ExpectFrameTypeAsync("message");
            var p = ZhimeiImProtocol.TryParseDownlinkMessage(dl.RootElement, dl.RootElement.GetRawText())!;
            await wsWx.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p.OriginalMessageId, true, null, authWx.ConnectorId, authWx.ThirdAccountId));
        }
        for (int i = 0; i < 2; i++)
        {
            using var dl = await wsWc.ExpectFrameTypeAsync("message");
            var p = ZhimeiImProtocol.TryParseDownlinkMessage(dl.RootElement, dl.RootElement.GetRawText())!;
            await wsWc.SendBytesAsync(ZhimeiImProtocol.BuildDownlinkReceipt(p.OriginalMessageId, true, null, authWc.ConnectorId, authWc.ThirdAccountId));
        }

        foreach (string id in dlIds)
        {
            using var rec = await server.WaitForMessageStatusAsync(id, "sent");
            Assert.That(rec.RootElement.GetProperty("status").GetString(), Is.EqualTo("sent"));
        }

        using var wcDb = new WeComDbFixture(_scratchDir);
        string convId = wcDb.AddExternalCustomer("wm_cust1", "企微客户1");
        long c0 = wcDb.InsertTextMessage(convId, "wm_cust1", "初始消息", sendTime: ts);
        long cursor;
        using (var r1 = wcDb.OpenReader()) cursor = r1.GetLatestMessageId();
        Assert.That(cursor, Is.EqualTo(c0));

        wcDb.InsertTextMessage(convId, wcDb.AccountId, "企微文本", serverId: 7101, sendTime: ts + 1);
        wcDb.InsertImageMessage(convId, wcDb.AccountId, "valid.png", serverId: 7102, sendTime: ts + 2);
        long c1 = wcDb.InsertTextMessage(convId, "wm_cust1", "探针之后新客户消息", sendTime: ts + 3);
        using (var r2 = wcDb.OpenReader())
        {
            Assert.That(r2.HasRecentOutgoingMessageMatching(convId, "企微文本", ts, minExclusiveMessageId: c0), Is.True);
            var delta = r2.ReadMessagesAfter(cursor);
            Assert.That(delta.Last().MessageId, Is.EqualTo(c1));
        }
    }

    [Test]
    public async Task T4_06_FullClientAssemblyAndRepoIntegrityGate()
    {
        string repoRoot = ServerHarness.FindRepoRoot();

        // Verify isolated Client.dll exists under tests/e2e/.build/client_bin
        string isolatedClientDll = Path.Combine(
            repoRoot, "tests", "e2e", ".build", "client_bin", "x64", "Release", "net10.0-windows10.0.26100.0", "win-x64", "Client.dll");
        Assert.That(File.Exists(isolatedClientDll), Is.True, "Isolated Client.dll must exist at " + isolatedClientDll);

        // Verify private docs untouched & unstaged
        Tier1FeatureTests.AssertGitCleanForPaths(repoRoot,
        [
            "doc/接口文档.md",
            "doc/智美AI微信连接器_开发现状与任务说明.md",
            "doc/需求介绍.png"
        ]);

        // Verify live Server + Client protocol round-trip
        await using var server = await ServerHarness.StartAsync();
        var org = await ZhimeiLicenseClient.VerifyOrgAsync(server.HttpBaseUrl, "ORG_ZHIMEI_TEST_2026");
        Assert.That(org.Success, Is.True);
    }
}
