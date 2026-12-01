using Client.Services;
using Client.Services.WeChat4Db;
using Client.Services.ZhimeiConnector;
using NUnit.Framework;

namespace Client.Tests;

[TestFixture]
public sealed class OutboundEchoTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 6, 0, 0, TimeSpan.Zero);

    [Test]
    public void Wx4LocalToServerIdTransition_ImmediateAndDelayed_SuppressedByRowIdentity()
    {
        var tracker = new OutboundEchoTracker();
        long ticketId = tracker.ArmTicket(
            "wechat",
            (string[])["wxid_customer_1"],
            (string[])["text"],
            "行",
            hasAtMentions: false,
            downlinkMessageId: "dl_100",
            utcNow: T0);

        tracker.ConfirmDelivery(
            ticketId,
            "wechat",
            (string[])["wxid_customer_1"],
            ((int, long)[])[(0, 100)],
            effectiveSentText: "行",
            utcNow: T0.AddMilliseconds(300));

        // Pass 1: wx4:l:0:100:...
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat",
                "wxid_customer_1",
                shard: 0,
                localId: 100,
                contentType: "text",
                content: "行",
                utcNow: T0.AddSeconds(1)),
            Is.True);

        // Pass 2: 10 minutes later on quiet session revisit (wx4:s:9988776655, same (Shard=0, LocalId=100))
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat",
                "wxid_customer_1",
                shard: 0,
                localId: 100,
                contentType: "text",
                content: "行",
                utcNow: T0.AddMinutes(10)),
            Is.True);
    }

    [Test]
    public void Wx4LocalToServerIdTransition_FirstDeltaBeforeConfirm_BindsRowAndSurvivesDelay()
    {
        var tracker = new OutboundEchoTracker();
        _ = tracker.ArmTicket(
            "wechat",
            (string[])["wxid_customer_2"],
            (string[])["text"],
            "好的没问题",
            hasAtMentions: false,
            downlinkMessageId: "dl_101",
            utcNow: T0);

        // FSW delta fires BEFORE ConfirmDelivery runs: Pass 1 consumes ticket AND binds (0, 200)
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat",
                "wxid_customer_2",
                shard: 0,
                localId: 200,
                contentType: "text",
                content: "好的没问题",
                utcNow: T0.AddMilliseconds(200)),
            Is.True);

        // Pass 2: 15 minutes later when server_id arrives (wx4:s:...) -> still suppressed by (0, 200)
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat",
                "wxid_customer_2",
                shard: 0,
                localId: 200,
                contentType: "text",
                content: "好的没问题",
                utcNow: T0.AddMinutes(15)),
            Is.True);

        // Different row (phone self-sent) with identical text -> NOT suppressed
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat",
                "wxid_customer_2",
                shard: 0,
                localId: 201,
                contentType: "text",
                content: "好的没问题",
                utcNow: T0.AddMinutes(15).AddSeconds(1)),
            Is.False);
    }

    [Test]
    public void GenuinePhoneSelfSent_IdenticalTextImmediatelyAfterConnectorSend_NotSuppressed()
    {
        var tracker = new OutboundEchoTracker();
        long ticketId = tracker.ArmTicket(
            "wechat",
            (string[])["wxid_customer_3"],
            (string[])["text"],
            "行",
            hasAtMentions: false,
            downlinkMessageId: "dl_102",
            utcNow: T0);

        tracker.ConfirmDelivery(
            ticketId,
            "wechat",
            (string[])["wxid_customer_3"],
            ((int, long)[])[(0, 100)],
            effectiveSentText: "行",
            utcNow: T0.AddMilliseconds(250));

        // 1 second later, user sends identical "行" from their phone -> different LocalId (101)
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat",
                "wxid_customer_3",
                shard: 0,
                localId: 101,
                contentType: "text",
                content: "行",
                utcNow: T0.AddSeconds(1)),
            Is.False);

        // Connector's own row (0, 100) is still suppressed when observed
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat",
                "wxid_customer_3",
                shard: 0,
                localId: 100,
                contentType: "text",
                content: "行",
                utcNow: T0.AddSeconds(2)),
            Is.True);
    }

    [Test]
    public void ConcurrentBackToBackIdenticalSends_FifoConsumesTwoTickets_ThirdPhonePasses()
    {
        var tracker = new OutboundEchoTracker();
        _ = tracker.ArmTicket("wechat", (string[])["wxid_c4"], (string[])["text"], "收到", hasAtMentions: false, "dl_201", T0);
        _ = tracker.ArmTicket("wechat", (string[])["wxid_c4"], (string[])["text"], "收到", hasAtMentions: false, "dl_202", T0.AddMilliseconds(50));

        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_c4", 0, 301, "text", "收到", utcNow: T0.AddSeconds(1)),
            Is.True);
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_c4", 0, 302, "text", "收到", utcNow: T0.AddSeconds(2)),
            Is.True);

        // 3rd row is genuine phone self-sent
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_c4", 0, 303, "text", "收到", utcNow: T0.AddSeconds(3)),
            Is.False);

        // Re-observing row 301 & 302 later (wx4:s:) remains suppressed
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_c4", 0, 301, "text", "收到", utcNow: T0.AddMinutes(5)),
            Is.True);
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_c4", 0, 302, "text", "收到", utcNow: T0.AddMinutes(5)),
            Is.True);
    }

    [Test]
    public void PreSendFailure_CancelsOnlyOwnTicket_SiblingAndPhoneUnaffected()
    {
        var tracker = new OutboundEchoTracker();
        long failedTicket = tracker.ArmTicket("wechat", (string[])["wxid_c5"], (string[])["text"], "收到", hasAtMentions: false, "dl_301", T0);
        long goodTicket = tracker.ArmTicket("wechat", (string[])["wxid_c5"], (string[])["text"], "收到", hasAtMentions: false, "dl_302", T0.AddMilliseconds(100));

        tracker.CancelTicket(failedTicket);

        // Good ticket still works and binds row (0, 401)
        tracker.ConfirmDelivery(goodTicket, "wechat", (string[])["wxid_c5"], ((int, long)[])[(0, 401)], "收到", T0.AddMilliseconds(400));
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_c5", 0, 401, "text", "收到", utcNow: T0.AddSeconds(1)),
            Is.True);

        // Phone message right after is NOT swallowed by the cancelled ticket
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_c5", 0, 402, "text", "收到", utcNow: T0.AddSeconds(2)),
            Is.False);
    }

    [Test]
    public void AmbiguousWalTimeout_ThreeSecondGrace_LateFlushSuppressed_AndRetryPrunesGrace()
    {
        // Case A: Late WAL flush within 3s grace is suppressed and survives wx4:s: transition
        var trackerA = new OutboundEchoTracker();
        long attempt1A = trackerA.ArmTicket("wechat", (string[])["wxid_c6"], (string[])["text"], "马上处理", hasAtMentions: false, "dl_400", T0);
        trackerA.DowngradeToShortGrace(attempt1A, TimeSpan.FromSeconds(3), T0.AddSeconds(5));

        Assert.That(
            trackerA.TrySuppressIncomingObservation("wechat", "wxid_c6", 0, 501, "text", "马上处理", utcNow: T0.AddSeconds(7)),
            Is.True);
        Assert.That(
            trackerA.TrySuppressIncomingObservation("wechat", "wxid_c6", 0, 501, "text", "马上处理", utcNow: T0.AddMinutes(3)),
            Is.True);

        // Case B: Retry (_r1_1) succeeds and prunes attempt 1's 3s grace ticket so subsequent phone message passes
        var trackerB = new OutboundEchoTracker();
        long attempt1B = trackerB.ArmTicket("wechat", (string[])["wxid_c6"], (string[])["text"], "马上处理", hasAtMentions: false, "dl_400", T0);
        trackerB.DowngradeToShortGrace(attempt1B, TimeSpan.FromSeconds(3), T0.AddSeconds(5));

        long retryTicket = trackerB.ArmTicket("wechat", (string[])["wxid_c6"], (string[])["text"], "马上处理", hasAtMentions: false, "dl_400_r1_1", T0.AddSeconds(5.5));
        trackerB.ConfirmDelivery(retryTicket, "wechat", (string[])["wxid_c6"], ((int, long)[])[(0, 502)], "马上处理", T0.AddSeconds(6));

        Assert.That(
            trackerB.TrySuppressIncomingObservation("wechat", "wxid_c6", 0, 502, "text", "马上处理", utcNow: T0.AddSeconds(6.2)),
            Is.True);
        // Phone message with identical text at +6.5s (within 3s of attempt1B grace) must NOT be swallowed because retry pruned attempt1B!
        Assert.That(
            trackerB.TrySuppressIncomingObservation("wechat", "wxid_c6", 0, 503, "text", "马上处理", utcNow: T0.AddSeconds(6.5)),
            Is.False);

        // Case C: Without retry, once 3s grace expires, phone message passes
        var trackerC = new OutboundEchoTracker();
        long attempt1C = trackerC.ArmTicket("wechat", (string[])["wxid_c6"], (string[])["text"], "马上处理", hasAtMentions: false, "dl_401", T0);
        trackerC.DowngradeToShortGrace(attempt1C, TimeSpan.FromSeconds(3), T0.AddSeconds(5));
        Assert.That(
            trackerC.TrySuppressIncomingObservation("wechat", "wxid_c6", 0, 504, "text", "马上处理", utcNow: T0.AddSeconds(8.1)),
            Is.False);
    }

    [Test]
    public void WeChatEmojiMap_FormatWeChatFaces_RoundTripMatchesReaderOutput()
    {
        Assert.That(WeChat4EmojiMap.FormatWeChatFaces("你好[微笑] [捂脸]"), Is.EqualTo("你好🙂 🤦"));

        var tracker = new OutboundEchoTracker();
        _ = tracker.ArmTicket("wechat", (string[])["wxid_c7"], (string[])["text"], "你好[微笑] [捂脸]", hasAtMentions: false, "dl_500", T0);

        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_c7", 0, 601, "text", "你好🙂 🤦", utcNow: T0.AddSeconds(1)),
            Is.True);
    }

    [Test]
    public void GroupAtMention_NickWithSpaceAndOneCharBody_Suppressed_WhileNonAtConnectorLeavesPhoneAtPassed()
    {
        var tracker = new OutboundEchoTracker();

        // Scenario A: Group @mention with multi-word nickname and 1-char body "行" (before ConfirmDelivery)
        _ = tracker.ArmTicket("wechat", (string[])["12345@chatroom"], (string[])["text"], "行", hasAtMentions: true, "dl_600", T0);
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "12345@chatroom", 0, 701, "text", "@Nick With Space 行", utcNow: T0.AddSeconds(1)),
            Is.True);

        // Scenario B: Non-@ connector sent "行", then phone sent "@张三 行" -> MUST NOT be suppressed!
        long nonAtTicket = tracker.ArmTicket("wechat", (string[])["12345@chatroom"], (string[])["text"], "行", hasAtMentions: false, "dl_601", T0.AddSeconds(5));
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "12345@chatroom", 0, 702, "text", "@张三 行", utcNow: T0.AddSeconds(6)),
            Is.False);
        // Connector's own "行" still consumes nonAtTicket
        tracker.ConfirmDelivery(nonAtTicket, "wechat", (string[])["12345@chatroom"], ((int, long)[])[(0, 703)], "行", T0.AddSeconds(6.2));
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "12345@chatroom", 0, 703, "text", "行", utcNow: T0.AddSeconds(7)),
            Is.True);
    }

    [Test]
    public void NativeVoice_AudioAndFileFallback_ZeroOrphanTicket_AndMultiChunkBindsAllRows()
    {
        // Multi-chunk native voice: confirms 2 rows (801, 802), retires ["audio", "file"] atomically
        var tracker = new OutboundEchoTracker();
        long voiceTicket = tracker.ArmTicket("wechat", (string[])["wxid_c8"], (string[])["audio", "file"], "", hasAtMentions: false, "dl_700", T0);
        tracker.ConfirmDelivery(voiceTicket, "wechat", (string[])["wxid_c8"], ((int, long)[])[(0, 801), (0, 802)], null, T0.AddSeconds(1));

        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_c8", 0, 801, "audio", "[语音]", utcNow: T0.AddSeconds(2)), Is.True);
        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_c8", 0, 802, "audio", "[语音]", utcNow: T0.AddSeconds(2)), Is.True);

        // Zero orphan "file" or "audio" ticket left behind
        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_c8", 0, 803, "file", "[文件]", utcNow: T0.AddSeconds(3)), Is.False);
        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_c8", 0, 804, "audio", "[语音]", utcNow: T0.AddSeconds(3)), Is.False);

        // Runtime fallback to "file": delta consumes "file" -> retires "audio" too
        _ = tracker.ArmTicket("wechat", (string[])["wxid_c8"], (string[])["audio", "file"], "", hasAtMentions: false, "dl_701", T0.AddSeconds(10));
        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_c8", 0, 805, "file", "[文件]", utcNow: T0.AddSeconds(11)), Is.True);
        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_c8", 0, 806, "audio", "[语音]", utcNow: T0.AddSeconds(12)), Is.False);
    }

    [Test]
    public void WeComDualTargetIds_ZeroOrphanTicket_OnDeltaConsumeAndConfirmDelivery()
    {
        var tracker = new OutboundEchoTracker();

        // Delta consumes via ConversationId before ConfirmDelivery -> zero orphan on peerId
        _ = tracker.ArmTicket(
            "wechat_work",
            (string[])["peer_123", "S:peer_123_self"],
            (string[])["text"],
            "您好",
            hasAtMentions: false,
            "dl_800",
            T0);

        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat_work",
                "S:peer_123_self",
                shard: 0,
                localId: 901,
                contentType: "text",
                content: "您好",
                secondaryTargetId: "peer_123",
                utcNow: T0.AddSeconds(1)),
            Is.True);

        // Subsequent phone message in same WeCom chat with identical text passes!
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat_work",
                "S:peer_123_self",
                shard: 0,
                localId: 902,
                contentType: "text",
                content: "您好",
                secondaryTargetId: "peer_123",
                utcNow: T0.AddSeconds(2)),
            Is.False);

        // ConfirmDelivery binds MessageId=903 across both target aliases
        long ticket2 = tracker.ArmTicket(
            "wechat_work",
            (string[])["peer_123", "S:peer_123_self"],
            (string[])["text"],
            "再见",
            hasAtMentions: false,
            "dl_801",
            T0.AddSeconds(5));
        tracker.ConfirmDelivery(ticket2, "wechat_work", (string[])["peer_123", "S:peer_123_self"], ((int, long)[])[(0, 903)], "再见", T0.AddSeconds(6));

        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat_work",
                "S:peer_123_self",
                0,
                903,
                "text",
                "再见",
                secondaryTargetId: "peer_123",
                utcNow: T0.AddSeconds(7)),
            Is.True);
        Assert.That(
            tracker.TrySuppressIncomingObservation(
                "wechat_work",
                "S:peer_123_self",
                0,
                904,
                "text",
                "再见",
                secondaryTargetId: "peer_123",
                utcNow: T0.AddSeconds(8)),
            Is.False);
    }

    [Test]
    public void LongMessageOver64Chars_DifferentTail_NotFalseMatched()
    {
        var tracker = new OutboundEchoTracker();
        string prefix = new('A', 75);
        _ = tracker.ArmTicket("wechat", (string[])["wxid_long"], (string[])["text"], prefix + "TAIL_1", hasAtMentions: false, "dl_900", T0);

        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_long", 0, 1001, "text", prefix + "TAIL_2", utcNow: T0.AddSeconds(1)),
            Is.False);
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_long", 0, 1002, "text", prefix + "TAIL_1", utcNow: T0.AddSeconds(2)),
            Is.True);
    }

    [Test]
    public void SuppressedRows_BoundedFifoEviction_Exceeds16384()
    {
        var tracker = new OutboundEchoTracker();
        string[] target = ["wxid_evict"];
        string[] contentType = ["text"];
        for (int i = 1; i <= 16_385; i++)
        {
            long id = tracker.ArmTicket("wechat", target, contentType, $"msg_{i}", hasAtMentions: false, $"dl_{i}", T0);
            tracker.ConfirmDelivery(id, "wechat", target, ((int, long)[])[(0, i)], $"msg_{i}", T0);
        }

        // Oldest entry (0, 1) was evicted at 16,385; newest entry (0, 16385) and (0, 2) are retained
        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_evict", 0, 1, "text", "msg_1", utcNow: T0.AddSeconds(1)), Is.False);
        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_evict", 0, 2, "text", "msg_2", utcNow: T0.AddSeconds(1)), Is.True);
        Assert.That(tracker.TrySuppressIncomingObservation("wechat", "wxid_evict", 0, 16_385, "text", "msg_16385", utcNow: T0.AddSeconds(1)), Is.True);
    }

    [Test]
    public void GroupAtMention_BoundaryAware_DoesNotSwallowPhoneNotXing_WhileSuppressingValidAtMentions()
    {
        var tracker = new OutboundEchoTracker();

        // P4C: Connector armed group "@Alice 行" and downgraded to 3s grace (e.g. 发送未确权).
        // Genuine phone "@Bob 不行" MUST NOT be swallowed or consume the active ticket!
        long graceTicket = tracker.ArmTicket("wechat", (string[])["room_p4c@chatroom"], (string[])["text"], "行", hasAtMentions: true, "dl_p4c_1", T0);
        tracker.DowngradeToShortGrace(graceTicket, TimeSpan.FromSeconds(3), T0.AddSeconds(1));

        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "room_p4c@chatroom", 0, 1101, "text", "@Bob 不行", utcNow: T0.AddSeconds(1.5)),
            Is.False);

        // Connector's own late "@Alice 行" within 3s grace STILL suppresses because "@Bob 不行" did NOT consume the ticket
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "room_p4c@chatroom", 0, 1102, "text", "@Alice 行", utcNow: T0.AddSeconds(2)),
            Is.True);

        // Active ticket with single-char "a" must NOT swallow "@Bob ba"
        _ = tracker.ArmTicket("wechat", (string[])["room_p4c@chatroom"], (string[])["text"], "a", hasAtMentions: true, "dl_p4c_2", T0.AddSeconds(5));
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "room_p4c@chatroom", 0, 1103, "text", "@Bob ba", utcNow: T0.AddSeconds(5.5)),
            Is.False);

        // All valid leading-@ separator variants MUST suppress
        string[] validAtVariants =
        [
            "@Nick With Space a",
            "@Nick\u2005With\u2005Space\u2005a",
            "@Alice @Bob a",
            "@所有人 a"
        ];
        for (int i = 0; i < validAtVariants.Length; i++)
        {
            var variantTracker = new OutboundEchoTracker();
            _ = variantTracker.ArmTicket("wechat", (string[])["room_p4c@chatroom"], (string[])["text"], "a", hasAtMentions: true, $"dl_var_{i}", T0);
            Assert.That(
                variantTracker.TrySuppressIncomingObservation("wechat", "room_p4c@chatroom", 0, 1200 + i, "text", validAtVariants[i], utcNow: T0.AddSeconds(1)),
                Is.True,
                $"Expected suppression for variant: {validAtVariants[i]}");
        }
    }

    [Test]
    public void GroupAtMention_MultiWordNickAndLongBodyOver510Chars_SuppressedBeforeConfirmDelivery()
    {
        // P4B: Body > 498 chars (510 and 600 chars) + "@Nick With Space " must match NormalizedBody (512-char body cap)
        foreach (int bodyLen in new[] { 510, 600 })
        {
            string body = new('a', bodyLen);
            string sent = OcrTextMatcher.PrependAtMentionText(body, (string[])["Nick With Space"]);

            var tracker = new OutboundEchoTracker();
            _ = tracker.ArmTicket("wechat", (string[])["room_p4b@chatroom"], (string[])["text"], body, hasAtMentions: true, $"dl_p4b_{bodyLen}", T0);

            Assert.That(
                tracker.TrySuppressIncomingObservation("wechat", "room_p4b@chatroom", 0, 1300 + bodyLen, "text", sent, utcNow: T0.AddMilliseconds(200)),
                Is.True,
                $"Expected pre-confirm suppression for body length {bodyLen}");

            // Respects HasAtMentions gating: non-@ ticket MUST NOT match @Nick With Space + long body
            var nonAtTracker = new OutboundEchoTracker();
            _ = nonAtTracker.ArmTicket("wechat", (string[])["room_p4b@chatroom"], (string[])["text"], body, hasAtMentions: false, $"dl_p4b_nonat_{bodyLen}", T0);
            Assert.That(
                nonAtTracker.TrySuppressIncomingObservation("wechat", "room_p4b@chatroom", 0, 2300 + bodyLen, "text", sent, utcNow: T0.AddMilliseconds(200)),
                Is.False,
                $"Non-@ ticket must not suppress @mention body length {bodyLen}");
        }
    }

    [Test]
    public void ConfirmDelivery_InvalidZeroRowTuple_FallsBackToTextGraceInsteadOfSilentConsume()
    {
        var tracker = new OutboundEchoTracker();
        long ticketId = tracker.ArmTicket("wechat", (string[])["wxid_zero"], (string[])["text"], "测试消息", hasAtMentions: false, "dl_zero", T0);

        // Passing invalid (0, 0) must NOT mark ticket consumed without binding _suppressedRows
        tracker.ConfirmDelivery(ticketId, "wechat", (string[])["wxid_zero"], ((int, long)[])[(0, 0)], "测试消息", T0.AddSeconds(1));

        // Actual message observation within 15s text fallback cap still suppresses AND binds real (0, 1401)
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_zero", 0, 1401, "text", "测试消息", utcNow: T0.AddSeconds(5)),
            Is.True);

        // Re-observing row (0, 1401) later stays suppressed, while distinct phone row (0, 1402) passes
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_zero", 0, 1401, "text", "测试消息", utcNow: T0.AddMinutes(5)),
            Is.True);
        Assert.That(
            tracker.TrySuppressIncomingObservation("wechat", "wxid_zero", 0, 1402, "text", "测试消息", utcNow: T0.AddMinutes(5)),
            Is.False);
    }

    [Test]
    public void DispatchSuffixStripping_ManualResendQueueDrainAndStacked_PrunesGraceTicketAndPreservesPhoneSelfSent()
    {
        foreach (string[] suffixChain in new[]
        {
            new[] { "_m2" },
            new[] { "_q3" },
            new[] { "_q1_r1_2" },
            new[] { "_q1", "_q1_r1_2_m3" }
        })
        {
            var tracker = new OutboundEchoTracker();
            const string peer = "wxid_suffix_peer";
            const string baseId = "dl_1760000000000_10";
            const string body = "同内容消息";

            long currentTicket = tracker.ArmTicket("wechat", (string[])[peer], (string[])["text"], body, hasAtMentions: false, baseId, T0);
            for (int i = 0; i < suffixChain.Length; i++)
            {
                DateTimeOffset stepTime = T0.AddSeconds(i + 1);
                tracker.DowngradeToShortGrace(currentTicket, TimeSpan.FromSeconds(3), stepTime);
                currentTicket = tracker.ArmTicket(
                    "wechat",
                    (string[])[peer],
                    (string[])["text"],
                    body,
                    hasAtMentions: false,
                    baseId + suffixChain[i],
                    stepTime.AddMilliseconds(200));
            }

            long confirmedLocalId = 1500;
            tracker.ConfirmDelivery(
                currentTicket,
                "wechat",
                (string[])[peer],
                ((int, long)[])[(0, confirmedLocalId)],
                effectiveSentText: body,
                utcNow: T0.AddSeconds(suffixChain.Length + 1));

            // Connector's own delivered row is suppressed immediately and after wx4:s: transition
            Assert.That(
                tracker.TrySuppressIncomingObservation("wechat", peer, 0, confirmedLocalId, "text", body, utcNow: T0.AddSeconds(suffixChain.Length + 1.2)),
                Is.True,
                $"Connector row must be suppressed for chain [{string.Join(",", suffixChain)}]");
            Assert.That(
                tracker.TrySuppressIncomingObservation("wechat", peer, 0, confirmedLocalId, "text", body, utcNow: T0.AddMinutes(10)),
                Is.True);

            // Genuine phone self-sent identical text arriving immediately after ConfirmDelivery MUST NOT be swallowed by prior grace tickets
            Assert.That(
                tracker.TrySuppressIncomingObservation("wechat", peer, 0, confirmedLocalId + 1, "text", body, utcNow: T0.AddSeconds(suffixChain.Length + 1.3)),
                Is.False,
                $"Genuine phone message must NOT be suppressed by orphaned grace ticket for chain [{string.Join(",", suffixChain)}]");
        }
    }
}
