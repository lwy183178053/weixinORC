using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Client.Services.WeChat4Db
{
    public enum WeChatSessionChatEligibility
    {
        AllowGroup,
        AllowPersonalFriend,
        DeferUnknownPendingContact,
        RejectNonChat
    }

    public sealed partial class WeChat4Reader : IDisposable
    {
        private static readonly HashSet<string> NonChatSystemUsernames = new(StringComparer.OrdinalIgnoreCase)
        {
            "filehelper", "fmessage", "medianote", "newsapp", "notification_messages",
            "notifymessage", "weixin", "qqmail", "tmessage", "qmessage", "floatbottle",
            "shakeapp", "lbsapp", "qqsync", "feedsapp", "voipapp", "blogapp",
            "brandsessionholder", "brandservicesessionholder", "brandservice",
            "weixinguanhaozhushou", "weixinreminder", "officialaccounts",
            "service_officialaccounts", "mphelper", "chatroom_session_box",
            "foldgroup", "masssendapp", "weibo", "wechatpay", "wxpay",
            "opencustomerservice", "finder_tl_session", "findersessionholder",
            "miniapp_session_holder"
        };
        public readonly record struct WeChat4DeliveryWatermark(
            bool DbReady,
            int ShardIndex,
            long MaxSortSeq,
            long MaxLocalId);

        public readonly record struct WeChat4OutgoingMatch(
            int Shard,
            long LocalId,
            long SortSeq,
            string ServerId,
            long CreateTime);

        private static readonly HttpClient AvatarHttp = new()
        {
            Timeout = TimeSpan.FromSeconds(10),
        };

        private readonly string _accountDir;
        private readonly WeChat4MediaDecoder _mediaDecoder;
        private readonly object _snapshotLock = new();
        private readonly ConcurrentDictionary<string, byte[]> _avatarCache = new(StringComparer.OrdinalIgnoreCase);

        private string _selfWxid;
        private WeChat4Contact? _selfContact;
        private int _messageShardCount;
        private List<string> _messageShardRelPaths = [];
        private Dictionary<string, string> _labelNames = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, WeChat4Contact> _allContactsByUsername = new(StringComparer.OrdinalIgnoreCase);
        private List<WeChat4Contact> _friends = [];
        private List<WeChat4Group> _groups = [];
        private Dictionary<string, WeChatSessionState> _sessionStates = new(StringComparer.OrdinalIgnoreCase);

        public WeChat4Reader(string accountDir, string selfWxid = "")
        {
            _accountDir = accountDir ?? string.Empty;
            _selfWxid = selfWxid ?? string.Empty;
            _mediaDecoder = new WeChat4MediaDecoder(_accountDir, _selfWxid);
            LoadInitialSnapshot();
        }

        public string AccountDir => _accountDir;
        internal string CacheDir => _accountDir;

        public string SelfWxid
        {
            get { lock (_snapshotLock) return _selfWxid; }
        }

        public WeChat4Contact? SelfContact
        {
            get { lock (_snapshotLock) return _selfContact; }
        }

        public int MessageShardCount
        {
            get { lock (_snapshotLock) return _messageShardCount; }
        }

        public IReadOnlyList<WeChat4Contact> Friends
        {
            get { lock (_snapshotLock) return _friends; }
        }

        public IReadOnlyList<WeChat4Contact> AllContacts
        {
            get { lock (_snapshotLock) return _allContactsByUsername.Values.ToList(); }
        }

        public IReadOnlyList<WeChat4Group> Groups
        {
            get { lock (_snapshotLock) return _groups; }
        }

        public IReadOnlyDictionary<string, string> LabelNames
        {
            get { lock (_snapshotLock) return _labelNames; }
        }

        public IReadOnlyDictionary<string, WeChatSessionState> SessionStates
        {
            get { lock (_snapshotLock) return _sessionStates; }
        }

        public IReadOnlyList<WeChat4Contact> GetFriendsSnapshot()
        {
            lock (_snapshotLock) return _friends.ToList();
        }

        public IReadOnlyList<WeChat4Group> GetGroupsSnapshot()
        {
            lock (_snapshotLock) return _groups.ToList();
        }

        public WeChat4Contact? FindContact(string? username)
        {
            if (string.IsNullOrWhiteSpace(username)) return null;
            lock (_snapshotLock)
            {
                return _allContactsByUsername.TryGetValue(username.Trim(), out var contact)
                    ? contact
                    : null;
            }
        }

        public string? GetMessageShardRelPath(int shardIndex)
        {
            lock (_snapshotLock)
            {
                return shardIndex >= 0 && shardIndex < _messageShardRelPaths.Count
                    ? _messageShardRelPaths[shardIndex]
                    : null;
            }
        }

        public static bool CanHotReloadRelPaths(IReadOnlyCollection<string>? changedRelPaths)
        {
            if (changedRelPaths is null || changedRelPaths.Count == 0) return false;
            foreach (var rel in changedRelPaths)
            {
                if (string.IsNullOrWhiteSpace(rel)) continue;
                string name = Path.GetFileName(rel.Trim());
                if (name.StartsWith("contact", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        public static bool IsGroupUsername(string? username) =>
            !string.IsNullOrWhiteSpace(username) &&
            (username.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) ||
             username.EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase));

        public static bool IsWeComGroupUsername(string? username) =>
            !string.IsNullOrWhiteSpace(username) &&
            username.EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase);

        public static bool IsWeComContactUsername(string? username) =>
            !string.IsNullOrWhiteSpace(username) &&
            (username.Trim().EndsWith("@openim", StringComparison.OrdinalIgnoreCase) ||
             username.Trim().EndsWith("@kefu.openim", StringComparison.OrdinalIgnoreCase));

        public static bool IsKnownNonChatSessionUsername(string? username)
        {
            if (string.IsNullOrWhiteSpace(username)) return true;
            string u = username.Trim();
            if (IsGroupUsername(u)) return false;
            if (NonChatSystemUsernames.Contains(u)) return true;
            return u.StartsWith("gh_", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("fake_", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("notifymessage", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("brandsession", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("brandservice", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("officialaccount", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("service_officialaccount", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("chatroom_session_box", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("foldgroup", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("finder_", StringComparison.OrdinalIgnoreCase) ||
                   u.StartsWith("miniapp_", StringComparison.OrdinalIgnoreCase) ||
                   u.EndsWith("@app", StringComparison.OrdinalIgnoreCase) ||
                   u.EndsWith("sessionholder", StringComparison.OrdinalIgnoreCase) ||
                   u.EndsWith("session_holder", StringComparison.OrdinalIgnoreCase) ||
                   u.EndsWith("session_box", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Strictly gates personal WeChat incoming session activity to genuine personal friends
        /// (including personal-WeChat WeCom contacts) and real group chats (@chatroom / @im.chatroom).
        /// Official accounts (gh_*), WeChat Pay, system notices, folded boxes, and strangers are rejected.
        /// </summary>
        public static WeChatSessionChatEligibility EvaluateChatSessionEligibility(
            string? sessionUsername,
            WeChat4Contact? contact,
            string? selfWxid = null)
        {
            if (string.IsNullOrWhiteSpace(sessionUsername))
            {
                return WeChatSessionChatEligibility.RejectNonChat;
            }

            string u = sessionUsername.Trim();
            if (!string.IsNullOrWhiteSpace(selfWxid) &&
                u.Equals(selfWxid.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return WeChatSessionChatEligibility.RejectNonChat;
            }

            if (IsGroupUsername(u))
            {
                if (contact is not null && (contact.IsOfficial || contact.IsSystem))
                {
                    return WeChatSessionChatEligibility.RejectNonChat;
                }
                return WeChatSessionChatEligibility.AllowGroup;
            }

            if (IsKnownNonChatSessionUsername(u))
            {
                return WeChatSessionChatEligibility.RejectNonChat;
            }

            if (contact is not null)
            {
                if (contact.IsOfficial || contact.IsSystem || contact.IsGroup ||
                    (contact.VerifyFlag & 8) != 0 || contact.VerifyFlag > 0)
                {
                    return WeChatSessionChatEligibility.RejectNonChat;
                }
                if (contact.IsFriend || contact.IsWeComContact)
                {
                    return WeChatSessionChatEligibility.AllowPersonalFriend;
                }
                return WeChatSessionChatEligibility.RejectNonChat;
            }

            // Contact record not yet present in snapshot: briefly defer only standard personal user IDs
            // so a brand-new friend whose first message flushes just before contact reload is not dropped.
            if (u.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase) ||
                IsWeComContactUsername(u))
            {
                return WeChatSessionChatEligibility.DeferUnknownPendingContact;
            }

            return WeChatSessionChatEligibility.RejectNonChat;
        }

        public static bool IsOfficialOrSystemAccount(string? username, int verifyFlag, int localType)
        {
            if (string.IsNullOrWhiteSpace(username)) return true;
            if (username.StartsWith("gh_", StringComparison.OrdinalIgnoreCase)) return true;
            if (verifyFlag > 0) return true;
            if (localType is 0 or 33) return true;
            return false;
        }

        public static string MsgTableFor(string sessionUsername)
        {
            byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(sessionUsername ?? string.Empty));
            return "Msg_" + Convert.ToHexStringLower(hash);
        }

        private void LoadInitialSnapshot()
        {
            var resp = OcrFrameRuntimeBridge.Wx4GetSnapshot(new Wx4GetSnapshotReq
            {
                AccountDir = _accountDir,
                IncludeContacts = true,
                IncludeLabels = true,
                IncludeChatRooms = true,
                IncludeSessions = true,
            });
            if (!resp.Ok)
            {
                return;
            }

            ApplyFullSnapshot(resp);
        }

        public void RefreshSessionsFromSnapshot()
        {
            var resp = OcrFrameRuntimeBridge.Wx4GetSnapshot(new Wx4GetSnapshotReq
            {
                AccountDir = _accountDir,
                IncludeContacts = false,
                IncludeLabels = false,
                IncludeChatRooms = false,
                IncludeSessions = true,
            });
            if (!resp.Ok)
            {
                return;
            }

            var nextSessions = new Dictionary<string, WeChatSessionState>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in resp.Sessions)
            {
                if (string.IsNullOrWhiteSpace(s.Username)) continue;
                nextSessions[s.Username] = MapSession(s);
            }

            lock (_snapshotLock)
            {
                if (resp.MessageShardCount > 0)
                {
                    _messageShardCount = resp.MessageShardCount;
                }
                if (resp.MessageShardRelPaths.Count > 0)
                {
                    _messageShardRelPaths = [.. resp.MessageShardRelPaths];
                }
                _sessionStates = nextSessions;

                foreach (var friend in _friends)
                {
                    if (nextSessions.TryGetValue(friend.Username, out var st))
                    {
                        ApplySessionToContact(friend, st);
                    }
                }
                foreach (var group in _groups)
                {
                    if (nextSessions.TryGetValue(group.Username, out var st))
                    {
                        ApplySessionToGroup(group, st);
                    }
                }
            }
        }

        private void ApplyFullSnapshot(Wx4GetSnapshotResp resp)
        {
            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lbl in resp.Labels)
            {
                if (!string.IsNullOrWhiteSpace(lbl.Id))
                {
                    labels[lbl.Id] = lbl.Name ?? string.Empty;
                }
            }

            var contactsByUser = new Dictionary<string, WeChat4Contact>(StringComparer.OrdinalIgnoreCase);
            var friends = new List<WeChat4Contact>();
            foreach (var dto in resp.Contacts)
            {
                if (string.IsNullOrWhiteSpace(dto.Username)) continue;
                var contact = MapContact(dto, labels);
                contactsByUser[contact.Username] = contact;
                if (contact.IsFriend && !contact.IsGroup && !contact.IsOfficial && !contact.IsSystem)
                {
                    friends.Add(contact);
                }
            }

            WeChat4Contact? selfContact = resp.SelfContact is not null && !string.IsNullOrWhiteSpace(resp.SelfContact.Username)
                ? MapContact(resp.SelfContact, labels)
                : null;
            string effectiveSelfWxid = !string.IsNullOrWhiteSpace(resp.SelfWxid)
                ? resp.SelfWxid
                : selfContact?.Username ?? _selfWxid;
            if (selfContact is not null)
            {
                contactsByUser[selfContact.Username] = selfContact;
            }
            else if (!string.IsNullOrWhiteSpace(effectiveSelfWxid) &&
                     contactsByUser.TryGetValue(effectiveSelfWxid, out var matchedSelf))
            {
                selfContact = matchedSelf;
            }

            var groups = new List<WeChat4Group>(resp.ChatRooms.Count);
            foreach (var g in resp.ChatRooms)
            {
                if (string.IsNullOrWhiteSpace(g.Username)) continue;
                groups.Add(MapGroup(g));
            }

            var sessions = new Dictionary<string, WeChatSessionState>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in resp.Sessions)
            {
                if (string.IsNullOrWhiteSpace(s.Username)) continue;
                var mapped = MapSession(s);
                sessions[mapped.Username] = mapped;
            }

            foreach (var f in friends)
            {
                if (sessions.TryGetValue(f.Username, out var st))
                {
                    ApplySessionToContact(f, st);
                }
            }
            foreach (var g in groups)
            {
                if (sessions.TryGetValue(g.Username, out var st))
                {
                    ApplySessionToGroup(g, st);
                }
            }

            friends.Sort(static (a, b) =>
            {
                int msgCmp = b.HasMessages.CompareTo(a.HasMessages);
                if (msgCmp != 0) return msgCmp;
                int timeCmp = b.LastMessageTime.CompareTo(a.LastMessageTime);
                if (timeCmp != 0) return timeCmp;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });

            groups.Sort(static (a, b) =>
            {
                int msgCmp = b.HasMessages.CompareTo(a.HasMessages);
                if (msgCmp != 0) return msgCmp;
                int timeCmp = b.LastMessageTime.CompareTo(a.LastMessageTime);
                if (timeCmp != 0) return timeCmp;
                return string.Compare(a.GroupName, b.GroupName, StringComparison.OrdinalIgnoreCase);
            });

            lock (_snapshotLock)
            {
                if (!string.IsNullOrWhiteSpace(effectiveSelfWxid))
                {
                    _selfWxid = effectiveSelfWxid;
                }
                _selfContact = selfContact;
                _messageShardCount = resp.MessageShardCount;
                _messageShardRelPaths = [.. resp.MessageShardRelPaths];
                _labelNames = labels;
                _allContactsByUsername = contactsByUser;
                _friends = friends;
                _groups = groups;
                _sessionStates = sessions;
            }
        }

        public List<WeChat4Message> ReadMessages(
            string sessionUsername,
            int maxCount = 50,
            bool skipSystem = true,
            CancellationToken ct = default,
            long beforeSortSeq = 0)
        {
            if (string.IsNullOrWhiteSpace(sessionUsername) || ct.IsCancellationRequested)
            {
                return [];
            }

            var resp = OcrFrameRuntimeBridge.Wx4QueryMessages(new Wx4QueryMessagesReq
            {
                AccountDir = _accountDir,
                SessionUsername = sessionUsername,
                Limit = maxCount,
                SkipSystem = skipSystem,
                BeforeSortSeq = beforeSortSeq,
            }, ct);
            if (!resp.Ok || resp.Messages.Count == 0)
            {
                return [];
            }

            var result = new List<WeChat4Message>(resp.Messages.Count);
            foreach (var dto in resp.Messages)
            {
                result.Add(MapMessage(dto));
            }
            return result;
        }

        public int EstimateSessionMessageCount(string sessionUsername)
        {
            if (string.IsNullOrWhiteSpace(sessionUsername)) return 0;
            var resp = OcrFrameRuntimeBridge.Wx4QueryMessages(new Wx4QueryMessagesReq
            {
                AccountDir = _accountDir,
                SessionUsername = sessionUsername,
                CountOnly = true,
            });
            return resp.Ok ? resp.TotalCount : 0;
        }

        public WeChat4Message? FindMessageByServerId(string sessionUsername, string serverId)
        {
            if (string.IsNullOrWhiteSpace(sessionUsername) || string.IsNullOrWhiteSpace(serverId))
            {
                return null;
            }

            var resp = OcrFrameRuntimeBridge.Wx4QueryMessages(new Wx4QueryMessagesReq
            {
                AccountDir = _accountDir,
                SessionUsername = sessionUsername,
                FindServerId = serverId.Trim(),
                SkipSystem = false,
            });
            if (!resp.Ok || resp.Messages.Count == 0)
            {
                return null;
            }
            return MapMessage(resp.Messages[0]);
        }

        public WeChat4DeliveryWatermark GetSessionDeliveryWatermark(string sessionUsername)
        {
            if (string.IsNullOrWhiteSpace(sessionUsername))
            {
                return new WeChat4DeliveryWatermark(false, -1, 0, 0);
            }

            var resp = OcrFrameRuntimeBridge.Wx4QueryMessages(new Wx4QueryMessagesReq
            {
                AccountDir = _accountDir,
                SessionUsername = sessionUsername,
                DeliveryWatermarkOnly = true,
            });
            if (!resp.Ok || resp.Watermark is null)
            {
                return new WeChat4DeliveryWatermark(MessageShardCount > 0, -1, 0, 0);
            }

            return new WeChat4DeliveryWatermark(
                resp.Watermark.DbReady,
                resp.Watermark.ShardIndex,
                resp.Watermark.MaxSortSeq,
                resp.Watermark.MaxLocalId);
        }

        public List<WeChat4OutgoingMatch> TryFindRecentOutgoingMessageMatches(
            string sessionUsername,
            string? expectedText,
            long minCreateTimeUnix,
            int expectedMediaBaseType,
            WeChat4DeliveryWatermark? watermark = null)
        {
            if (string.IsNullOrWhiteSpace(sessionUsername))
            {
                return [];
            }

            var wm = watermark ?? default;
            var resp = OcrFrameRuntimeBridge.Wx4QueryMessages(new Wx4QueryMessagesReq
            {
                AccountDir = _accountDir,
                SessionUsername = sessionUsername,
                OutgoingMatch = new Wx4OutgoingMatchReq
                {
                    ExpectedText = expectedText ?? string.Empty,
                    MinCreateTimeUnix = minCreateTimeUnix,
                    ExpectedMediaBaseType = expectedMediaBaseType,
                    Watermark = new Wx4DeliveryWatermarkDto
                    {
                        DbReady = wm.DbReady,
                        ShardIndex = wm.ShardIndex,
                        MaxSortSeq = wm.MaxSortSeq,
                        MaxLocalId = wm.MaxLocalId,
                    },
                },
            });
            if (!resp.Ok || resp.OutgoingMatches.Count == 0)
            {
                return [];
            }

            var matches = new List<WeChat4OutgoingMatch>(resp.OutgoingMatches.Count);
            foreach (var item in resp.OutgoingMatches)
            {
                matches.Add(new WeChat4OutgoingMatch(
                    item.Shard,
                    item.LocalId,
                    item.SortSeq,
                    item.ServerId ?? string.Empty,
                    item.CreateTime));
            }
            return matches;
        }

        public bool IsSessionInTopVisibleList(string? sessionKey, string? expectedTitle, bool isGroup, int topN = 10)
        {
            if (topN <= 0) return false;

            List<WeChatSessionState> topSessions;
            Dictionary<string, WeChat4Contact> contacts;
            Dictionary<string, WeChat4Group> groupsByUser;

            lock (_snapshotLock)
            {
                topSessions = _sessionStates.Values
                    .Where(static s => !s.IsHidden && !string.IsNullOrWhiteSpace(s.Username))
                    .OrderByDescending(static s => s.IsPinned)
                    .ThenByDescending(static s => s.SortTimestamp > 0 ? s.SortTimestamp : s.LastTimestamp)
                    .Take(topN)
                    .ToList();

                contacts = _allContactsByUsername;
                groupsByUser = _groups.ToDictionary(static g => g.Username, StringComparer.OrdinalIgnoreCase);
            }

            if (topSessions.Count == 0) return false;

            if (!string.IsNullOrWhiteSpace(sessionKey))
            {
                string targetKey = sessionKey.Trim();
                if (topSessions.Any(s => string.Equals(s.Username, targetKey, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            if (string.IsNullOrWhiteSpace(expectedTitle)) return false;

            foreach (var s in topSessions)
            {
                if (isGroup && groupsByUser.TryGetValue(s.Username, out var grp))
                {
                    if (!string.IsNullOrWhiteSpace(grp.GroupName) &&
                        OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, grp.GroupName) >= 0.85)
                    {
                        return true;
                    }
                }
                else if (contacts.TryGetValue(s.Username, out var c))
                {
                    foreach (var cand in new[] { c.Remark, c.NickName, c.DisplayName, c.Alias })
                    {
                        if (!string.IsNullOrWhiteSpace(cand) &&
                            OcrTextMatcher.ComputeStrictChatTitleSimilarity(expectedTitle, cand) >= 0.85)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public string ResolveDisplayName(string? username)
        {
            if (string.IsNullOrWhiteSpace(username)) return string.Empty;
            string key = username.Trim();
            lock (_snapshotLock)
            {
                if (_allContactsByUsername.TryGetValue(key, out var contact))
                {
                    return contact.DisplayName;
                }
                var group = _groups.FirstOrDefault(g => string.Equals(g.Username, key, StringComparison.OrdinalIgnoreCase));
                if (group is not null && !string.IsNullOrWhiteSpace(group.GroupName))
                {
                    return group.GroupName;
                }
            }
            return key;
        }

        public byte[]? TryResolveMessageImageBytes(string sessionUsername, WeChat4Message msg)
        {
            if (msg is null || msg.MediaHints.Count == 0) return null;
            return _mediaDecoder.TryResolveSessionImage(sessionUsername, msg.MediaHints);
        }

        public async Task<byte[]?> TryResolveMessageImageBytesAsync(string sessionUsername, WeChat4Message msg, CancellationToken ct = default)
        {
            if (msg is null || msg.MediaHints.Count == 0) return null;

            byte[]? local = await Task.Run(() => TryResolveMessageImageBytes(sessionUsername, msg), ct);
            if (local is not null) return local;

            foreach (var hint in msg.MediaHints)
            {
                if (string.IsNullOrWhiteSpace(hint)) continue;
                string trimmed = hint.Trim();
                if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, trimmed);
                    using var resp = await AvatarHttp.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode) continue;
                    byte[] raw = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (raw.Length is >= 32 and <= 12 * 1024 * 1024)
                    {
                        return raw;
                    }
                }
                catch { }
            }

            return null;
        }

        public (byte[]? CoverImageBytes, string? VideoFilePath) TryResolveVideoAssets(WeChat4Message msg)
        {
            if (msg is null || msg.MediaHints.Count == 0) return (null, null);
            return _mediaDecoder.TryResolveVideoAssets(msg.MediaHints);
        }

        public string? TryResolveMessageFilePath(WeChat4Message msg)
        {
            if (msg is null) return null;

            foreach (var hint in msg.MediaHints)
            {
                if (!WeChat4MediaDecoder.IsSafeSingleFileName(hint)) continue;
                string? path = _mediaDecoder.TryResolveFileAttachmentPath(hint);
                if (!string.IsNullOrWhiteSpace(path)) return path;
            }

            string? contentFileName = TryExtractFileNameFromFileContent(msg.Content);
            if (!string.IsNullOrWhiteSpace(contentFileName))
            {
                return _mediaDecoder.TryResolveFileAttachmentPath(contentFileName);
            }

            return null;
        }

        private static string? TryExtractFileNameFromFileContent(string? rawContent)
        {
            var content = (rawContent ?? string.Empty).Trim();
            string? afterPrefix = null;
            if (content.StartsWith("📎 [文件]", StringComparison.Ordinal))
            {
                afterPrefix = content["📎 [文件]".Length..].Trim();
            }
            else if (content.StartsWith("[文件]", StringComparison.Ordinal))
            {
                afterPrefix = content["[文件]".Length..].Trim();
            }
            if (string.IsNullOrWhiteSpace(afterPrefix)) return null;

            int sizeIdx = afterPrefix.LastIndexOf(" (", StringComparison.Ordinal);
            if (sizeIdx > 0) afterPrefix = afterPrefix[..sizeIdx].Trim();
            return WeChat4MediaDecoder.IsSafeSingleFileName(afterPrefix) ? afterPrefix : null;
        }

        public byte[]? TryResolveVoiceWavBytes(string sessionUsername, WeChat4Message msg)
        {
            if (msg is null) return null;

            string voiceName = string.Empty;
            foreach (var hint in msg.MediaHints)
            {
                if (!string.IsNullOrWhiteSpace(hint))
                {
                    voiceName = hint.Trim();
                    break;
                }
            }

            var resp = OcrFrameRuntimeBridge.Wx4GetVoiceBlob(new Wx4GetVoiceBlobReq
            {
                AccountDir = _accountDir,
                SessionUsername = sessionUsername ?? string.Empty,
                MsgSvrId = msg.ServerId ?? string.Empty,
                VoiceName = voiceName,
            });
            if (!resp.Ok || string.IsNullOrWhiteSpace(resp.DataBase64))
            {
                return null;
            }

            try
            {
                byte[] raw = Convert.FromBase64String(resp.DataBase64);
                if (raw.Length < 12) return null;
                if (string.Equals(resp.Format, "wav", StringComparison.OrdinalIgnoreCase))
                {
                    return WeChat4MediaDecoder.RepairMalformedKonataWav(raw);
                }
                return WeChat4MediaDecoder.DecodeSilkToWav(raw)
                    ?? WeChat4MediaDecoder.RepairMalformedKonataWav(raw);
            }
            catch
            {
                return null;
            }
        }

        public async Task<byte[]?> TryGetAvatarBytesAsync(string username, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(username) || ct.IsCancellationRequested) return null;
            string key = username.Trim();
            if (_avatarCache.TryGetValue(key, out var cached) && cached.Length >= 32)
            {
                return cached;
            }

            Wx4GetAvatarResp resp;
            try
            {
                resp = await Task.Run(() => OcrFrameRuntimeBridge.Wx4GetAvatar(new Wx4GetAvatarReq
                {
                    AccountDir = _accountDir,
                    Username = key,
                }, ct), ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            if (resp.Ok && !string.IsNullOrWhiteSpace(resp.DataBase64))
            {
                try
                {
                    byte[] raw = Convert.FromBase64String(resp.DataBase64);
                    if (raw.Length is >= 32 and <= 8 * 1024 * 1024)
                    {
                        _avatarCache[key] = raw;
                        return raw;
                    }
                }
                catch { }
            }

            var urlCandidates = new List<string>(2);
            lock (_snapshotLock)
            {
                if (_allContactsByUsername.TryGetValue(key, out var contact))
                {
                    if (!string.IsNullOrWhiteSpace(contact.BigHeadUrl)) urlCandidates.Add(contact.BigHeadUrl.Trim());
                    if (!string.IsNullOrWhiteSpace(contact.SmallHeadUrl)) urlCandidates.Add(contact.SmallHeadUrl.Trim());
                }
                else
                {
                    var grp = _groups.FirstOrDefault(g => string.Equals(g.Username, key, StringComparison.OrdinalIgnoreCase));
                    if (grp is not null && !string.IsNullOrWhiteSpace(grp.AvatarUrl))
                    {
                        urlCandidates.Add(grp.AvatarUrl.Trim());
                    }
                }
            }

            foreach (var url in urlCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    using var httpReq = new HttpRequestMessage(HttpMethod.Get, url);
                    using var httpResp = await AvatarHttp.SendAsync(httpReq, ct);
                    if (!httpResp.IsSuccessStatusCode) continue;
                    byte[] raw = await httpResp.Content.ReadAsByteArrayAsync(ct);
                    if (raw.Length is >= 32 and <= 8 * 1024 * 1024)
                    {
                        _avatarCache[key] = raw;
                        return raw;
                    }
                }
                catch { }
            }

            return null;
        }

        public async Task<byte[]?> TryGetGroupAvatarOrCollageBytesAsync(string groupUsername, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(groupUsername)) return null;

            byte[]? direct = await TryGetAvatarBytesAsync(groupUsername, ct);
            if (direct is not null && direct.Length >= 32)
            {
                return direct;
            }

            WeChat4Group? group;
            lock (_snapshotLock)
            {
                group = _groups.FirstOrDefault(g => string.Equals(g.Username, groupUsername, StringComparison.OrdinalIgnoreCase));
            }
            if (group is null || group.Members.Count == 0) return null;

            var memberAvatars = new List<byte[]>(9);
            foreach (var member in group.Members.Take(12))
            {
                if (ct.IsCancellationRequested || memberAvatars.Count >= 9) break;
                if (string.IsNullOrWhiteSpace(member.Username)) continue;
                byte[]? mBytes = await TryGetAvatarBytesAsync(member.Username, ct);
                if (mBytes is not null && mBytes.Length >= 32)
                {
                    memberAvatars.Add(mBytes);
                }
            }

            if (memberAvatars.Count == 0) return null;
            return await CoreMediaImagingService.BuildWeChatGroupCollagePngAsync(memberAvatars);
        }

        private static WeChat4Contact MapContact(Wx4ContactDto dto, IReadOnlyDictionary<string, string> labels)
        {
            var tagList = new List<string>();
            if (dto.TagList.Count > 0)
            {
                foreach (var t in dto.TagList)
                {
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    string resolved = labels.TryGetValue(t, out var lblName) && !string.IsNullOrWhiteSpace(lblName)
                        ? lblName
                        : t;
                    if (!tagList.Contains(resolved, StringComparer.OrdinalIgnoreCase))
                    {
                        tagList.Add(resolved);
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(dto.Tags))
            {
                foreach (var part in dto.Tags.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string resolved = labels.TryGetValue(part, out var lblName) && !string.IsNullOrWhiteSpace(lblName)
                        ? lblName
                        : part;
                    if (!tagList.Contains(resolved, StringComparer.OrdinalIgnoreCase))
                    {
                        tagList.Add(resolved);
                    }
                }
            }

            string bigUrl = !string.IsNullOrWhiteSpace(dto.BigHeadUrl) ? dto.BigHeadUrl : dto.AvatarUrl;
            string smallUrl = !string.IsNullOrWhiteSpace(dto.SmallHeadUrl) ? dto.SmallHeadUrl : dto.AvatarUrl;

            return new WeChat4Contact
            {
                Username = dto.Username ?? string.Empty,
                Alias = dto.Alias ?? string.Empty,
                NickName = dto.NickName ?? string.Empty,
                Remark = dto.Remark ?? string.Empty,
                Gender = dto.Gender ?? string.Empty,
                Region = dto.Region ?? string.Empty,
                Signature = dto.Signature ?? string.Empty,
                Description = dto.Description ?? string.Empty,
                Tags = tagList.Count > 0 ? string.Join(", ", tagList) : (dto.Tags ?? string.Empty),
                TagList = tagList,
                Phone = dto.Phone ?? string.Empty,
                BigHeadUrl = bigUrl ?? string.Empty,
                SmallHeadUrl = smallUrl ?? string.Empty,
                VerifyFlag = dto.VerifyFlag,
                LocalType = dto.LocalType,
                IsFriend = dto.IsFriend,
                IsGroup = dto.IsGroup || IsGroupUsername(dto.Username),
                IsWeComContact = dto.IsWeComContact,
                IsWeComGroup = dto.IsWeComGroup || IsWeComGroupUsername(dto.Username),
                IsOfficial = dto.IsOfficial,
                IsSystem = dto.IsSystem,
                HasMessages = dto.HasMessages,
                EstimatedMessageCount = dto.EstimatedMessageCount,
                LastMessageSummary = dto.LastMessageSummary ?? string.Empty,
                LastMessageTime = dto.LastMessageTime,
                UnreadCount = dto.UnreadCount,
                IsHidden = dto.IsHidden,
                IsPinned = dto.IsPinned,
                Draft = dto.Draft ?? string.Empty,
            };
        }

        private static WeChat4Group MapGroup(Wx4GroupDto dto)
        {
            var members = new List<WeChat4GroupMember>(dto.Members.Count);
            foreach (var m in dto.Members)
            {
                if (string.IsNullOrWhiteSpace(m.Username)) continue;
                members.Add(new WeChat4GroupMember
                {
                    Username = m.Username ?? string.Empty,
                    Alias = m.Alias ?? string.Empty,
                    NickName = m.NickName ?? string.Empty,
                    Remark = m.Remark ?? string.Empty,
                    GroupNickname = m.GroupNickname ?? string.Empty,
                    Gender = m.Gender ?? string.Empty,
                    Region = m.Region ?? string.Empty,
                    Signature = m.Signature ?? string.Empty,
                    Role = m.Role ?? string.Empty,
                    AvatarUrl = m.AvatarUrl ?? string.Empty,
                    IsFriend = m.IsFriend,
                    IsWeComContact = m.IsWeComContact,
                    NativeIdKind = m.NativeIdKind ?? string.Empty,
                });
            }

            return new WeChat4Group
            {
                Username = dto.Username ?? string.Empty,
                GroupName = dto.GroupName ?? string.Empty,
                MyNickname = dto.MyNickname ?? string.Empty,
                Announcement = dto.Announcement ?? string.Empty,
                AvatarUrl = dto.AvatarUrl ?? string.Empty,
                MemberCount = dto.MemberCount > 0 ? dto.MemberCount : members.Count,
                Members = members,
                IsWeComGroup = dto.IsWeComGroup || IsWeComGroupUsername(dto.Username),
                HasWeComMembers = dto.HasWeComMembers,
                IsFullSnapshot = dto.IsFullSnapshot,
                SnapshotNote = dto.SnapshotNote ?? string.Empty,
                HasMessages = dto.HasMessages,
                EstimatedMessageCount = dto.EstimatedMessageCount,
                LastMessageSummary = dto.LastMessageSummary ?? string.Empty,
                LastMessageTime = dto.LastMessageTime,
                UnreadCount = dto.UnreadCount,
                IsHidden = dto.IsHidden,
                IsPinned = dto.IsPinned,
                Draft = dto.Draft ?? string.Empty,
            };
        }

        private static WeChatSessionState MapSession(Wx4SessionDto dto) => new()
        {
            Username = dto.Username ?? string.Empty,
            UnreadCount = dto.UnreadCount,
            UnreadFirstMsgSvrId = dto.UnreadFirstMsgSvrId,
            IsHidden = dto.IsHidden,
            IsPinned = dto.IsPinned,
            Draft = dto.Draft ?? string.Empty,
            Summary = dto.Summary ?? string.Empty,
            LastTimestamp = dto.LastTimestamp,
            SortTimestamp = dto.SortTimestamp,
            LastMsgLocalId = dto.LastMsgLocalId,
        };

        private static void ApplySessionToContact(WeChat4Contact contact, WeChatSessionState st)
        {
            contact.UnreadCount = st.UnreadCount;
            contact.IsHidden = st.IsHidden;
            contact.IsPinned = st.IsPinned;
            contact.Draft = st.Draft;
            if (!string.IsNullOrWhiteSpace(st.Summary)) contact.LastMessageSummary = st.Summary;
            long ts = st.SortTimestamp > 0 ? st.SortTimestamp : st.LastTimestamp;
            if (ts > contact.LastMessageTime) contact.LastMessageTime = ts;
            if (ts > 0 || !string.IsNullOrWhiteSpace(st.Summary)) contact.HasMessages = true;
        }

        private static void ApplySessionToGroup(WeChat4Group group, WeChatSessionState st)
        {
            group.UnreadCount = st.UnreadCount;
            group.IsHidden = st.IsHidden;
            group.IsPinned = st.IsPinned;
            group.Draft = st.Draft;
            if (!string.IsNullOrWhiteSpace(st.Summary)) group.LastMessageSummary = st.Summary;
            long ts = st.SortTimestamp > 0 ? st.SortTimestamp : st.LastTimestamp;
            if (ts > group.LastMessageTime) group.LastMessageTime = ts;
            if (ts > 0 || !string.IsNullOrWhiteSpace(st.Summary)) group.HasMessages = true;
        }

        private WeChat4Message MapMessage(Wx4MessageDto dto)
        {
            string senderName = !string.IsNullOrWhiteSpace(dto.SenderName)
                ? dto.SenderName
                : (!string.IsNullOrWhiteSpace(dto.SenderWxid) ? ResolveDisplayName(dto.SenderWxid) : string.Empty);

            string kind = string.IsNullOrWhiteSpace(dto.Kind) ? "text" : dto.Kind;
            bool isFileKind = string.Equals(kind, "file", StringComparison.OrdinalIgnoreCase);
            List<string> hints = dto.MediaHints is { Count: > 0 }
                ? (isFileKind
                    ? dto.MediaHints.Where(WeChat4MediaDecoder.IsSafeSingleFileName).ToList()
                    : [.. dto.MediaHints])
                : [];
            if (hints.Count == 0 && isFileKind)
            {
                string? extractedFile = TryExtractFileNameFromFileContent(dto.Content);
                if (!string.IsNullOrWhiteSpace(extractedFile))
                {
                    hints.Add(extractedFile);
                }
            }

            return new WeChat4Message
            {
                ExternalId = dto.ExternalId ?? string.Empty,
                LocalId = dto.LocalId,
                ServerId = dto.ServerId ?? string.Empty,
                Shard = dto.Shard,
                SortSeq = dto.SortSeq,
                BaseType = dto.BaseType,
                Kind = kind,
                SenderWxid = dto.SenderWxid ?? string.Empty,
                SenderName = senderName,
                IsOutgoing = dto.IsOutgoing,
                MentionedSelf = dto.MentionedSelf,
                MentionedAll = dto.MentionedAll,
                AtUsernames = dto.AtUsernames is { Count: > 0 } ? [.. dto.AtUsernames] : [],
                IsSystemEvent = dto.IsSystemEvent,
                ReferencedServerId = dto.ReferencedServerId ?? string.Empty,
                ReferencedMsgType = dto.ReferencedMsgType,
                ReferencedSenderName = dto.ReferencedSenderName ?? string.Empty,
                ReferencedContent = dto.ReferencedContent ?? string.Empty,
                JoinedMembers = dto.JoinedMembers is { Count: > 0 } ? [.. dto.JoinedMembers] : [],
                Content = dto.Content ?? string.Empty,
                MediaHints = hints,
                CreateTime = dto.CreateTime,
            };
        }

        public void Dispose()
        {
            _avatarCache.Clear();
        }
    }
}
