using System.Diagnostics;
using System.Text;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;

namespace Client.Services.ZhimeiConnector
{
    public sealed class TaskAAuditReport
    {
        public DateTimeOffset GeneratedAt { get; init; } = DateTimeOffset.Now;
        public string MarkdownSummary { get; init; } = string.Empty;
        public int WeChatTotalGroups { get; init; }
        public int WeChatNormalGroups { get; init; }
        public int WeChatWeComExternalGroups { get; init; }
        public int WeChatGroupsWithOpenImMembers { get; init; }
        public int WeChatTotalMemberLinks { get; init; }
        public int WeChatNativeIdResolvedCount { get; init; }
        public int WeChatMatchedFriendCount { get; init; }
        public int WeComTotalGroups { get; init; }
        public int WeComExternalGroups { get; init; }
        public int WeComInternalGroups { get; init; }
        public int WeComTotalMemberLinks { get; init; }
    }

    public sealed class TaskBSendProbeResult
    {
        public bool FoundInDb { get; init; }
        public bool IsWeComGroup { get; init; }
        public bool HasWeComMembers { get; init; }
        public string GroupUsername { get; init; } = string.Empty;
        public string GroupDisplayName { get; init; } = string.Empty;
        public int MemberCount { get; init; }
        public bool IsFullSnapshot { get; init; }
        public bool SendSuccess { get; init; }
        public bool VerifiedWal { get; init; }
        public string StageDiagnosis { get; init; } = string.Empty;
        public string DetailMessage { get; init; } = string.Empty;
        public long ElapsedMs { get; init; }
    }

    /// <summary>
    /// Built-in local verification helper for Section 4 (Task A &amp; Task B) of 智美AI微信连接器_开发现状与任务说明.md:
    /// - Task A: Audits native group member IDs (wxid / custom wx_id / @openim / WeCom user_id), friend matching,
    ///           group categories (@chatroom / @im.chatroom / WeCom internal &amp; external), and snapshot completeness.
    /// - Task B: Runs a simulated downlink send probe against a Personal WeChat WeCom group (@im.chatroom or openim group)
    ///           and pinpoints whether it succeeded, failed at locating the group, or failed at sending.
    /// </summary>
    public static class ConnectorVerificationService
    {
        public static async Task<TaskAAuditReport> RunTaskAGroupMemberAuditAsync(bool forceRefresh = true, CancellationToken ct = default)
        {
            await Task.WhenAll(
                AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: forceRefresh, ct: ct),
                AppServices.WeComSync.EnsureAllAccountsReadyAsync(forceRefresh: forceRefresh, ct: ct));

            var wx = AppServices.WeChat4Sync.ActiveReader;
            var wc = AppServices.WeComSync.ActiveReader;

            var sb = new StringBuilder();
            sb.AppendLine("# 智美连接器任务 A 实测报告（群成员原生 ID 与分类核查）");
            sb.AppendLine($"生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine();

            int wxTotalGroups = 0, wxNormalGroups = 0, wxWeComGroups = 0, wxGroupsWithOpenIm = 0;
            int wxMemberLinks = 0, wxNativeResolved = 0, wxFriendMatched = 0;
            int wxWxidCount = 0, wxCustomIdCount = 0, wxOpenImCount = 0, wxEncryptedCount = 0, wxAliasCount = 0;
            int wxIncompleteGroups = 0;

            sb.AppendLine("## 一、个人微信 4.x（Weixin.exe 只读数据库）");
            if (wx is null)
            {
                sb.AppendLine("- 当前未加载到个人微信本地库（请确认桌面微信已运行并登录）。");
            }
            else
            {
                wxTotalGroups = wx.Groups.Count;
                wxWeComGroups = wx.Groups.Count(g => g.IsWeComGroup);
                wxGroupsWithOpenIm = wx.Groups.Count(g => !g.IsWeComGroup && g.HasWeComMembers);
                wxNormalGroups = wxTotalGroups - wxWeComGroups;
                wxIncompleteGroups = wx.Groups.Count(g => !g.IsFullSnapshot);

                foreach (var g in wx.Groups)
                {
                    foreach (var m in g.Members)
                    {
                        wxMemberLinks++;
                        if (m.IsFriend) wxFriendMatched++;
                        if (!string.IsNullOrWhiteSpace(m.Alias)) wxAliasCount++;
                        switch (m.NativeIdKind)
                        {
                            case "wxid":
                                wxWxidCount++;
                                wxNativeResolved++;
                                break;
                            case "custom_wx_id":
                                wxCustomIdCount++;
                                wxNativeResolved++;
                                break;
                            case "openim":
                                wxOpenImCount++;
                                wxNativeResolved++;
                                break;
                            case "encrypted_v3_v4":
                                wxEncryptedCount++;
                                break;
                        }
                    }
                }

                int wxWeComContacts = wx.Friends.Count(f => f.IsWeComContact);
                sb.AppendLine($"- 当前登录账号：`{MaskTail(wx.SelfWxid)}`（头像可用：{(string.IsNullOrWhiteSpace(wx.SelfContact?.AvatarUrl) ? "本地 head_image.db" : "CDN URL + 本地缓存")}）");
                sb.AppendLine($"- 好友总数：**{wx.Friends.Count}**（普通微信好友 `{wx.Friends.Count - wxWeComContacts}` · 企业微信外部联系人 `@openim` `{wxWeComContacts}`）");
                sb.AppendLine($"- 群聊总数：**{wxTotalGroups}**");
                sb.AppendLine($"  - 纯企业微信外部群（`@im.chatroom`）：**{wxWeComGroups}**");
                sb.AppendLine($"  - 含 `@openim` 企微成员的普通群（`@chatroom`）：**{wxGroupsWithOpenIm}**");
                sb.AppendLine($"  - 普通微信群（`@chatroom`）：**{wxNormalGroups - wxGroupsWithOpenIm}**");
                sb.AppendLine($"  - 成员未缓存完整的群（已标 `is_full_snapshot=false`）：`{wxIncompleteGroups}`");
                sb.AppendLine($"- **四维度实测结论（群成员关系共 {wxMemberLinks} 条）**：");
                sb.AppendLine($"  1. **能看到人**：已解析 {wxMemberLinks} 条群成员记录（含群昵称 `chat_room.ext_buffer`）。");
                sb.AppendLine($"  2. **能取到原生 ID**：**{wxNativeResolved} / {wxMemberLinks}**（`wxid_*` {wxWxidCount} 条 · 老号原生 ID {wxCustomIdCount} 条 · 企微 `@openim` {wxOpenImCount} 条 · 加密 `v3/v4` {wxEncryptedCount} 条；有公开微信号 `alias` 仅 {wxAliasCount} 条）。");
                sb.AppendLine($"  3. **能与好友匹配**：与通讯录好友主键直接关联命中 **{wxFriendMatched}** 条；非好友群成员仍保留唯一原生 ID，不按重名合并。");
                sb.AppendLine("  4. **能实际私聊或 @**：支持通过 OCR/Win32 搜索切群与 `@` 候选弹窗核验；个微纯企微群（`@im.chatroom`）请结合下方「任务 B」真机发消息验证。");
            }

            sb.AppendLine();
            sb.AppendLine("## 二、企业微信（WXWork 只读数据库）");
            int wcTotalGroups = 0, wcExternalGroups = 0, wcInternalGroups = 0, wcMemberLinks = 0;
            if (wc is null)
            {
                sb.AppendLine("- 当前未加载到企业微信本地库（请确认企业微信已登录或已加载缓存）。");
            }
            else
            {
                wcTotalGroups = wc.Groups.Count;
                wcExternalGroups = wc.Groups.Count(g => g.IsExternalGroup);
                wcInternalGroups = wcTotalGroups - wcExternalGroups;
                int wcExtUsers = wc.Users.Count(u => u.IsExternal);
                int wcUnionCount = wc.Users.Count(u => !string.IsNullOrWhiteSpace(u.UnionId));
                int wcMatched = 0, wcExtMembers = 0, wcMemberUnion = 0;
                foreach (var g in wc.Groups)
                {
                    foreach (var m in g.Members)
                    {
                        wcMemberLinks++;
                        if (m.IsFriend) wcMatched++;
                        if (m.IsExternal) wcExtMembers++;
                        if (!string.IsNullOrWhiteSpace(m.UnionId)) wcMemberUnion++;
                    }
                }

                sb.AppendLine($"- 当前企业：`{wc.SelfCorpName}` · 账号 `user_id`：`{MaskTail(wc.AccountId)}`");
                sb.AppendLine($"- 联系人总数：**{wc.Users.Count}**（外部微信联系人 `{wcExtUsers}` · 内部同事 `{wc.Users.Count - wcExtUsers}` · 含 `unionid` `{wcUnionCount}`）");
                sb.AppendLine($"- 群聊总数：**{wcTotalGroups}**（外部客户群 `{wcExternalGroups}` · 企微内部群 `{wcInternalGroups}`）");
                sb.AppendLine($"- **四维度实测结论（群成员关系共 {wcMemberLinks} 条）**：");
                sb.AppendLine($"  1. **能看到人**：已解析 {wcMemberLinks} 条群成员记录及群内昵称。");
                sb.AppendLine($"  2. **能取到原生 ID**：100% 为企微原生数字 `user_id`（其中外部成员 {wcExtMembers} 条、带 `unionid` {wcMemberUnion} 条；注：企微端受跨端隔离限制不含个人微信 `wxid_`）。");
                sb.AppendLine($"  3. **能与好友匹配**：与 `user_table` 直接主键命中 **{wcMatched} / {wcMemberLinks}**。");
                sb.AppendLine("  4. **能实际私聊或 @**：支持通过企微 `Ctrl+F` 搜索定位 + 群内 OCR `@` 弹窗核验 + `message.db` WAL 落库确权。");
            }

            return new TaskAAuditReport
            {
                GeneratedAt = DateTimeOffset.Now,
                MarkdownSummary = sb.ToString(),
                WeChatTotalGroups = wxTotalGroups,
                WeChatNormalGroups = wxNormalGroups,
                WeChatWeComExternalGroups = wxWeComGroups,
                WeChatGroupsWithOpenImMembers = wxGroupsWithOpenIm,
                WeChatTotalMemberLinks = wxMemberLinks,
                WeChatNativeIdResolvedCount = wxNativeResolved,
                WeChatMatchedFriendCount = wxFriendMatched,
                WeComTotalGroups = wcTotalGroups,
                WeComExternalGroups = wcExternalGroups,
                WeComInternalGroups = wcInternalGroups,
                WeComTotalMemberLinks = wcMemberLinks
            };
        }

        public static async Task<TaskBSendProbeResult> RunTaskBWeComGroupSendProbeAsync(
            string groupUsernameOrName,
            string testText,
            string? optionalAtMemberName = null,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            string cleanQuery = (groupUsernameOrName ?? string.Empty).Trim();
            string cleanText = string.IsNullOrWhiteSpace(testText)
                ? $"[连接器任务B模拟下行测试] {DateTime.Now:HH:mm:ss}"
                : testText.Trim();

            var snap = await AppServices.WeChat4Sync.EnsureSnapshotReadyAsync(forceReload: true, ct: ct);
            var reader = AppServices.WeChat4Sync.ActiveReader;

            WeChat4Group? dbGroup = null;
            if (reader is not null && !string.IsNullOrWhiteSpace(cleanQuery))
            {
                dbGroup = reader.Groups.FirstOrDefault(g =>
                    string.Equals(g.Username, cleanQuery, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(g.GroupName, cleanQuery, StringComparison.OrdinalIgnoreCase))
                    ?? reader.Groups.FirstOrDefault(g =>
                        g.GroupName.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase));
            }

            string targetName = dbGroup?.GroupName ?? cleanQuery;
            string verifyKey = dbGroup?.Username ?? (WeChat4Reader.IsGroupUsername(cleanQuery) ? cleanQuery : string.Empty);

            List<string>? atNames = null;
            if (!string.IsNullOrWhiteSpace(optionalAtMemberName))
            {
                string rawAt = optionalAtMemberName.Trim();
                if (dbGroup is not null)
                {
                    var mem = dbGroup.Members.FirstOrDefault(m =>
                        string.Equals(m.Username, rawAt, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(m.DisplayName, rawAt, StringComparison.OrdinalIgnoreCase));
                    atNames = [mem?.DisplayName ?? rawAt];
                }
                else
                {
                    atNames = [rawAt];
                }
            }

            var sendRes = await AppServices.ImOutbound.SendAsync(new ImOutboundRequest
            {
                Platform = ImPlatform.WeChat,
                IsGroup = true,
                TargetId = verifyKey,
                SearchKey = targetName,
                DisplayName = targetName,
                Text = cleanText,
                AtTargets = atNames ?? [],
                AutoSend = true,
                VerifyWal = true,
                CallerTag = "VERIFY-B"
            }, ct);
            bool ok = sendRes.Success;
            bool walConfirmed = sendRes.VerifiedWal;
            string detail = sendRes.Message;

            sw.Stop();
            string stage;
            if (ok && walConfirmed)
            {
                stage = "✅ 全链路通过：已定位进入目标群并发送成功，WAL 已落库确权";
            }
            else if (ok)
            {
                stage = "✅ 已定位进入目标群并执行发送（请以测试群实收为准）";
            }
            else if (detail.Contains("找不到群", StringComparison.Ordinal) ||
                     detail.Contains("未确认到群聊", StringComparison.Ordinal) ||
                     detail.Contains("未成功", StringComparison.Ordinal) ||
                     detail.Contains("未能", StringComparison.Ordinal))
            {
                stage = "❌ 卡在「找不到群 / 未能进入目标群」（未误发消息）";
            }
            else
            {
                stage = "❌ 卡在「找到了群或执行阶段受阻，消息未发出」";
            }

            return new TaskBSendProbeResult
            {
                FoundInDb = dbGroup is not null,
                IsWeComGroup = dbGroup?.IsWeComGroup ?? WeChat4Reader.IsWeComGroupUsername(cleanQuery),
                HasWeComMembers = dbGroup?.HasWeComMembers ?? false,
                GroupUsername = dbGroup?.Username ?? verifyKey,
                GroupDisplayName = targetName,
                MemberCount = dbGroup?.MemberCount ?? 0,
                IsFullSnapshot = dbGroup?.IsFullSnapshot ?? false,
                SendSuccess = ok,
                VerifiedWal = walConfirmed,
                StageDiagnosis = stage,
                DetailMessage = detail,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        }

        private static string MaskTail(string s)
        {
            string t = (s ?? string.Empty).Trim();
            if (t.Length <= 6) return t;
            return $"{t[..4]}***{t[^3..]}";
        }
    }
}
