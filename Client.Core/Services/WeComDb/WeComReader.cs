using System.Collections.Concurrent;
using System.Net.Http;

namespace Client.Services.WeComDb
{
    public enum WeComSessionChatEligibility
    {
        AllowGroup,
        AllowPersonalChat,
        RejectNonChat
    }

    public sealed class WeComReader : IDisposable
    {
        private static readonly HashSet<string> KnownNonChatExactIdentifiersOrTitles = new(StringComparer.OrdinalIgnoreCase)
        {
            "文件传输助手", "filehelper", "file_helper", "fileassistant", "file_assistant", "filetransfer", "ww_filehelper",
            "企业微信团队", "wxworkteam", "wecomteam", "wxwork_team", "wecom_team", "企微团队",
            "微信团队", "weixin", "notifymessage", "notification_messages", "newsapp", "fmessage",
            "微信客服", "企业微信客服", "企微助手",
            "应用提醒", "应用通知", "系统通知", "系统消息", "服务通知", "安全通知", "登录操作通知", "安全中心",
            "审批", "打卡", "汇报", "微盘", "微文档", "收集表", "企业邮", "日程通知", "会议通知", "公告"
        };

        private static readonly string[] KnownNonChatPrefixes =
        [
            "sys_", "system_", "app_", "notify_", "official_", "service_", "fake_", "gh_", "bot_",
            "sys:", "app:", "notify:"
        ];

        private static readonly string[] KnownNonChatSuffixes =
        [
            "@app", "_app", "sessionholder", "session_holder", "session_box"
        ];

        private static readonly HttpClient AvatarHttp = new()
        {
            Timeout = TimeSpan.FromSeconds(10),
        };

        private readonly Dictionary<string, WeComUser> _usersById = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, WeComGroup> _groupsByKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte[]> _avatarBytesCache = new(StringComparer.OrdinalIgnoreCase);
        private long _latestMessageId;
        private volatile bool _disposed;

        internal WeComReader(
            WeComSyncAcctResp initialSync,
            string accountId,
            string accountPath,
            string dataPath)
        {
            AccountId = !string.IsNullOrWhiteSpace(initialSync.AccountId) ? initialSync.AccountId : (accountId ?? string.Empty);
            AccountPath = !string.IsNullOrWhiteSpace(initialSync.AccountDir) ? initialSync.AccountDir : (accountPath ?? string.Empty);
            DataPath = dataPath ?? string.Empty;
            CacheDir = !string.IsNullOrWhiteSpace(initialSync.CacheDir) ? initialSync.CacheDir : AccountPath;
            CachePath = CacheDir;
            _latestMessageId = initialSync.LatestMessageId;

            LoadFromSyncResult(initialSync);
        }

        public string CacheDir { get; }
        public string AccountId { get; }
        public string AccountPath { get; }
        public string DataPath { get; }
        public string CachePath { get; }

        public WeComUser? SelfUser { get; private set; }
        public string SelfCorpId { get; private set; } = string.Empty;
        public string SelfCorpName { get; private set; } = string.Empty;
        public string SelfCorpLogoUrl { get; private set; } = string.Empty;
        public Dictionary<string, WeComCorpInfo> CorpsById { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<WeComUser> Users { get; } = [];
        public List<WeComGroup> Groups { get; } = [];
        internal bool IsDisposed => _disposed;

        public WeComUser? FindUser(string? userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return null;
            return _usersById.TryGetValue(userId.Trim(), out var user) ? user : null;
        }

        public WeComGroup? FindGroup(string? chatRoomIdOrConvId)
        {
            if (string.IsNullOrWhiteSpace(chatRoomIdOrConvId)) return null;
            string key = chatRoomIdOrConvId.Trim();
            if (_groupsByKey.TryGetValue(key, out var g)) return g;
            if (!key.StartsWith("R:", StringComparison.OrdinalIgnoreCase) &&
                _groupsByKey.TryGetValue("R:" + key, out g))
            {
                return g;
            }
            return null;
        }

        public static bool IsSelfConversationId(
            string? conversationId,
            string? selfUserId = null,
            string? accountId = null)
        {
            if (string.IsNullOrWhiteSpace(conversationId)) return false;
            string conv = conversationId.Trim();
            if (!conv.StartsWith("S:", StringComparison.OrdinalIgnoreCase)) return false;

            string body = conv[2..].Trim();
            if (string.IsNullOrWhiteSpace(body)) return false;

            if (!string.IsNullOrWhiteSpace(selfUserId))
            {
                string self = selfUserId.Trim();
                if (body.Equals($"{self}_{self}", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(accountId))
            {
                string acct = accountId.Trim();
                if (body.Equals($"{acct}_{acct}", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (body.Length >= 3 && body.Length % 2 == 1 && body[body.Length / 2] == '_')
            {
                int half = body.Length / 2;
                if (body.AsSpan(0, half).Equals(body.AsSpan(half + 1), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string[] parts = body.Split('_');
            if (parts.Length == 2 &&
                !string.IsNullOrWhiteSpace(parts[0]) &&
                parts[0].Trim().Equals(parts[1].Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool IsKnownNonChatIdentifierOrTitle(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string trimmed = value.Trim();

            if (KnownNonChatExactIdentifiersOrTitles.Contains(trimmed))
            {
                return true;
            }

            string normalizedCore = OcrTextMatcher.ExtractWeComNormalizedCore(trimmed);
            if (!string.IsNullOrEmpty(normalizedCore) &&
                KnownNonChatExactIdentifiersOrTitles.Contains(normalizedCore))
            {
                return true;
            }

            foreach (string prefix in KnownNonChatPrefixes)
            {
                if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            foreach (string suffix in KnownNonChatSuffixes)
            {
                if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static WeComSessionChatEligibility EvaluateChatSessionEligibility(
            string? conversationId,
            string? peerId,
            string? senderId,
            string? senderName,
            string? displayName,
            bool isGroup,
            string? selfUserId = null,
            string? accountId = null,
            string? messageKind = null,
            string? messageContent = null)
        {
            string kind = (messageKind ?? string.Empty).Trim();
            if (string.Equals(kind, "system", StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(kind, "unknown", StringComparison.OrdinalIgnoreCase) &&
                 string.IsNullOrWhiteSpace(messageContent)))
            {
                return WeComSessionChatEligibility.RejectNonChat;
            }

            if (string.IsNullOrWhiteSpace(conversationId) && string.IsNullOrWhiteSpace(peerId))
            {
                return WeComSessionChatEligibility.RejectNonChat;
            }

            string conv = (conversationId ?? string.Empty).Trim();
            string peer = (peerId ?? string.Empty).Trim();

            if (IsSelfConversationId(conv, selfUserId, accountId))
            {
                return WeComSessionChatEligibility.RejectNonChat;
            }

            bool effectiveIsGroup = isGroup || conv.StartsWith("R:", StringComparison.OrdinalIgnoreCase);

            if (!effectiveIsGroup && !string.IsNullOrWhiteSpace(peer))
            {
                if ((!string.IsNullOrWhiteSpace(selfUserId) &&
                     peer.Equals(selfUserId.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(accountId) &&
                     peer.Equals(accountId.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return WeComSessionChatEligibility.RejectNonChat;
                }
            }

            if (!string.IsNullOrEmpty(conv) &&
                !conv.StartsWith("S:", StringComparison.OrdinalIgnoreCase) &&
                !conv.StartsWith("R:", StringComparison.OrdinalIgnoreCase))
            {
                if (conv.StartsWith("A:", StringComparison.OrdinalIgnoreCase) ||
                    conv.StartsWith("N:", StringComparison.OrdinalIgnoreCase) ||
                    conv.StartsWith("B:", StringComparison.OrdinalIgnoreCase) ||
                    conv.StartsWith("APP:", StringComparison.OrdinalIgnoreCase) ||
                    conv.StartsWith("SYS:", StringComparison.OrdinalIgnoreCase) ||
                    IsKnownNonChatIdentifierOrTitle(conv))
                {
                    return WeComSessionChatEligibility.RejectNonChat;
                }
            }

            if (effectiveIsGroup)
            {
                if (IsKnownNonChatIdentifierOrTitle(conv) ||
                    IsKnownNonChatIdentifierOrTitle(displayName))
                {
                    return WeComSessionChatEligibility.RejectNonChat;
                }
                return WeComSessionChatEligibility.AllowGroup;
            }

            if (IsKnownNonChatIdentifierOrTitle(conv) ||
                IsKnownNonChatIdentifierOrTitle(peer) ||
                IsKnownNonChatIdentifierOrTitle(senderId) ||
                IsKnownNonChatIdentifierOrTitle(senderName) ||
                IsKnownNonChatIdentifierOrTitle(displayName))
            {
                return WeComSessionChatEligibility.RejectNonChat;
            }

            if (conv.StartsWith("S:", StringComparison.OrdinalIgnoreCase))
            {
                string body = conv[2..].Trim();
                if (!body.Contains('_') && IsKnownNonChatIdentifierOrTitle(body))
                {
                    return WeComSessionChatEligibility.RejectNonChat;
                }
            }

            return WeComSessionChatEligibility.AllowPersonalChat;
        }

        public static WeComSessionChatEligibility EvaluateMessageEligibility(
            WeComMessage? message,
            WeComReader? reader = null,
            string? accountIdFallback = null)
        {
            if (message is null)
            {
                return WeComSessionChatEligibility.RejectNonChat;
            }

            string? selfUserId = reader?.SelfUser?.UserId;
            string? accountId = !string.IsNullOrWhiteSpace(reader?.AccountId)
                ? reader.AccountId
                : accountIdFallback;

            bool effectiveIsGroup = message.IsGroup ||
                (!string.IsNullOrWhiteSpace(message.ConversationId) &&
                 message.ConversationId.Trim().StartsWith("R:", StringComparison.OrdinalIgnoreCase));

            if (effectiveIsGroup)
            {
                var grp = reader?.FindGroup(message.ConversationId);
                if (grp is not null && IsKnownNonChatIdentifierOrTitle(grp.DisplayName))
                {
                    return WeComSessionChatEligibility.RejectNonChat;
                }

                string? groupDisplayName = !string.IsNullOrWhiteSpace(grp?.Name)
                    ? grp.Name
                    : grp?.DisplayName;

                return EvaluateChatSessionEligibility(
                    message.ConversationId,
                    message.PeerId,
                    message.SenderId,
                    message.SenderName,
                    groupDisplayName,
                    isGroup: true,
                    selfUserId: selfUserId,
                    accountId: accountId,
                    messageKind: message.Kind,
                    messageContent: message.Content);
            }

            var peerUser = reader?.FindUser(message.PeerId);
            var senderUser = !string.Equals(message.SenderId, message.PeerId, StringComparison.OrdinalIgnoreCase)
                ? reader?.FindUser(message.SenderId)
                : null;

            static bool HasBlockedUserField(WeComUser? user) =>
                user is not null &&
                (IsKnownNonChatIdentifierOrTitle(user.UserId) ||
                 IsKnownNonChatIdentifierOrTitle(user.Name) ||
                 IsKnownNonChatIdentifierOrTitle(user.RealName) ||
                 IsKnownNonChatIdentifierOrTitle(user.DisplayName) ||
                 IsKnownNonChatIdentifierOrTitle(user.Account) ||
                 IsKnownNonChatIdentifierOrTitle(user.Remark));

            if (HasBlockedUserField(peerUser) || HasBlockedUserField(senderUser))
            {
                return WeComSessionChatEligibility.RejectNonChat;
            }

            string? personalDisplayName = peerUser?.DisplayName ?? senderUser?.DisplayName;
            return EvaluateChatSessionEligibility(
                message.ConversationId,
                message.PeerId,
                message.SenderId,
                message.SenderName,
                personalDisplayName,
                isGroup: false,
                selfUserId: selfUserId,
                accountId: accountId,
                messageKind: message.Kind,
                messageContent: message.Content);
        }

        public long GetLatestMessageId()
        {
            if (_disposed) return _latestMessageId;
            var resp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
            {
                AccountId = AccountId,
                DataDir = DataPath,
                CacheDir = CacheDir,
                LatestOnly = true,
            });
            if (resp.Ok && resp.LatestId > _latestMessageId)
            {
                _latestMessageId = resp.LatestId;
            }
            return _latestMessageId;
        }

        public List<WeComMessage> ReadConversationMessages(string conversationId, int limit = 150)
        {
            if (_disposed || string.IsNullOrWhiteSpace(conversationId)) return [];

            var resp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
            {
                AccountId = AccountId,
                DataDir = DataPath,
                CacheDir = CacheDir,
                ConvId = conversationId.Trim(),
                Limit = limit,
            });
            if (!resp.Ok || resp.Messages.Count == 0) return [];

            var result = new List<WeComMessage>(resp.Messages.Count);
            foreach (var dto in resp.Messages)
            {
                var mapped = MapMessage(dto);
                if (mapped.MessageId > _latestMessageId) _latestMessageId = mapped.MessageId;
                result.Add(mapped);
            }
            return result;
        }

        public List<WeComMessage> ReadMessagesAfter(long afterMessageId, int limit = 200)
        {
            if (_disposed || limit <= 0) return [];

            const int goQueryMaxLimit = 2000;
            if (afterMessageId > 0)
            {
                var resp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
                {
                    AccountId = AccountId,
                    DataDir = DataPath,
                    CacheDir = CacheDir,
                    AfterId = afterMessageId,
                    Limit = goQueryMaxLimit,
                });
                if (!resp.Ok) return [];
                if (resp.LatestId > _latestMessageId) _latestMessageId = resp.LatestId;
                if (resp.Messages.Count == 0) return [];

                // Go worker's AfterId query uses an unparenthesized S:% OR R:% predicate, so S:% rows with
                // message_id <= afterMessageId can consume the 2000-row cap. If fewer than 2000 rows were
                // returned, no truncation occurred; otherwise fall back to per-conversation BeforeId paging.
                if (resp.Messages.Count < goQueryMaxLimit)
                {
                    var result = new List<WeComMessage>(Math.Min(limit, resp.Messages.Count));
                    foreach (var dto in resp.Messages)
                    {
                        if (dto.MessageId <= afterMessageId)
                        {
                            continue;
                        }
                        var mapped = MapMessage(dto);
                        if (mapped.MessageId > _latestMessageId) _latestMessageId = mapped.MessageId;
                        result.Add(mapped);
                    }

                    if (result.Count > 1)
                    {
                        result.Sort(static (a, b) => a.MessageId.CompareTo(b.MessageId));
                    }
                    return result.Count > limit ? result.GetRange(0, limit) : result;
                }
            }

            return ReadMessagesAfterViaConversationPaging(afterMessageId, limit);
        }

        private List<WeComMessage> ReadMessagesAfterViaConversationPaging(long afterMessageId, int limit)
        {
            var convIds = CollectKnownConversationIds();
            if (convIds.Count == 0) return [];

            const int batchLimit = 500;
            var byId = new Dictionary<long, WeComMessage>();
            foreach (string convId in convIds)
            {
                long beforeId = 0;
                while (true)
                {
                    var resp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
                    {
                        AccountId = AccountId,
                        DataDir = DataPath,
                        CacheDir = CacheDir,
                        ConvId = convId,
                        BeforeId = beforeId,
                        Limit = batchLimit,
                    });
                    if (!resp.Ok || resp.Messages.Count == 0)
                    {
                        break;
                    }

                    long minBatchId = long.MaxValue;
                    foreach (var dto in resp.Messages)
                    {
                        if (dto.MessageId < minBatchId)
                        {
                            minBatchId = dto.MessageId;
                        }
                        if (dto.MessageId <= afterMessageId)
                        {
                            continue;
                        }
                        if (!byId.ContainsKey(dto.MessageId))
                        {
                            var mapped = MapMessage(dto);
                            if (mapped.MessageId > _latestMessageId) _latestMessageId = mapped.MessageId;
                            byId[mapped.MessageId] = mapped;
                        }
                    }

                    if (resp.Messages.Count < batchLimit ||
                        minBatchId <= afterMessageId ||
                        minBatchId <= 0 ||
                        (beforeId > 0 && minBatchId >= beforeId))
                    {
                        break;
                    }

                    beforeId = minBatchId;
                }
            }

            var combined = byId.Values
                .OrderBy(static m => m.MessageId)
                .Take(limit)
                .ToList();
            foreach (var m in combined)
            {
                if (m.MessageId > _latestMessageId) _latestMessageId = m.MessageId;
            }
            return combined;
        }

        private HashSet<string> CollectKnownConversationIds()
        {
            var convIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var statsResp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
            {
                AccountId = AccountId,
                DataDir = DataPath,
                CacheDir = CacheDir,
                AnnotateStats = true,
            });
            if (statsResp.Ok)
            {
                foreach (var stat in statsResp.Stats)
                {
                    if (!string.IsNullOrWhiteSpace(stat.ConvId))
                    {
                        convIds.Add(stat.ConvId.Trim());
                    }
                }
                return convIds;
            }

            foreach (var g in Groups)
            {
                if (!string.IsNullOrWhiteSpace(g.ConversationId))
                {
                    convIds.Add(g.ConversationId.Trim());
                }
            }

            string selfId = !string.IsNullOrWhiteSpace(SelfUser?.UserId) ? SelfUser.UserId : AccountId;
            foreach (var u in Users)
            {
                if (!string.IsNullOrWhiteSpace(u.ConversationId))
                {
                    convIds.Add(u.ConversationId.Trim());
                    continue;
                }

                if (string.IsNullOrWhiteSpace(u.UserId) ||
                    string.Equals(u.UserId, selfId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string singleConvId = BuildSingleConversationId(u.UserId);
                if (!string.IsNullOrWhiteSpace(singleConvId))
                {
                    convIds.Add(singleConvId);
                }
                if (!string.IsNullOrWhiteSpace(selfId) &&
                    string.Compare(selfId, u.UserId, StringComparison.Ordinal) > 0)
                {
                    convIds.Add($"S:{selfId}_{u.UserId.Trim()}");
                }
            }

            return convIds;
        }

        public long GetLatestConversationMessageId(string conversationId)
        {
            if (_disposed || string.IsNullOrWhiteSpace(conversationId)) return 0;

            var resp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
            {
                AccountId = AccountId,
                DataDir = DataPath,
                CacheDir = CacheDir,
                ConvId = conversationId.Trim(),
                LatestOnly = true,
            });
            return resp.Ok ? resp.LatestId : 0;
        }

        public bool HasRecentOutgoingMessageMatching(
            string conversationId,
            string expectedText,
            long minUnixSeconds,
            long minExclusiveMessageId = 0)
        {
            if (_disposed || string.IsNullOrWhiteSpace(conversationId)) return false;

            var resp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
            {
                AccountId = AccountId,
                DataDir = DataPath,
                CacheDir = CacheDir,
                ConvId = conversationId.Trim(),
                OutgoingMatch = new WeComOutgoingMatchReq
                {
                    Enabled = true,
                    ExpectedText = expectedText ?? string.Empty,
                    MinUnixSeconds = minUnixSeconds,
                    MinExclusiveMessageId = minExclusiveMessageId,
                },
            });
            return resp.Ok && resp.MatchedOutgoing;
        }

        public string BuildSingleConversationId(string peerUserId)
        {
            string peer = (peerUserId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(peer)) return string.Empty;
            if (peer.StartsWith("S:", StringComparison.OrdinalIgnoreCase) ||
                peer.StartsWith("R:", StringComparison.OrdinalIgnoreCase))
            {
                return peer;
            }

            if (!_disposed)
            {
                var resp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
                {
                    AccountId = AccountId,
                    DataDir = DataPath,
                    CacheDir = CacheDir,
                    PeerUserId = peer,
                    BuildSingleConvId = true,
                });
                if (resp.Ok && !string.IsNullOrWhiteSpace(resp.BuiltConvId))
                {
                    return resp.BuiltConvId;
                }
            }

            string selfId = !string.IsNullOrWhiteSpace(SelfUser?.UserId) ? SelfUser.UserId : AccountId;
            if (string.IsNullOrWhiteSpace(selfId)) return $"S:{peer}";
            return string.Compare(selfId, peer, StringComparison.Ordinal) <= 0
                ? $"S:{selfId}_{peer}"
                : $"S:{peer}_{selfId}";
        }

        public string? TryLocateLocalMediaFile(string? md5, string? fileName, string? cdnKey, string kind)
        {
            if (_disposed) return null;
            if (string.IsNullOrWhiteSpace(md5) &&
                string.IsNullOrWhiteSpace(fileName) &&
                string.IsNullOrWhiteSpace(cdnKey))
            {
                return null;
            }

            var resp = OcrFrameRuntimeBridge.WeComQueryMessages(new WeComQueryMessagesReq
            {
                AccountId = AccountId,
                DataDir = DataPath,
                CacheDir = CacheDir,
                LocateMedia = new WeComLocateMediaReq
                {
                    Md5 = md5 ?? string.Empty,
                    FileName = fileName ?? string.Empty,
                    CdnKey = cdnKey ?? string.Empty,
                    Kind = kind ?? string.Empty,
                },
            });
            return resp.Ok && !string.IsNullOrWhiteSpace(resp.ResolvedMediaPath)
                ? resp.ResolvedMediaPath
                : null;
        }

        public async Task<byte[]?> TryGetUserAvatarBytesAsync(
            string? userId,
            string? avatarUrl = null,
            string? singleConvId = null,
            CancellationToken ct = default)
        {
            if (_disposed || ct.IsCancellationRequested) return null;
            string uid = (userId ?? string.Empty).Trim();
            string cacheKey = !string.IsNullOrEmpty(uid) ? "u:" + uid : "url:" + (avatarUrl ?? string.Empty).Trim();
            if (_avatarBytesCache.TryGetValue(cacheKey, out var cached) && cached.Length >= 32)
            {
                return cached;
            }

            WeComUser? user = !string.IsNullOrEmpty(uid) ? FindUser(uid) : null;
            string effectiveUrl = !string.IsNullOrWhiteSpace(avatarUrl)
                ? avatarUrl.Trim()
                : (user?.AvatarUrl ?? string.Empty).Trim();
            string effectiveConvId = !string.IsNullOrWhiteSpace(singleConvId)
                ? singleConvId.Trim()
                : (!string.IsNullOrWhiteSpace(user?.ConversationId)
                    ? user.ConversationId
                    : (!string.IsNullOrEmpty(uid) ? BuildSingleConversationId(uid) : string.Empty));

            if (!string.IsNullOrWhiteSpace(effectiveUrl))
            {
                byte[]? direct = await TryDownloadAvatarUrlAsync(effectiveUrl, ct);
                if (direct is not null)
                {
                    _avatarBytesCache[cacheKey] = direct;
                    return direct;
                }
            }

            WeComGetAvatarResp resp;
            try
            {
                resp = await Task.Run(() => OcrFrameRuntimeBridge.WeComGetAvatar(new WeComGetAvatarReq
                {
                    AccountId = AccountId,
                    DataDir = DataPath,
                    UserId = uid,
                    ConvId = effectiveConvId,
                    AvatarUrl = effectiveUrl,
                }, ct), ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            if (resp.Ok)
            {
                if (!string.IsNullOrWhiteSpace(resp.DataBase64))
                {
                    try
                    {
                        byte[] raw = Convert.FromBase64String(resp.DataBase64);
                        if (raw.Length is >= 32 and <= 8 * 1024 * 1024)
                        {
                            _avatarBytesCache[cacheKey] = raw;
                            return raw;
                        }
                    }
                    catch { }
                }
                if (!string.IsNullOrWhiteSpace(resp.ResolvedUrl) &&
                    !string.Equals(resp.ResolvedUrl.Trim(), effectiveUrl, StringComparison.OrdinalIgnoreCase))
                {
                    byte[]? fetched = await TryDownloadAvatarUrlAsync(resp.ResolvedUrl.Trim(), ct);
                    if (fetched is not null)
                    {
                        _avatarBytesCache[cacheKey] = fetched;
                        return fetched;
                    }
                }
            }

            return null;
        }

        public async Task<byte[]?> TryGetGroupAvatarOrCollageBytesAsync(WeComGroup group, CancellationToken ct = default)
        {
            if (group is null || string.IsNullOrWhiteSpace(group.ConversationId) || _disposed || ct.IsCancellationRequested) return null;
            string cacheKey = "g:" + group.ConversationId;
            if (_avatarBytesCache.TryGetValue(cacheKey, out var cached) && cached.Length >= 32)
            {
                return cached;
            }

            string directUrl = (group.AvatarUrl ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(directUrl))
            {
                byte[]? direct = await TryDownloadAvatarUrlAsync(directUrl, ct);
                if (direct is not null)
                {
                    _avatarBytesCache[cacheKey] = direct;
                    return direct;
                }
            }

            WeComGetAvatarResp directResp;
            try
            {
                directResp = await Task.Run(() => OcrFrameRuntimeBridge.WeComGetAvatar(new WeComGetAvatarReq
                {
                    AccountId = AccountId,
                    DataDir = DataPath,
                    ConvId = group.ConversationId,
                    AvatarUrl = directUrl,
                }, ct), ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            if (directResp.Ok && !string.IsNullOrWhiteSpace(directResp.DataBase64))
            {
                try
                {
                    byte[] raw = Convert.FromBase64String(directResp.DataBase64);
                    if (raw.Length is >= 32 and <= 8 * 1024 * 1024)
                    {
                        _avatarBytesCache[cacheKey] = raw;
                        return raw;
                    }
                }
                catch { }
            }

            if (group.Members.Count == 0) return null;

            var candidates = group.Members.Take(12).ToList();
            var fetched = new byte[]?[candidates.Count];
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = candidates.Select(async (member, idx) =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    fetched[idx] = await TryGetUserAvatarBytesAsync(member.UserId, member.AvatarUrl, null, ct);
                }
                catch { }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            var avatars = fetched
                .Where(static b => b is { Length: >= 32 })
                .Take(9)
                .Cast<byte[]>()
                .ToList();
            if (avatars.Count == 0) return null;

            byte[]? collage = await CoreMediaImagingService.BuildWeChatGroupCollagePngAsync(avatars);
            if (collage is { Length: >= 32 })
            {
                _avatarBytesCache[cacheKey] = collage;
            }
            return collage;
        }

        private static async Task<byte[]?> TryDownloadAvatarUrlAsync(string url, CancellationToken ct)
        {
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await AvatarHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                return bytes.Length is >= 32 and <= 8 * 1024 * 1024 ? bytes : null;
            }
            catch
            {
                return null;
            }
        }

        private void LoadFromSyncResult(WeComSyncAcctResp first)
        {
            SelfCorpId = first.SelfCorpId ?? string.Empty;
            SelfCorpName = first.SelfCorpName ?? string.Empty;
            SelfCorpLogoUrl = first.SelfCorpLogoUrl ?? string.Empty;

            foreach (var c in first.Companies)
            {
                if (string.IsNullOrWhiteSpace(c.CorpId)) continue;
                CorpsById[c.CorpId] = new WeComCorpInfo
                {
                    CorpId = c.CorpId,
                    Name = c.Name ?? string.Empty,
                    ShortName = c.ShortName ?? string.Empty,
                    LogoUrl = c.LogoUrl ?? string.Empty,
                    WwCorpId = c.WwCorpId ?? string.Empty,
                };
            }

            if (first.SelfUser is not null && !string.IsNullOrWhiteSpace(first.SelfUser.UserId))
            {
                SelfUser = MapUser(first.SelfUser);
            }

            AppendSnapshotPage(first);

            // Paginate remaining users / groups if the native runtime chunked the snapshot
            int userOffset = first.Users.Count;
            int groupOffset = first.Sessions.Count;
            bool hasMoreUsers = first.HasMoreUsers;
            bool hasMoreGroups = first.HasMoreGroups;
            int safetyIterations = 0;

            while ((hasMoreUsers || hasMoreGroups) && safetyIterations < 32)
            {
                safetyIterations++;
                var nextResp = OcrFrameRuntimeBridge.WeComSync(new WeComSyncReq
                {
                    Accounts =
                    [
                        new WeComSyncAcctReq
                        {
                            AccountId = AccountId,
                            DataDir = DataPath,
                            CacheDir = CacheDir,
                        }
                    ],
                    UseKeyCache = true,
                    ProbeLiveOnly = false,
                    IncludeSnapshot = true,
                    Retries = 1,
                    UserOffset = hasMoreUsers ? userOffset : 0,
                    UserLimit = hasMoreUsers ? 5000 : 0,
                    GroupOffset = hasMoreGroups ? groupOffset : 0,
                    GroupLimit = hasMoreGroups ? 2000 : 0,
                });

                var page = nextResp.Results.FirstOrDefault(r =>
                    string.Equals(r.AccountId, AccountId, StringComparison.OrdinalIgnoreCase))
                    ?? nextResp.Results.FirstOrDefault();
                if (!nextResp.Ok || page is null || (page.Users.Count == 0 && page.Sessions.Count == 0))
                {
                    break;
                }

                AppendSnapshotPage(page);
                userOffset += page.Users.Count;
                groupOffset += page.Sessions.Count;
                hasMoreUsers = page.HasMoreUsers && page.Users.Count > 0;
                hasMoreGroups = page.HasMoreGroups && page.Sessions.Count > 0;
            }

            if (SelfUser is null && !string.IsNullOrWhiteSpace(AccountId))
            {
                SelfUser = FindUser(AccountId) ?? new WeComUser
                {
                    UserId = AccountId,
                    Name = AccountId,
                    CorpId = SelfCorpId,
                    OwnerAccountId = AccountId,
                    OwnerCorpId = SelfCorpId,
                    OwnerCorpName = SelfCorpName,
                };
            }

            Users.Sort(static (a, b) =>
            {
                int timeCmp = b.LastMessageTime.CompareTo(a.LastMessageTime);
                if (timeCmp != 0) return timeCmp;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });

            Groups.Sort(static (a, b) =>
            {
                int pinCmp = b.IsPinned.CompareTo(a.IsPinned);
                if (pinCmp != 0) return pinCmp;
                int timeCmp = b.LastMessageTime.CompareTo(a.LastMessageTime);
                if (timeCmp != 0) return timeCmp;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });
        }

        private void AppendSnapshotPage(WeComSyncAcctResp page)
        {
            foreach (var dto in page.Users)
            {
                if (string.IsNullOrWhiteSpace(dto.UserId)) continue;
                var user = MapUser(dto);
                if (_usersById.TryAdd(user.UserId, user))
                {
                    Users.Add(user);
                }
            }

            foreach (var dto in page.Sessions)
            {
                if (string.IsNullOrWhiteSpace(dto.ConversationId) && string.IsNullOrWhiteSpace(dto.RoomId))
                {
                    continue;
                }
                var group = MapGroup(dto);
                string primaryKey = !string.IsNullOrWhiteSpace(group.ConversationId)
                    ? group.ConversationId
                    : "R:" + group.RoomId;
                if (_groupsByKey.TryAdd(primaryKey, group))
                {
                    if (!string.IsNullOrWhiteSpace(group.RoomId))
                    {
                        _groupsByKey[group.RoomId] = group;
                    }
                    Groups.Add(group);
                }
            }
        }

        private WeComUser MapUser(WeComUserDto dto)
        {
            string ownerCorpName = !string.IsNullOrWhiteSpace(dto.OwnerCorpName)
                ? dto.OwnerCorpName
                : SelfCorpName;
            string extCorpName = dto.ExternalCorpName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(extCorpName) &&
                !string.IsNullOrWhiteSpace(dto.CorpId) &&
                CorpsById.TryGetValue(dto.CorpId, out var corp))
            {
                extCorpName = corp.DisplayName;
            }

            return new WeComUser
            {
                UserId = dto.UserId ?? string.Empty,
                Name = dto.Name ?? string.Empty,
                EnglishName = dto.EnglishName ?? string.Empty,
                RealName = dto.RealName ?? string.Empty,
                Remark = dto.Remark ?? string.Empty,
                Description = dto.Description ?? string.Empty,
                Account = dto.Account ?? string.Empty,
                Mobile = dto.Mobile ?? string.Empty,
                Phone = dto.Phone ?? string.Empty,
                Email = dto.Email ?? string.Empty,
                AvatarUrl = dto.AvatarUrl ?? string.Empty,
                CorpId = dto.CorpId ?? string.Empty,
                ExternalCorpName = extCorpName,
                Position = dto.Position ?? string.Empty,
                UnionId = dto.UnionId ?? string.Empty,
                Gender = dto.Gender,
                IsExternal = dto.IsExternal,
                AddTime = dto.AddTime,
                ConversationId = dto.ConversationId ?? string.Empty,
                LastMessageTime = dto.LastMessageTime,
                LastMessageSummary = dto.LastMessageSummary ?? string.Empty,
                MessageCount = dto.MessageCount,
                OwnerAccountId = !string.IsNullOrWhiteSpace(dto.OwnerAccountId) ? dto.OwnerAccountId : AccountId,
                OwnerCorpId = !string.IsNullOrWhiteSpace(dto.OwnerCorpId) ? dto.OwnerCorpId : SelfCorpId,
                OwnerCorpName = ownerCorpName,
            };
        }

        private WeComGroup MapGroup(WeComGroupDto dto)
        {
            var group = new WeComGroup
            {
                ConversationId = dto.ConversationId ?? string.Empty,
                RoomId = dto.RoomId ?? string.Empty,
                Name = dto.Name ?? string.Empty,
                Remark = dto.Remark ?? string.Empty,
                OwnerUserId = dto.OwnerUserId ?? string.Empty,
                Announcement = dto.Announcement ?? string.Empty,
                WelcomeMessage = dto.WelcomeMessage ?? string.Empty,
                AvatarUrl = dto.AvatarUrl ?? string.Empty,
                IsPinned = dto.IsPinned,
                CustomerRoomType = dto.CustomerRoomType,
                PersonalRoomType = dto.PersonalRoomType,
                RoomFlag = dto.RoomFlag,
                IsExternalGroup = dto.IsExternalGroup,
                IsFullSnapshot = dto.IsFullSnapshot,
                CreateTime = dto.CreateTime,
                LastMessageTime = dto.LastMessageTime,
                LastMessageSummary = dto.LastMessageSummary ?? string.Empty,
                MessageCount = dto.MessageCount,
                OwnerAccountId = !string.IsNullOrWhiteSpace(dto.OwnerAccountId) ? dto.OwnerAccountId : AccountId,
                OwnerCorpId = !string.IsNullOrWhiteSpace(dto.OwnerCorpId) ? dto.OwnerCorpId : SelfCorpId,
                OwnerCorpName = !string.IsNullOrWhiteSpace(dto.OwnerCorpName) ? dto.OwnerCorpName : SelfCorpName,
            };

            foreach (var m in dto.Members)
            {
                if (string.IsNullOrWhiteSpace(m.UserId)) continue;
                group.Members.Add(new WeComGroupMember
                {
                    UserId = m.UserId ?? string.Empty,
                    GroupNickname = m.GroupNickname ?? string.Empty,
                    Name = m.Name ?? string.Empty,
                    Remark = m.Remark ?? string.Empty,
                    AvatarUrl = m.AvatarUrl ?? string.Empty,
                    UnionId = m.UnionId ?? string.Empty,
                    CorpId = m.CorpId ?? string.Empty,
                    IsExternal = m.IsExternal,
                    IsFriend = m.IsFriend,
                    IsAdmin = m.IsAdmin,
                    JoinTime = m.JoinTime,
                });
            }

            return group;
        }

        private WeComMessage MapMessage(WeComMessageDto dto)
        {
            string senderName = dto.SenderName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(senderName) && !string.IsNullOrWhiteSpace(dto.SenderId))
            {
                senderName = FindUser(dto.SenderId)?.DisplayName ?? dto.SenderId;
            }

            var msg = new WeComMessage
            {
                MessageId = dto.MessageId,
                ServerId = dto.ServerId,
                Sequence = dto.Sequence,
                ConversationId = dto.ConversationId ?? string.Empty,
                IsGroup = dto.IsGroup,
                PeerId = dto.PeerId ?? string.Empty,
                SenderId = dto.SenderId ?? string.Empty,
                SenderName = senderName,
                IsOutgoing = dto.IsOutgoing,
                ContentType = dto.ContentType,
                Kind = string.IsNullOrWhiteSpace(dto.Kind) ? "text" : dto.Kind,
                Content = dto.Content ?? string.Empty,
                SendTime = dto.SendTime,
                FileName = dto.FileName ?? string.Empty,
                FileSize = dto.FileSize,
                FileMd5 = dto.FileMd5 ?? string.Empty,
                CdnKey = dto.CdnKey ?? string.Empty,
                AesKey = dto.AesKey ?? string.Empty,
                MediaUrl = dto.MediaUrl ?? string.Empty,
                LocalFilePath = dto.LocalFilePath ?? string.Empty,
            };
            if (dto.AtUserIds is { Count: > 0 })
            {
                msg.AtUserIds.AddRange(dto.AtUserIds);
            }
            return msg;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _avatarBytesCache.Clear();
        }
    }
}
