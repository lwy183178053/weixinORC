using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace Client.Services.WeChat4Db
{
    /// <summary>
    /// Reads decrypted Windows WeChat 4.x SQLite databases (contact.db, session.db, head_image.db,
    /// message_N.db, media_N.db) into structured contacts, tags, groups, group members, avatars,
    /// rich formatted messages (text, emojis, images, voice, video, files, quotes, forwards, transfers),
    /// and local image attachment bytes.
    /// </summary>
    public sealed partial class WeChat4Reader : IDisposable
    {
        private static readonly byte[] ZstdMagic = [0x28, 0xB5, 0x2F, 0xFD];

        private static readonly HashSet<string> SystemUsernames = new(StringComparer.OrdinalIgnoreCase)
        {
            "filehelper", "fmessage", "medianote", "newsapp", "notification_messages",
            "weixin", "qqmail", "tmessage", "qmessage", "floatbottle", "shakeapp",
            "lbsapp", "qqsync", "feedsapp", "voipapp", "blogapp", "brandsessionholder",
            "weixinguanhaozhushou", "weixinreminder", "officialaccounts", "notifymessage",
            "mphelper", "chatroom_session_box", "brandservice"
        };

        private static readonly Dictionary<int, string> TypeNames = new()
        {
            [1] = "文本", [3] = "图片", [34] = "语音", [37] = "好友请求", [42] = "名片",
            [43] = "视频", [47] = "动画表情", [48] = "位置", [49] = "应用消息", [50] = "音视频通话",
            [51] = "状态", [62] = "小视频", [66] = "连线", [10000] = "系统消息", [10002] = "系统消息",
            [11000] = "动画表情", [11001] = "引用消息", [11002] = "文件"
        };

        private static readonly Dictionary<int, string> AppMsgSubTypes = new()
        {
            [1] = "文本", [2] = "图片", [3] = "音乐", [4] = "视频", [5] = "链接", [6] = "文件",
            [7] = "合并转发", [8] = "动画表情", [9] = "小程序", [10] = "视频号", [11] = "视频号直播",
            [13] = "卡包", [14] = "聊天记录", [15] = "位置共享", [16] = "音乐", [17] = "位置共享",
            [19] = "合并转发聊天记录", [20] = "聊天记录", [21] = "卡包", [24] = "笔记",
            [33] = "小程序", [36] = "小程序", [44] = "微信红包封面", [48] = "视频号",
            [51] = "视频号直播", [53] = "接龙", [57] = "引用消息", [62] = "视频号",
            [63] = "直播", [87] = "群公告", [88] = "直播",
            [2000] = "转账", [2001] = "红包", [2003] = "红包"
        };

        [GeneratedRegex(@"&(?!(?:amp|lt|gt|quot|apos|#\d+|#x[0-9a-fA-F]+);)", RegexOptions.Compiled)]
        private static partial Regex BareAmpRegex();

        [GeneratedRegex(@"^message(?:_\d+)?\.db$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
        private static partial Regex MessageDbNameRegex();

        [GeneratedRegex(@"^media(?:_\d+)?\.db$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
        private static partial Regex MediaDbNameRegex();

        [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.@-]{1,190}$", RegexOptions.Compiled)]
        private static partial Regex SenderPrefixRegex();

        [GeneratedRegex(@"\$([A-Za-z_][A-Za-z0-9_]*)\$|\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled)]
        private static partial Regex SysTemplateVarRegex();

        [GeneratedRegex(@"^[0-9a-fA-F]{32}$", RegexOptions.Compiled)]
        private static partial Regex Md5HexRegex();

        public string DecryptedDir { get; }
        public string AccountPath { get; }
        public string SelfWxid { get; private set; }
        public WeChat4Contact? SelfContact { get; private set; }
        public List<WeChat4Contact> Friends { get; } = [];
        public List<WeChat4Group> Groups { get; } = [];
        public Dictionary<string, string> LabelNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, WeChatSessionState> SessionStates { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsWeComGroupUsername(string? username) =>
            !string.IsNullOrWhiteSpace(username) &&
            username.Trim().EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase);

        public static bool IsGroupUsername(string? username) =>
            !string.IsNullOrWhiteSpace(username) &&
            (username.Trim().EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) ||
             username.Trim().EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase));

        public static bool IsWeComContactUsername(string? username) =>
            !string.IsNullOrWhiteSpace(username) &&
            (username.Trim().EndsWith("@openim", StringComparison.OrdinalIgnoreCase) ||
             username.Trim().EndsWith("@kefu.openim", StringComparison.OrdinalIgnoreCase));

        public static string ClassifyNativeIdKind(string? username)
        {
            if (string.IsNullOrWhiteSpace(username)) return "unknown";
            string u = username.Trim();
            if (u.EndsWith("@openim", StringComparison.OrdinalIgnoreCase) ||
                u.EndsWith("@kefu.openim", StringComparison.OrdinalIgnoreCase)) return "openim";
            if (u.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase)) return "wxid";
            if (u.StartsWith("v3_", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("v4_", StringComparison.OrdinalIgnoreCase)) return "encrypted_v3_v4";
            return "custom_wx_id";
        }

        public WeChat4Contact? FindContact(string? username) =>
            !string.IsNullOrWhiteSpace(username) && _allContactsByUsername.TryGetValue(username.Trim(), out var c)
                ? c
                : null;

        public IReadOnlyCollection<WeChat4Contact> AllContacts => _allContactsByUsername.Values;

        private readonly Dictionary<string, WeChat4Contact> _allContactsByUsername = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, WeChat4Contact> _allContactsByRowId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _groupMemberSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Path, SqliteConnection Conn, HashSet<string> Tables, Dictionary<long, string> Name2Id)> _msgDbs = [];
        private readonly object _msgDbLock = new();
        private readonly List<(string Path, SqliteConnection Conn, HashSet<string> Tables)> _mediaDbs = [];
        private readonly object _mediaDbLock = new();
        private readonly List<(string Path, SqliteConnection Conn, List<string> Tables)> _headImageDbs = [];
        private readonly object _headImageDbLock = new();
        private readonly Dictionary<string, string?> _headImageUserColCache = new(StringComparer.OrdinalIgnoreCase);
        private SqliteConnection? _resourceConn;
        private string? _resourceDbPath;
        private string? _sessionDbPath;
        private readonly Dictionary<string, long> _resourceChatName2Id = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _resourceLock = new();
        private bool _hasResourceDetailTable;
        private readonly WeChat4MediaDecoder _mediaDecoder;
        private readonly ConcurrentDictionary<string, byte[]?> _avatarBytesCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HttpClient AvatarHttpClient = new() { Timeout = TimeSpan.FromSeconds(4) };
        private readonly Decompressor _zstd = new();
        private readonly object _zstdLock = new();
        private readonly object _collectionsLock = new();
        private volatile bool _disposed;

        private (string Path, SqliteConnection Conn, HashSet<string> Tables, Dictionary<long, string> Name2Id)[] GetMsgDbsSnapshot()
        {
            lock (_msgDbLock)
            {
                if (_disposed) return [];
                return [.. _msgDbs];
            }
        }

        private (string Path, SqliteConnection Conn, HashSet<string> Tables)[] GetMediaDbsSnapshot()
        {
            lock (_mediaDbLock)
            {
                if (_disposed) return [];
                return [.. _mediaDbs];
            }
        }

        public List<WeChat4Contact> GetFriendsSnapshot()
        {
            lock (_collectionsLock) return [.. Friends];
        }

        public List<WeChat4Group> GetGroupsSnapshot()
        {
            lock (_collectionsLock) return [.. Groups];
        }

        public WeChat4Reader(string decryptedDir, string wxid, string accountPath = "", Action<string>? progress = null)
        {
            DecryptedDir = decryptedDir;
            AccountPath = accountPath;
            SelfWxid = WeChat4Paths.SplitWxid(wxid);
            _mediaDecoder = new WeChat4MediaDecoder(accountPath, SelfWxid);

            LoadAll(progress);
        }

        private void LoadAll(Action<string>? progress)
        {
            string? contactDb = null;
            string? sessionDb = null;
            string? resourceDb = null;
            var msgDbPaths = new List<string>();
            var mediaDbPaths = new List<string>();
            var headDbPaths = new List<string>();

            foreach (var path in Directory.EnumerateFiles(DecryptedDir, "*.db", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(path).ToLowerInvariant();
                if (name == "contact.db") contactDb = path;
                else if (name == "session.db") sessionDb = path;
                else if (name == "message_resource.db") resourceDb = path;
                else if (name.Contains("head") || name.Contains("avatar")) headDbPaths.Add(path);
                else if (MessageDbNameRegex().IsMatch(name)) msgDbPaths.Add(path);
                else if (MediaDbNameRegex().IsMatch(name)) mediaDbPaths.Add(path);
            }

            if (resourceDb is not null)
            {
                _resourceDbPath = resourceDb;
                LoadResourceDbIndex(resourceDb);
            }

            msgDbPaths.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var p in msgDbPaths)
            {
                var conn = OpenReadOnly(p);
                if (conn is null) continue;
                var tables = ListTables(conn);
                var n2i = LoadName2Id(conn, tables);
                _msgDbs.Add((p, conn, tables, n2i));
            }

            foreach (var p in mediaDbPaths)
            {
                var conn = OpenReadOnly(p);
                if (conn is null) continue;
                _mediaDbs.Add((p, conn, ListTables(conn)));
            }

            foreach (var p in headDbPaths)
            {
                var conn = OpenReadOnly(p);
                if (conn is null) continue;
                _headImageDbs.Add((p, conn, ListTables(conn).ToList()));
            }

            if (contactDb is not null)
            {
                LoadContactsAndRooms(contactDb, progress);
            }
            else
            {
                progress?.Invoke("警告：未在解密结果中找到 contact.db");
            }

            if (sessionDb is not null)
            {
                _sessionDbPath = sessionDb;
                LoadSessionMetadata(sessionDb);
            }

            AnnotateMessageCounts(progress);

            Friends.Sort((a, b) =>
            {
                int cmp = b.LastMessageTime.CompareTo(a.LastMessageTime);
                if (cmp != 0) return cmp;
                cmp = b.HasMessages.CompareTo(a.HasMessages);
                if (cmp != 0) return cmp;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
            });

            Groups.Sort((a, b) =>
            {
                int cmp = b.LastMessageTime.CompareTo(a.LastMessageTime);
                if (cmp != 0) return cmp;
                cmp = b.HasMessages.CompareTo(a.HasMessages);
                if (cmp != 0) return cmp;
                return string.Compare(a.GroupName, b.GroupName, StringComparison.CurrentCultureIgnoreCase);
            });

            int groupsWithMsg = Groups.Count(g => g.HasMessages);
            progress?.Invoke($"解析完成：{Friends.Count} 位好友、{LabelNames.Count} 个微信标签、{Groups.Count} 个群聊（其中 {groupsWithMsg} 个有群聊记录）、{_msgDbs.Count} 个消息库");
        }

        internal int MessageShardCount
        {
            get
            {
                lock (_msgDbLock) return _disposed ? 0 : _msgDbs.Count;
            }
        }

        /// <summary>
        /// Returns the relative path (under <see cref="DecryptedDir"/>) of message shard <paramref name="shardIndex"/>
        /// for targeted single-shard refresh during post-send delivery verification.
        /// </summary>
        public string? GetMessageShardRelPath(int shardIndex)
        {
            string? path;
            lock (_msgDbLock)
            {
                if (_disposed || shardIndex < 0 || shardIndex >= _msgDbs.Count) return null;
                path = _msgDbs[shardIndex].Path;
            }
            try
            {
                return Path.GetRelativePath(DecryptedDir, path);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Returns true when every changed DB file can be hot-reloaded in-place without rebuilding
        /// contacts, groups, members, or media directory indexes (i.e. contact.db did not change).
        /// </summary>
        public static bool CanHotReloadRelPaths(IReadOnlyCollection<string> changedRelPaths)
        {
            if (changedRelPaths.Count == 0) return true;
            foreach (string rel in changedRelPaths)
            {
                if (Path.GetFileName(rel).Equals("contact.db", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Temporarily closes ONLY the open SQLite file handles matching <paramref name="relPaths"/>
        /// so <see cref="WeChat4Decryptor.DecryptIncremental"/> can WAL-patch them in-place without
        /// tearing down unchanged shards, contacts, groups, or media indexes.
        /// </summary>
        public void CloseShardsForUpdate(IReadOnlyCollection<string> relPaths)
        {
            if (_disposed || relPaths.Count == 0) return;
            var targetFullPaths = new HashSet<string>(
                relPaths.Select(r => Path.GetFullPath(Path.Combine(DecryptedDir, r))),
                StringComparer.OrdinalIgnoreCase);

            lock (_msgDbLock)
            {
                if (_disposed) return;
                for (int i = 0; i < _msgDbs.Count; i++)
                {
                    var item = _msgDbs[i];
                    if (targetFullPaths.Contains(Path.GetFullPath(item.Path)))
                    {
                        try { item.Conn?.Dispose(); } catch { }
                        _msgDbs[i] = (item.Path, null!, item.Tables, item.Name2Id);
                    }
                }
            }

            lock (_mediaDbLock)
            {
                if (_disposed) return;
                for (int i = 0; i < _mediaDbs.Count; i++)
                {
                    var item = _mediaDbs[i];
                    if (targetFullPaths.Contains(Path.GetFullPath(item.Path)))
                    {
                        try { item.Conn?.Dispose(); } catch { }
                        _mediaDbs[i] = (item.Path, null!, item.Tables);
                    }
                }
            }

            lock (_headImageDbLock)
            {
                if (_disposed) return;
                for (int i = 0; i < _headImageDbs.Count; i++)
                {
                    var item = _headImageDbs[i];
                    if (targetFullPaths.Contains(Path.GetFullPath(item.Path)))
                    {
                        try { item.Conn?.Dispose(); } catch { }
                        _headImageDbs[i] = (item.Path, null!, item.Tables);
                    }
                }
            }

            lock (_resourceLock)
            {
                if (!_disposed && _resourceDbPath is not null && targetFullPaths.Contains(Path.GetFullPath(_resourceDbPath)))
                {
                    try { _resourceConn?.Dispose(); } catch { }
                    _resourceConn = null;
                }
            }
        }

        /// <summary>
        /// Reopens ONLY the SQLite shards listed in <paramref name="relPaths"/> after in-place WAL patching,
        /// refreshing SessionTable if session.db changed while preserving all contacts, groups, and media caches.
        /// </summary>
        public void ReopenShardsAfterUpdate(IReadOnlyCollection<string> relPaths)
        {
            if (_disposed || relPaths.Count == 0) return;
            var targetFullPaths = relPaths
                .Select(r => Path.GetFullPath(Path.Combine(DecryptedDir, r)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var targetSet = new HashSet<string>(targetFullPaths, StringComparer.OrdinalIgnoreCase);

            lock (_msgDbLock)
            {
                if (_disposed) return;
                var existingMsgPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _msgDbs.Count; i++)
                {
                    var item = _msgDbs[i];
                    string full = Path.GetFullPath(item.Path);
                    existingMsgPaths.Add(full);
                    if (targetSet.Contains(full) || item.Conn is null)
                    {
                        if (item.Conn is not null)
                        {
                            try { item.Conn.Dispose(); } catch { }
                        }
                        var conn = OpenReadOnly(item.Path);
                        if (conn is not null)
                        {
                            var tables = ListTables(conn);
                            var n2i = LoadName2Id(conn, tables);
                            _msgDbs[i] = (item.Path, conn, tables, n2i);
                        }
                        else if (item.Conn is not null)
                        {
                            _msgDbs[i] = (item.Path, null!, item.Tables, item.Name2Id);
                        }
                    }
                }

                foreach (string full in targetFullPaths)
                {
                    if (!File.Exists(full)) continue;
                    string name = Path.GetFileName(full).ToLowerInvariant();
                    if (MessageDbNameRegex().IsMatch(name) && !existingMsgPaths.Contains(full))
                    {
                        var conn = OpenReadOnly(full);
                        if (conn is not null)
                        {
                            var tables = ListTables(conn);
                            _msgDbs.Add((full, conn, tables, LoadName2Id(conn, tables)));
                            existingMsgPaths.Add(full);
                        }
                    }
                }
            }

            lock (_mediaDbLock)
            {
                if (_disposed) return;
                var existingMediaPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _mediaDbs.Count; i++)
                {
                    var item = _mediaDbs[i];
                    string full = Path.GetFullPath(item.Path);
                    existingMediaPaths.Add(full);
                    if (targetSet.Contains(full) || item.Conn is null)
                    {
                        if (item.Conn is not null)
                        {
                            try { item.Conn.Dispose(); } catch { }
                        }
                        var conn = OpenReadOnly(item.Path);
                        if (conn is not null)
                        {
                            _mediaDbs[i] = (item.Path, conn, ListTables(conn));
                        }
                        else if (item.Conn is not null)
                        {
                            _mediaDbs[i] = (item.Path, null!, item.Tables);
                        }
                    }
                }

                foreach (string full in targetFullPaths)
                {
                    if (!File.Exists(full)) continue;
                    string name = Path.GetFileName(full).ToLowerInvariant();
                    if (MediaDbNameRegex().IsMatch(name) && !existingMediaPaths.Contains(full))
                    {
                        var conn = OpenReadOnly(full);
                        if (conn is not null)
                        {
                            _mediaDbs.Add((full, conn, ListTables(conn)));
                            existingMediaPaths.Add(full);
                        }
                    }
                }
            }

            bool headChanged = false;
            lock (_headImageDbLock)
            {
                if (_disposed) return;
                var existingHeadPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _headImageDbs.Count; i++)
                {
                    var item = _headImageDbs[i];
                    string full = Path.GetFullPath(item.Path);
                    existingHeadPaths.Add(full);
                    if (targetSet.Contains(full) || item.Conn is null)
                    {
                        if (item.Conn is not null)
                        {
                            try { item.Conn.Dispose(); } catch { }
                        }
                        var conn = OpenReadOnly(item.Path);
                        if (conn is not null)
                        {
                            _headImageDbs[i] = (item.Path, conn, ListTables(conn).ToList());
                            headChanged = true;
                        }
                        else if (item.Conn is not null)
                        {
                            _headImageDbs[i] = (item.Path, null!, item.Tables);
                        }
                    }
                }

                foreach (string full in targetFullPaths)
                {
                    if (!File.Exists(full)) continue;
                    string name = Path.GetFileName(full).ToLowerInvariant();
                    if ((name.Contains("head") || name.Contains("avatar")) && !existingHeadPaths.Contains(full))
                    {
                        var conn = OpenReadOnly(full);
                        if (conn is not null)
                        {
                            _headImageDbs.Add((full, conn, ListTables(conn).ToList()));
                            existingHeadPaths.Add(full);
                            headChanged = true;
                        }
                    }
                }
            }
            if (headChanged) _avatarBytesCache.Clear();

            foreach (string full in targetFullPaths)
            {
                if (_disposed) return;
                if (!File.Exists(full)) continue;
                string name = Path.GetFileName(full).ToLowerInvariant();
                if (name == "session.db")
                {
                    _sessionDbPath = full;
                    LoadSessionMetadata(full);
                    lock (_collectionsLock)
                    {
                        Friends.Sort((a, b) =>
                        {
                            int cmp = b.LastMessageTime.CompareTo(a.LastMessageTime);
                            if (cmp != 0) return cmp;
                            cmp = b.HasMessages.CompareTo(a.HasMessages);
                            if (cmp != 0) return cmp;
                            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
                        });
                        Groups.Sort((a, b) =>
                        {
                            int cmp = b.LastMessageTime.CompareTo(a.LastMessageTime);
                            if (cmp != 0) return cmp;
                            cmp = b.HasMessages.CompareTo(a.HasMessages);
                            if (cmp != 0) return cmp;
                            return string.Compare(a.GroupName, b.GroupName, StringComparison.CurrentCultureIgnoreCase);
                        });
                    }
                }
                else if (name == "message_resource.db")
                {
                    lock (_resourceLock)
                    {
                        if (_disposed) return;
                        try { _resourceConn?.Dispose(); } catch { }
                        _resourceConn = null;
                        _resourceDbPath = full;
                        _resourceChatName2Id.Clear();
                        LoadResourceDbIndex(full);
                    }
                }
            }
        }

        /// <summary>
        /// Builds the tag selector list for tag-driven customer import.
        /// </summary>
        public List<WeChat4TagOption> BuildTagOptions(ISet<string>? preselectedTags = null, bool preselectUntagged = false)
        {
            var tagStats = new Dictionary<string, (int Total, int WithMsgs)>(StringComparer.OrdinalIgnoreCase);
            foreach (var tagName in LabelNames.Values.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                tagStats[tagName] = (0, 0);
            }

            int untaggedTotal = 0, untaggedWithMsgs = 0;
            List<WeChat4Contact> friendsSnapshot;
            lock (_collectionsLock) friendsSnapshot = [.. Friends];
            foreach (var f in friendsSnapshot)
            {
                if (f.TagList.Count == 0)
                {
                    untaggedTotal++;
                    if (f.HasMessages) untaggedWithMsgs++;
                    continue;
                }
                foreach (var t in f.TagList)
                {
                    tagStats.TryGetValue(t, out var cur);
                    tagStats[t] = (cur.Total + 1, cur.WithMsgs + (f.HasMessages ? 1 : 0));
                }
            }

            var options = tagStats
                .OrderByDescending(kv => kv.Value.Total)
                .ThenBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(kv => new WeChat4TagOption
                {
                    TagName = kv.Key,
                    IsUntaggedBucket = false,
                    ContactCount = kv.Value.Total,
                    ContactsWithMessagesCount = kv.Value.WithMsgs,
                    IsSelected = preselectedTags is not null && preselectedTags.Contains(kv.Key)
                })
                .ToList();

            if (untaggedTotal > 0)
            {
                options.Add(new WeChat4TagOption
                {
                    TagName = "未打标签好友",
                    IsUntaggedBucket = true,
                    ContactCount = untaggedTotal,
                    ContactsWithMessagesCount = untaggedWithMsgs,
                    IsSelected = preselectUntagged
                });
            }

            return options;
        }

        private void LoadContactsAndRooms(string contactDbPath, Action<string>? progress)
        {
            using var conn = OpenReadOnly(contactDbPath);
            if (conn is null) return;
            var tables = ListTables(conn);

            foreach (var labelTable in tables.Where(t => t.Contains("label", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT * FROM \"{labelTable.Replace("\"", "\"\"")}\"";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        string id = GetColString(r, "label_id_", "label_id", "labelid", "id");
                        string name = GetColString(r, "label_name_", "label_name", "labelname", "name");
                        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                        {
                            LabelNames[id.Trim()] = name.Trim();
                        }
                    }
                }
                catch { }
            }

            foreach (var table in new[] { "contact", "stranger" })
            {
                if (!tables.Contains(table)) continue;
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT * FROM \"{table}\"";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        string username = GetColString(r, "username", "user_name");
                        if (string.IsNullOrWhiteSpace(username)) continue;

                        string rowId = GetColString(r, "id");
                        string alias = GetColString(r, "alias");
                        string nick = GetColString(r, "nick_name", "nickname");
                        string remark = GetColString(r, "remark");
                        string desc = GetColString(r, "description");
                        string bigHead = GetColString(r, "big_head_url");
                        string smallHead = GetColString(r, "small_head_url");
                        int verifyFlag = GetColInt(r, "verify_flag", "verifyflag");
                        int localType = GetColInt(r, "local_type", "type");
                        string rawLabels = GetColString(r, "label_id_list", "label_id_list_", "labelidlist", "label_ids", "label_id", "contact_label_list");
                        byte[]? extraBuf = GetColBytes(r, "extra_buffer");

                        var (gender, region, signature, phone, extraDesc, extraLabelIds) = ParseContactExtraBuffer(extraBuf);
                        if (string.IsNullOrWhiteSpace(desc) && !string.IsNullOrWhiteSpace(extraDesc))
                        {
                            desc = extraDesc;
                        }
                        if (string.IsNullOrWhiteSpace(rawLabels) && !string.IsNullOrWhiteSpace(extraLabelIds))
                        {
                            rawLabels = extraLabelIds;
                        }

                        var tagList = ResolveLabelList(rawLabels);
                        string tags = string.Join(", ", tagList);
                        bool isWeComGroup = IsWeComGroupUsername(username);
                        bool isGroup = IsGroupUsername(username);
                        bool isWeComContact = IsWeComContactUsername(username);
                        bool isOfficial = username.StartsWith("gh_", StringComparison.OrdinalIgnoreCase) || (verifyFlag & 8) != 0;
                        bool isSystem = SystemUsernames.Contains(username) || username.StartsWith("fake_", StringComparison.OrdinalIgnoreCase);

                        bool isSelf = !string.IsNullOrWhiteSpace(SelfWxid) &&
                                      username.Equals(SelfWxid, StringComparison.OrdinalIgnoreCase);
                        bool isFriend = table == "contact" && !isGroup && !isOfficial && !isSystem && !isSelf &&
                                        (isWeComContact || localType == 0 || localType == 1 || localType == 3 || localType == 5 || !string.IsNullOrWhiteSpace(remark));

                        var contact = new WeChat4Contact
                        {
                            Username = username,
                            Alias = alias,
                            NickName = nick,
                            Remark = remark,
                            Gender = gender,
                            Region = region,
                            Signature = signature,
                            Description = desc,
                            Tags = tags,
                            TagList = tagList,
                            Phone = phone,
                            BigHeadUrl = bigHead,
                            SmallHeadUrl = smallHead,
                            VerifyFlag = verifyFlag,
                            LocalType = localType,
                            IsFriend = isFriend,
                            IsGroup = isGroup,
                            IsWeComContact = isWeComContact,
                            IsWeComGroup = isWeComGroup,
                            IsOfficial = isOfficial,
                            IsSystem = isSystem
                        };

                        if (!string.IsNullOrEmpty(rowId))
                        {
                            _allContactsByRowId.TryAdd(rowId, contact);
                        }
                        if (!_allContactsByUsername.ContainsKey(username))
                        {
                            _allContactsByUsername[username] = contact;
                            if (isFriend)
                            {
                                Friends.Add(contact);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    progress?.Invoke($"读取 {table} 表时出现异常：{ex.Message}");
                }
            }

            if (!string.IsNullOrWhiteSpace(SelfWxid) && _allContactsByUsername.TryGetValue(SelfWxid, out var me))
            {
                SelfContact = me;
            }

            if (tables.Contains("chat_room"))
            {
                // Pre-load group announcements from chat_room_info_detail (if present in this WeChat 4.x build)
                var announcementByRoom = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var detailTable in tables.Where(t =>
                    t.Equals("chat_room_info_detail", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("chatroom_info_detail", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        using var dCmd = conn.CreateCommand();
                        dCmd.CommandText = $"SELECT * FROM \"{detailTable.Replace("\"", "\"\"")}\"";
                        using var dr = dCmd.ExecuteReader();
                        while (dr.Read())
                        {
                            string u = GetColString(dr, "username", "room_username", "chat_room_name", "room_name", "user_name");
                            string ann = GetColString(dr, "announcement_", "announcement", "notice", "chatroom_notice");
                            if (!string.IsNullOrWhiteSpace(u) && !string.IsNullOrWhiteSpace(ann))
                            {
                                announcementByRoom[u.Trim()] = ann.Trim();
                            }
                        }
                    }
                    catch { }
                }

                var roomById = new Dictionary<string, (string Username, string Owner, string DisplayName, string Announcement, Dictionary<string, string> MemberNicks)>();
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT * FROM \"chat_room\"";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        string username = GetColString(r, "username", "user_name");
                        if (!IsGroupUsername(username))
                            continue;

                        string id = GetColString(r, "id");
                        string owner = GetColString(r, "owner");
                        byte[]? extBuf = GetColBytes(r, "ext_buffer");
                        var memberNicks = ParseChatRoomMemberDisplayNames(extBuf);

                        string announcement = GetColString(r, "announcement_", "announcement", "notice", "chatroom_notice");
                        if (string.IsNullOrWhiteSpace(announcement) && announcementByRoom.TryGetValue(username, out var detailAnn))
                        {
                            announcement = detailAnn;
                        }

                        string name = string.Empty;
                        if (_allContactsByUsername.TryGetValue(username, out var roomContact))
                        {
                            name = !string.IsNullOrWhiteSpace(roomContact.Remark)
                                ? roomContact.Remark
                                : roomContact.NickName;
                        }
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            name = GetColString(r, "nick_name", "remark", "name");
                        }

                        if (!string.IsNullOrEmpty(id))
                        {
                            roomById[id] = (username, owner, name, announcement, memberNicks);
                        }
                    }
                }
                catch { }

                var membersByRoom = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var unresolvedByRoom = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                if (tables.Contains("chatroom_member"))
                {
                    try
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = "SELECT room_id, member_id FROM \"chatroom_member\"";
                        using var r = cmd.ExecuteReader();
                        while (r.Read())
                        {
                            string roomId = GetColString(r, "room_id");
                            string memId = GetColString(r, "member_id");
                            if (!roomById.TryGetValue(roomId, out var roomInfo)) continue;
                            if (!_allContactsByRowId.TryGetValue(memId, out var memContact))
                            {
                                unresolvedByRoom[roomInfo.Username] = unresolvedByRoom.GetValueOrDefault(roomInfo.Username) + 1;
                                continue;
                            }

                            if (!membersByRoom.TryGetValue(roomInfo.Username, out var list))
                            {
                                list = [];
                                membersByRoom[roomInfo.Username] = list;
                            }
                            list.Add(memContact.Username);
                        }
                    }
                    catch { }
                }

                var addedGroupUsernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in roomById.Values)
                {
                    var memberUsernames = membersByRoom.TryGetValue(kv.Username, out var rawMembers)
                        ? rawMembers.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                        : [];

                    // Also merge any member usernames seen in chat_room.ext_buffer if chatroom_member missed them
                    foreach (string extKey in kv.MemberNicks.Keys)
                    {
                        if (!string.IsNullOrWhiteSpace(extKey) &&
                            !memberUsernames.Contains(extKey, StringComparer.OrdinalIgnoreCase))
                        {
                            memberUsernames.Add(extKey);
                        }
                    }

                    _groupMemberSet[kv.Username] = new HashSet<string>(memberUsernames, StringComparer.OrdinalIgnoreCase);
                    var members = new List<WeChat4GroupMember>(memberUsernames.Count);
                    string myNick = string.Empty;
                    bool hasWeComMembers = false;
                    bool hasEncryptedMembers = false;

                    foreach (var mWxid in memberUsernames)
                    {
                        _allContactsByUsername.TryGetValue(mWxid, out var mc);
                        kv.MemberNicks.TryGetValue(mWxid, out var gNick);
                        gNick ??= string.Empty;

                        bool mIsWeCom = IsWeComContactUsername(mWxid);
                        if (mIsWeCom) hasWeComMembers = true;
                        string idKind = ClassifyNativeIdKind(mWxid);
                        if (idKind == "encrypted_v3_v4") hasEncryptedMembers = true;

                        if (!string.IsNullOrWhiteSpace(SelfWxid) && mWxid.Equals(SelfWxid, StringComparison.OrdinalIgnoreCase))
                        {
                            myNick = !string.IsNullOrWhiteSpace(gNick) ? gNick : (mc?.NickName ?? string.Empty);
                        }

                        members.Add(new WeChat4GroupMember
                        {
                            Username = mWxid,
                            Alias = mc?.Alias ?? string.Empty,
                            NickName = mc?.NickName ?? string.Empty,
                            Remark = mc?.Remark ?? string.Empty,
                            GroupNickname = gNick,
                            Gender = mc?.Gender ?? string.Empty,
                            Region = mc?.Region ?? string.Empty,
                            Signature = mc?.Signature ?? string.Empty,
                            Role = !string.IsNullOrWhiteSpace(kv.Owner) && mWxid.Equals(kv.Owner, StringComparison.OrdinalIgnoreCase) ? "群主" : string.Empty,
                            AvatarUrl = mc?.AvatarUrl ?? string.Empty,
                            IsFriend = mc?.IsFriend ?? false,
                            IsWeComContact = mIsWeCom,
                            NativeIdKind = idKind
                        });
                    }

                    int unresolvedCount = unresolvedByRoom.GetValueOrDefault(kv.Username);
                    bool isFullSnapshot = members.Count > 0 && unresolvedCount == 0 && !hasEncryptedMembers;
                    string snapshotNote = isFullSnapshot
                        ? string.Empty
                        : (members.Count == 0
                            ? "本地 chatroom_member 尚未缓存该群成员，请先在桌面微信打开该群"
                            : unresolvedCount > 0
                                ? $"有 {unresolvedCount} 条成员关联未在本地通讯录命中"
                                : "含加密临时成员标识(v3/v4)");

                    string groupName = kv.DisplayName;
                    if (string.IsNullOrWhiteSpace(groupName))
                    {
                        var sampleNames = members.Take(3).Select(m => m.DisplayName).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                        groupName = sampleNames.Count > 0
                            ? string.Join("、", sampleNames)
                            : kv.Username
                                .Replace("@im.chatroom", "", StringComparison.OrdinalIgnoreCase)
                                .Replace("@chatroom", "", StringComparison.OrdinalIgnoreCase);
                    }

                    _allContactsByUsername.TryGetValue(kv.Username, out var roomContactForAvatar);
                    Groups.Add(new WeChat4Group
                    {
                        Username = kv.Username,
                        GroupName = groupName,
                        MyNickname = myNick,
                        Announcement = kv.Announcement,
                        AvatarUrl = roomContactForAvatar?.AvatarUrl ?? string.Empty,
                        MemberCount = members.Count,
                        Members = members,
                        IsWeComGroup = IsWeComGroupUsername(kv.Username),
                        HasWeComMembers = hasWeComMembers,
                        IsFullSnapshot = isFullSnapshot,
                        SnapshotNote = snapshotNote
                    });
                    addedGroupUsernames.Add(kv.Username);
                }

                // Fallback: capture any @im.chatroom or @chatroom present in contact table but absent from chat_room
                foreach (var c in _allContactsByUsername.Values)
                {
                    if (!c.IsGroup || addedGroupUsernames.Contains(c.Username)) continue;
                    string gName = !string.IsNullOrWhiteSpace(c.Remark) ? c.Remark
                        : !string.IsNullOrWhiteSpace(c.NickName) ? c.NickName
                        : c.Username.Replace("@im.chatroom", "", StringComparison.OrdinalIgnoreCase)
                                    .Replace("@chatroom", "", StringComparison.OrdinalIgnoreCase);
                    announcementByRoom.TryGetValue(c.Username, out var fbAnn);
                    Groups.Add(new WeChat4Group
                    {
                        Username = c.Username,
                        GroupName = gName,
                        Announcement = fbAnn ?? string.Empty,
                        AvatarUrl = c.AvatarUrl,
                        MemberCount = 0,
                        Members = [],
                        IsWeComGroup = IsWeComGroupUsername(c.Username),
                        HasWeComMembers = IsWeComGroupUsername(c.Username),
                        IsFullSnapshot = false,
                        SnapshotNote = "仅从 contact 表识别到该群，chat_room 尚未缓存完整成员列表"
                    });
                    addedGroupUsernames.Add(c.Username);
                }
            }
        }

        private void LoadSessionMetadata(string sessionDbPath)
        {
            using var conn = OpenReadOnly(sessionDbPath);
            if (conn is null) return;
            var tables = ListTables(conn);
            if (!tables.Contains("SessionTable")) return;

            Dictionary<string, WeChat4Contact> friendMap;
            Dictionary<string, WeChat4Group> groupMap;
            lock (_collectionsLock)
            {
                friendMap = Friends.ToDictionary(f => f.Username, StringComparer.OrdinalIgnoreCase);
                groupMap = Groups.ToDictionary(g => g.Username, StringComparer.OrdinalIgnoreCase);
            }
            const long Year2100Unix = 4_102_444_800L;

            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM \"SessionTable\"";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string username = GetColString(r, "username");
                    if (string.IsNullOrWhiteSpace(username)) continue;

                    string summary = WeChat4EmojiMap.FormatWeChatFaces(DecodeValueToText(GetRawColumn(r, "summary")));
                    if (summary.Length > 100) summary = summary[..100];

                    string draft = DecodeValueToText(GetRawColumn(r, "draft")).Trim();
                    int unreadCount = Math.Max(0, GetColInt(r, "unread_count"));
                    long unreadFirstSvrId = GetColLong(r, "unread_first_msg_srv_id");
                    bool isHidden = GetColInt(r, "is_hidden") != 0;
                    long lastTs = GetColLong(r, "last_timestamp");
                    long sortTs = GetColLong(r, "sort_timestamp");
                    long lastMsgLocalId = GetColLong(r, "last_msg_locald_id", "last_msg_local_id");
                    int isTopCol = GetColInt(r, "is_top", "is_pinned", "is_sticky");

                    // WeChat often encodes pinned sessions via an explicit is_top flag OR an inflated sort_timestamp (> year 2100 or >> last_timestamp).
                    bool isPinned = isTopCol != 0 ||
                                    (sortTs >= Year2100Unix) ||
                                    (sortTs > 0 && lastTs > 0 && sortTs - lastTs > 86400L * 365);

                    long effectiveLastTime = (sortTs > 0 && sortTs < Year2100Unix)
                        ? Math.Max(sortTs, lastTs)
                        : lastTs;

                    var state = new WeChatSessionState
                    {
                        Username = username,
                        UnreadCount = unreadCount,
                        UnreadFirstMsgSvrId = unreadFirstSvrId,
                        IsHidden = isHidden,
                        IsPinned = isPinned,
                        Draft = draft,
                        Summary = summary,
                        LastTimestamp = lastTs,
                        SortTimestamp = sortTs,
                        LastMsgLocalId = lastMsgLocalId
                    };
                    SessionStates[username] = state;

                    if (friendMap.TryGetValue(username, out var f))
                    {
                        f.LastMessageSummary = summary;
                        f.LastMessageTime = Math.Max(f.LastMessageTime, effectiveLastTime);
                        f.UnreadCount = unreadCount;
                        f.IsHidden = isHidden;
                        f.IsPinned = isPinned;
                        f.Draft = draft;
                    }
                    else if (groupMap.TryGetValue(username, out var g))
                    {
                        g.LastMessageSummary = summary;
                        g.LastMessageTime = Math.Max(g.LastMessageTime, effectiveLastTime);
                        g.UnreadCount = unreadCount;
                        g.IsHidden = isHidden;
                        g.IsPinned = isPinned;
                        g.Draft = draft;
                    }
                    else if (IsGroupUsername(username))
                    {
                        // Capture newly-active @im.chatroom or @chatroom sessions that haven't been flushed into chat_room yet
                        var fbGroup = new WeChat4Group
                        {
                            Username = username,
                            GroupName = username
                                .Replace("@im.chatroom", "", StringComparison.OrdinalIgnoreCase)
                                .Replace("@chatroom", "", StringComparison.OrdinalIgnoreCase),
                            IsWeComGroup = IsWeComGroupUsername(username),
                            HasWeComMembers = IsWeComGroupUsername(username),
                            IsFullSnapshot = false,
                            SnapshotNote = "仅从 SessionTable 识别到该群，尚未同步完整成员列表",
                            LastMessageSummary = summary,
                            LastMessageTime = effectiveLastTime,
                            UnreadCount = unreadCount,
                            IsHidden = isHidden,
                            IsPinned = isPinned,
                            Draft = draft
                        };
                        lock (_collectionsLock) Groups.Add(fbGroup);
                        groupMap[username] = fbGroup;
                    }
                }
            }
            catch { }
        }

        private void AnnotateMessageCounts(Action<string>? progress)
        {
            if (MessageShardCount == 0) return;
            progress?.Invoke("正在统计好友与群聊的历史消息数量...");

            foreach (var f in Friends)
            {
                int cnt = CountMessagesForSession(f.Username);
                f.HasMessages = cnt > 0;
                f.EstimatedMessageCount = cnt;
            }
            foreach (var g in Groups)
            {
                int cnt = CountMessagesForSession(g.Username);
                g.HasMessages = cnt > 0;
                g.EstimatedMessageCount = cnt;
            }
        }

        public int CountMessagesForSession(string username)
        {
            string table = MsgTableFor(username);
            int total = 0;
            var msgDbs = GetMsgDbsSnapshot();
            foreach (var (_, conn, tables, _) in msgDbs)
            {
                if (conn is null || !tables.Contains(table)) continue;
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
                    var v = cmd.ExecuteScalar();
                    if (v is long l) total += (int)l;
                    else if (v is int i) total += i;
                }
                catch { }
            }
            return total;
        }

        public byte[]? TryResolveMessageImageBytes(string sessionUsername, WeChat4Message msg)
        {
            if (msg.Kind is not ("image" or "emoji") || msg.MediaHints.Count == 0) return null;
            return _mediaDecoder.TryResolveSessionImage(sessionUsername, msg.MediaHints);
        }

        /// <summary>
        /// Resolves local image / animated emoji bytes first from disk (.dat), then falls back to
        /// trusted Tencent CDN emoji URLs (cdnurl/thumburl) for animated stickers not cached locally.
        /// </summary>
        public async Task<byte[]?> TryResolveMessageImageBytesAsync(string sessionUsername, WeChat4Message msg, CancellationToken ct = default)
        {
            byte[]? local = await Task.Run(() => TryResolveMessageImageBytes(sessionUsername, msg), ct);
            if (local is { Length: > 0 }) return local;

            if (msg.Kind == "emoji")
            {
                foreach (var hint in msg.MediaHints)
                {
                    if (string.IsNullOrWhiteSpace(hint) || !hint.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!IsTrustedTencentAvatarUrl(hint)) continue;
                    try
                    {
                        using var resp = await AvatarHttpClient.GetAsync(hint, ct);
                        if (!resp.IsSuccessStatusCode) continue;
                        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                        if (bytes.Length is >= 32 and <= 4 * 1024 * 1024 && IsValidImageBytes(bytes))
                        {
                            return bytes;
                        }
                    }
                    catch { }
                }
            }
            return null;
        }

        public (byte[]? CoverImageBytes, string? VideoFilePath) TryResolveVideoAssets(WeChat4Message msg)
        {
            if (msg.Kind != "video" || msg.MediaHints.Count == 0) return (null, null);
            return _mediaDecoder.TryResolveVideoAssets(msg.MediaHints);
        }

        /// <summary>
        /// Extracts the attachment filename from a WeChat 4.x file message ("📎 [文件] foo.pdf (120 KB)")
        /// and resolves its local path under msg/file/&lt;yyyy-MM&gt;/.
        /// </summary>
        public string? TryResolveMessageFilePath(WeChat4Message msg)
        {
            if (msg.Kind != "file" || string.IsNullOrWhiteSpace(msg.Content)) return null;
            string name = ExtractFileNameFromFileMessage(msg.Content);
            return string.IsNullOrWhiteSpace(name) ? null : _mediaDecoder.TryResolveFileAttachmentPath(name);
        }

        public static string ExtractFileNameFromFileMessage(string content)
        {
            string s = (content ?? string.Empty).Trim();
            int idx = s.IndexOf("[文件]", StringComparison.Ordinal);
            if (idx >= 0) s = s[(idx + "[文件]".Length)..].Trim();
            if (s.EndsWith(")", StringComparison.Ordinal))
            {
                int open = s.LastIndexOf(" (", StringComparison.Ordinal);
                if (open > 0) s = s[..open].Trim();
            }
            return s;
        }

        /// <summary>
        /// Reads voice audio blob from decrypted media_N.db (VoiceInfo) for a voice message
        /// and decodes Tencent SILK v3 into playable 24kHz mono PCM WAV bytes.
        /// </summary>
        public byte[]? TryResolveVoiceWavBytes(string sessionUsername, WeChat4Message msg)
        {
            if (msg.Kind != "voice" || string.IsNullOrWhiteSpace(msg.ServerId)) return null;
            if (!long.TryParse(msg.ServerId, out long svrId) &&
                !(ulong.TryParse(msg.ServerId, out ulong uSvr) && (svrId = unchecked((long)uSvr)) != 0))
            {
                return null;
            }
            if (svrId == 0) return null;

            byte[]? rawBlob = TryReadVoiceBlob(sessionUsername, svrId);
            if (rawBlob is null || rawBlob.Length == 0) return null;
            return WeChat4MediaDecoder.DecodeSilkToWav(rawBlob);
        }

        private byte[]? TryReadVoiceBlob(string sessionUsername, long svrId)
        {
            bool mapped = false;
            var mediaDbs = GetMediaDbsSnapshot();
            foreach (var (_, conn, tables) in mediaDbs)
            {
                if (conn is null || !tables.Contains("VoiceInfo")) continue;
                try
                {
                    if (tables.Contains("Name2Id"))
                    {
                        using var idCmd = conn.CreateCommand();
                        idCmd.CommandText = "SELECT rowid FROM Name2Id WHERE user_name = @u LIMIT 1";
                        idCmd.Parameters.AddWithValue("@u", sessionUsername);
                        var rowIdObj = idCmd.ExecuteScalar();
                        if (rowIdObj is long chatNameId)
                        {
                            mapped = true;
                            using var vCmd = conn.CreateCommand();
                            vCmd.CommandText = "SELECT voice_data FROM VoiceInfo WHERE chat_name_id = @cid AND svr_id = @sid AND length(voice_data) BETWEEN 1 AND 16777216 ORDER BY create_time DESC LIMIT 1";
                            vCmd.Parameters.AddWithValue("@cid", chatNameId);
                            vCmd.Parameters.AddWithValue("@sid", svrId);
                            if (vCmd.ExecuteScalar() is byte[] blob && blob.Length > 0)
                            {
                                return blob;
                            }
                        }
                    }
                }
                catch { }
            }

            if (!mapped && svrId > 0)
            {
                foreach (var (_, conn, tables) in mediaDbs)
                {
                    if (conn is null || !tables.Contains("VoiceInfo")) continue;
                    try
                    {
                        using var vCmd = conn.CreateCommand();
                        vCmd.CommandText = "SELECT voice_data FROM VoiceInfo WHERE svr_id = @sid AND length(voice_data) BETWEEN 1 AND 16777216 LIMIT 2";
                        vCmd.Parameters.AddWithValue("@sid", svrId);
                        using var r = vCmd.ExecuteReader();
                        byte[]? found = null;
                        while (r.Read())
                        {
                            if (r.GetValue(0) is byte[] b && b.Length > 0)
                            {
                                if (found is not null) return null; // ambiguous
                                found = b;
                            }
                        }
                        if (found is not null) return found;
                    }
                    catch { }
                }
            }
            return null;
        }

        public List<WeChat4Message> ReadMessages(string sessionUsername, int maxCount = 0, bool skipSystem = true, CancellationToken ct = default)
        {
            string table = MsgTableFor(sessionUsername);
            var all = new List<WeChat4Message>();
            bool isGroup = IsGroupUsername(sessionUsername);
            var msgDbs = GetMsgDbsSnapshot();

            for (int shard = 0; shard < msgDbs.Length; shard++)
            {
                ct.ThrowIfCancellationRequested();
                var (_, conn, tables, name2Id) = msgDbs[shard];
                if (conn is null || !tables.Contains(table)) continue;

                try
                {
                    var tableCols = ListColumns(conn, table);
                    string Sel(string col, string fallback) => tableCols.Contains(col) ? $"\"{col}\"" : fallback;
                    string orderBy = tableCols.Contains("sort_seq")
                        ? "ORDER BY sort_seq ASC, local_id ASC"
                        : (tableCols.Contains("create_time") ? "ORDER BY create_time ASC, local_id ASC" : "ORDER BY local_id ASC");

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        $"SELECT {Sel("local_id", "rowid")}, {Sel("server_id", "0")}, {Sel("local_type", "1")}, " +
                        $"{Sel("sort_seq", "0")}, {Sel("real_sender_id", "0")}, {Sel("create_time", "0")}, " +
                        $"{Sel("message_content", "NULL")}, {Sel("compress_content", "NULL")}, {Sel("packed_info_data", "NULL")}, " +
                        $"{Sel("source", "NULL")} " +
                        $"FROM \"{table}\" {orderBy}";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        long localId = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                        string serverId = r.IsDBNull(1) ? string.Empty : Convert.ToString(r.GetValue(1)) ?? string.Empty;
                        long rawType = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                        long sortSeq = r.IsDBNull(3) ? 0 : r.GetInt64(3);
                        long realSenderId = r.IsDBNull(4) ? 0 : r.GetInt64(4);
                        long createTime = r.IsDBNull(5) ? 0 : r.GetInt64(5);
                        object? rawMsgContent = r.IsDBNull(6) ? null : r.GetValue(6);
                        object? rawCompress = r.IsDBNull(7) ? null : r.GetValue(7);
                        byte[]? packedInfo = r.IsDBNull(8) ? null : r.GetValue(8) as byte[];
                        object? rawSource = r.IsDBNull(9) ? null : r.GetValue(9);

                        int baseType = NormalizeLocalType(rawType);
                        if (baseType == 51) continue;

                        string body = DecodeContent(rawMsgContent, rawCompress);
                        name2Id.TryGetValue(realSenderId, out string? sender);
                        sender ??= string.Empty;

                        if (isGroup)
                        {
                            StripGroupSenderPrefix(sessionUsername, name2Id, ref sender, ref body);
                        }

                        var (kind, text, refSvrId, refMsgType) = DescribeMessage(baseType, rawType, body, packedInfo);
                        string refSenderName = string.Empty;
                        string refFullContent = string.Empty;
                        if (kind == "quote")
                        {
                            TryExtractReferMsgMeta(body, out refSenderName, out refFullContent);
                        }
                        bool isSystemEvent = false;
                        List<string> joinedMembers = [];
                        if (baseType is 10000 or 10002 || kind == "system")
                        {
                            var (eventKind, eventText, joined) = ClassifyKeySystemEvent(text, isGroup);
                            if (!string.IsNullOrEmpty(eventKind))
                            {
                                kind = eventKind;
                                text = eventText;
                                isSystemEvent = true;
                                joinedMembers = joined;
                                if (kind == "recall" && string.IsNullOrWhiteSpace(refSvrId))
                                {
                                    refSvrId = TryExtractRevokedServerId(body, serverId);
                                }
                            }
                            else if (skipSystem)
                            {
                                continue;
                            }
                        }
                        if (string.IsNullOrWhiteSpace(text)) continue;

                        text = WeChat4EmojiMap.FormatWeChatFaces(text);
                        var hints = kind is "image" or "emoji" or "video" ? ExtractMediaHints(body, packedInfo) : [];
                        if (kind is "image" or "emoji" or "video")
                        {
                            EnrichMediaHintsFromResourceDb(sessionUsername, localId, serverId, hints);
                        }

                        bool isOutgoing = !isSystemEvent &&
                                          !string.IsNullOrEmpty(sender) &&
                                          !string.IsNullOrEmpty(SelfWxid) &&
                                          sender.Equals(SelfWxid, StringComparison.OrdinalIgnoreCase);

                        bool mentionedSelf = false;
                        bool mentionedAll = false;
                        List<string> atUsernames = [];
                        if (isGroup && !isSystemEvent && rawSource is not null)
                        {
                            string sourceText = DecodeContent(rawSource, null);
                            ParseAtMentionFlags(sourceText, SelfWxid, out mentionedSelf, out mentionedAll, atUsernames);
                            if (isOutgoing)
                            {
                                mentionedSelf = false;
                            }
                        }

                        string senderName = isSystemEvent
                            ? "系统"
                            : (!string.IsNullOrEmpty(sender)
                                ? ResolveDisplayName(sender)
                                : (kind == "system" ? "系统" : "群成员"));

                        string extId = !string.IsNullOrWhiteSpace(serverId) && serverId != "0"
                            ? $"wx4:s:{serverId}"
                            : $"wx4:l:{shard}:{localId}:{createTime}";

                        all.Add(new WeChat4Message
                        {
                            ExternalId = extId,
                            LocalId = localId,
                            ServerId = serverId,
                            Shard = shard,
                            SortSeq = sortSeq,
                            BaseType = baseType,
                            Kind = kind,
                            SenderWxid = sender,
                            SenderName = senderName,
                            IsOutgoing = isOutgoing,
                            MentionedSelf = mentionedSelf,
                            MentionedAll = mentionedAll,
                            AtUsernames = atUsernames,
                            IsSystemEvent = isSystemEvent,
                            ReferencedServerId = refSvrId,
                            ReferencedMsgType = refMsgType,
                            ReferencedSenderName = refSenderName,
                            ReferencedContent = refFullContent,
                            JoinedMembers = joinedMembers,
                            Content = text,
                            MediaHints = hints,
                            CreateTime = createTime
                        });
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("WX4", $"读取消息表 {table} (分片 {shard}) 失败：{ex.Message}");
                }
            }

            all.Sort((a, b) =>
            {
                int cmp = a.CreateTime.CompareTo(b.CreateTime);
                if (cmp != 0) return cmp;
                cmp = a.Shard.CompareTo(b.Shard);
                if (cmp != 0) return cmp;
                return a.LocalId.CompareTo(b.LocalId);
            });

            if (maxCount > 0 && all.Count > maxCount)
            {
                return all.GetRange(all.Count - maxCount, maxCount);
            }
            return all;
        }

        /// <summary>
        /// Looks up a single historical message by its WeChat server_id (e.g. from &lt;refermsg&gt;&lt;svrid&gt;)
        /// so quoted product images or older messages can be resolved for multimodal AI replies.
        /// </summary>
        public WeChat4Message? FindMessageByServerId(string sessionUsername, string serverId)
        {
            if (string.IsNullOrWhiteSpace(sessionUsername) || string.IsNullOrWhiteSpace(serverId)) return null;
            if (!long.TryParse(serverId.Trim(), out long svrId) || svrId == 0) return null;

            string table = MsgTableFor(sessionUsername);
            bool isGroup = IsGroupUsername(sessionUsername);
            var msgDbs = GetMsgDbsSnapshot();

            for (int shard = msgDbs.Length - 1; shard >= 0; shard--)
            {
                var (_, conn, tables, name2Id) = msgDbs[shard];
                if (conn is null || !tables.Contains(table)) continue;
                try
                {
                    var tableCols = ListColumns(conn, table);
                    if (!tableCols.Contains("server_id")) continue;
                    string Sel(string col, string fallback) => tableCols.Contains(col) ? $"\"{col}\"" : fallback;

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        $"SELECT {Sel("local_id", "rowid")}, {Sel("server_id", "0")}, {Sel("local_type", "1")}, " +
                        $"{Sel("real_sender_id", "0")}, {Sel("create_time", "0")}, " +
                        $"{Sel("message_content", "NULL")}, {Sel("compress_content", "NULL")}, {Sel("packed_info_data", "NULL")} " +
                        $"FROM \"{table}\" WHERE server_id = @sid LIMIT 1";
                    cmd.Parameters.AddWithValue("@sid", svrId);
                    using var r = cmd.ExecuteReader();
                    if (!r.Read()) continue;

                    long localId = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                    long rawType = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                    long realSenderId = r.IsDBNull(3) ? 0 : r.GetInt64(3);
                    long createTime = r.IsDBNull(4) ? 0 : r.GetInt64(4);
                    object? rawMsgContent = r.IsDBNull(5) ? null : r.GetValue(5);
                    object? rawCompress = r.IsDBNull(6) ? null : r.GetValue(6);
                    byte[]? packedInfo = r.IsDBNull(7) ? null : r.GetValue(7) as byte[];

                    int baseType = NormalizeLocalType(rawType);
                    string body = DecodeContent(rawMsgContent, rawCompress);
                    name2Id.TryGetValue(realSenderId, out string? sender);
                    sender ??= string.Empty;
                    if (isGroup)
                    {
                        StripGroupSenderPrefix(sessionUsername, name2Id, ref sender, ref body);
                    }

                    var (kind, text, refSvr, refType) = DescribeMessage(baseType, rawType, body, packedInfo);
                    string refSender = string.Empty;
                    string refBody = string.Empty;
                    if (kind == "quote")
                    {
                        TryExtractReferMsgMeta(body, out refSender, out refBody);
                    }
                    var hints = kind is "image" or "emoji" or "video" ? ExtractMediaHints(body, packedInfo) : [];
                    if (kind is "image" or "emoji" or "video")
                    {
                        EnrichMediaHintsFromResourceDb(sessionUsername, localId, serverId, hints);
                    }

                    return new WeChat4Message
                    {
                        ExternalId = $"wx4:s:{svrId}",
                        LocalId = localId,
                        ServerId = svrId.ToString(),
                        Shard = shard,
                        BaseType = baseType,
                        Kind = kind,
                        SenderWxid = sender,
                        SenderName = !string.IsNullOrEmpty(sender) ? ResolveDisplayName(sender) : "群成员",
                        IsOutgoing = !string.IsNullOrEmpty(sender) && !string.IsNullOrEmpty(SelfWxid) && sender.Equals(SelfWxid, StringComparison.OrdinalIgnoreCase),
                        ReferencedServerId = refSvr,
                        ReferencedMsgType = refType,
                        ReferencedSenderName = refSender,
                        ReferencedContent = refBody,
                        Content = WeChat4EmojiMap.FormatWeChatFaces(text),
                        MediaHints = hints,
                        CreateTime = createTime
                    };
                }
                catch { }
            }
            return null;
        }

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

        /// <summary>
        /// Snapshots the highest persisted message watermark (<c>ShardIndex</c>, <c>sort_seq</c>, <c>local_id</c>)
        /// for <paramref name="sessionUsername"/> right before sending an outgoing message so post-send WAL
        /// verification strictly accepts ONLY newly written rows (zero false positives from earlier identical messages!).
        /// </summary>
        public WeChat4DeliveryWatermark GetSessionDeliveryWatermark(string sessionUsername)
        {
            var msgDbs = GetMsgDbsSnapshot();
            if (string.IsNullOrWhiteSpace(sessionUsername) || msgDbs.Length == 0)
            {
                return new WeChat4DeliveryWatermark(DbReady: msgDbs.Length > 0, ShardIndex: -1, MaxSortSeq: 0, MaxLocalId: 0);
            }

            string table = MsgTableFor(sessionUsername);
            for (int shard = msgDbs.Length - 1; shard >= 0; shard--)
            {
                var (_, conn, tables, _) = msgDbs[shard];
                if (conn is null || !tables.Contains(table)) continue;
                try
                {
                    var tableCols = ListColumns(conn, table);
                    string selSort = tableCols.Contains("sort_seq") ? "\"sort_seq\"" : "0";
                    string selLocal = tableCols.Contains("local_id") ? "\"local_id\"" : "rowid";
                    string orderBy = tableCols.Contains("sort_seq")
                        ? "ORDER BY sort_seq DESC, local_id DESC"
                        : "ORDER BY local_id DESC";

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT {selSort}, {selLocal} FROM \"{table}\" {orderBy} LIMIT 1";
                    using var r = cmd.ExecuteReader();
                    if (r.Read())
                    {
                        long sortSeq = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                        long localId = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                        return new WeChat4DeliveryWatermark(DbReady: true, ShardIndex: shard, MaxSortSeq: sortSeq, MaxLocalId: localId);
                    }
                }
                catch { }
            }

            return new WeChat4DeliveryWatermark(DbReady: true, ShardIndex: -1, MaxSortSeq: 0, MaxLocalId: 0);
        }

        private static readonly HashSet<string> FoldedOrNonRowSessionIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "fmessage", "tmessage", "qmessage", "floatbottle", "medianote", "newsapp",
            "weibo", "qqmail", "brandsessionholder", "brandservice", "notifymessage",
            "weixin", "mphelper", "qqsync", "feedsapp", "masssendapp", "shakeapp", "lbsapp"
        };

        /// <summary>
        /// Uses WeChat 4.x's live <c>SessionTable</c> ordering (<c>IsPinned DESC, SortTimestamp DESC</c>) to determine
        /// whether the target conversation is likely sitting in the top <paramref name="topN"/> visible rows of the
        /// left sidebar — AND verifies no other top session shares an ambiguous colliding display title.
        /// Enables direct 1-click left-list switching (skipping the entire search bar + dropdown roundtrip!).
        /// </summary>
        public bool IsSessionInTopVisibleList(string? sessionKey, string? expectedTitle, bool isGroup, int topN = 7)
        {
            if (SessionStates.IsEmpty) return false;
            string cleanKey = (sessionKey ?? string.Empty).Trim();
            string cleanTitle = (expectedTitle ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanKey) && string.IsNullOrEmpty(cleanTitle)) return false;

            var ordered = SessionStates.Values
                .Where(s =>
                    !s.IsHidden &&
                    !string.IsNullOrWhiteSpace(s.Username) &&
                    !s.Username.StartsWith("gh_", StringComparison.OrdinalIgnoreCase) &&
                    !FoldedOrNonRowSessionIds.Contains(s.Username))
                .OrderByDescending(s => s.IsPinned)
                .ThenByDescending(s => s.SortTimestamp > 0 ? s.SortTimestamp : s.LastTimestamp)
                .ThenByDescending(s => s.LastTimestamp)
                .Take(Math.Max(topN + 4, 12))
                .ToList();

            if (ordered.Count == 0) return false;

            List<WeChat4Group> groupsSnapshot;
            List<WeChat4Contact> friendsSnapshot;
            lock (_collectionsLock)
            {
                groupsSnapshot = [.. Groups];
                friendsSnapshot = [.. Friends];
            }

            string ResolveVisibleTitle(string username)
            {
                if (IsGroupUsername(username))
                {
                    var g = groupsSnapshot.FirstOrDefault(x => string.Equals(x.Username, username, StringComparison.OrdinalIgnoreCase));
                    return g?.GroupName ?? string.Empty;
                }
                var f = friendsSnapshot.FirstOrDefault(x => string.Equals(x.Username, username, StringComparison.OrdinalIgnoreCase));
                return f is not null
                    ? (!string.IsNullOrWhiteSpace(f.Remark) ? f.Remark : f.NickName)
                    : string.Empty;
            }

            int matchedRank = -1;
            string matchedUsername = string.Empty;
            for (int i = 0; i < Math.Min(topN, ordered.Count); i++)
            {
                string u = ordered[i].Username;
                if (!string.IsNullOrEmpty(cleanKey) && string.Equals(u, cleanKey, StringComparison.OrdinalIgnoreCase))
                {
                    matchedRank = i;
                    matchedUsername = u;
                    break;
                }
                if (string.IsNullOrEmpty(cleanKey) && !string.IsNullOrEmpty(cleanTitle))
                {
                    bool rowIsGroup = IsGroupUsername(u);
                    if (rowIsGroup != isGroup) continue;
                    string rowTitle = ResolveVisibleTitle(u);
                    if (!string.IsNullOrWhiteSpace(rowTitle) &&
                        OcrTextMatcher.ComputeStrictChatTitleSimilarity(cleanTitle, rowTitle) >= 0.88)
                    {
                        matchedRank = i;
                        matchedUsername = u;
                        break;
                    }
                }
            }

            if (matchedRank < 0) return false;

            // Ambiguity guard: if another visible top session has a near-identical title, fall back to search bar
            string compareTitle = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : ResolveVisibleTitle(matchedUsername);
            if (!string.IsNullOrWhiteSpace(compareTitle))
            {
                foreach (var other in ordered)
                {
                    if (string.Equals(other.Username, matchedUsername, StringComparison.OrdinalIgnoreCase)) continue;
                    string otherTitle = ResolveVisibleTitle(other.Username);
                    if (!string.IsNullOrWhiteSpace(otherTitle) &&
                        OcrTextMatcher.ComputeStrictChatTitleSimilarity(compareTitle, otherTitle) >= 0.80)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Checks the newest messages of a session across message shards to confirm whether an outgoing
        /// automated reply (text, image, voice, video, or file) actually persisted into WeChat's SQLite/WAL storage.
        /// When <paramref name="watermark"/> is provided, strictly requires rows newer than the pre-send watermark
        /// (<c>sort_seq</c> / <c>local_id</c> / newer shard) to eliminate false positives from earlier identical messages.
        /// </summary>
        public bool HasRecentOutgoingMessageMatching(
            string sessionUsername,
            string? expectedText,
            long minCreateTimeUnix,
            int expectedMediaBaseType = 0,
            WeChat4DeliveryWatermark? watermark = null) =>
            TryFindRecentOutgoingMessageMatches(
                sessionUsername,
                expectedText,
                minCreateTimeUnix,
                expectedMediaBaseType,
                watermark).Count > 0;

        /// <summary>
        /// Searches the newest messages of a session across message shards for outgoing automated replies
        /// (text, image, voice, video, or file) newer than <paramref name="watermark"/>, sorted ascending by
        /// <c>(Shard, SortSeq, LocalId)</c> so an earlier connector row is selected even if a subsequent phone
        /// message arrives right after it. Returns all matching rows for multi-chunk native voice (<c>34</c>),
        /// or the earliest matching row otherwise.
        /// </summary>
        public IReadOnlyList<WeChat4OutgoingMatch> TryFindRecentOutgoingMessageMatches(
            string sessionUsername,
            string? expectedText,
            long minCreateTimeUnix,
            int expectedMediaBaseType = 0,
            WeChat4DeliveryWatermark? watermark = null)
        {
            if (string.IsNullOrWhiteSpace(sessionUsername)) return [];
            string expectedNorm = NormalizeMessageForDeliveryMatch(expectedText ?? string.Empty);
            bool checkText = expectedNorm.Length > 0;
            if (!checkText && expectedMediaBaseType == 0) return [];
            string probe = checkText && expectedNorm.Length > 32 ? expectedNorm[..32] : expectedNorm;

            string table = MsgTableFor(sessionUsername);
            bool isGroup = IsGroupUsername(sessionUsername);
            var matches = new List<WeChat4OutgoingMatch>();
            var msgDbs = GetMsgDbsSnapshot();

            for (int shard = msgDbs.Length - 1; shard >= 0; shard--)
            {
                if (watermark is { DbReady: true, ShardIndex: >= 0 } wmFloor && shard < wmFloor.ShardIndex)
                {
                    break;
                }

                var (_, conn, tables, name2Id) = msgDbs[shard];
                if (conn is null || !tables.Contains(table)) continue;
                try
                {
                    var tableCols = ListColumns(conn, table);
                    string Sel(string col, string fallback) => tableCols.Contains(col) ? $"\"{col}\"" : fallback;
                    string orderBy = tableCols.Contains("sort_seq")
                        ? "ORDER BY sort_seq DESC, local_id DESC"
                        : (tableCols.Contains("create_time") ? "ORDER BY create_time DESC, local_id DESC" : "ORDER BY local_id DESC");

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        $"SELECT {Sel("local_type", "1")}, {Sel("real_sender_id", "0")}, {Sel("create_time", "0")}, " +
                        $"{Sel("message_content", "NULL")}, {Sel("compress_content", "NULL")}, " +
                        $"{Sel("sort_seq", "0")}, {Sel("local_id", "rowid")}, {Sel("server_id", "0")} " +
                        $"FROM \"{table}\" {orderBy} LIMIT 15";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        long createTime = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                        long sortSeq = r.IsDBNull(5) ? 0 : r.GetInt64(5);
                        long localId = r.IsDBNull(6) ? 0 : r.GetInt64(6);
                        string serverId = r.IsDBNull(7) ? string.Empty : Convert.ToString(r.GetValue(7)) ?? string.Empty;

                        if (watermark is { DbReady: true } wm)
                        {
                            if (wm.ShardIndex >= 0 && shard == wm.ShardIndex)
                            {
                                if (wm.MaxSortSeq > 0 && sortSeq > 0)
                                {
                                    if (sortSeq <= wm.MaxSortSeq) continue;
                                }
                                else if (wm.MaxLocalId > 0 && localId > 0)
                                {
                                    if (localId <= wm.MaxLocalId) continue;
                                }
                                else if (createTime > 0 && createTime < minCreateTimeUnix)
                                {
                                    continue;
                                }
                            }
                            else if (createTime > 0 && createTime < minCreateTimeUnix)
                            {
                                continue;
                            }
                        }
                        else if (createTime > 0 && createTime < minCreateTimeUnix)
                        {
                            continue;
                        }

                        long rawType = r.IsDBNull(0) ? 0 : r.GetInt64(0);
                        int baseType = NormalizeLocalType(rawType);
                        if (checkText)
                        {
                            if (baseType != 1) continue;
                        }
                        else
                        {
                            bool mediaMatch = expectedMediaBaseType < 0
                                ? baseType is 3 or 34 or 43 or 62 or 49 or 11001 or 11002
                                : expectedMediaBaseType == 43
                                    ? baseType is 43 or 62
                                    : expectedMediaBaseType == 49
                                        ? baseType is 49 or 11001 or 11002
                                        : baseType == expectedMediaBaseType;
                            if (!mediaMatch) continue;
                        }

                        long realSenderId = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                        name2Id.TryGetValue(realSenderId, out string? sender);
                        sender ??= string.Empty;

                        string body = DecodeContent(r.IsDBNull(3) ? null : r.GetValue(3), r.IsDBNull(4) ? null : r.GetValue(4));
                        if (isGroup)
                        {
                            StripGroupSenderPrefix(sessionUsername, name2Id, ref sender, ref body);
                        }

                        bool isOutgoing = !string.IsNullOrEmpty(sender) &&
                                          !string.IsNullOrEmpty(SelfWxid) &&
                                          sender.Equals(SelfWxid, StringComparison.OrdinalIgnoreCase);
                        if (!isOutgoing) continue;

                        if (!checkText)
                        {
                            matches.Add(new WeChat4OutgoingMatch(shard, localId, sortSeq, serverId, createTime));
                            continue;
                        }

                        string actualNorm = NormalizeMessageForDeliveryMatch(body);
                        if (actualNorm.Length == 0) continue;
                        if (actualNorm == expectedNorm ||
                            (probe.Length >= 5 && actualNorm.Contains(probe, StringComparison.OrdinalIgnoreCase)) ||
                            (expectedNorm.Length >= 8 && expectedNorm.Contains(actualNorm, StringComparison.OrdinalIgnoreCase) && actualNorm.Length >= Math.Min(12, expectedNorm.Length)))
                        {
                            matches.Add(new WeChat4OutgoingMatch(shard, localId, sortSeq, serverId, createTime));
                        }
                    }
                }
                catch { }
            }

            if (matches.Count == 0) return [];
            matches.Sort((a, b) =>
            {
                int c = a.Shard.CompareTo(b.Shard);
                if (c != 0) return c;
                c = a.SortSeq.CompareTo(b.SortSeq);
                if (c != 0) return c;
                return a.LocalId.CompareTo(b.LocalId);
            });

            if (!checkText && expectedMediaBaseType == 34)
            {
                return matches;
            }

            return [matches[0]];
        }

        private static string NormalizeMessageForDeliveryMatch(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (!char.IsWhiteSpace(c) && c != '\u2005' && c != '\u200B')
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static void ParseAtMentionFlags(
            string sourceXml,
            string selfWxid,
            out bool mentionedSelf,
            out bool mentionedAll,
            List<string>? atUsernames = null)
        {
            mentionedSelf = false;
            mentionedAll = false;
            if (string.IsNullOrWhiteSpace(sourceXml)) return;

            int start = sourceXml.IndexOf("<atuserlist>", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return;
            start += "<atuserlist>".Length;
            int end = sourceXml.IndexOf("</atuserlist>", start, StringComparison.OrdinalIgnoreCase);
            if (end <= start) return;

            string list = sourceXml[start..end].Replace("<![CDATA[", "").Replace("]]>", "");
            foreach (string raw in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (atUsernames is not null && !atUsernames.Contains(raw, StringComparer.OrdinalIgnoreCase))
                {
                    atUsernames.Add(raw);
                }
                if (raw.Equals("notify@all", StringComparison.OrdinalIgnoreCase))
                {
                    mentionedAll = true;
                }
                else if (!string.IsNullOrWhiteSpace(selfWxid) &&
                         raw.Equals(selfWxid, StringComparison.OrdinalIgnoreCase))
                {
                    mentionedSelf = true;
                }
            }
        }

        /// <summary>
        /// Gets avatar image bytes for a friend or group (@chatroom):
        /// 1. Checks local head_image.db first (fast, offline).
        /// 2. Falls back to downloading big_head_url / small_head_url from trusted Tencent CDN hosts.
        /// </summary>
        public async Task<byte[]?> TryGetAvatarBytesAsync(string username, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(username) || _disposed) return null;
            if (_avatarBytesCache.TryGetValue(username, out var cached)) return cached;
            if (ct.IsCancellationRequested) return null;

            byte[]? local = TryGetLocalAvatarBytes(username);
            if (local is { Length: > 0 })
            {
                _avatarBytesCache[username] = local;
                return local;
            }

            if (_allContactsByUsername.TryGetValue(username, out var contact) &&
                !string.IsNullOrWhiteSpace(contact.AvatarUrl) &&
                IsTrustedTencentAvatarUrl(contact.AvatarUrl))
            {
                try
                {
                    using var resp = await AvatarHttpClient.GetAsync(contact.AvatarUrl, ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                        if (bytes.Length is >= 32 and <= 2 * 1024 * 1024 && IsValidImageBytes(bytes))
                        {
                            _avatarBytesCache[username] = bytes;
                            return bytes;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return null;
                }
                catch { }
            }

            if (!ct.IsCancellationRequested)
            {
                _avatarBytesCache[username] = null;
            }
            return null;
        }

        /// <summary>
        /// Gets avatar image bytes for a WeChat group (@chatroom):
        /// 1. Tries direct group avatar from head_image.db / contact.db head URL.
        /// 2. If not cached yet by WeChat, composes a classic WeChat 9-grid (up to 9 members) PNG collage.
        /// </summary>
        public async Task<byte[]?> TryGetGroupAvatarOrCollageBytesAsync(string groupUsername, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(groupUsername) || _disposed) return null;

            byte[]? direct = await TryGetAvatarBytesAsync(groupUsername, ct);
            if (direct is { Length: > 0 }) return direct;
            if (ct.IsCancellationRequested) return null;

            string collageKey = "__collage__:" + groupUsername;
            if (_avatarBytesCache.TryGetValue(collageKey, out var cachedCollage)) return cachedCollage;

            WeChat4Group? group;
            lock (_collectionsLock)
            {
                group = Groups.FirstOrDefault(g => g.Username.Equals(groupUsername, StringComparison.OrdinalIgnoreCase));
            }
            if (group is null || group.Members.Count == 0)
            {
                if (!ct.IsCancellationRequested)
                {
                    _avatarBytesCache[collageKey] = null;
                }
                return null;
            }

            var memberAvatars = new List<byte[]>(9);
            foreach (var member in group.Members)
            {
                if (memberAvatars.Count >= 9) break;
                ct.ThrowIfCancellationRequested();
                byte[]? mBytes = await TryGetAvatarBytesAsync(member.Username, ct);
                if (mBytes is { Length: > 0 })
                {
                    memberAvatars.Add(mBytes);
                }
            }

            byte[]? collage = memberAvatars.Count > 0
                ? await AvatarImageService.BuildWeChatGroupCollagePngAsync(memberAvatars, 192)
                : null;

            if (!ct.IsCancellationRequested)
            {
                _avatarBytesCache[collageKey] = collage;
            }
            return collage;
        }

        private static bool IsTrustedTencentAvatarUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme is not ("http" or "https")) return false;
            string host = uri.Host.ToLowerInvariant();
            return host == "qpic.cn" || host.EndsWith(".qpic.cn", StringComparison.Ordinal) ||
                   host == "qlogo.cn" || host.EndsWith(".qlogo.cn", StringComparison.Ordinal) ||
                   host == "weixin.qq.com" || host.EndsWith(".weixin.qq.com", StringComparison.Ordinal) ||
                   host == "wxapp.tc.qq.com" || host.EndsWith(".tc.qq.com", StringComparison.Ordinal);
        }

        public byte[]? TryGetLocalAvatarBytes(string username)
        {
            if (string.IsNullOrWhiteSpace(username) || _disposed) return null;

            lock (_headImageDbLock)
            {
                if (_disposed) return null;
                for (int dbIdx = 0; dbIdx < _headImageDbs.Count; dbIdx++)
                {
                    var (_, conn, tables) = _headImageDbs[dbIdx];
                    if (conn is null) continue;
                    foreach (var table in tables)
                    {
                        try
                        {
                            string cacheKey = $"{dbIdx}|{table}";
                            if (!_headImageUserColCache.TryGetValue(cacheKey, out string? userCol))
                            {
                                var cols = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                using (var infoCmd = conn.CreateCommand())
                                {
                                    infoCmd.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"")}\")";
                                    using var ir = infoCmd.ExecuteReader();
                                    while (ir.Read())
                                    {
                                        string colName = ir.GetString(1);
                                        cols[colName] = colName;
                                    }
                                }
                                string? matched = new[] { "username", "user_name", "usrname", "wxid" }
                                    .FirstOrDefault(c => cols.ContainsKey(c));
                                userCol = matched is not null ? cols[matched] : null;
                                _headImageUserColCache[cacheKey] = userCol;
                            }
                            if (string.IsNullOrEmpty(userCol)) continue;

                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = $"SELECT * FROM \"{table.Replace("\"", "\"\"")}\" WHERE \"{userCol}\" = @u LIMIT 1";
                            cmd.Parameters.AddWithValue("@u", username);
                            using var r = cmd.ExecuteReader();
                            if (r.Read())
                            {
                                for (int i = 0; i < r.FieldCount; i++)
                                {
                                    if (r.IsDBNull(i)) continue;
                                    if (r.GetValue(i) is byte[] bytes && bytes.Length is >= 32 and <= 2 * 1024 * 1024 && IsValidImageBytes(bytes))
                                    {
                                        return bytes;
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            return null;
        }

        public string ResolveDisplayName(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return string.Empty;
            if (_allContactsByUsername.TryGetValue(username, out var c))
            {
                return c.DisplayName;
            }
            if (!string.IsNullOrEmpty(SelfWxid) && username.Equals(SelfWxid, StringComparison.OrdinalIgnoreCase))
            {
                return "我";
            }
            return username;
        }

        public static string MsgTableFor(string username)
        {
            byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(username));
            return "Msg_" + Convert.ToHexString(hash).ToLowerInvariant();
        }

        private void StripGroupSenderPrefix(
            string sessionUsername,
            Dictionary<long, string> id2Name,
            ref string sender,
            ref string content)
        {
            int limit = Math.Min(content.Length, 256);
            int nl = content.IndexOf('\n', 0, limit);
            if (nl <= 1) return;

            string head = content[..nl].TrimEnd('\r');
            if (!head.EndsWith(':')) return;

            string maybe = head[..^1];
            if (!SenderPrefixRegex().IsMatch(maybe)) return;

            bool known = maybe.Equals(sender, StringComparison.OrdinalIgnoreCase)
                || _allContactsByUsername.ContainsKey(maybe)
                || id2Name.Values.Contains(maybe, StringComparer.OrdinalIgnoreCase)
                || (_groupMemberSet.TryGetValue(sessionUsername, out var mset) && mset.Contains(maybe));

            bool recognizable = string.IsNullOrEmpty(sender) &&
                (maybe.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase) ||
                 IsWeComContactUsername(maybe));

            if (known || recognizable)
            {
                if (string.IsNullOrEmpty(sender)) sender = maybe;
                content = content[(nl + 1)..];
            }
        }

        private string DecodeContent(object? messageContent, object? compressContent)
        {
            foreach (var raw in new[] { messageContent, compressContent })
            {
                if (raw is byte[] b && b.Length >= 4 && b.AsSpan(0, 4).SequenceEqual(ZstdMagic))
                {
                    string s = DecodeValueToText(b);
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
            }
            foreach (var raw in new[] { compressContent, messageContent })
            {
                string s = DecodeValueToText(raw);
                if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
            }
            return string.Empty;
        }

        private string DecodeValueToText(object? value)
        {
            if (value is null || value is DBNull) return string.Empty;
            if (value is string s) return s;
            if (value is byte[] bytes)
            {
                if (bytes.Length >= 4 && bytes.AsSpan(0, 4).SequenceEqual(ZstdMagic))
                {
                    try
                    {
                        lock (_zstdLock)
                        {
                            if (_disposed) return string.Empty;
                            var decompressed = _zstd.Unwrap(bytes);
                            return Encoding.UTF8.GetString(decompressed);
                        }
                    }
                    catch
                    {
                        return string.Empty;
                    }
                }

                string txt = Encoding.UTF8.GetString(bytes);
                int lt = txt.IndexOf('<');
                if (lt is > 0 and <= 24) txt = txt[lt..];
                int end = txt.IndexOf("\u0001\u0000", StringComparison.Ordinal);
                if (end > 0) txt = txt[..end];
                return txt;
            }
            return Convert.ToString(value) ?? string.Empty;
        }

        private (string Kind, string Text, string RefSvrId, int RefMsgType) DescribeMessage(int mtype, long rawType, string content, byte[]? packedInfo)
        {
            switch (mtype)
            {
                case 1:
                    return ("text", content, string.Empty, 0);
                case 3:
                    return ("image", "🖼️ [图片]", string.Empty, 0);
                case 37:
                    return ("friend_request", DescribeFriendRequestMessage(content), string.Empty, 0);
                case 43 or 62:
                {
                    var root = ParseXmlSafe(content);
                    string lenStr = XmlAttrOrText(root, "playlength");
                    string dur = int.TryParse(lenStr, out int sec) && sec > 0 ? $" {sec}\"" : string.Empty;
                    return ("video", $"🎬 [视频{dur}]", string.Empty, 0);
                }
                case 34:
                {
                    var root = ParseXmlSafe(content);
                    string secStr = XmlAttrOrText(root, "voicelength");
                    string dur = int.TryParse(secStr, out int ms) && ms > 0 ? $" {Math.Max(1, ms / 1000)}\"" : string.Empty;
                    string transcript = ExtractVoiceTranscriptFromPacked(packedInfo);
                    return string.IsNullOrWhiteSpace(transcript)
                        ? ("voice", $"🎤 [语音{dur}]", string.Empty, 0)
                        : ("voice", $"🎤 [语音{dur}] {transcript}", string.Empty, 0);
                }
                case 47 or 11000:
                {
                    var root = ParseXmlSafe(content);
                    string gameLabel = DescribeGameEmoji(root);
                    if (!string.IsNullOrEmpty(gameLabel)) return ("emoji", gameLabel, string.Empty, 0);
                    string desc = XmlAttrOrText(root, "desc");
                    return ("emoji", string.IsNullOrWhiteSpace(desc) ? "😄 [动画表情]" : $"😄 [动画表情: {desc}]", string.Empty, 0);
                }
                case 42:
                {
                    var root = ParseXmlSafe(content);
                    string nick = XmlAttrOrText(root, "nickname");
                    return ("card", string.IsNullOrWhiteSpace(nick) ? "🪪 [名片]" : $"🪪 [名片] {nick}", string.Empty, 0);
                }
                case 48:
                {
                    var root = ParseXmlSafe(content);
                    var loc = FindXmlElement(root, "location");
                    string poi = loc?.Attribute("poiname")?.Value ?? string.Empty;
                    string locLabel = loc?.Attribute("label")?.Value ?? string.Empty;
                    string detail = string.Join(" · ", new[] { poi, locLabel }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
                    return ("location", string.IsNullOrWhiteSpace(detail) ? "📍 [位置]" : $"📍 [位置] {detail}", string.Empty, 0);
                }
                case 50:
                    return ("voip", DescribeVoipMessage(content), string.Empty, 0);
                case 10000 or 10002:
                    return ("system", DescribeSystemMessage(content), string.Empty, 0);
                case 49 or 11001 or 11002:
                    return DescribeAppMsg(rawType, content);
                default:
                    if (content.Contains("<appmsg", StringComparison.OrdinalIgnoreCase))
                    {
                        return DescribeAppMsg(rawType, content);
                    }
                    string tn = TypeNames.TryGetValue(mtype, out var label) ? label : $"消息({mtype})";
                    return ("other", $"[{tn}]", string.Empty, 0);
            }
        }

        private static string DescribeFriendRequestMessage(string content)
        {
            var root = ParseXmlSafe(content);
            if (root is null) return "🤝 [好友验证请求]";
            string nick = XmlAttrOrText(root, "fromnickname");
            string verify = XmlAttrOrText(root, "content");
            string scene = DescribeAddScene(XmlAttrOrText(root, "scene"));
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(nick)) parts.Add(nick);
            if (!string.IsNullOrWhiteSpace(scene)) parts.Add($"来源:{scene}");
            if (!string.IsNullOrWhiteSpace(verify)) parts.Add($"附言:{verify}");
            return parts.Count > 0 ? $"🤝 [好友验证] {string.Join(" · ", parts)}" : "🤝 [好友验证请求]";
        }

        public static string DescribeAddScene(string rawScene)
        {
            return rawScene?.Trim() switch
            {
                "3" or "1000003" => "搜索微信号",
                "14" or "1000014" => "通过群聊添加",
                "15" or "1000015" => "搜索手机号",
                "17" or "1000017" => "通过名片分享",
                "30" or "1000030" => "扫一扫二维码",
                "10" or "13" => "手机通讯录匹配",
                "6" => "朋友验证",
                _ => string.Empty
            };
        }

        private static string DescribeVoipMessage(string content)
        {
            var root = ParseXmlSafe(content);
            if (root is null)
            {
                if (content.Contains("视频", StringComparison.Ordinal)) return "📹 [视频通话]";
                return "📞 [语音通话]";
            }

            string roomType = XmlAttrOrText(root, "roomtype");
            string typeStr = XmlAttrOrText(root, "type");
            bool isVideo = roomType == "0" || content.Contains("voip_content_video", StringComparison.OrdinalIgnoreCase);
            string icon = isVideo ? "📹" : "📞";
            string label = isVideo ? "视频通话" : "语音通话";

            string durationRaw = XmlAttrOrText(root, "duration");
            if (int.TryParse(durationRaw, out int secs) && secs > 0)
            {
                string durText = secs >= 3600
                    ? $"{secs / 3600}小时{(secs % 3600) / 60}分{secs % 60}秒"
                    : (secs >= 60 ? $"{secs / 60}分{secs % 60}秒" : $"{secs}秒");
                return $"{icon} [{label} {durText}]";
            }

            string statusRaw = XmlAttrOrText(root, "status");
            string reason = (statusRaw, typeStr) switch
            {
                ("4", _) or (_, "4") => "已取消",
                ("5", _) or (_, "5") => "对方已拒绝",
                ("6", _) or (_, "6") => "对方无应答",
                ("7", _) => "已在其他设备接听",
                _ => string.Empty
            };
            if (string.IsNullOrEmpty(reason))
            {
                if (content.Contains("cancel", StringComparison.OrdinalIgnoreCase)) reason = "已取消";
                else if (content.Contains("reject", StringComparison.OrdinalIgnoreCase)) reason = "已拒绝";
                else if (content.Contains("busy", StringComparison.OrdinalIgnoreCase)) reason = "对方忙线";
            }
            return string.IsNullOrEmpty(reason) ? $"{icon} [{label}]" : $"{icon} [{label} · {reason}]";
        }

        private static (string EventKind, string FormattedText, List<string> JoinedMembers) ClassifyKeySystemEvent(string rawText, bool isGroup)
        {
            string text = (rawText ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text)) return (string.Empty, string.Empty, []);

            // 1. Group member join events
            if (isGroup && (text.Contains("加入了群聊", StringComparison.Ordinal) ||
                            text.Contains("加入群聊", StringComparison.Ordinal) ||
                            text.Contains("joined the group chat", StringComparison.OrdinalIgnoreCase)))
            {
                var joined = ExtractJoinedMemberNames(text);
                return ("member_join", $"👋 {text}", joined);
            }

            // 2. Message recall events
            if (text.Contains("撤回了一条消息", StringComparison.Ordinal) ||
                text.Contains("recalled a message", StringComparison.OrdinalIgnoreCase))
            {
                return ("recall", $"↩️ {text}", []);
            }

            // 3. New friend added events (private chats)
            if (!isGroup && (text.Contains("你已添加了", StringComparison.Ordinal) ||
                             text.Contains("已经成为好友", StringComparison.Ordinal) ||
                             text.Contains("现在可以开始聊天", StringComparison.Ordinal) ||
                             text.Contains("通过了你的朋友验证", StringComparison.Ordinal) ||
                             text.Contains("以上是打招呼的内容", StringComparison.Ordinal)))
            {
                return ("friend_added", $"🤝 {text}", []);
            }

            return (string.Empty, string.Empty, []);
        }

        /// <summary>
        /// Extracts the revoked message's server ID from WeChat 4.x <c>10002</c> recall XML
        /// (<c>&lt;revokemsg&gt;&lt;newmsgid&gt;...&lt;/newmsgid&gt;</c> or <c>&lt;msgid&gt;</c>),
        /// falling back to the row's own <paramref name="fallbackServerId"/> when WeChat overwrites
        /// the original message row in-place.
        /// </summary>
        internal static string TryExtractRevokedServerId(string rawBody, string fallbackServerId = "")
        {
            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                var root = ParseXmlSafe(rawBody);
                if (root is not null)
                {
                    var revokeNode = FindXmlElement(root, "revokemsg") ?? root;
                    string newMsgId = XmlText(revokeNode, "newmsgid").Trim();
                    if (!string.IsNullOrWhiteSpace(newMsgId) && newMsgId != "0") return newMsgId;

                    string msgId = XmlText(revokeNode, "msgid").Trim();
                    if (!string.IsNullOrWhiteSpace(msgId) && msgId != "0") return msgId;
                }
            }

            string fb = (fallbackServerId ?? string.Empty).Trim();
            return !string.IsNullOrWhiteSpace(fb) && fb != "0" ? fb : string.Empty;
        }

        /// <summary>
        /// Parses newly joined member names from WeChat Chinese/English group-join system notices, e.g.:
        /// - "\"张三\"邀请\"李四、王五\"加入了群聊"
        /// - "你邀请\"李四\"加入了群聊"
        /// - "\"李四\"通过扫描\"张三\"分享的二维码加入群聊"
        /// - "张三邀请李四加入了群聊"
        /// </summary>
        public static List<string> ExtractJoinedMemberNames(string systemNotice)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(systemNotice)) return result;

            string text = systemNotice.Trim();

            // Pattern A: "<inviter>邀请<invitees>加入了群聊"
            int inviteIdx = text.IndexOf("邀请", StringComparison.Ordinal);
            int joinIdx = text.IndexOf("加入", StringComparison.Ordinal);
            if (inviteIdx >= 0 && joinIdx > inviteIdx + 2)
            {
                string middle = text[(inviteIdx + 2)..joinIdx].Trim();
                AddParsedJoinNames(middle, result);
                if (result.Count > 0) return result;
            }

            // Pattern B: "<member>通过扫描...加入群聊" or "<member>通过...加入群聊"
            int viaIdx = text.IndexOf("通过", StringComparison.Ordinal);
            if (viaIdx > 0 && joinIdx > viaIdx)
            {
                string head = text[..viaIdx].Trim();
                AddParsedJoinNames(head, result);
                if (result.Count > 0) return result;
            }

            // Pattern C: English "X invited Y to the group chat" / "Y joined the group chat"
            int invitedEn = text.IndexOf(" invited ", StringComparison.OrdinalIgnoreCase);
            int toGrpEn = text.IndexOf(" to the group", StringComparison.OrdinalIgnoreCase);
            if (invitedEn > 0 && toGrpEn > invitedEn + 9)
            {
                AddParsedJoinNames(text[(invitedEn + 9)..toGrpEn], result);
                if (result.Count > 0) return result;
            }

            return result;
        }

        private static void AddParsedJoinNames(string rawSegment, List<string> target)
        {
            string clean = rawSegment.Trim().Trim('"', '“', '”', '\'', '「', '」', '《', '》');
            if (string.IsNullOrWhiteSpace(clean)) return;
            foreach (string part in clean.Split(['、', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string name = part.Trim().Trim('"', '“', '”', '\'', '「', '」');
                if (!string.IsNullOrWhiteSpace(name) &&
                    !name.Equals("你", StringComparison.Ordinal) &&
                    !name.Equals("You", StringComparison.OrdinalIgnoreCase) &&
                    !target.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    target.Add(name);
                }
            }
        }

        private static string DescribeGameEmoji(XElement? root)
        {
            if (root is null) return string.Empty;
            string gameType = XmlAttrOrText(root, "gametype");
            string gameExt = XmlAttrOrText(root, "gameext");
            if (gameType == "1" && gameExt is "1" or "2" or "3")
            {
                string rps = gameExt switch { "1" => "剪刀 ✌️", "2" => "石头 ✊", _ => "布 ✋" };
                return $"🎮 [猜拳: {rps}]";
            }
            if (gameType == "2" && int.TryParse(gameExt, out int dice) && dice is >= 1 and <= 6)
            {
                return $"🎲 [骰子: {dice}点]";
            }
            return string.Empty;
        }

        /// <summary>
        /// Best-effort extraction of WeChat's own voice-to-text transcript if cached inside packed_info_data.
        /// </summary>
        private static string ExtractVoiceTranscriptFromPacked(byte[]? packed)
        {
            if (packed is null || packed.Length < 4) return string.Empty;
            try
            {
                int pos = 0;
                while (pos < packed.Length)
                {
                    if (!TryReadVarint(packed, ref pos, out ulong tag)) break;
                    int wire = (int)(tag & 7);
                    if (wire == 0) { if (!TryReadVarint(packed, ref pos, out _)) break; }
                    else if (wire == 1) pos += 8;
                    else if (wire == 5) pos += 4;
                    else if (wire == 2)
                    {
                        if (!TryReadVarint(packed, ref pos, out ulong lenU) || lenU > 8192 || pos + (int)lenU > packed.Length) break;
                        string s = SafeUtf8String(packed.AsSpan(pos, (int)lenU));
                        pos += (int)lenU;
                        // Transcripts typically contain CJK or readable sentence text (not hex hashes or xml/paths)
                        if (s.Length >= 2 && !s.StartsWith('<') && !s.Contains('\\') && !Md5HexRegex().IsMatch(s) &&
                            s.Any(c => c >= 0x4E00 && c <= 0x9FFF))
                        {
                            return s;
                        }
                    }
                    else break;
                }
            }
            catch { }
            return string.Empty;
        }

        private static List<string> ExtractMediaHints(string content, byte[]? packedInfo)
        {
            var hints = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string? v)
            {
                if (string.IsNullOrWhiteSpace(v)) return;
                string clean = v.Trim();
                if (seen.Add(clean)) hints.Add(clean);
            }

            var root = ParseXmlSafe(content);
            if (root is not null)
            {
                foreach (var el in root.DescendantsAndSelf())
                {
                    foreach (var attr in el.Attributes())
                    {
                        string an = attr.Name.LocalName.ToLowerInvariant();
                        string av = attr.Value.Trim();
                        if ((an.Contains("md5") && Md5HexRegex().IsMatch(av)) || an is "filename" or "datname")
                        {
                            Add(av);
                        }
                        else if (an is "cdnurl" or "thumburl" or "encrypturl" &&
                                 (av.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                  av.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                        {
                            Add(av);
                        }
                    }
                    string tn = el.Name.LocalName.ToLowerInvariant();
                    string tv = el.Value.Trim();
                    if ((tn is "md5" or "filemd5" or "fullmd5" or "thumbfullmd5" or "rawmd5") && Md5HexRegex().IsMatch(tv))
                    {
                        Add(tv);
                    }
                }
            }

            // Recursively scan packed_info_data protobufs (WeChat 4.x nests the 32-char MD5 inside sub-messages!)
            if (packedInfo is { Length: > 0 and <= 65536 })
            {
                ScanProtobufForMediaHints(packedInfo, 0, Add);
            }

            return hints;
        }

        private static void ScanProtobufForMediaHints(ReadOnlySpan<byte> buf, int depth, Action<string?> add)
        {
            if (depth > 4 || buf.Length == 0) return;
            try
            {
                int pos = 0;
                while (pos < buf.Length)
                {
                    if (!TryReadVarint(buf, ref pos, out ulong tag)) break;
                    if ((tag >> 3) == 0) break;
                    int wire = (int)(tag & 7);
                    if (wire == 0) { if (!TryReadVarint(buf, ref pos, out _)) break; }
                    else if (wire == 1) pos += 8;
                    else if (wire == 5) pos += 4;
                    else if (wire == 2)
                    {
                        if (!TryReadVarint(buf, ref pos, out ulong lenU) || pos + (int)lenU > buf.Length) break;
                        var slice = buf.Slice(pos, (int)lenU);
                        pos += (int)lenU;
                        if (lenU == 16)
                        {
                            add(Convert.ToHexString(slice).ToLowerInvariant());
                        }
                        else if (lenU is >= 8 and <= 256)
                        {
                            string s = SafeUtf8String(slice);
                            if (Md5HexRegex().IsMatch(s))
                            {
                                add(s);
                            }
                            else if (s.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) ||
                                     s.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                     s.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                            {
                                add(Path.GetFileNameWithoutExtension(s));
                            }
                            else if (lenU >= 16)
                            {
                                ScanProtobufForMediaHints(slice, depth + 1, add);
                            }
                        }
                        else if (lenU > 256 && lenU <= 65536)
                        {
                            ScanProtobufForMediaHints(slice, depth + 1, add);
                        }
                    }
                    else break;
                }
            }
            catch { }
        }

        private (string Kind, string Text, string RefSvrId, int RefMsgType) DescribeAppMsg(long rawType, string content)
        {
            var root = ParseXmlSafe(content);
            if (root is null)
            {
                bool plain = !string.IsNullOrWhiteSpace(content) && !content.TrimStart().StartsWith('<');
                return plain ? ("text", content, string.Empty, 0) : ("other", "[应用消息]", string.Empty, 0);
            }

            var appmsg = root.Name.LocalName.Equals("appmsg", StringComparison.OrdinalIgnoreCase)
                ? root
                : FindXmlElement(root, "appmsg") ?? root;

            string subStr = appmsg.Element("type")?.Value ?? string.Empty;
            int rawSub = (int)((rawType >> 32) & 0xFFFFFFFF);
            if (!int.TryParse(subStr, out int sub)) sub = rawSub;
            if (appmsg.Element("refermsg") is not null && (string.IsNullOrEmpty(subStr) || rawSub == 57))
            {
                sub = 57;
            }

            string title = appmsg.Element("title")?.Value?.Trim() ?? string.Empty;
            string desc = appmsg.Element("des")?.Value?.Trim() ?? string.Empty;
            string url = appmsg.Element("url")?.Value?.Trim() ?? string.Empty;

            if (sub == 1)
            {
                return ("text", !string.IsNullOrWhiteSpace(title) ? title : (!string.IsNullOrWhiteSpace(desc) ? desc : content), string.Empty, 0);
            }
            if (sub == 57)
            {
                var refer = FindXmlElement(appmsg, "refermsg");
                string refName = XmlText(refer, "displayname");
                string refContent = XmlText(refer, "content");
                string refSvrId = XmlText(refer, "svrid");
                _ = int.TryParse(XmlText(refer, "type"), out int refMsgType);

                if (refMsgType == 3)
                {
                    refContent = "🖼️ [图片]";
                }
                else if (refContent.TrimStart().StartsWith('<'))
                {
                    var refXml = ParseXmlSafe(refContent);
                    refContent = XmlText(refXml, "title");
                    if (string.IsNullOrWhiteSpace(refContent))
                    {
                        refContent = refMsgType switch
                        {
                            3 => "🖼️ [图片]",
                            34 => "🎤 [语音]",
                            43 or 62 => "🎬 [视频]",
                            47 => "😄 [动画表情]",
                            _ => "[媒体消息]"
                        };
                    }
                }
                if (refContent.Length > 100) refContent = refContent[..100] + "...";
                string reply = string.IsNullOrWhiteSpace(title) ? "[引用回复]" : title;
                string formatted = string.IsNullOrWhiteSpace(refContent)
                    ? reply
                    : $"{reply}\n「引用 {(string.IsNullOrWhiteSpace(refName) ? "" : refName + ": ")}{refContent}」";
                return ("quote", formatted, refSvrId, refMsgType);
            }
            if (sub is 19 or 20 or 7 or 14)
            {
                var rec = FindXmlElement(appmsg, "recorditem");
                var previews = new List<string>();
                if (rec is not null)
                {
                    var inner = ParseXmlSafe(rec.Value);
                    if (inner is not null)
                    {
                        foreach (var item in inner.Descendants("dataitem").Take(3))
                        {
                            string sName = XmlText(item, "sourcename");
                            string sDesc = XmlText(item, "datadesc");
                            if (!string.IsNullOrWhiteSpace(sDesc))
                            {
                                previews.Add(string.IsNullOrWhiteSpace(sName) ? sDesc : $"{sName}: {sDesc}");
                            }
                        }
                    }
                }
                string head = $"📋 [合并转发] {(string.IsNullOrWhiteSpace(title) ? "聊天记录" : title)}";
                return ("chatrecord", previews.Count > 0 ? $"{head}\n" + string.Join("\n", previews.Select(p => "· " + (p.Length > 60 ? p[..60] + "..." : p))) : head, string.Empty, 0);
            }
            if (sub == 6)
            {
                var attach = FindXmlElement(appmsg, "appattach");
                string fname = XmlText(attach, "filename");
                if (string.IsNullOrWhiteSpace(fname)) fname = title;
                string sizeStr = XmlText(attach, "totallen");
                string sizeTag = long.TryParse(sizeStr, out long sz) && sz > 0 ? $" ({FormatBytes(sz)})" : string.Empty;
                return ("file", $"📎 [文件] {(string.IsNullOrWhiteSpace(fname) ? desc : fname)}{sizeTag}", string.Empty, 0);
            }
            if (sub == 8)
            {
                return ("emoji", string.IsNullOrWhiteSpace(title) ? "😄 [动画表情]" : $"😄 [{title}]", string.Empty, 0);
            }
            if (sub is 2000 or 2001 or 2003)
            {
                var pay = FindXmlElement(appmsg, "wcpayinfo");
                string fee = XmlText(pay, "feedesc");
                string memo = XmlText(pay, "pay_memo");
                if (sub == 2000 || !string.IsNullOrWhiteSpace(fee))
                {
                    string extra = string.Join(" · ", new[] { fee, memo }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    return ("transfer", string.IsNullOrWhiteSpace(extra) ? "💰 [微信转账]" : $"💰 [微信转账] {extra}", string.Empty, 0);
                }
                return ("hongbao", $"🧧 [微信红包] {(string.IsNullOrWhiteSpace(title) ? desc : title)}", string.Empty, 0);
            }
            if (sub is 33 or 36 or 44)
            {
                string srcName = XmlText(appmsg, "sourcedisplayname");
                string detail = string.Join(" · ", new[] { srcName, title }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
                string line = $"🧩 [小程序] {detail}";
                return ("miniprogram", !string.IsNullOrWhiteSpace(url) && url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? $"{line}\n{url}" : line, string.Empty, 0);
            }
            if (sub == 5)
            {
                var lines = new List<string>(3);
                lines.Add($"🔗 [链接] {(string.IsNullOrWhiteSpace(title) ? "网页链接" : title)}");
                if (!string.IsNullOrWhiteSpace(desc) && !desc.Equals(title, StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add(desc);
                }
                if (!string.IsNullOrWhiteSpace(url))
                {
                    lines.Add(url);
                }
                return ("link", string.Join("\n", lines), string.Empty, 0);
            }

            string kindLabel = AppMsgSubTypes.TryGetValue(sub, out var lbl) ? lbl : $"应用消息({sub})";
            string rest = string.Join(" · ", new[] { title, desc, url }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return ("appmsg", string.IsNullOrWhiteSpace(rest) ? $"[{kindLabel}]" : $"[{kindLabel}] {rest}", string.Empty, 0);
        }

        private string DescribeSystemMessage(string content)
        {
            var root = ParseXmlSafe(content);
            if (root is null) return string.IsNullOrWhiteSpace(content) ? "[系统消息]" : content;

            string replace = XmlText(root, "replacemsg");
            if (!string.IsNullOrWhiteSpace(replace)) return StripInnerTags(replace);

            var container = FindXmlElement(root, "content_template") ?? root;
            string template = XmlText(container, "template");
            if (!string.IsNullOrWhiteSpace(template))
            {
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var link in container.Descendants("link"))
                {
                    string? name = link.Attribute("name")?.Value;
                    if (string.IsNullOrEmpty(name)) continue;
                    var members = link.Descendants("member").ToList();
                    if (members.Count > 0)
                    {
                        var names = members.Select(m =>
                        {
                            string u = m.Element("username")?.Value ?? string.Empty;
                            string n = m.Element("nickname")?.Value ?? m.Element("displayname")?.Value ?? string.Empty;
                            return !string.IsNullOrWhiteSpace(n) ? n : ResolveDisplayName(u);
                        }).Where(x => !string.IsNullOrWhiteSpace(x));
                        string sep = link.Element("separator")?.Value ?? "、";
                        values[name] = string.Join(sep, names);
                    }
                    else
                    {
                        foreach (var f in new[] { "plain", "title", "nickname", "text" })
                        {
                            string v = XmlText(link, f);
                            if (!string.IsNullOrWhiteSpace(v)) { values[name] = v; break; }
                        }
                    }
                }
                return SysTemplateVarRegex().Replace(template, m =>
                {
                    string key = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    return values.TryGetValue(key, out var val) ? val : string.Empty;
                }).Trim();
            }

            string plain = XmlText(root, "plain");
            return !string.IsNullOrWhiteSpace(plain) ? plain : "[系统消息]";
        }

        private List<string> ResolveLabelList(string rawLabels)
        {
            var names = new List<string>();
            if (string.IsNullOrWhiteSpace(rawLabels)) return names;
            foreach (var part in rawLabels.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (LabelNames.TryGetValue(part, out var name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }
            return names;
        }

        private void LoadResourceDbIndex(string resourceDbPath)
        {
            var conn = OpenReadOnly(resourceDbPath);
            if (conn is null) return;
            var tables = ListTables(conn);
            if (!tables.Contains("ChatName2Id") || !tables.Contains("MessageResourceInfo"))
            {
                conn.Dispose();
                return;
            }

            _resourceConn = conn;
            _hasResourceDetailTable = tables.Contains("MessageResourceDetail");
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT rowid, user_name FROM ChatName2Id";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0) && !r.IsDBNull(1))
                    {
                        string uname = r.GetString(1);
                        if (!string.IsNullOrWhiteSpace(uname))
                        {
                            _resourceChatName2Id[uname] = r.GetInt64(0);
                        }
                    }
                }
            }
            catch { }
        }

        private void EnrichMediaHintsFromResourceDb(string sessionUsername, long localId, string serverId, List<string> hints)
        {
            if (_disposed) return;

            var seen = new HashSet<string>(hints, StringComparer.OrdinalIgnoreCase);
            void AddHint(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string clean = raw.Trim();
                if (seen.Add(clean)) hints.Add(clean);
            }

            lock (_resourceLock)
            {
                if (_disposed || _resourceConn is null || !_resourceChatName2Id.TryGetValue(sessionUsername, out long chatId))
                    return;

                try
                {
                    bool hasSvr = long.TryParse(serverId, out long svrId) && svrId != 0;
                    using var cmd = _resourceConn.CreateCommand();
                    if (hasSvr)
                    {
                        cmd.CommandText = "SELECT message_id, packed_info FROM MessageResourceInfo WHERE chat_id = @cid AND (message_svr_id = @sid OR message_local_id = @lid) LIMIT 4";
                        cmd.Parameters.AddWithValue("@cid", chatId);
                        cmd.Parameters.AddWithValue("@sid", svrId);
                        cmd.Parameters.AddWithValue("@lid", localId);
                    }
                    else
                    {
                        cmd.CommandText = "SELECT message_id, packed_info FROM MessageResourceInfo WHERE chat_id = @cid AND message_local_id = @lid LIMIT 4";
                        cmd.Parameters.AddWithValue("@cid", chatId);
                        cmd.Parameters.AddWithValue("@lid", localId);
                    }

                    var matchedMsgIds = new List<long>();
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            if (!r.IsDBNull(0)) matchedMsgIds.Add(r.GetInt64(0));
                            if (!r.IsDBNull(1) && r.GetValue(1) is byte[] packed && packed.Length > 0)
                            {
                                foreach (var h in ExtractMediaHints(string.Empty, packed)) AddHint(h);
                            }
                        }
                    }

                    if (_hasResourceDetailTable && matchedMsgIds.Count > 0)
                    {
                        foreach (long mid in matchedMsgIds)
                        {
                            using var dCmd = _resourceConn.CreateCommand();
                            dCmd.CommandText = "SELECT data_index, packed_info FROM MessageResourceDetail WHERE message_id = @mid LIMIT 8";
                            dCmd.Parameters.AddWithValue("@mid", mid);
                            using var dr = dCmd.ExecuteReader();
                            while (dr.Read())
                            {
                                if (!dr.IsDBNull(0))
                                {
                                    string dataIdx = dr.GetString(0)?.Trim() ?? string.Empty;
                                    if (!string.IsNullOrWhiteSpace(dataIdx))
                                    {
                                        AddHint(dataIdx);
                                        string fname = Path.GetFileNameWithoutExtension(dataIdx);
                                        if (!string.IsNullOrWhiteSpace(fname)) AddHint(fname);
                                    }
                                }
                                if (!dr.IsDBNull(1) && dr.GetValue(1) is byte[] dPacked && dPacked.Length > 0)
                                {
                                    foreach (var h in ExtractMediaHints(string.Empty, dPacked)) AddHint(h);
                                }
                            }
                        }
                    }
                }
                catch { }
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }

        private static (string Gender, string Region, string Signature, string Phone, string Description, string LabelIdList) ParseContactExtraBuffer(byte[]? buf)
        {
            if (buf is null || buf.Length == 0) return (string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);

            int genderCode = 0;
            string country = string.Empty, province = string.Empty, city = string.Empty;
            string signature = string.Empty, phone = string.Empty, description = string.Empty;
            string labelIdList = string.Empty;

            try
            {
                int pos = 0;
                while (pos < buf.Length)
                {
                    if (!TryReadVarint(buf, ref pos, out ulong tag)) break;
                    int fieldNo = (int)(tag >> 3);
                    int wire = (int)(tag & 7);
                    if (fieldNo <= 0) break;

                    if (wire == 0)
                    {
                        if (!TryReadVarint(buf, ref pos, out ulong val)) break;
                        if (fieldNo == 2 && val is 1 or 2) genderCode = (int)val;
                    }
                    else if (wire == 1) pos += 8;
                    else if (wire == 5) pos += 4;
                    else if (wire == 2)
                    {
                        if (!TryReadVarint(buf, ref pos, out ulong lenU) || lenU > 65536) break;
                        int len = (int)lenU;
                        if (pos + len > buf.Length) break;
                        string str = SafeUtf8String(buf.AsSpan(pos, len));
                        pos += len;

                        switch (fieldNo)
                        {
                            case 4: signature = str; break;
                            case 5: country = str; break;
                            case 6: province = str; break;
                            case 7: city = str; break;
                            case 10: if (string.IsNullOrEmpty(description)) description = str; break;
                            case 13:
                            case 14:
                                if (string.IsNullOrEmpty(phone) && str.Any(char.IsDigit) && str.Length <= 32)
                                    phone = str;
                                break;
                            case 30:
                                // Windows WeChat 4.x stores comma-separated contact_label IDs in extra_buffer field 30
                                if (string.IsNullOrEmpty(labelIdList) && !string.IsNullOrWhiteSpace(str))
                                    labelIdList = str;
                                break;
                        }
                    }
                    else break;
                }
            }
            catch { }

            string gender = genderCode switch { 1 => "男", 2 => "女", _ => string.Empty };
            var regionParts = new[] { country, province, city }
                .Where(s => !string.IsNullOrWhiteSpace(s) && s != "CN")
                .Distinct()
                .ToList();
            return (gender, string.Join(" ", regionParts), signature, phone, description, labelIdList);
        }

        private static Dictionary<string, string> ParseChatRoomMemberDisplayNames(byte[]? extBuf)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (extBuf is null || extBuf.Length == 0) return result;
            try
            {
                int pos = 0;
                while (pos < extBuf.Length)
                {
                    if (!TryReadVarint(extBuf, ref pos, out ulong tag)) break;
                    int wire = (int)(tag & 7);
                    if (wire == 0) { if (!TryReadVarint(extBuf, ref pos, out _)) break; }
                    else if (wire == 1) pos += 8;
                    else if (wire == 5) pos += 4;
                    else if (wire == 2)
                    {
                        if (!TryReadVarint(extBuf, ref pos, out ulong lenU) || lenU > 256 * 1024) break;
                        int len = (int)lenU;
                        if (pos + len > extBuf.Length) break;
                        var slice = extBuf.AsSpan(pos, len);
                        pos += len;

                        int ip = 0;
                        string wx = string.Empty, nick = string.Empty;
                        while (ip < slice.Length)
                        {
                            if (!TryReadVarint(slice, ref ip, out ulong itag)) break;
                            int ifield = (int)(itag >> 3);
                            int iwire = (int)(itag & 7);
                            if (iwire == 0) { if (!TryReadVarint(slice, ref ip, out _)) break; }
                            else if (iwire == 1) ip += 8;
                            else if (iwire == 5) ip += 4;
                            else if (iwire == 2)
                            {
                                if (!TryReadVarint(slice, ref ip, out ulong ilenU) || ip + (int)ilenU > slice.Length) break;
                                string s = SafeUtf8String(slice.Slice(ip, (int)ilenU));
                                ip += (int)ilenU;
                                if (ifield == 1 && string.IsNullOrEmpty(wx)) wx = s;
                                else if (ifield == 2 && string.IsNullOrEmpty(nick)) nick = s;
                            }
                            else break;
                        }
                        if (!string.IsNullOrWhiteSpace(wx) && !string.IsNullOrWhiteSpace(nick) && SenderPrefixRegex().IsMatch(wx))
                        {
                            result[wx] = nick;
                        }
                    }
                    else break;
                }
            }
            catch { }
            return result;
        }

        private static bool TryReadVarint(ReadOnlySpan<byte> buf, ref int pos, out ulong value)
        {
            value = 0;
            int shift = 0;
            while (pos < buf.Length && shift < 64)
            {
                byte b = buf[pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
            }
            return false;
        }

        private static string SafeUtf8String(ReadOnlySpan<byte> span)
        {
            if (span.Length == 0 || span.IndexOf((byte)0) >= 0) return string.Empty;
            try
            {
                string s = Encoding.UTF8.GetString(span).Trim();
                return s.Any(c => char.IsControl(c) && c != '\n' && c != '\r' && c != '\t') ? string.Empty : s;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static int NormalizeLocalType(long t)
        {
            if (t is >= 0 and <= 0xFFFF) return (int)t;
            int low = (int)(t & 0xFFFFFFFF);
            if (TypeNames.ContainsKey(low) || (low >= 1 && low <= 100)) return low;
            return low & 0xFF;
        }

        private static XElement? ParseXmlSafe(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            int idx = text.IndexOf('<');
            if (idx < 0) return null;
            string xml = text[idx..].Trim();
            try { return XElement.Parse(xml); } catch { }
            try
            {
                string fixedXml = BareAmpRegex().Replace(xml, "&amp;");
                return XElement.Parse(fixedXml);
            }
            catch
            {
                return null;
            }
        }

        private static XElement? FindXmlElement(XElement? root, string localName) =>
            root?.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

        private static void TryExtractReferMsgMeta(string rawBody, out string senderName, out string fullContent)
        {
            senderName = string.Empty;
            fullContent = string.Empty;
            var root = ParseXmlSafe(rawBody);
            if (root is null) return;
            var appmsg = root.Name.LocalName.Equals("appmsg", StringComparison.OrdinalIgnoreCase)
                ? root
                : FindXmlElement(root, "appmsg") ?? root;
            var refer = FindXmlElement(appmsg, "refermsg");
            if (refer is null) return;

            senderName = XmlText(refer, "displayname").Trim();
            string rawRef = XmlText(refer, "content");
            _ = int.TryParse(XmlText(refer, "type"), out int refMsgType);
            if (refMsgType == 3)
            {
                fullContent = "[图片]";
                return;
            }
            if (rawRef.TrimStart().StartsWith('<'))
            {
                var refXml = ParseXmlSafe(rawRef);
                string t = XmlText(refXml, "title").Trim();
                fullContent = !string.IsNullOrWhiteSpace(t)
                    ? t
                    : refMsgType switch
                    {
                        3 => "[图片]",
                        34 => "[语音]",
                        43 or 62 => "[视频]",
                        47 => "[动画表情]",
                        _ => "[媒体消息]"
                    };
            }
            else
            {
                fullContent = WeChat4EmojiMap.FormatWeChatFaces(rawRef.Trim());
            }
            if (fullContent.Length > 500) fullContent = fullContent[..500] + "...";
        }

        private static string XmlText(XElement? root, string localName)
        {
            if (root is null) return string.Empty;
            var direct = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));
            if (direct is not null) return direct.Value.Trim();
            var desc = FindXmlElement(root, localName);
            return desc?.Value.Trim() ?? string.Empty;
        }

        private static string XmlAttrOrText(XElement? root, string name)
        {
            if (root is null) return string.Empty;
            foreach (var el in root.DescendantsAndSelf())
            {
                var attr = el.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (attr is not null && !string.IsNullOrWhiteSpace(attr.Value)) return attr.Value.Trim();
            }
            return XmlText(root, name);
        }

        private static string StripInnerTags(string text)
        {
            if (!text.Contains('<')) return text;
            var el = ParseXmlSafe($"<r>{text}</r>");
            return el?.Value.Trim() ?? text;
        }

        private static bool IsValidImageBytes(byte[] b)
        {
            if (b.Length < 12) return false;
            if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true;
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true;
            if (b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x38) return true;
            if (b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 &&
                b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return true;
            return false;
        }

        private static SqliteConnection? OpenReadOnly(string path)
        {
            try
            {
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                };
                var conn = new SqliteConnection(csb.ToString());
                conn.Open();
                return conn;
            }
            catch
            {
                return null;
            }
        }

        private static HashSet<string> ListColumns(SqliteConnection conn, string table)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"")}\")";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!r.IsDBNull(1)) set.Add(r.GetString(1));
            }
            return set;
        }

        private static HashSet<string> ListTables(SqliteConnection conn)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!r.IsDBNull(0)) set.Add(r.GetString(0));
            }
            return set;
        }

        private static Dictionary<long, string> LoadName2Id(SqliteConnection conn, HashSet<string> tables)
        {
            var map = new Dictionary<long, string>();
            if (!tables.Contains("Name2Id")) return map;
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT rowid, user_name FROM Name2Id";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0) && !r.IsDBNull(1))
                    {
                        map[r.GetInt64(0)] = r.GetString(1);
                    }
                }
            }
            catch { }
            return map;
        }

        private static object? GetRawColumn(SqliteDataReader reader, params string[] names)
        {
            foreach (var name in names)
            {
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    if (reader.GetName(i).Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        return reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }
                }
            }
            return null;
        }

        private static string GetColString(SqliteDataReader reader, params string[] names)
        {
            var raw = GetRawColumn(reader, names);
            if (raw is null) return string.Empty;
            if (raw is string s) return s.Trim();
            if (raw is byte[] b) return SafeUtf8String(b);
            return Convert.ToString(raw)?.Trim() ?? string.Empty;
        }

        private static int GetColInt(SqliteDataReader reader, params string[] names)
        {
            var raw = GetRawColumn(reader, names);
            if (raw is null) return 0;
            try { return Convert.ToInt32(raw); } catch { return 0; }
        }

        private static long GetColLong(SqliteDataReader reader, params string[] names)
        {
            var raw = GetRawColumn(reader, names);
            if (raw is null) return 0;
            try { return Convert.ToInt64(raw); } catch { return 0; }
        }

        private static byte[]? GetColBytes(SqliteDataReader reader, params string[] names)
        {
            var raw = GetRawColumn(reader, names);
            if (raw is byte[] b) return b;
            return null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_zstdLock)
            {
                try { _zstd.Dispose(); } catch { }
            }
            lock (_msgDbLock)
            {
                foreach (var (_, conn, _, _) in _msgDbs) { try { conn?.Dispose(); } catch { } }
                _msgDbs.Clear();
            }
            lock (_mediaDbLock)
            {
                foreach (var (_, conn, _) in _mediaDbs) { try { conn?.Dispose(); } catch { } }
                _mediaDbs.Clear();
            }
            lock (_headImageDbLock)
            {
                foreach (var (_, conn, _) in _headImageDbs) { try { conn?.Dispose(); } catch { } }
                _headImageDbs.Clear();
            }
            lock (_resourceLock)
            {
                try { _resourceConn?.Dispose(); } catch { }
                _resourceConn = null;
                _resourceChatName2Id.Clear();
            }
        }
    }
}
