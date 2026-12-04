using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using Client.Models;
using Client.Services;
using Client.Services.WeComDb;
using Client.Services.ZhimeiConnector;
using NUnit.Framework;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace Client.Tests;

[TestFixture]
public sealed class WeComOcrRpaTests
{
    // =========================================================================
    // R3: Non-Chat Session Gating (WeComReader)
    // =========================================================================

    [Test]
    public void WeComReader_IsSelfConversationId_BlocksSelfVariantsAndAllowsPeerAndGroup()
    {
        Assert.That(WeComReader.IsSelfConversationId("S:self01_self01", selfUserId: "self01"), Is.True);
        Assert.That(WeComReader.IsSelfConversationId("s:SELF01_self01", selfUserId: "self01"), Is.True);
        Assert.That(WeComReader.IsSelfConversationId("S:acct01_acct01", accountId: "acct01"), Is.True);
        Assert.That(WeComReader.IsSelfConversationId("S:abc123_abc123"), Is.True);
        Assert.That(WeComReader.IsSelfConversationId("S:user_a_user_a"), Is.True); // symmetric across center '_' (self="user_a")
        Assert.That(WeComReader.IsSelfConversationId("S:user_a_user_b"), Is.False);
        Assert.That(WeComReader.IsSelfConversationId("S:user_a_user_a", selfUserId: "user_a"), Is.True);

        Assert.That(WeComReader.IsSelfConversationId("S:self01_peer02", selfUserId: "self01"), Is.False);
        Assert.That(WeComReader.IsSelfConversationId("R:172055180323330", selfUserId: "self01"), Is.False);
        Assert.That(WeComReader.IsSelfConversationId(null, selfUserId: "self01"), Is.False);
        Assert.That(WeComReader.IsSelfConversationId("   ", selfUserId: "self01"), Is.False);
    }

    [Test]
    public void WeComReader_IsKnownNonChatIdentifierOrTitle_BlocksBuiltInNonChatAndAllowsNormalChats()
    {
        string[] blocked =
        [
            "文件传输助手",
            "filehelper",
            "file_helper",
            "fileassistant",
            "ww_filehelper",
            "企业微信团队",
            "企业微信团队 (官方)",
            "企业微信团队（官方）",
            "wxworkteam",
            "wecomteam",
            "微信团队",
            "weixin",
            "notifymessage",
            "fmessage",
            "审批",
            "打卡",
            "汇报",
            "微盘",
            "微文档",
            "收集表",
            "企业邮",
            "应用提醒",
            "应用通知",
            "系统通知",
            "系统消息",
            "服务通知",
            "安全通知",
            "登录操作通知",
            "安全中心",
            "日程通知",
            "会议通知",
            "公告",
            "微信客服",
            "企业微信客服",
            "sys_notice",
            "system_alert",
            "app_approval",
            "notify_123",
            "official_bot",
            "service_msg",
            "fake_1001",
            "gh_3dfda90e39d6",
            "bot_assistant",
            "sys:1001",
            "app:2002",
            "notify:3003",
            "foo@app",
            "approval_app",
            "my_sessionholder",
            "chat_session_holder",
            "folded_session_box"
        ];

        foreach (string item in blocked)
        {
            Assert.That(
                WeComReader.IsKnownNonChatIdentifierOrTitle(item),
                Is.True,
                $"Expected '{item}' to be blocked as WeCom non-chat.");
        }

        string[] allowed =
        [
            "张三",
            "李四 (产品经理)",
            "项目审批讨论群",
            "每日打卡交流群",
            "外部客户王五 @某某科技",
            "S:1688850001_1688850002",
            "R:109823481234"
        ];

        foreach (string item in allowed)
        {
            Assert.That(
                WeComReader.IsKnownNonChatIdentifierOrTitle(item),
                Is.False,
                $"Expected '{item}' to remain allowed.");
        }
    }

    [Test]
    public void WeComReader_EvaluateChatSessionEligibility_GatesSystemSelfNonChatAndAllowsPersonalAndGroup()
    {
        // System & empty unknown
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:a_b", "b", "b", "张三", "张三", isGroup: false, messageKind: "system", messageContent: "撤回了一条消息"),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:a_b", "b", "b", "张三", "张三", isGroup: false, messageKind: "unknown", messageContent: "  "),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:a_b", "b", "b", "张三", "张三", isGroup: false, messageKind: "unknown", messageContent: "收到"),
            Is.EqualTo(WeComSessionChatEligibility.AllowPersonalChat));

        // Missing both conversationId and peerId
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("", " ", "b", "张三", "张三", isGroup: false),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));

        // Self-chat by conversationId or peerId
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:u_self_u_self", "u_self", "u_self", "我", "我", isGroup: false, selfUserId: "u_self"),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:u_self_x", "u_self", "u_self", "我", "我", isGroup: false, selfUserId: "u_self"),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:acct1_x", "acct1", "acct1", "我", "我", isGroup: false, accountId: "acct1"),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));

        // Non-S/R prefixes
        foreach (string badConv in new[] { "A:1001", "N:1002", "B:1003", "APP:1004", "SYS:1005", "notify:1006", "foo@app" })
        {
            Assert.That(
                WeComReader.EvaluateChatSessionEligibility(badConv, "p1", "p1", "通知", "通知", isGroup: false),
                Is.EqualTo(WeComSessionChatEligibility.RejectNonChat),
                $"Expected '{badConv}' to be rejected.");
        }

        // Non-chat personal sessions via title/sender/peer
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:u_self_file", "filehelper", "filehelper", "文件传输助手", "文件传输助手", isGroup: false),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:u_self_team", "u_team", "u_team", "企业微信团队 (官方)", "企业微信团队", isGroup: false),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));

        // Legitimate personal chat
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("S:u_self_u_peer", "u_peer", "u_peer", "张三", "客户张三", isGroup: false, selfUserId: "u_self", accountId: "acct1", messageKind: "text", messageContent: "你好"),
            Is.EqualTo(WeComSessionChatEligibility.AllowPersonalChat));

        // Legitimate group chat even if a member name or message content mentions "审批" or "打卡"
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility(
                "R:12345",
                "12345",
                "u_member",
                "审批",
                "研发交付群",
                isGroup: true,
                selfUserId: "u_self",
                messageKind: "text",
                messageContent: "请大家完成审批和打卡"),
            Is.EqualTo(WeComSessionChatEligibility.AllowGroup));

        // Group chat whose own displayName is a system notice -> RejectNonChat
        Assert.That(
            WeComReader.EvaluateChatSessionEligibility("R:99999", "99999", "u_member", "张三", "系统通知", isGroup: true),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));
    }

    [Test]
    public void WeComReader_EvaluateMessageEligibility_ResolvesSenderWhenPeerIdMissing_AndGatesReaderRecords()
    {
        using var reader = CreateInMemoryWeComReader(
            accountId: "acct_self_01",
            selfUserId: "uid_self_01",
            users:
            [
                new WeComUserDto { UserId = "uid_team", Name = "企业微信团队 (官方)" },
                new WeComUserDto { UserId = "uid_app_remark", Name = "提醒账号", Remark = "应用提醒" },
                new WeComUserDto { UserId = "uid_peer", Name = "张三", Remark = "VIP客户张三" }
            ],
            groups:
            [
                new WeComGroupDto { ConversationId = "R:888001", RoomId = "888001", Name = "客户交付群" },
                new WeComGroupDto { ConversationId = "R:888002", RoomId = "888002", Name = "系统通知" }
            ]);

        Assert.That(WeComReader.EvaluateMessageEligibility(null, reader), Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));

        // Missing PeerId must still check SenderId against reader.FindUser(...)
        var teamWithMissingPeer = new WeComMessage
        {
            MessageId = 1,
            ConversationId = "S:uid_self_01",
            IsGroup = false,
            PeerId = string.Empty,
            SenderId = "uid_team",
            SenderName = string.Empty,
            Kind = "text",
            Content = "欢迎使用企业微信"
        };
        Assert.That(
            WeComReader.EvaluateMessageEligibility(teamWithMissingPeer, reader),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));

        // Blocked via user Remark
        var appRemarkMsg = new WeComMessage
        {
            MessageId = 2,
            ConversationId = "S:uid_self_01_uid_app_remark",
            IsGroup = false,
            PeerId = "uid_app_remark",
            SenderId = "uid_app_remark",
            Kind = "text",
            Content = "您有新的提醒"
        };
        Assert.That(
            WeComReader.EvaluateMessageEligibility(appRemarkMsg, reader),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));

        // Self-chat via SelfUser.UserId or AccountId
        Assert.That(
            WeComReader.EvaluateMessageEligibility(new WeComMessage
            {
                MessageId = 3,
                ConversationId = "S:uid_self_01_uid_self_01",
                PeerId = "uid_self_01",
                SenderId = "uid_self_01",
                Kind = "text",
                Content = "备忘录"
            }, reader),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));

        Assert.That(
            WeComReader.EvaluateMessageEligibility(new WeComMessage
            {
                MessageId = 4,
                ConversationId = "S:acct_self_01_acct_self_01",
                PeerId = "acct_self_01",
                SenderId = "acct_self_01",
                Kind = "text",
                Content = "备忘录"
            }, reader),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));

        // Legitimate personal message
        var validPersonal = new WeComMessage
        {
            MessageId = 5,
            ConversationId = "S:uid_self_01_uid_peer",
            IsGroup = false,
            PeerId = "uid_peer",
            SenderId = "uid_peer",
            SenderName = "张三",
            Kind = "text",
            Content = "下午安排会议"
        };
        Assert.That(
            WeComReader.EvaluateMessageEligibility(validPersonal, reader),
            Is.EqualTo(WeComSessionChatEligibility.AllowPersonalChat));

        // Legitimate group message mentioning "审批" and "打卡"
        var validGroup = new WeComMessage
        {
            MessageId = 6,
            ConversationId = "R:888001",
            IsGroup = true,
            PeerId = "888001",
            SenderId = "uid_peer",
            SenderName = "审批",
            Kind = "text",
            Content = "请记得审批和打卡"
        };
        Assert.That(
            WeComReader.EvaluateMessageEligibility(validGroup, reader),
            Is.EqualTo(WeComSessionChatEligibility.AllowGroup));

        // Blocked group whose group display name is "系统通知"
        var blockedGroup = new WeComMessage
        {
            MessageId = 7,
            ConversationId = "R:888002",
            IsGroup = true,
            PeerId = "888002",
            SenderId = "uid_peer",
            Kind = "text",
            Content = "通知内容"
        };
        Assert.That(
            WeComReader.EvaluateMessageEligibility(blockedGroup, reader),
            Is.EqualTo(WeComSessionChatEligibility.RejectNonChat));
    }

    // =========================================================================
    // R3: Defense-in-Depth Gating (WeChatOcrReadService & ZhimeiImConnectorService)
    // =========================================================================

    [Test]
    public void WeChatOcrReadService_EnqueueAutoRead_RejectsWeComNonChatTriggers()
    {
        bool prevAutoRead = AppServices.Settings.Current.RpaAutoOcrRead;
        AppServices.Settings.Current.RpaAutoOcrRead = true;
        try
        {
            using var svc = new WeChatOcrReadService();
            var pendingOrderField = typeof(WeChatOcrReadService).GetField(
                "_pendingOrder",
                BindingFlags.NonPublic | BindingFlags.Instance)!;

            var blockedCases = new (string Session, string Display, string Source, string? AccountId)[]
            {
                ("文件传输助手", "文件传输助手", "connector_auto", "acct_01"),
                ("filehelper", "文件传输助手", "sync_auto", "acct_01"),
                ("企业微信团队", "企业微信团队", "connector_auto", "acct_01"),
                ("S:u1", "企业微信团队 (官方)", "connector_auto", "acct_01"),
                ("S:acct_01_acct_01", "自己", "connector_auto", "acct_01"),
                ("S:self_x_self_x", "自己", "sync_auto", null),
                ("审批", "审批", "connector_auto", "acct_01"),
                ("打卡", "打卡", "sync_auto", "acct_01"),
                ("应用提醒", "应用提醒", "connector_auto", "acct_01"),
                ("系统通知", "系统通知", "sync_auto", "acct_01"),
                ("app_notice", "通知", "connector_auto", "acct_01"),
                ("notify:9001", "通知", "sync_auto", "acct_01")
            };

            foreach (var (session, display, source, acctId) in blockedCases)
            {
                svc.EnqueueAutoRead(new WeChatOcrReadTrigger
                {
                    Platform = ImPlatform.WeCom,
                    SessionUsername = session,
                    DisplayName = display,
                    AccountId = acctId,
                    IsGroup = false,
                    TriggerSource = source
                });
            }

            int pendingCount = ((System.Collections.ICollection)pendingOrderField.GetValue(svc)!).Count;
            Assert.That(pendingCount, Is.EqualTo(0));
            Assert.That(svc.TotalGateExecutions, Is.EqualTo(0));
            Assert.That(svc.LastGateExecutedTrigger, Is.Null);
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = prevAutoRead;
        }
    }

    [Test]
    public async Task ZhimeiPlatformChannel_ProcessSingleWeComEventAsync_BlocksNonChatBeforeUpstreamAndOcr()
    {
        const string accountId = "acct_gate_wecom_test";
        const string selfUid = "uid_self_gate";

        using var reader = CreateInMemoryWeComReader(
            accountId: accountId,
            selfUserId: selfUid,
            users:
            [
                new WeComUserDto { UserId = "uid_team_01", Name = "企业微信团队 (官方)" },
                new WeComUserDto { UserId = "uid_file_01", Name = "文件传输助手" }
            ],
            groups: []);

        var acct = new WeComAccountDir
        {
            AccountId = accountId,
            AccountPath = string.Empty,
            DataPath = string.Empty,
            CachePath = string.Empty,
            LastModified = DateTimeOffset.UtcNow
        };

        var cfg = new ConnectorConfigService();
        cfg.Local.WeCom.BoundAccountId = accountId;
        cfg.Local.WeCom.BoundDisplayName = "测试账号";
        cfg.Local.WeCom.BoundCorpName = "测试企业";

        bool prevAutoRead = AppServices.Settings.Current.RpaAutoOcrRead;
        AppServices.Settings.Current.RpaAutoOcrRead = true;
        AppServices.WeComSync.UpsertSnapshot(acct, reader, isPrimary: false);

        using var channel = new ZhimeiPlatformChannel("wechat_work", cfg);
        using var ws = new ClientWebSocket();

        var processMethod = typeof(ZhimeiPlatformChannel).GetMethod(
            "ProcessSingleWeComEventAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.That(processMethod, Is.Not.Null);

        var pendingOrderField = typeof(WeChatOcrReadService).GetField(
            "_pendingOrder",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        try
        {
            long gateBefore = AppServices.WeChatOcrRead.TotalGateExecutions;
            int pendingBefore = ((System.Collections.ICollection)pendingOrderField.GetValue(AppServices.WeChatOcrRead)!).Count;

            // Include a media message (Kind="image") for blocked targets: if gating fails to return early,
            // ProcessSingleWeComEventAsync would sleep 3*400ms=1200ms in TryLocateLocalMediaFile retry!
            var blockedMessages = new[]
            {
                new WeComMessage
                {
                    MessageId = 101,
                    ConversationId = "S:uid_self_gate_filehelper",
                    PeerId = "filehelper",
                    SenderId = "filehelper",
                    SenderName = "文件传输助手",
                    Kind = "image",
                    Content = "[图片]"
                },
                new WeComMessage
                {
                    MessageId = 102,
                    ConversationId = "S:uid_self_gate",
                    PeerId = string.Empty,
                    SenderId = "uid_team_01",
                    SenderName = string.Empty,
                    Kind = "image",
                    Content = "[图片]"
                },
                new WeComMessage
                {
                    MessageId = 103,
                    ConversationId = $"S:{selfUid}_{selfUid}",
                    PeerId = selfUid,
                    SenderId = selfUid,
                    SenderName = "我",
                    Kind = "text",
                    Content = "给自己发消息"
                },
                new WeComMessage
                {
                    MessageId = 104,
                    ConversationId = "A:approval_01",
                    PeerId = "审批",
                    SenderId = "审批",
                    SenderName = "审批",
                    Kind = "image",
                    Content = "审批通知"
                },
                new WeComMessage
                {
                    MessageId = 105,
                    ConversationId = "S:uid_self_gate_uid_file_01",
                    PeerId = "uid_file_01",
                    SenderId = "uid_file_01",
                    Kind = "text",
                    Content = "文件"
                },
                new WeComMessage
                {
                    MessageId = 106,
                    ConversationId = "S:uid_self_gate_peer",
                    PeerId = "peer",
                    SenderId = "peer",
                    Kind = "system",
                    Content = "系统消息"
                }
            };

            var sw = Stopwatch.StartNew();
            foreach (var msg in blockedMessages)
            {
                var ev = new WeComEvent
                {
                    EventKind = "message",
                    AccountId = accountId,
                    Message = msg
                };
                var task = (Task)processMethod.Invoke(channel, [ws, ev, CancellationToken.None])!;
                await task;
            }
            sw.Stop();

            Assert.That(channel.UpstreamSentCount, Is.EqualTo(0));
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(600),
                "Blocked non-chat WeCom events (including image events) must return immediately before media retry delays.");
            Assert.That(AppServices.WeChatOcrRead.TotalGateExecutions, Is.EqualTo(gateBefore));
            int pendingAfter = ((System.Collections.ICollection)pendingOrderField.GetValue(AppServices.WeChatOcrRead)!).Count;
            Assert.That(pendingAfter, Is.EqualTo(pendingBefore));
        }
        finally
        {
            AppServices.Settings.Current.RpaAutoOcrRead = prevAutoRead;
            _ = AppServices.WeComSync.RemoveSnapshotIfReaderMatches(accountId, reader);
        }
    }

    // =========================================================================
    // R1 & R2: Left-Rail Geometry, Filter Buttons, Unread Candidates & Send ROI
    // =========================================================================

    [Test]
    public void OcrTextMatcher_WeComFilterButtons_NonChatTitles_SendButtonRoi_AndTrailingBadges()
    {
        // 1. Group filter buttons
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("未读", "未读"), Is.True);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("未读 2", "未读"), Is.True);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("未读(12)", "未读"), Is.True);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("未读 99+", "未读"), Is.True);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("未读消息", "未读"), Is.False);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("单聊", "单聊"), Is.True);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText(" 单聊 ", "单聊"), Is.True);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("单聊 2", "单聊"), Is.False);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("群聊", "群聊"), Is.True);
        Assert.That(OcrTextMatcher.IsWeComGroupFilterButtonText("群聊(3)", "群聊"), Is.False);

        // 2. Blocked WeCom non-chat titles
        foreach (string title in new[]
        {
            "文件传输助手", "企业微信团队", "企业微信团队 (官方)", "企业微信团队（官方）",
            "审批", "打卡", "汇报", "微盘", "应用提醒", "系统通知", "服务通知", "微信客服"
        })
        {
            Assert.That(OcrTextMatcher.IsBlockedWeComNonChatTitle(title), Is.True, $"Expected '{title}' to be blocked.");
        }
        Assert.That(OcrTextMatcher.IsBlockedWeComNonChatTitle("张三"), Is.False);
        Assert.That(OcrTextMatcher.IsBlockedWeComNonChatTitle("项目审批讨论群 (8)"), Is.False);

        // 3. LocateSendButtonInRoi: right sidebar expanded (~80.5% width) vs collapsed (~95% width)
        // Main window ROI spans fx=0.56..1.00 (on 1120px width: cropWidth ~ 493px; 80.5% is X~274, 95% is X~437)
        var expandedSidebarRoi = new OcrRecognitionResult
        {
            ImageWidth = 493,
            ImageHeight = 152,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "按Enter键发送消息", Confidence = 0.96f, Bounds = new PixelRect(150, 118, 108, 20) },
                new OcrLineResult { Index = 2, Text = "发送(S)", Confidence = 0.98f, Bounds = new PixelRect(245, 114, 56, 26) }
            ]
        };
        var hitExpanded = OcrTextMatcher.LocateSendButtonInRoi(expandedSidebarRoi);
        Assert.That(hitExpanded, Is.Not.Null);
        Assert.That(hitExpanded!.Text, Is.EqualTo("发送(S)"));
        Assert.That(hitExpanded.Bounds.X, Is.EqualTo(245));

        var collapsedSidebarRoi = new OcrRecognitionResult
        {
            ImageWidth = 493,
            ImageHeight = 152,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "发送(S)", Confidence = 0.98f, Bounds = new PixelRect(410, 114, 56, 26) }
            ]
        };
        var hitCollapsed = OcrTextMatcher.LocateSendButtonInRoi(collapsedSidebarRoi);
        Assert.That(hitCollapsed, Is.Not.Null);
        Assert.That(hitCollapsed!.Text, Is.EqualTo("发送(S)"));
        Assert.That(hitCollapsed.Bounds.X, Is.EqualTo(410));

        // 4. TrailingWeComBadgeRegex via HasWeComBadge / NormalizeChatTitle
        Assert.That(OcrTextMatcher.HasWeComBadge("张三 @某某科技"), Is.True);
        Assert.That(OcrTextMatcher.NormalizeChatTitle("张三 @某某科技"), Is.EqualTo("张三"));
        Assert.That(OcrTextMatcher.HasWeComBadge("项目交流群 (6) 外部群"), Is.True);
        Assert.That(OcrTextMatcher.NormalizeChatTitle("项目交流群 (6) 外部群"), Is.EqualTo("项目交流群"));
        Assert.That(OcrTextMatcher.NormalizeChatTitle("王五 企业微信"), Is.EqualTo("王五"));
        Assert.That(OcrTextMatcher.NormalizeChatTitle("合作群 客户群"), Is.EqualTo("合作群"));
    }

    [Test]
    public void OcrRpaHelper_DetectWeComLeftRailFromInputs_DistinguishesCollapsedAndExpandedLayouts()
    {
        const int winW = 1120;
        const int winH = 760;
        const double scale = 1.0;
        var visRect = new Win32WindowHelper.RECT { Left = 100, Top = 80, Right = 100 + winW, Bottom = 80 + winH };
        int stripW = (int)Math.Ceiling(winW * 0.38); // 426px
        var railCropRect = new Win32WindowHelper.RECT { Left = 100, Top = 80 + (int)Math.Floor(winH * 0.42), Right = 100 + (int)Math.Ceiling(winW * 0.17), Bottom = 80 + winH };

        // 1. Collapsed left rail (~5% rail=56px, divider=308px -> 0.275)
        using var collapsedBmp = SynthesizeWeComLeftStripBitmap(stripW, winH, railRightX: 56, listDividerX: 308);
        var collapsedOcr = new OcrRecognitionResult
        {
            ImageWidth = railCropRect.Width,
            ImageHeight = railCropRect.Height,
            Lines = []
        };

        var collapsed = OcrRpaHelper.DetectWeComLeftRailFromInputs(visRect, collapsedBmp, collapsedOcr, railCropRect, scale);
        Assert.That(collapsed.IsExpanded, Is.False);
        Assert.That(collapsed.RailRightFrac, Is.InRange(0.045, 0.055));
        Assert.That(collapsed.ListDividerFrac, Is.InRange(0.265, 0.285));
        Assert.That(collapsed.UnreadButtonRect, Is.Null);
        Assert.That(collapsed.SingleChatButtonRect, Is.Null);
        Assert.That(collapsed.GroupChatButtonRect, Is.Null);
        Assert.That(collapsed.ExpandToggleFallbackPoint, Is.Not.Null);
        Assert.That(collapsed.ExpandToggleFallbackPoint!.Value.X, Is.InRange(visRect.Left + 10, visRect.Left + collapsed.RailRightX));
        Assert.That(collapsed.ExpandToggleFallbackPoint.Value.Y, Is.InRange(visRect.Bottom - 45, visRect.Bottom - 10));

        var (colListRect, colSearchBottomY) = OcrRpaHelper.ComputeWeComSessionListBounds(visRect, collapsed, scale);
        Assert.That(colListRect.Left, Is.EqualTo(visRect.Left + collapsed.RailRightX + 4));
        Assert.That(colListRect.Right, Is.EqualTo(visRect.Left + collapsed.ListDividerX - 4));
        Assert.That(colListRect.Top, Is.EqualTo(colSearchBottomY));

        // 2. Expanded left rail (~12.5% rail=140px, divider=381px -> 0.340) with 分组/未读/单聊/群聊
        using var expandedBmp = SynthesizeWeComLeftStripBitmap(stripW, winH, railRightX: 140, listDividerX: 381);
        int railCropTopOffset = railCropRect.Top - visRect.Top;
        var expandedOcr = new OcrRecognitionResult
        {
            ImageWidth = railCropRect.Width,
            ImageHeight = railCropRect.Height,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "分组", Confidence = 0.98f, Bounds = new PixelRect(18, 463 - railCropTopOffset, 32, 20) },
                new OcrLineResult { Index = 2, Text = "未读 2", Confidence = 0.97f, Bounds = new PixelRect(38, 501 - railCropTopOffset, 52, 20) },
                new OcrLineResult { Index = 3, Text = "单聊", Confidence = 0.98f, Bounds = new PixelRect(38, 566 - railCropTopOffset, 36, 20) },
                new OcrLineResult { Index = 4, Text = "群聊", Confidence = 0.98f, Bounds = new PixelRect(38, 598 - railCropTopOffset, 36, 20) },
                // Distractor outside 16% left rail must be ignored
                new OcrLineResult { Index = 5, Text = "群聊", Confidence = 0.95f, Bounds = new PixelRect(210, 480 - railCropTopOffset, 36, 20) }
            ]
        };

        var expanded = OcrRpaHelper.DetectWeComLeftRailFromInputs(visRect, expandedBmp, expandedOcr, railCropRect, scale);
        Assert.That(expanded.IsExpanded, Is.True);
        Assert.That(expanded.RailRightFrac, Is.InRange(0.115, 0.135));
        Assert.That(expanded.ListDividerFrac, Is.InRange(0.330, 0.350));
        Assert.That(expanded.UnreadButtonRect, Is.Not.Null);
        Assert.That(expanded.SingleChatButtonRect, Is.Not.Null);
        Assert.That(expanded.GroupChatButtonRect, Is.Not.Null);
        Assert.That(expanded.GroupChatButtonRect!.Value.X, Is.LessThan(visRect.Left + expanded.RailRightX));
        Assert.That(expanded.ExpandToggleFallbackPoint, Is.Null);

        var (expListRect, _) = OcrRpaHelper.ComputeWeComSessionListBounds(visRect, expanded, scale);
        Assert.That(expListRect.Left, Is.EqualTo(visRect.Left + expanded.RailRightX + 4));
        Assert.That(expListRect.Right, Is.EqualTo(visRect.Left + expanded.ListDividerX - 4));
        Assert.That(expListRect.Left, Is.GreaterThan(colListRect.Left));
        Assert.That(expListRect.Right, Is.GreaterThan(colListRect.Right));
    }

    [Test]
    public void OcrRpaHelper_ExtractWeComUnreadSessionCandidates_FiltersNonChatAndPrioritizesTarget()
    {
        var listCropRect = new Win32WindowHelper.RECT { Left = 144, Top = 144, Right = 380, Bottom = 760 };
        var listOcr = new OcrRecognitionResult
        {
            ImageWidth = listCropRect.Width,
            ImageHeight = listCropRect.Height,
            Lines =
            [
                // Blocked row 1: 文件传输助手
                new OcrLineResult { Index = 1, Text = "文件传输助手", Bounds = new PixelRect(46, 12, 92, 20) },
                new OcrLineResult { Index = 2, Text = "10:15", Bounds = new PixelRect(186, 12, 36, 18) },
                // Blocked row 2: 企业微信团队 (官方)
                new OcrLineResult { Index = 3, Text = "企业微信团队 (官方)", Bounds = new PixelRect(46, 68, 120, 20) },
                // Blocked row 3: 审批
                new OcrLineResult { Index = 4, Text = "审批", Bounds = new PixelRect(46, 124, 34, 20) },
                // Blocked row 4: 打卡
                new OcrLineResult { Index = 5, Text = "打卡", Bounds = new PixelRect(46, 178, 34, 20) },
                // Blocked row 5: 应用提醒
                new OcrLineResult { Index = 6, Text = "应用提醒", Bounds = new PixelRect(46, 232, 60, 20) },
                // Blocked row 6: 系统通知
                new OcrLineResult { Index = 7, Text = "系统通知", Bounds = new PixelRect(46, 286, 60, 20) },
                // Eligible non-target row: 李四
                new OcrLineResult { Index = 8, Text = "2", Bounds = new PixelRect(18, 340, 16, 16) },
                new OcrLineResult { Index = 9, Text = "李四", Bounds = new PixelRect(46, 340, 34, 20) },
                new OcrLineResult { Index = 10, Text = "10:30", Bounds = new PixelRect(186, 340, 36, 18) },
                new OcrLineResult { Index = 11, Text = "收到方案了吗", Bounds = new PixelRect(46, 364, 88, 18) },
                // Eligible non-target group row: 研发同步群 (5)
                new OcrLineResult { Index = 12, Text = "研发同步群 (5)", Bounds = new PixelRect(46, 408, 96, 20) },
                new OcrLineResult { Index = 13, Text = "下午两点开会", Bounds = new PixelRect(46, 432, 88, 18) },
                // Target row placed AFTER other eligible rows (matched via alternateDisplayNames "小张")
                new OcrLineResult { Index = 14, Text = "张三", Bounds = new PixelRect(46, 476, 34, 20) },
                new OcrLineResult { Index = 15, Text = "10:35", Bounds = new PixelRect(186, 476, 36, 18) },
                new OcrLineResult { Index = 16, Text = "合同已发请查收", Bounds = new PixelRect(46, 500, 98, 18) }
            ]
        };

        var candidates = OcrRpaHelper.ExtractWeComUnreadSessionCandidates(
            listOcr,
            listCropRect,
            targetDisplayName: "张总",
            alternateDisplayNames: (string[])["张三", "ZhangSan"],
            expectedPreview: "合同已发");

        Assert.That(candidates, Has.Count.EqualTo(3));
        Assert.That(candidates[0].IsTargetMatch, Is.True);
        Assert.That(candidates[0].Title, Is.EqualTo("张三"));

        var titles = candidates.Select(c => c.Title).ToList();
        Assert.That(titles, Does.Not.Contain("文件传输助手"));
        Assert.That(titles, Does.Not.Contain("企业微信团队 (官方)"));
        Assert.That(titles, Does.Not.Contain("审批"));
        Assert.That(titles, Does.Not.Contain("打卡"));
        Assert.That(titles, Does.Not.Contain("应用提醒"));
        Assert.That(titles, Does.Not.Contain("系统通知"));
        Assert.That(titles, Does.Contain("李四"));
        Assert.That(titles, Does.Contain("研发同步群 (5)"));

        foreach (var cand in candidates)
        {
            Assert.That(cand.ClickX, Is.InRange(listCropRect.Left, listCropRect.Right));
            Assert.That(cand.ClickY, Is.InRange(cand.RowRect.Y, cand.RowRect.Y + cand.RowRect.Height));
        }
    }

    [Test]
    public void OcrRpaHelper_EvaluateAtPopupCandidates_HandlesEmptyNoticeAndSlimRows()
    {
        // 1. Empty-search banner ("无搜索结果") must return PopupVisible: false even with large diff metrics
        var emptyNoticeOcr = new OcrRecognitionResult
        {
            ImageWidth = 320,
            ImageHeight = 140,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "无搜索结果", Bounds = new PixelRect(24, 16, 84, 22) },
                new OcrLineResult { Index = 2, Text = "快速会议", Bounds = new PixelRect(20, 96, 62, 20) },
                new OcrLineResult { Index = 3, Text = "发送(S)", Bounds = new PixelRect(240, 96, 56, 22) },
                new OcrLineResult { Index = 4, Text = "@不存在的人", Bounds = new PixelRect(20, 118, 90, 20) }
            ]
        };

        var emptyEval = OcrRpaHelper.EvaluateAtPopupCandidates(
            emptyNoticeOcr,
            publicLabel: "不存在的人",
            typedToken: "不存在的人",
            alternateMatchNames: null,
            hasSeparatePopupHwnd: false,
            diffWidth: 160,
            diffHeight: 42,
            diffPixels: 280,
            scale: 1.0);
        Assert.That(emptyEval.PopupVisible, Is.False);
        Assert.That(emptyEval.CandidateCount, Is.EqualTo(0));

        // 2. Slim-row WeCom @ popup (diffHeight=22 >= 20*s, diffPixels=95 >= 85) detects candidate rows and selects match
        var slimPopupOcr = new OcrRecognitionResult
        {
            ImageWidth = 320,
            ImageHeight = 140,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "所有人(2)", Bounds = new PixelRect(24, 12, 74, 22) },
                new OcrLineResult { Index = 2, Text = "张三", Bounds = new PixelRect(24, 42, 42, 22) },
                new OcrLineResult { Index = 3, Text = "@张", Bounds = new PixelRect(20, 108, 36, 20) }
            ]
        };

        var slimEval = OcrRpaHelper.EvaluateAtPopupCandidates(
            slimPopupOcr,
            publicLabel: "张三",
            typedToken: "张",
            alternateMatchNames: null,
            hasSeparatePopupHwnd: false,
            diffWidth: 110,
            diffHeight: 22,
            diffPixels: 95,
            scale: 1.0);
        Assert.That(slimEval.PopupVisible, Is.True);
        Assert.That(slimEval.CandidateCount, Is.EqualTo(2));
        Assert.That(slimEval.SelectedRowIndex, Is.EqualTo(1));
        Assert.That(slimEval.MatchedCandidateText, Is.EqualTo("张三"));
    }

    // =========================================================================
    // R1: Sequential Unread Loop, Preemption & Coalesce Key Isolation
    // =========================================================================

    [Test]
    public async Task WeChatOcrReadService_RunWeComUnreadReadLoopAsync_VisitsUpToMaxAndPreemptsOrCancels()
    {
        var candidates = Enumerable.Range(1, 5)
            .Select(i => new OcrRpaHelper.WeComUnreadSessionCandidate(
                Title: $"联系人{i}",
                RowSignature: $"sig_{i}",
                ClickX: 200,
                ClickY: 160 + i * 50,
                RowRect: new RectInt32(150, 140 + i * 50, 200, 46),
                IsTargetMatch: i == 1))
            .ToList();

        // 1. Visits up to maxSessions=3 sequentially
        var visited1 = new List<string>();
        var res1 = await WeChatOcrReadService.RunWeComUnreadReadLoopAsync(
            candidates,
            maxSessions: 3,
            clickAndReadSessionAsync: (cand, idx, _) =>
            {
                visited1.Add($"{idx}:{cand.Title}");
                return Task.FromResult(true);
            },
            hasPendingHighPriority: () => false,
            isEscapePressed: () => false,
            CancellationToken.None);

        Assert.That(res1.SessionsRead, Is.EqualTo(3));
        Assert.That(res1.PreemptedByHighPriority, Is.False);
        Assert.That(res1.Cancelled, Is.False);
        Assert.That(res1.VisitedTitles, Is.EqualTo(new[] { "联系人1", "联系人2", "联系人3" }));
        Assert.That(visited1, Is.EqualTo(new[] { "0:联系人1", "1:联系人2", "2:联系人3" }));

        // 2. High-priority downlink preemption between session 0 and session 1
        int readsBeforePreempt = 0;
        var res2 = await WeChatOcrReadService.RunWeComUnreadReadLoopAsync(
            candidates,
            maxSessions: 5,
            clickAndReadSessionAsync: (_, _, _) =>
            {
                readsBeforePreempt++;
                return Task.FromResult(true);
            },
            hasPendingHighPriority: () => readsBeforePreempt >= 1,
            isEscapePressed: () => false,
            CancellationToken.None);

        Assert.That(res2.SessionsRead, Is.EqualTo(1));
        Assert.That(res2.PreemptedByHighPriority, Is.True);
        Assert.That(res2.Cancelled, Is.False);
        Assert.That(res2.VisitedTitles, Is.EqualTo(new[] { "联系人1" }));

        // 3. Escape key aborts cleanly
        int readsBeforeEsc = 0;
        var res3 = await WeChatOcrReadService.RunWeComUnreadReadLoopAsync(
            candidates,
            maxSessions: 5,
            clickAndReadSessionAsync: (_, _, _) =>
            {
                readsBeforeEsc++;
                return Task.FromResult(true);
            },
            hasPendingHighPriority: () => false,
            isEscapePressed: () => readsBeforeEsc >= 1,
            CancellationToken.None);

        Assert.That(res3.SessionsRead, Is.EqualTo(1));
        Assert.That(res3.Cancelled, Is.True);
        Assert.That(res3.PreemptedByHighPriority, Is.False);

        // 4. CancellationToken aborts cleanly
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var res4 = await WeChatOcrReadService.RunWeComUnreadReadLoopAsync(
            candidates,
            maxSessions: 5,
            clickAndReadSessionAsync: (_, _, _) => Task.FromResult(true),
            hasPendingHighPriority: () => false,
            isEscapePressed: () => false,
            cts.Token);

        Assert.That(res4.SessionsRead, Is.EqualTo(0));
        Assert.That(res4.Cancelled, Is.True);
    }

    [Test]
    public void WeChatOcrReadService_BuildCoalesceKey_IsolatesWeComFromWeChat()
    {
        var defTrigger = new WeChatOcrReadTrigger();
        Assert.That(defTrigger.Platform, Is.EqualTo(ImPlatform.WeChat));
        Assert.That(defTrigger.AccountId, Is.Null);
        Assert.That(defTrigger.CorpName, Is.Null);

        var buildKey = typeof(WeChatOcrReadService).GetMethod(
            "BuildCoalesceKey",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.That(buildKey, Is.Not.Null);

        var wxTrigger = new WeChatOcrReadTrigger
        {
            Platform = ImPlatform.WeChat,
            SessionUsername = "wxid_shared_1",
            DisplayName = "张三",
            TargetHwnd = new nint(0x1234)
        };
        var wecomTrigger = new WeChatOcrReadTrigger
        {
            Platform = ImPlatform.WeCom,
            SessionUsername = "wxid_shared_1",
            DisplayName = "张三",
            TargetHwnd = new nint(0x1234)
        };

        string wxKey = (string)buildKey.Invoke(null, [wxTrigger])!;
        string wecomKey = (string)buildKey.Invoke(null, [wecomTrigger])!;

        Assert.That(wxKey, Is.EqualTo($"{new nint(0x1234)}:wxid_shared_1"));
        Assert.That(wecomKey, Does.StartWith("wecom:"));
        Assert.That(wecomKey, Is.Not.EqualTo(wxKey));
    }

    // =========================================================================
    // R2 & R4: Search Dropdown Matching, Header Guard & Zero VK_ESCAPE Audit
    // =========================================================================

    [Test]
    public void WeComAutoReplyExecutor_DropdownMatchingAndHeaderVerification_HandlesFallbackPolarityAndShift()
    {
        var locateDropdown = typeof(WeComAutoReplyExecutor).GetMethod(
            "LocateTargetInWeComDropdown",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var verifyTitle = typeof(WeComAutoReplyExecutor).GetMethod(
            "VerifyWeComTitle",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.That(locateDropdown, Is.Not.Null);
        Assert.That(verifyTitle, Is.Not.Null);

        // 1. Exact/strict match inside preferred section ("联系人") while blocking wrong-polarity group row ("张三 (5)")
        var dropdownStrictOcr = new OcrRecognitionResult
        {
            ImageWidth = 650,
            ImageHeight = 640,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "群聊", Bounds = new PixelRect(18, 28, 36, 20) },
                new OcrLineResult { Index = 2, Text = "张三 (5)", Bounds = new PixelRect(48, 62, 74, 22) },
                new OcrLineResult { Index = 3, Text = "联系人", Bounds = new PixelRect(18, 112, 48, 20) },
                new OcrLineResult { Index = 4, Text = "张三", Bounds = new PixelRect(48, 148, 42, 22) },
                new OcrLineResult { Index = 5, Text = "进入全局搜索 (Ctrl+Alt+F)", Bounds = new PixelRect(18, 210, 180, 20) },
                new OcrLineResult { Index = 6, Text = "张三", Bounds = new PixelRect(48, 250, 42, 22) }
            ]
        };

        var strictHit = (OcrLineResult?)locateDropdown.Invoke(null, [dropdownStrictOcr, "张三", "张三", false]);
        Assert.That(strictHit, Is.Not.Null);
        Assert.That(strictHit!.Text, Is.EqualTo("张三"));
        Assert.That(strictHit.Bounds.Y, Is.EqualTo(148));

        // 2. Fallback to #1 result inside confirmed preferred section when strict similarity < 0.70
        var dropdownFallbackOcr = new OcrRecognitionResult
        {
            ImageWidth = 650,
            ImageHeight = 640,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "联系人", Bounds = new PixelRect(18, 40, 48, 20) },
                new OcrLineResult { Index = 2, Text = "王五-研发部", Bounds = new PixelRect(48, 76, 98, 22) },
                new OcrLineResult { Index = 3, Text = "李四", Bounds = new PixelRect(48, 114, 42, 22) },
                new OcrLineResult { Index = 4, Text = "进入全局搜索 (Ctrl+Alt+F)", Bounds = new PixelRect(18, 165, 180, 20) }
            ]
        };

        var fallbackHit = (OcrLineResult?)locateDropdown.Invoke(null, [dropdownFallbackOcr, "ww_alias", "王总", false]);
        Assert.That(fallbackHit, Is.Not.Null);
        Assert.That(fallbackHit!.Text, Is.EqualTo("王五-研发部"));

        // 3. Stop-header boundary + empty-search banner must return null
        var emptyDropdownOcr = new OcrRecognitionResult
        {
            ImageWidth = 650,
            ImageHeight = 640,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "无搜索结果", Bounds = new PixelRect(48, 60, 88, 22) },
                new OcrLineResult { Index = 2, Text = "进入全局搜索 (Ctrl+Alt+F)", Bounds = new PixelRect(18, 110, 180, 20) },
                new OcrLineResult { Index = 3, Text = "王总", Bounds = new PixelRect(48, 160, 42, 22) }
            ]
        };
        var emptyHit = (OcrLineResult?)locateDropdown.Invoke(null, [emptyDropdownOcr, "王总", "王总", false]);
        Assert.That(emptyHit, Is.Null);

        // 4. VerifyWeComTitle rejects left-list row impersonation in full-window mode & enforces polarity
        var fullWinLeftRowOcr = new OcrRecognitionResult
        {
            ImageWidth = 1120,
            ImageHeight = 760,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "张三", Bounds = new PixelRect(190, 62, 42, 22) }, // inside expanded chat list (< 0.24*1120=268.8)
                new OcrLineResult { Index = 2, Text = "李四", Bounds = new PixelRect(402, 26, 42, 22) }  // actual open right-pane header
            ]
        };
        var leftImpersonationRes = ((bool Ok, string Header))verifyTitle.Invoke(null, [fullWinLeftRowOcr, "张三", false, 0.275, true])!;
        Assert.That(leftImpersonationRes.Ok, Is.False);

        // With expanded left rail (listDividerFrac=0.34), even a row at X=320 (0.286*W > 0.24*W) must be rejected in full-window mode
        var expandedLeftRowOcr = new OcrRecognitionResult
        {
            ImageWidth = 1120,
            ImageHeight = 760,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "张三", Bounds = new PixelRect(320, 62, 42, 22) },
                new OcrLineResult { Index = 2, Text = "李四", Bounds = new PixelRect(410, 26, 42, 22) }
            ]
        };
        var expandedLeftImpersonationRes = ((bool Ok, string Header))verifyTitle.Invoke(null, [expandedLeftRowOcr, "张三", false, 0.34, true])!;
        Assert.That(expandedLeftImpersonationRes.Ok, Is.False);

        var wrongPolarityOcr = new OcrRecognitionResult
        {
            ImageWidth = 740,
            ImageHeight = 120,
            Lines =
            [
                new OcrLineResult { Index = 1, Text = "张三 (5)", Bounds = new PixelRect(24, 24, 76, 24) }
            ]
        };
        var wrongPolarityRes = ((bool Ok, string Header))verifyTitle.Invoke(null, [wrongPolarityOcr, "张三", false, 0.275, false])!;
        Assert.That(wrongPolarityRes.Ok, Is.False);
    }

    [Test]
    public void R4_WeComRpaAndOcrPaths_NeverSendVkEscape_AndPreserveEscapePolling()
    {
        string repoRoot = FindRepoRoot();
        string wecomExecutorPath = Path.Combine(repoRoot, "Client.Core", "Services", "WeComAutoReplyExecutor.cs");
        string ocrReadPath = Path.Combine(repoRoot, "Client.Core", "Services", "WeChatOcrReadService.cs");

        string executorSrc = File.ReadAllText(wecomExecutorPath);
        Assert.That(
            executorSrc,
            Does.Not.Contain("SendVirtualKey(Win32WindowHelper.VK_ESCAPE)"),
            "WeComAutoReplyExecutor.cs must NEVER send VK_ESCAPE on WXWork.");
        Assert.That(
            executorSrc,
            Does.Contain("Win32WindowHelper.IsEscapePressed()"),
            "WeComAutoReplyExecutor.cs must preserve IsEscapePressed() user-abort polling.");

        string ocrReadSrc = File.ReadAllText(ocrReadPath);
        int wecomStartIdx = ocrReadSrc.IndexOf("internal static async Task<WeComUnreadReadLoopResult> RunWeComUnreadReadLoopAsync(", StringComparison.Ordinal);
        int wecomEndIdx = ocrReadSrc.IndexOf("private static async Task<nint> ResolveAndValidateTargetWindowAsync(", StringComparison.Ordinal);
        Assert.That(wecomStartIdx, Is.GreaterThan(0), "Expected RunWeComUnreadReadLoopAsync definition in WeChatOcrReadService.cs.");
        Assert.That(wecomEndIdx, Is.GreaterThan(wecomStartIdx), "Expected ResolveAndValidateTargetWindowAsync definition after WeCom methods.");
        string wecomSlice = ocrReadSrc[wecomStartIdx..wecomEndIdx];
        Assert.That(wecomSlice, Does.Contain("RunWeComReadInternalAsync"));
        Assert.That(wecomSlice, Does.Contain("DismissWeComPopupSafely"));
        Assert.That(
            wecomSlice,
            Does.Not.Contain("SendVirtualKey(Win32WindowHelper.VK_ESCAPE)"),
            "WeChatOcrReadService WeCom path must NEVER send VK_ESCAPE on WXWork.");
        Assert.That(
            ocrReadSrc,
            Does.Contain("Win32WindowHelper.IsEscapePressed()"),
            "WeChatOcrReadService.cs must preserve IsEscapePressed() user-abort polling.");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static WeComReader CreateInMemoryWeComReader(
        string accountId,
        string selfUserId,
        List<WeComUserDto> users,
        List<WeComGroupDto> groups)
    {
        var resp = new WeComSyncAcctResp
        {
            Ok = true,
            AccountId = accountId,
            SelfCorpId = "corp_test",
            SelfCorpName = "测试企业",
            SelfUser = new WeComUserDto
            {
                UserId = selfUserId,
                Name = "我自己",
                OwnerAccountId = accountId
            },
            Users = users,
            Sessions = groups,
            HasMoreUsers = false,
            HasMoreGroups = false
        };
        return new WeComReader(resp, accountId, string.Empty, string.Empty);
    }

    private static SoftwareBitmap SynthesizeWeComLeftStripBitmap(
        int width,
        int height,
        int railRightX,
        int listDividerX)
    {
        byte[] bgra = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int rowOff = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int i = rowOff + x * 4;
                if (x < railRightX)
                {
                    bgra[i] = 46; bgra[i + 1] = 46; bgra[i + 2] = 46; bgra[i + 3] = 255;
                }
                else if (x == railRightX)
                {
                    bgra[i] = 216; bgra[i + 1] = 216; bgra[i + 2] = 216; bgra[i + 3] = 255;
                }
                else if (x < listDividerX)
                {
                    bgra[i] = 245; bgra[i + 1] = 245; bgra[i + 2] = 245; bgra[i + 3] = 255;
                }
                else if (x == listDividerX)
                {
                    bgra[i] = 205; bgra[i + 1] = 205; bgra[i + 2] = 205; bgra[i + 3] = 255;
                }
                else
                {
                    bgra[i] = 255; bgra[i + 1] = 255; bgra[i + 2] = 255; bgra[i + 3] = 255;
                }
            }
        }

        return SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            width,
            height,
            BitmapAlphaMode.Premultiplied);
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
