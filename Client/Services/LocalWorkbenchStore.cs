using System.Security.Cryptography;
using System.Text;
using Client.Models;
using Microsoft.Data.Sqlite;

namespace Client.Services
{
    /// <summary>
    /// 100% local in-process SQLite &amp; media repository (%LOCALAPPDATA%\weixinORC\workbench.db + media\).
    /// Replaces the external Go server so the entire desktop app runs as a single standalone EXE.
    /// </summary>
    public sealed class LocalWorkbenchStore : IDisposable
    {
        private readonly object _dbLock = new();
        private readonly SqliteConnection _conn;
        private bool _disposed;

        public string DataRootDir { get; }
        public string DatabasePath { get; }
        public string MediaRootDir { get; }

        public LocalWorkbenchStore()
        {
            DataRootDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "weixinORC");
            Directory.CreateDirectory(DataRootDir);

            DatabasePath = Path.Combine(DataRootDir, "workbench.db");
            MediaRootDir = Path.Combine(DataRootDir, "media");
            Directory.CreateDirectory(MediaRootDir);

            _conn = new SqliteConnection($"Data Source={DatabasePath};Cache=Shared");
            _conn.Open();
            InitializeSchema();
        }

        private void InitializeSchema()
        {
            lock (_dbLock)
            {
                Exec(@"
                    PRAGMA journal_mode = WAL;
                    PRAGMA synchronous = NORMAL;
                    PRAGMA foreign_keys = ON;

                    CREATE TABLE IF NOT EXISTS customers (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        owner_wxid TEXT NOT NULL DEFAULT '',
                        wechat_remark TEXT NOT NULL DEFAULT '',
                        wechat_name TEXT NOT NULL DEFAULT '',
                        wechat_account TEXT NOT NULL DEFAULT '',
                        gender TEXT NOT NULL DEFAULT '',
                        avatar_url TEXT NOT NULL DEFAULT '',
                        description TEXT NOT NULL DEFAULT '',
                        tags TEXT NOT NULL DEFAULT '',
                        follow_status TEXT NOT NULL DEFAULT '',
                        local_key TEXT NOT NULL DEFAULT '',
                        native_id TEXT NOT NULL DEFAULT '',
                        note TEXT NOT NULL DEFAULT '',
                        region TEXT NOT NULL DEFAULT '',
                        phone TEXT NOT NULL DEFAULT '',
                        signature TEXT NOT NULL DEFAULT '',
                        source TEXT NOT NULL DEFAULT '',
                        added_date TEXT NOT NULL DEFAULT '',
                        last_message TEXT NOT NULL DEFAULT '',
                        last_message_at TEXT NOT NULL DEFAULT '',
                        created_at TEXT NOT NULL DEFAULT '',
                        updated_at TEXT NOT NULL DEFAULT ''
                    );
                    CREATE INDEX IF NOT EXISTS idx_customers_owner_native ON customers(owner_wxid, native_id);
                    CREATE INDEX IF NOT EXISTS idx_customers_updated ON customers(updated_at DESC, id DESC);

                    CREATE TABLE IF NOT EXISTS customer_messages (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        customer_id INTEGER NOT NULL,
                        external_id TEXT NOT NULL DEFAULT '',
                        direction TEXT NOT NULL DEFAULT 'incoming',
                        content TEXT NOT NULL DEFAULT '',
                        image_url TEXT NOT NULL DEFAULT '',
                        audio_url TEXT NOT NULL DEFAULT '',
                        video_url TEXT NOT NULL DEFAULT '',
                        sent_at TEXT NOT NULL DEFAULT '',
                        FOREIGN KEY(customer_id) REFERENCES customers(id) ON DELETE CASCADE
                    );
                    CREATE INDEX IF NOT EXISTS idx_cmsg_cust ON customer_messages(customer_id, id DESC);
                    CREATE UNIQUE INDEX IF NOT EXISTS idx_cmsg_ext ON customer_messages(customer_id, external_id) WHERE external_id != '';

                    CREATE TABLE IF NOT EXISTS groups (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        owner_wxid TEXT NOT NULL DEFAULT '',
                        group_name TEXT NOT NULL DEFAULT '',
                        group_key TEXT NOT NULL DEFAULT '',
                        my_nickname TEXT NOT NULL DEFAULT '',
                        avatar_url TEXT NOT NULL DEFAULT '',
                        member_count INTEGER NOT NULL DEFAULT 0,
                        members_text TEXT NOT NULL DEFAULT '',
                        announcement TEXT NOT NULL DEFAULT '',
                        note TEXT NOT NULL DEFAULT '',
                        auto_reply_enabled INTEGER NOT NULL DEFAULT 0,
                        welcome_enabled INTEGER NOT NULL DEFAULT 0,
                        welcome_template TEXT NOT NULL DEFAULT '',
                        last_message TEXT NOT NULL DEFAULT '',
                        last_message_at TEXT NOT NULL DEFAULT '',
                        created_at TEXT NOT NULL DEFAULT '',
                        updated_at TEXT NOT NULL DEFAULT ''
                    );
                    CREATE INDEX IF NOT EXISTS idx_groups_owner_key ON groups(owner_wxid, group_key);

                    CREATE TABLE IF NOT EXISTS group_members (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        group_id INTEGER NOT NULL,
                        local_key TEXT NOT NULL DEFAULT '',
                        native_id TEXT NOT NULL DEFAULT '',
                        group_nickname TEXT NOT NULL DEFAULT '',
                        wechat_name TEXT NOT NULL DEFAULT '',
                        wechat_remark TEXT NOT NULL DEFAULT '',
                        wechat_account TEXT NOT NULL DEFAULT '',
                        gender TEXT NOT NULL DEFAULT '',
                        avatar_url TEXT NOT NULL DEFAULT '',
                        region TEXT NOT NULL DEFAULT '',
                        phone TEXT NOT NULL DEFAULT '',
                        signature TEXT NOT NULL DEFAULT '',
                        source TEXT NOT NULL DEFAULT '',
                        role TEXT NOT NULL DEFAULT '',
                        note TEXT NOT NULL DEFAULT '',
                        FOREIGN KEY(group_id) REFERENCES groups(id) ON DELETE CASCADE
                    );
                    CREATE INDEX IF NOT EXISTS idx_gmem_group ON group_members(group_id, id ASC);

                    CREATE TABLE IF NOT EXISTS group_messages (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        group_id INTEGER NOT NULL,
                        external_id TEXT NOT NULL DEFAULT '',
                        sender_name TEXT NOT NULL DEFAULT '',
                        direction TEXT NOT NULL DEFAULT 'incoming',
                        content TEXT NOT NULL DEFAULT '',
                        image_url TEXT NOT NULL DEFAULT '',
                        audio_url TEXT NOT NULL DEFAULT '',
                        video_url TEXT NOT NULL DEFAULT '',
                        sent_at TEXT NOT NULL DEFAULT '',
                        FOREIGN KEY(group_id) REFERENCES groups(id) ON DELETE CASCADE
                    );
                    CREATE INDEX IF NOT EXISTS idx_gmsg_group ON group_messages(group_id, id DESC);
                    CREATE UNIQUE INDEX IF NOT EXISTS idx_gmsg_ext ON group_messages(group_id, external_id) WHERE external_id != '';

                    CREATE TABLE IF NOT EXISTS wechat_accounts (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        account_type TEXT NOT NULL DEFAULT 'personal',
                        wechat_id TEXT NOT NULL UNIQUE,
                        alias TEXT NOT NULL DEFAULT '',
                        nickname TEXT NOT NULL DEFAULT '',
                        avatar_url TEXT NOT NULL DEFAULT '',
                        region TEXT NOT NULL DEFAULT '',
                        signature TEXT NOT NULL DEFAULT '',
                        status TEXT NOT NULL DEFAULT 'offline',
                        last_heartbeat_at TEXT NOT NULL DEFAULT '',
                        created_at TEXT NOT NULL DEFAULT '',
                        updated_at TEXT NOT NULL DEFAULT ''
                    );
                ");
            }
        }

        private void Exec(string sql)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static string NowIso() => DateTimeOffset.UtcNow.ToString("O");

        private static string SafeStr(SqliteDataReader r, int idx) => r.IsDBNull(idx) ? string.Empty : r.GetString(idx);

        // =========================================================================
        // Local Content-Addressed Media Storage (local://media/<cat>/<sha256><ext>)
        // =========================================================================

        public string SaveMediaBytes(string category, byte[] bytes, string? forcedExt = null)
        {
            string ext = !string.IsNullOrWhiteSpace(forcedExt) ? forcedExt : DetectMediaExtension(category, bytes);
            string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..24];
            string dir = Path.Combine(MediaRootDir, category);
            Directory.CreateDirectory(dir);
            string fileName = hash + ext;
            string fullPath = Path.Combine(dir, fileName);
            if (!File.Exists(fullPath))
            {
                File.WriteAllBytes(fullPath, bytes);
            }
            return $"local://media/{category}/{fileName}";
        }

        public string? TryResolveMediaFilePath(string? mediaUrl)
        {
            if (string.IsNullOrWhiteSpace(mediaUrl)) return null;
            string clean = mediaUrl.Trim();
            if (clean.StartsWith("local://media/", StringComparison.OrdinalIgnoreCase))
            {
                string rel = clean["local://media/".Length..].Replace('/', Path.DirectorySeparatorChar);
                if (rel.Contains("..", StringComparison.Ordinal)) return null;
                string full = Path.Combine(MediaRootDir, rel);
                return File.Exists(full) ? full : null;
            }
            if (File.Exists(clean)) return clean;
            return null;
        }

        public byte[]? TryReadMediaBytes(string? mediaUrl)
        {
            string? path = TryResolveMediaFilePath(mediaUrl);
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return File.ReadAllBytes(path); }
            catch { return null; }
        }

        private static string DetectMediaExtension(string category, byte[] bytes)
        {
            if (category == "audio")
            {
                if (bytes.Length >= 4 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F') return ".wav";
                return ".bin";
            }
            if (bytes.Length >= 4)
            {
                if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
                if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
                if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return ".gif";
                if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[8] == 'W' && bytes[9] == 'E') return ".webp";
            }
            return category == "video" ? ".mp4" : ".jpg";
        }

        // =========================================================================
        // Customers CRUD & Messages
        // =========================================================================

        public CustomerListResponse ListCustomers(int limit = 100, long cursor = 0)
        {
            lock (_dbLock)
            {
                int safeLimit = Math.Clamp(limit, 1, 500);
                var items = new List<CustomerDto>();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = cursor > 0
                    ? "SELECT * FROM customers WHERE id < @cur ORDER BY id DESC LIMIT @lim"
                    : "SELECT * FROM customers ORDER BY id DESC LIMIT @lim";
                if (cursor > 0) cmd.Parameters.AddWithValue("@cur", cursor);
                cmd.Parameters.AddWithValue("@lim", safeLimit + 1);
                using var r = cmd.ExecuteReader();
                while (r.Read()) items.Add(ReadCustomer(r));

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new CustomerListResponse { Items = items, NextCursor = nextCursor };
            }
        }

        public CustomerDto? GetCustomer(long id)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM customers WHERE id = @id LIMIT 1";
                cmd.Parameters.AddWithValue("@id", id);
                using var r = cmd.ExecuteReader();
                return r.Read() ? ReadCustomer(r) : null;
            }
        }

        public CustomerDto? UpdateCustomer(long id, CreateCustomerRequest req)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE customers SET
                        wechat_remark = @remark,
                        wechat_name = @name,
                        wechat_account = @acct,
                        gender = @gender,
                        description = @desc,
                        tags = @tags,
                        follow_status = @follow,
                        local_key = CASE WHEN @lkey != '' THEN @lkey ELSE local_key END,
                        native_id = CASE WHEN @nid != '' THEN @nid ELSE native_id END,
                        note = @note,
                        region = @region,
                        phone = @phone,
                        signature = @sig,
                        source = @src,
                        added_date = @added,
                        updated_at = @now
                    WHERE id = @id";
                cmd.Parameters.AddWithValue("@remark", req.WechatRemark ?? string.Empty);
                cmd.Parameters.AddWithValue("@name", req.WechatName ?? string.Empty);
                cmd.Parameters.AddWithValue("@acct", req.WechatAccount ?? string.Empty);
                cmd.Parameters.AddWithValue("@gender", req.Gender ?? string.Empty);
                cmd.Parameters.AddWithValue("@desc", req.Description ?? string.Empty);
                cmd.Parameters.AddWithValue("@tags", req.Tags ?? string.Empty);
                cmd.Parameters.AddWithValue("@follow", req.FollowStatus ?? string.Empty);
                cmd.Parameters.AddWithValue("@lkey", req.LocalKey ?? string.Empty);
                cmd.Parameters.AddWithValue("@nid", req.NativeId ?? string.Empty);
                cmd.Parameters.AddWithValue("@note", req.Note ?? string.Empty);
                cmd.Parameters.AddWithValue("@region", req.Region ?? string.Empty);
                cmd.Parameters.AddWithValue("@phone", req.Phone ?? string.Empty);
                cmd.Parameters.AddWithValue("@sig", req.Signature ?? string.Empty);
                cmd.Parameters.AddWithValue("@src", req.Source ?? string.Empty);
                cmd.Parameters.AddWithValue("@added", req.AddedDate ?? string.Empty);
                cmd.Parameters.AddWithValue("@now", NowIso());
                cmd.Parameters.AddWithValue("@id", id);
                if (cmd.ExecuteNonQuery() == 0) return null;
                return GetCustomer(id);
            }
        }

        public bool DeleteCustomer(long id)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DELETE FROM customers WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                return cmd.ExecuteNonQuery() > 0;
            }
        }

        public CustomerDto? SetCustomerAvatar(long id, string avatarUrl)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "UPDATE customers SET avatar_url = @url, updated_at = @now WHERE id = @id";
                cmd.Parameters.AddWithValue("@url", avatarUrl ?? string.Empty);
                cmd.Parameters.AddWithValue("@now", NowIso());
                cmd.Parameters.AddWithValue("@id", id);
                if (cmd.ExecuteNonQuery() == 0) return null;
                return GetCustomer(id);
            }
        }

        public MessageListResponse ListCustomerMessages(long customerId, int limit = 100, long cursor = 0)
        {
            lock (_dbLock)
            {
                int safeLimit = Math.Clamp(limit, 1, 500);
                var items = new List<MessageDto>();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = cursor > 0
                    ? "SELECT id, customer_id, direction, content, image_url, audio_url, video_url, sent_at FROM customer_messages WHERE customer_id = @cid AND id < @cur ORDER BY id DESC LIMIT @lim"
                    : "SELECT id, customer_id, direction, content, image_url, audio_url, video_url, sent_at FROM customer_messages WHERE customer_id = @cid ORDER BY id DESC LIMIT @lim";
                cmd.Parameters.AddWithValue("@cid", customerId);
                if (cursor > 0) cmd.Parameters.AddWithValue("@cur", cursor);
                cmd.Parameters.AddWithValue("@lim", safeLimit + 1);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    items.Add(new MessageDto
                    {
                        Id = r.GetInt64(0),
                        CustomerId = r.GetInt64(1),
                        Direction = SafeStr(r, 2),
                        Content = SafeStr(r, 3),
                        ImageUrl = SafeStr(r, 4),
                        AudioUrl = SafeStr(r, 5),
                        VideoUrl = SafeStr(r, 6),
                        SentAt = SafeStr(r, 7)
                    });
                }

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new MessageListResponse { Items = items, NextCursor = nextCursor };
            }
        }

        public MessageDto CreateCustomerMessage(long customerId, string direction, string content, string imageUrl, string? sentAtIso)
        {
            lock (_dbLock)
            {
                string ts = string.IsNullOrWhiteSpace(sentAtIso) ? NowIso() : sentAtIso.Trim();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO customer_messages(customer_id, external_id, direction, content, image_url, audio_url, video_url, sent_at)
                    VALUES(@cid, '', @dir, @content, @img, '', '', @ts);
                    SELECT last_insert_rowid();";
                cmd.Parameters.AddWithValue("@cid", customerId);
                cmd.Parameters.AddWithValue("@dir", direction);
                cmd.Parameters.AddWithValue("@content", content);
                cmd.Parameters.AddWithValue("@img", imageUrl);
                cmd.Parameters.AddWithValue("@ts", ts);
                long newId = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);

                TouchCustomerLastMessage(customerId, content, ts);
                return new MessageDto
                {
                    Id = newId,
                    CustomerId = customerId,
                    Direction = direction,
                    Content = content,
                    ImageUrl = imageUrl,
                    SentAt = ts
                };
            }
        }

        public MessageDto? UpdateCustomerMessage(long customerId, long messageId, string direction, string content, string imageUrl)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE customer_messages SET direction = @dir, content = @content, image_url = @img
                    WHERE id = @mid AND customer_id = @cid";
                cmd.Parameters.AddWithValue("@dir", direction);
                cmd.Parameters.AddWithValue("@content", content);
                cmd.Parameters.AddWithValue("@img", imageUrl);
                cmd.Parameters.AddWithValue("@mid", messageId);
                cmd.Parameters.AddWithValue("@cid", customerId);
                if (cmd.ExecuteNonQuery() == 0) return null;

                using var sel = _conn.CreateCommand();
                sel.CommandText = "SELECT id, customer_id, direction, content, image_url, audio_url, video_url, sent_at FROM customer_messages WHERE id = @mid";
                sel.Parameters.AddWithValue("@mid", messageId);
                using var r = sel.ExecuteReader();
                if (!r.Read()) return null;
                return new MessageDto
                {
                    Id = r.GetInt64(0),
                    CustomerId = r.GetInt64(1),
                    Direction = SafeStr(r, 2),
                    Content = SafeStr(r, 3),
                    ImageUrl = SafeStr(r, 4),
                    AudioUrl = SafeStr(r, 5),
                    VideoUrl = SafeStr(r, 6),
                    SentAt = SafeStr(r, 7)
                };
            }
        }

        // =========================================================================
        // Groups, Members & Group Messages
        // =========================================================================

        public GroupListResponse ListGroups(int limit = 100, long cursor = 0)
        {
            lock (_dbLock)
            {
                int safeLimit = Math.Clamp(limit, 1, 500);
                var items = new List<GroupDto>();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = cursor > 0
                    ? "SELECT * FROM groups WHERE id < @cur ORDER BY id DESC LIMIT @lim"
                    : "SELECT * FROM groups ORDER BY id DESC LIMIT @lim";
                if (cursor > 0) cmd.Parameters.AddWithValue("@cur", cursor);
                cmd.Parameters.AddWithValue("@lim", safeLimit + 1);
                using var r = cmd.ExecuteReader();
                while (r.Read()) items.Add(ReadGroup(r));

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new GroupListResponse { Items = items, NextCursor = nextCursor };
            }
        }

        public GroupDto? GetGroup(long id)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM groups WHERE id = @id LIMIT 1";
                cmd.Parameters.AddWithValue("@id", id);
                using var r = cmd.ExecuteReader();
                return r.Read() ? ReadGroup(r) : null;
            }
        }

        public GroupDto? UpdateGroup(long id, CreateGroupRequest req)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE groups SET
                        group_name = CASE WHEN @name != '' THEN @name ELSE group_name END,
                        group_key = CASE WHEN @gkey != '' THEN @gkey ELSE group_key END,
                        my_nickname = @mynick,
                        member_count = CASE WHEN @mcnt > 0 THEN @mcnt ELSE member_count END,
                        members_text = CASE WHEN @mtext != '' THEN @mtext ELSE members_text END,
                        announcement = COALESCE(@ann, announcement),
                        note = @note,
                        welcome_enabled = COALESCE(@wen, welcome_enabled),
                        welcome_template = COALESCE(@wtpl, welcome_template),
                        updated_at = @now
                    WHERE id = @id";
                cmd.Parameters.AddWithValue("@name", req.GroupName ?? string.Empty);
                cmd.Parameters.AddWithValue("@gkey", req.GroupKey ?? string.Empty);
                cmd.Parameters.AddWithValue("@mynick", req.MyNickname ?? string.Empty);
                cmd.Parameters.AddWithValue("@mcnt", req.MemberCount);
                cmd.Parameters.AddWithValue("@mtext", req.MembersText ?? string.Empty);
                cmd.Parameters.AddWithValue("@ann", req.Announcement is null ? DBNull.Value : req.Announcement);
                cmd.Parameters.AddWithValue("@note", req.Note ?? string.Empty);
                cmd.Parameters.AddWithValue("@wen", req.WelcomeEnabled is null ? DBNull.Value : (req.WelcomeEnabled.Value ? 1 : 0));
                cmd.Parameters.AddWithValue("@wtpl", req.WelcomeTemplate is null ? DBNull.Value : req.WelcomeTemplate);
                cmd.Parameters.AddWithValue("@now", NowIso());
                cmd.Parameters.AddWithValue("@id", id);
                if (cmd.ExecuteNonQuery() == 0) return null;
                return GetGroup(id);
            }
        }

        public GroupDto? SetGroupAutoReply(long id, bool enabled)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "UPDATE groups SET auto_reply_enabled = @en, updated_at = @now WHERE id = @id";
                cmd.Parameters.AddWithValue("@en", enabled ? 1 : 0);
                cmd.Parameters.AddWithValue("@now", NowIso());
                cmd.Parameters.AddWithValue("@id", id);
                return cmd.ExecuteNonQuery() > 0 ? GetGroup(id) : null;
            }
        }

        public GroupDto? SetGroupWelcome(long id, bool enabled, string template)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "UPDATE groups SET welcome_enabled = @en, welcome_template = @tpl, updated_at = @now WHERE id = @id";
                cmd.Parameters.AddWithValue("@en", enabled ? 1 : 0);
                cmd.Parameters.AddWithValue("@tpl", template ?? string.Empty);
                cmd.Parameters.AddWithValue("@now", NowIso());
                cmd.Parameters.AddWithValue("@id", id);
                return cmd.ExecuteNonQuery() > 0 ? GetGroup(id) : null;
            }
        }

        public GroupDto? SetGroupAvatar(long id, string avatarUrl)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "UPDATE groups SET avatar_url = @url, updated_at = @now WHERE id = @id";
                cmd.Parameters.AddWithValue("@url", avatarUrl ?? string.Empty);
                cmd.Parameters.AddWithValue("@now", NowIso());
                cmd.Parameters.AddWithValue("@id", id);
                return cmd.ExecuteNonQuery() > 0 ? GetGroup(id) : null;
            }
        }

        public bool DeleteGroup(long id)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DELETE FROM groups WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                return cmd.ExecuteNonQuery() > 0;
            }
        }

        public GroupMemberListResponse ListGroupMembers(long groupId, int limit = 100, long cursor = 0)
        {
            lock (_dbLock)
            {
                int safeLimit = Math.Clamp(limit, 1, 500);
                var items = new List<GroupMemberDto>();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = cursor > 0
                    ? "SELECT * FROM group_members WHERE group_id = @gid AND id > @cur ORDER BY id ASC LIMIT @lim"
                    : "SELECT * FROM group_members WHERE group_id = @gid ORDER BY id ASC LIMIT @lim";
                cmd.Parameters.AddWithValue("@gid", groupId);
                if (cursor > 0) cmd.Parameters.AddWithValue("@cur", cursor);
                cmd.Parameters.AddWithValue("@lim", safeLimit + 1);
                using var r = cmd.ExecuteReader();
                while (r.Read()) items.Add(ReadGroupMember(r));

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new GroupMemberListResponse { Items = items, NextCursor = nextCursor };
            }
        }

        public GroupMemberDto? SetGroupMemberAvatar(long groupId, long memberId, string avatarUrl)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "UPDATE group_members SET avatar_url = @url WHERE id = @mid AND group_id = @gid";
                cmd.Parameters.AddWithValue("@url", avatarUrl ?? string.Empty);
                cmd.Parameters.AddWithValue("@mid", memberId);
                cmd.Parameters.AddWithValue("@gid", groupId);
                if (cmd.ExecuteNonQuery() == 0) return null;

                using var sel = _conn.CreateCommand();
                sel.CommandText = "SELECT * FROM group_members WHERE id = @mid";
                sel.Parameters.AddWithValue("@mid", memberId);
                using var r = sel.ExecuteReader();
                return r.Read() ? ReadGroupMember(r) : null;
            }
        }

        public GroupMessageListResponse ListGroupMessages(long groupId, int limit = 100, long cursor = 0)
        {
            lock (_dbLock)
            {
                int safeLimit = Math.Clamp(limit, 1, 500);
                var items = new List<GroupMessageDto>();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = cursor > 0
                    ? "SELECT id, group_id, sender_name, direction, content, image_url, audio_url, video_url, sent_at FROM group_messages WHERE group_id = @gid AND id < @cur ORDER BY id DESC LIMIT @lim"
                    : "SELECT id, group_id, sender_name, direction, content, image_url, audio_url, video_url, sent_at FROM group_messages WHERE group_id = @gid ORDER BY id DESC LIMIT @lim";
                cmd.Parameters.AddWithValue("@gid", groupId);
                if (cursor > 0) cmd.Parameters.AddWithValue("@cur", cursor);
                cmd.Parameters.AddWithValue("@lim", safeLimit + 1);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    items.Add(new GroupMessageDto
                    {
                        Id = r.GetInt64(0),
                        GroupId = r.GetInt64(1),
                        SenderName = SafeStr(r, 2),
                        Direction = SafeStr(r, 3),
                        Content = SafeStr(r, 4),
                        ImageUrl = SafeStr(r, 5),
                        AudioUrl = SafeStr(r, 6),
                        VideoUrl = SafeStr(r, 7),
                        SentAt = SafeStr(r, 8)
                    });
                }

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new GroupMessageListResponse { Items = items, NextCursor = nextCursor };
            }
        }

        public GroupMessageDto CreateGroupMessage(long groupId, string senderName, string direction, string content, string imageUrl, string? sentAtIso)
        {
            lock (_dbLock)
            {
                string ts = string.IsNullOrWhiteSpace(sentAtIso) ? NowIso() : sentAtIso.Trim();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO group_messages(group_id, external_id, sender_name, direction, content, image_url, audio_url, video_url, sent_at)
                    VALUES(@gid, '', @sender, @dir, @content, @img, '', '', @ts);
                    SELECT last_insert_rowid();";
                cmd.Parameters.AddWithValue("@gid", groupId);
                cmd.Parameters.AddWithValue("@sender", senderName);
                cmd.Parameters.AddWithValue("@dir", direction);
                cmd.Parameters.AddWithValue("@content", content);
                cmd.Parameters.AddWithValue("@img", imageUrl);
                cmd.Parameters.AddWithValue("@ts", ts);
                long newId = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);

                TouchGroupLastMessage(groupId, content, ts);
                return new GroupMessageDto
                {
                    Id = newId,
                    GroupId = groupId,
                    SenderName = senderName,
                    Direction = direction,
                    Content = content,
                    ImageUrl = imageUrl,
                    SentAt = ts
                };
            }
        }

        public GroupMessageDto? UpdateGroupMessage(long groupId, long messageId, string senderName, string direction, string content, string imageUrl)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE group_messages SET sender_name = @sender, direction = @dir, content = @content, image_url = @img
                    WHERE id = @mid AND group_id = @gid";
                cmd.Parameters.AddWithValue("@sender", senderName);
                cmd.Parameters.AddWithValue("@dir", direction);
                cmd.Parameters.AddWithValue("@content", content);
                cmd.Parameters.AddWithValue("@img", imageUrl);
                cmd.Parameters.AddWithValue("@mid", messageId);
                cmd.Parameters.AddWithValue("@gid", groupId);
                if (cmd.ExecuteNonQuery() == 0) return null;

                using var sel = _conn.CreateCommand();
                sel.CommandText = "SELECT id, group_id, sender_name, direction, content, image_url, audio_url, video_url, sent_at FROM group_messages WHERE id = @mid";
                sel.Parameters.AddWithValue("@mid", messageId);
                using var r = sel.ExecuteReader();
                if (!r.Read()) return null;
                return new GroupMessageDto
                {
                    Id = r.GetInt64(0),
                    GroupId = r.GetInt64(1),
                    SenderName = SafeStr(r, 2),
                    Direction = SafeStr(r, 3),
                    Content = SafeStr(r, 4),
                    ImageUrl = SafeStr(r, 5),
                    AudioUrl = SafeStr(r, 6),
                    VideoUrl = SafeStr(r, 7),
                    SentAt = SafeStr(r, 8)
                };
            }
        }

        // =========================================================================
        // WeChat Accounts & Idempotent Batch Sync
        // =========================================================================

        public List<WeChatAccountDto> ListWeChatAccounts()
        {
            lock (_dbLock)
            {
                var list = new List<WeChatAccountDto>();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT a.id, a.account_type, a.wechat_id, a.alias, a.nickname, a.avatar_url,
                           a.region, a.signature, a.status, a.last_heartbeat_at, a.created_at, a.updated_at,
                           (SELECT COUNT(*) FROM customers c WHERE c.owner_wxid = a.wechat_id) AS cust_cnt,
                           (SELECT COUNT(*) FROM groups g WHERE g.owner_wxid = a.wechat_id) AS grp_cnt
                    FROM wechat_accounts a
                    ORDER BY CASE WHEN a.status = 'online' THEN 0 ELSE 1 END, a.updated_at DESC";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new WeChatAccountDto
                    {
                        Id = r.GetInt64(0),
                        AccountType = SafeStr(r, 1),
                        WechatId = SafeStr(r, 2),
                        Alias = SafeStr(r, 3),
                        Nickname = SafeStr(r, 4),
                        AvatarUrl = SafeStr(r, 5),
                        Region = SafeStr(r, 6),
                        Signature = SafeStr(r, 7),
                        Status = SafeStr(r, 8),
                        LastHeartbeatAt = SafeStr(r, 9),
                        CreatedAt = SafeStr(r, 10),
                        UpdatedAt = SafeStr(r, 11),
                        CustomerCount = r.GetInt32(12),
                        GroupCount = r.GetInt32(13)
                    });
                }
                return list;
            }
        }

        public WeChatAccountDto UpsertWeChatAccount(
            string accountType, string wechatId, string nickname, string status, string alias, string region, string signature)
        {
            lock (_dbLock)
            {
                string now = NowIso();
                if (string.Equals(status, "online", StringComparison.OrdinalIgnoreCase))
                {
                    using var off = _conn.CreateCommand();
                    off.CommandText = "UPDATE wechat_accounts SET status = 'offline' WHERE wechat_id != @wid";
                    off.Parameters.AddWithValue("@wid", wechatId);
                    off.ExecuteNonQuery();
                }

                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO wechat_accounts(account_type, wechat_id, alias, nickname, avatar_url, region, signature, status, last_heartbeat_at, created_at, updated_at)
                    VALUES(@atype, @wid, @alias, @nick, '', @region, @sig, @status, @now, @now, @now)
                    ON CONFLICT(wechat_id) DO UPDATE SET
                        account_type = excluded.account_type,
                        alias = CASE WHEN excluded.alias != '' THEN excluded.alias ELSE wechat_accounts.alias END,
                        nickname = CASE WHEN excluded.nickname != '' THEN excluded.nickname ELSE wechat_accounts.nickname END,
                        region = CASE WHEN excluded.region != '' THEN excluded.region ELSE wechat_accounts.region END,
                        signature = CASE WHEN excluded.signature != '' THEN excluded.signature ELSE wechat_accounts.signature END,
                        status = excluded.status,
                        last_heartbeat_at = excluded.last_heartbeat_at,
                        updated_at = excluded.updated_at";
                cmd.Parameters.AddWithValue("@atype", string.IsNullOrWhiteSpace(accountType) ? "personal" : accountType);
                cmd.Parameters.AddWithValue("@wid", wechatId);
                cmd.Parameters.AddWithValue("@alias", alias ?? string.Empty);
                cmd.Parameters.AddWithValue("@nick", nickname ?? string.Empty);
                cmd.Parameters.AddWithValue("@region", region ?? string.Empty);
                cmd.Parameters.AddWithValue("@sig", signature ?? string.Empty);
                cmd.Parameters.AddWithValue("@status", status ?? "online");
                cmd.Parameters.AddWithValue("@now", now);
                cmd.ExecuteNonQuery();

                return ListWeChatAccounts().First(a => string.Equals(a.WechatId, wechatId, StringComparison.OrdinalIgnoreCase));
            }
        }

        public WeChatAccountDto? SetWeChatAccountAvatar(long accountId, string avatarUrl)
        {
            lock (_dbLock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "UPDATE wechat_accounts SET avatar_url = @url, updated_at = @now WHERE id = @id";
                cmd.Parameters.AddWithValue("@url", avatarUrl ?? string.Empty);
                cmd.Parameters.AddWithValue("@now", NowIso());
                cmd.Parameters.AddWithValue("@id", accountId);
                if (cmd.ExecuteNonQuery() == 0) return null;
                return ListWeChatAccounts().FirstOrDefault(a => a.Id == accountId);
            }
        }

        public WeChatSyncCustomersResponse SyncWeChatCustomers(List<WeChatSyncCustomerPayload> items, string defaultOwnerWxid)
        {
            lock (_dbLock)
            {
                var resp = new WeChatSyncCustomersResponse();
                string now = NowIso();
                using var tx = _conn.BeginTransaction();
                foreach (var it in items)
                {
                    string owner = !string.IsNullOrWhiteSpace(it.OwnerWxid) ? it.OwnerWxid : defaultOwnerWxid;
                    long existingId = 0;
                    string existingAvatar = string.Empty;

                    using (var find = _conn.CreateCommand())
                    {
                        find.Transaction = tx;
                        find.CommandText = @"
                            SELECT id, avatar_url FROM customers
                            WHERE owner_wxid = @owner AND ((native_id != '' AND native_id = @nid) OR (local_key != '' AND local_key = @lkey))
                            LIMIT 1";
                        find.Parameters.AddWithValue("@owner", owner ?? string.Empty);
                        find.Parameters.AddWithValue("@nid", it.NativeId ?? string.Empty);
                        find.Parameters.AddWithValue("@lkey", it.LocalKey ?? string.Empty);
                        using var r = find.ExecuteReader();
                        if (r.Read())
                        {
                            existingId = r.GetInt64(0);
                            existingAvatar = SafeStr(r, 1);
                        }
                    }

                    if (existingId > 0)
                    {
                        using var upd = _conn.CreateCommand();
                        upd.Transaction = tx;
                        upd.CommandText = @"
                            UPDATE customers SET
                                wechat_remark = CASE WHEN @remark != '' THEN @remark ELSE wechat_remark END,
                                wechat_name = CASE WHEN @name != '' THEN @name ELSE wechat_name END,
                                wechat_account = CASE WHEN @acct != '' THEN @acct ELSE wechat_account END,
                                gender = CASE WHEN @gender != '' THEN @gender ELSE gender END,
                                description = CASE WHEN @desc != '' THEN @desc ELSE description END,
                                tags = CASE WHEN @tags != '' THEN @tags ELSE tags END,
                                region = CASE WHEN @region != '' THEN @region ELSE region END,
                                phone = CASE WHEN @phone != '' THEN @phone ELSE phone END,
                                signature = CASE WHEN @sig != '' THEN @sig ELSE signature END,
                                source = CASE WHEN @src != '' THEN @src ELSE source END,
                                added_date = CASE WHEN @added != '' THEN @added ELSE added_date END,
                                updated_at = @now
                            WHERE id = @id";
                        upd.Parameters.AddWithValue("@remark", it.WechatRemark ?? string.Empty);
                        upd.Parameters.AddWithValue("@name", it.WechatName ?? string.Empty);
                        upd.Parameters.AddWithValue("@acct", it.WechatAccount ?? string.Empty);
                        upd.Parameters.AddWithValue("@gender", it.Gender ?? string.Empty);
                        upd.Parameters.AddWithValue("@desc", it.Description ?? string.Empty);
                        upd.Parameters.AddWithValue("@tags", it.Tags ?? string.Empty);
                        upd.Parameters.AddWithValue("@region", it.Region ?? string.Empty);
                        upd.Parameters.AddWithValue("@phone", it.Phone ?? string.Empty);
                        upd.Parameters.AddWithValue("@sig", it.Signature ?? string.Empty);
                        upd.Parameters.AddWithValue("@src", it.Source ?? string.Empty);
                        upd.Parameters.AddWithValue("@added", it.AddedDate ?? string.Empty);
                        upd.Parameters.AddWithValue("@now", now);
                        upd.Parameters.AddWithValue("@id", existingId);
                        upd.ExecuteNonQuery();

                        resp.Updated++;
                        resp.Items.Add(new WeChatSyncCustomerResultDto { NativeId = it.NativeId ?? string.Empty, Id = existingId, Created = false, AvatarUrl = existingAvatar });
                    }
                    else
                    {
                        using var ins = _conn.CreateCommand();
                        ins.Transaction = tx;
                        ins.CommandText = @"
                            INSERT INTO customers(owner_wxid, wechat_remark, wechat_name, wechat_account, gender, avatar_url, description, tags, follow_status, local_key, native_id, note, region, phone, signature, source, added_date, last_message, last_message_at, created_at, updated_at)
                            VALUES(@owner, @remark, @name, @acct, @gender, '', @desc, @tags, '', @lkey, @nid, '', @region, @phone, @sig, @src, @added, '', '', @now, @now);
                            SELECT last_insert_rowid();";
                        ins.Parameters.AddWithValue("@owner", owner ?? string.Empty);
                        ins.Parameters.AddWithValue("@remark", it.WechatRemark ?? string.Empty);
                        ins.Parameters.AddWithValue("@name", it.WechatName ?? string.Empty);
                        ins.Parameters.AddWithValue("@acct", it.WechatAccount ?? string.Empty);
                        ins.Parameters.AddWithValue("@gender", it.Gender ?? string.Empty);
                        ins.Parameters.AddWithValue("@desc", it.Description ?? string.Empty);
                        ins.Parameters.AddWithValue("@tags", it.Tags ?? string.Empty);
                        ins.Parameters.AddWithValue("@lkey", it.LocalKey ?? string.Empty);
                        ins.Parameters.AddWithValue("@nid", it.NativeId ?? string.Empty);
                        ins.Parameters.AddWithValue("@region", it.Region ?? string.Empty);
                        ins.Parameters.AddWithValue("@phone", it.Phone ?? string.Empty);
                        ins.Parameters.AddWithValue("@sig", it.Signature ?? string.Empty);
                        ins.Parameters.AddWithValue("@src", it.Source ?? string.Empty);
                        ins.Parameters.AddWithValue("@added", it.AddedDate ?? string.Empty);
                        ins.Parameters.AddWithValue("@now", now);
                        long newId = Convert.ToInt64(ins.ExecuteScalar() ?? 0L);

                        resp.Created++;
                        resp.Items.Add(new WeChatSyncCustomerResultDto { NativeId = it.NativeId ?? string.Empty, Id = newId, Created = true, AvatarUrl = string.Empty });
                    }
                }
                tx.Commit();
                return resp;
            }
        }

        public WeChatSyncGroupsResponse SyncWeChatGroups(List<WeChatSyncGroupPayload> items, string defaultOwnerWxid)
        {
            lock (_dbLock)
            {
                var resp = new WeChatSyncGroupsResponse();
                string now = NowIso();
                using var tx = _conn.BeginTransaction();
                foreach (var it in items)
                {
                    string owner = !string.IsNullOrWhiteSpace(it.OwnerWxid) ? it.OwnerWxid : defaultOwnerWxid;
                    long grpId = 0;
                    string grpAvatar = string.Empty;

                    using (var find = _conn.CreateCommand())
                    {
                        find.Transaction = tx;
                        find.CommandText = "SELECT id, avatar_url FROM groups WHERE owner_wxid = @owner AND group_key = @gkey LIMIT 1";
                        find.Parameters.AddWithValue("@owner", owner ?? string.Empty);
                        find.Parameters.AddWithValue("@gkey", it.GroupKey ?? string.Empty);
                        using var r = find.ExecuteReader();
                        if (r.Read())
                        {
                            grpId = r.GetInt64(0);
                            grpAvatar = SafeStr(r, 1);
                        }
                    }

                    bool created;
                    if (grpId > 0)
                    {
                        using var upd = _conn.CreateCommand();
                        upd.Transaction = tx;
                        upd.CommandText = @"
                            UPDATE groups SET
                                group_name = CASE WHEN @name != '' THEN @name ELSE group_name END,
                                my_nickname = CASE WHEN @mynick != '' THEN @mynick ELSE my_nickname END,
                                member_count = CASE WHEN @mcnt > 0 THEN @mcnt ELSE member_count END,
                                members_text = CASE WHEN @mtext != '' THEN @mtext ELSE members_text END,
                                announcement = CASE WHEN @ann != '' THEN @ann ELSE announcement END,
                                updated_at = @now
                            WHERE id = @id";
                        upd.Parameters.AddWithValue("@name", it.GroupName ?? string.Empty);
                        upd.Parameters.AddWithValue("@mynick", it.MyNickname ?? string.Empty);
                        upd.Parameters.AddWithValue("@mcnt", it.MemberCount);
                        upd.Parameters.AddWithValue("@mtext", it.MembersText ?? string.Empty);
                        upd.Parameters.AddWithValue("@ann", it.Announcement ?? string.Empty);
                        upd.Parameters.AddWithValue("@now", now);
                        upd.Parameters.AddWithValue("@id", grpId);
                        upd.ExecuteNonQuery();
                        resp.Updated++;
                        created = false;
                    }
                    else
                    {
                        using var ins = _conn.CreateCommand();
                        ins.Transaction = tx;
                        ins.CommandText = @"
                            INSERT INTO groups(owner_wxid, group_name, group_key, my_nickname, avatar_url, member_count, members_text, announcement, note, auto_reply_enabled, welcome_enabled, welcome_template, last_message, last_message_at, created_at, updated_at)
                            VALUES(@owner, @name, @gkey, @mynick, '', @mcnt, @mtext, @ann, '', 0, 0, '', '', '', @now, @now);
                            SELECT last_insert_rowid();";
                        ins.Parameters.AddWithValue("@owner", owner ?? string.Empty);
                        ins.Parameters.AddWithValue("@name", it.GroupName ?? string.Empty);
                        ins.Parameters.AddWithValue("@gkey", it.GroupKey ?? string.Empty);
                        ins.Parameters.AddWithValue("@mynick", it.MyNickname ?? string.Empty);
                        ins.Parameters.AddWithValue("@mcnt", it.MemberCount);
                        ins.Parameters.AddWithValue("@mtext", it.MembersText ?? string.Empty);
                        ins.Parameters.AddWithValue("@ann", it.Announcement ?? string.Empty);
                        ins.Parameters.AddWithValue("@now", now);
                        grpId = Convert.ToInt64(ins.ExecuteScalar() ?? 0L);
                        resp.Created++;
                        created = true;
                    }

                    var grpResult = new WeChatSyncGroupResultDto
                    {
                        GroupKey = it.GroupKey ?? string.Empty,
                        Id = grpId,
                        Created = created,
                        AvatarUrl = grpAvatar
                    };

                    if (it.Members is { Count: > 0 })
                    {
                        var existingMem = new Dictionary<string, (long Id, string Avatar)>(StringComparer.OrdinalIgnoreCase);
                        using (var selM = _conn.CreateCommand())
                        {
                            selM.Transaction = tx;
                            selM.CommandText = "SELECT id, native_id, avatar_url FROM group_members WHERE group_id = @gid";
                            selM.Parameters.AddWithValue("@gid", grpId);
                            using var r = selM.ExecuteReader();
                            while (r.Read())
                            {
                                string nid = SafeStr(r, 1);
                                if (!string.IsNullOrWhiteSpace(nid)) existingMem[nid] = (r.GetInt64(0), SafeStr(r, 2));
                            }
                        }

                        foreach (var m in it.Members)
                        {
                            if (string.IsNullOrWhiteSpace(m.NativeId)) continue;
                            if (existingMem.TryGetValue(m.NativeId, out var ex))
                            {
                                using var updM = _conn.CreateCommand();
                                updM.Transaction = tx;
                                updM.CommandText = @"
                                    UPDATE group_members SET
                                        group_nickname = @gnick, wechat_name = @wname, wechat_remark = @wrem,
                                        wechat_account = @wacct, gender = @gen, region = @reg, signature = @sig, role = @role
                                    WHERE id = @id";
                                updM.Parameters.AddWithValue("@gnick", m.GroupNickname ?? string.Empty);
                                updM.Parameters.AddWithValue("@wname", m.WechatName ?? string.Empty);
                                updM.Parameters.AddWithValue("@wrem", m.WechatRemark ?? string.Empty);
                                updM.Parameters.AddWithValue("@wacct", m.WechatAccount ?? string.Empty);
                                updM.Parameters.AddWithValue("@gen", m.Gender ?? string.Empty);
                                updM.Parameters.AddWithValue("@reg", m.Region ?? string.Empty);
                                updM.Parameters.AddWithValue("@sig", m.Signature ?? string.Empty);
                                updM.Parameters.AddWithValue("@role", m.Role ?? string.Empty);
                                updM.Parameters.AddWithValue("@id", ex.Id);
                                updM.ExecuteNonQuery();
                                grpResult.Members.Add(new WeChatSyncGroupMemberResultDto { NativeId = m.NativeId, Id = ex.Id, Created = false, AvatarUrl = ex.Avatar });
                            }
                            else
                            {
                                using var insM = _conn.CreateCommand();
                                insM.Transaction = tx;
                                insM.CommandText = @"
                                    INSERT INTO group_members(group_id, local_key, native_id, group_nickname, wechat_name, wechat_remark, wechat_account, gender, avatar_url, region, phone, signature, source, role, note)
                                    VALUES(@gid, @lkey, @nid, @gnick, @wname, @wrem, @wacct, @gen, '', @reg, '', @sig, '', @role, '');
                                    SELECT last_insert_rowid();";
                                insM.Parameters.AddWithValue("@gid", grpId);
                                insM.Parameters.AddWithValue("@lkey", m.LocalKey ?? string.Empty);
                                insM.Parameters.AddWithValue("@nid", m.NativeId);
                                insM.Parameters.AddWithValue("@gnick", m.GroupNickname ?? string.Empty);
                                insM.Parameters.AddWithValue("@wname", m.WechatName ?? string.Empty);
                                insM.Parameters.AddWithValue("@wrem", m.WechatRemark ?? string.Empty);
                                insM.Parameters.AddWithValue("@wacct", m.WechatAccount ?? string.Empty);
                                insM.Parameters.AddWithValue("@gen", m.Gender ?? string.Empty);
                                insM.Parameters.AddWithValue("@reg", m.Region ?? string.Empty);
                                insM.Parameters.AddWithValue("@sig", m.Signature ?? string.Empty);
                                insM.Parameters.AddWithValue("@role", m.Role ?? string.Empty);
                                long mid = Convert.ToInt64(insM.ExecuteScalar() ?? 0L);
                                grpResult.Members.Add(new WeChatSyncGroupMemberResultDto { NativeId = m.NativeId, Id = mid, Created = true, AvatarUrl = string.Empty });
                            }
                        }
                    }

                    resp.Items.Add(grpResult);
                }
                tx.Commit();
                return resp;
            }
        }

        public WeChatSyncMessagesResponse SyncCustomerMessages(long customerId, List<WeChatSyncMessagePayload> items)
        {
            lock (_dbLock)
            {
                int inserted = 0, skipped = 0;
                string latestContent = string.Empty, latestAt = string.Empty;
                using var tx = _conn.BeginTransaction();
                foreach (var it in items)
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO customer_messages(customer_id, external_id, direction, content, image_url, audio_url, video_url, sent_at)
                        VALUES(@cid, @ext, @dir, @content, @img, @aud, @vid, @ts)";
                    cmd.Parameters.AddWithValue("@cid", customerId);
                    cmd.Parameters.AddWithValue("@ext", it.ExternalId ?? string.Empty);
                    cmd.Parameters.AddWithValue("@dir", string.IsNullOrWhiteSpace(it.Direction) ? "incoming" : it.Direction);
                    cmd.Parameters.AddWithValue("@content", it.Content ?? string.Empty);
                    cmd.Parameters.AddWithValue("@img", it.ImageUrl ?? string.Empty);
                    cmd.Parameters.AddWithValue("@aud", it.AudioUrl ?? string.Empty);
                    cmd.Parameters.AddWithValue("@vid", it.VideoUrl ?? string.Empty);
                    cmd.Parameters.AddWithValue("@ts", string.IsNullOrWhiteSpace(it.SentAt) ? NowIso() : it.SentAt);
                    if (cmd.ExecuteNonQuery() > 0)
                    {
                        inserted++;
                        if (string.CompareOrdinal(it.SentAt, latestAt) >= 0)
                        {
                            latestAt = it.SentAt;
                            latestContent = it.Content ?? string.Empty;
                        }
                    }
                    else skipped++;
                }
                if (inserted > 0) TouchCustomerLastMessage(customerId, latestContent, latestAt, tx);
                tx.Commit();
                return new WeChatSyncMessagesResponse { Inserted = inserted, Skipped = skipped };
            }
        }

        public WeChatSyncMessagesResponse SyncGroupMessages(long groupId, List<WeChatSyncMessagePayload> items)
        {
            lock (_dbLock)
            {
                int inserted = 0, skipped = 0;
                string latestContent = string.Empty, latestAt = string.Empty;
                using var tx = _conn.BeginTransaction();
                foreach (var it in items)
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO group_messages(group_id, external_id, sender_name, direction, content, image_url, audio_url, video_url, sent_at)
                        VALUES(@gid, @ext, @sender, @dir, @content, @img, @aud, @vid, @ts)";
                    cmd.Parameters.AddWithValue("@gid", groupId);
                    cmd.Parameters.AddWithValue("@ext", it.ExternalId ?? string.Empty);
                    cmd.Parameters.AddWithValue("@sender", it.SenderName ?? string.Empty);
                    cmd.Parameters.AddWithValue("@dir", string.IsNullOrWhiteSpace(it.Direction) ? "incoming" : it.Direction);
                    cmd.Parameters.AddWithValue("@content", it.Content ?? string.Empty);
                    cmd.Parameters.AddWithValue("@img", it.ImageUrl ?? string.Empty);
                    cmd.Parameters.AddWithValue("@aud", it.AudioUrl ?? string.Empty);
                    cmd.Parameters.AddWithValue("@vid", it.VideoUrl ?? string.Empty);
                    cmd.Parameters.AddWithValue("@ts", string.IsNullOrWhiteSpace(it.SentAt) ? NowIso() : it.SentAt);
                    if (cmd.ExecuteNonQuery() > 0)
                    {
                        inserted++;
                        if (string.CompareOrdinal(it.SentAt, latestAt) >= 0)
                        {
                            latestAt = it.SentAt;
                            latestContent = it.Content ?? string.Empty;
                        }
                    }
                    else skipped++;
                }
                if (inserted > 0) TouchGroupLastMessage(groupId, latestContent, latestAt, tx);
                tx.Commit();
                return new WeChatSyncMessagesResponse { Inserted = inserted, Skipped = skipped };
            }
        }

        public WeChatExistingIdsResponse CheckExistingMessageIds(string scope, long targetId, List<string> externalIds)
        {
            lock (_dbLock)
            {
                var found = new List<string>();
                if (externalIds.Count == 0) return new WeChatExistingIdsResponse { ExistingIds = found };

                bool isGroup = string.Equals(scope, "group", StringComparison.OrdinalIgnoreCase);
                string table = isGroup ? "group_messages" : "customer_messages";
                string idCol = isGroup ? "group_id" : "customer_id";

                var existingSet = new HashSet<string>(StringComparer.Ordinal);
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = $"SELECT external_id FROM {table} WHERE {idCol} = @tid AND external_id != ''";
                cmd.Parameters.AddWithValue("@tid", targetId);
                using var r = cmd.ExecuteReader();
                while (r.Read()) existingSet.Add(SafeStr(r, 0));

                foreach (string ext in externalIds)
                {
                    if (!string.IsNullOrWhiteSpace(ext) && existingSet.Contains(ext)) found.Add(ext);
                }
                return new WeChatExistingIdsResponse { ExistingIds = found };
            }
        }

        // =========================================================================
        // Local Workspace Stats & Search (used by LocalDirectAiService)
        // =========================================================================

        public (int Customers, int Groups, int CustomerMessages, int GroupMessages) GetWorkspaceCounts()
        {
            lock (_dbLock)
            {
                int Count(string sql)
                {
                    using var c = _conn.CreateCommand();
                    c.CommandText = sql;
                    return Convert.ToInt32(c.ExecuteScalar() ?? 0);
                }
                return (
                    Count("SELECT COUNT(*) FROM customers"),
                    Count("SELECT COUNT(*) FROM groups"),
                    Count("SELECT COUNT(*) FROM customer_messages"),
                    Count("SELECT COUNT(*) FROM group_messages")
                );
            }
        }

        public List<(string Scope, long TargetId, string TargetName, string Sender, string Content, string SentAt)> SearchChatMessages(string keyword, int limit = 25)
        {
            lock (_dbLock)
            {
                var hits = new List<(string, long, string, string, string, string)>();
                if (string.IsNullOrWhiteSpace(keyword)) return hits;
                string like = $"%{keyword.Trim()}%";
                int half = Math.Max(5, limit / 2);

                using (var c1 = _conn.CreateCommand())
                {
                    c1.CommandText = @"
                        SELECT m.customer_id, COALESCE(NULLIF(c.wechat_remark,''), NULLIF(c.wechat_name,''), c.wechat_account), m.direction, m.content, m.sent_at
                        FROM customer_messages m JOIN customers c ON c.id = m.customer_id
                        WHERE m.content LIKE @q ORDER BY m.id DESC LIMIT @lim";
                    c1.Parameters.AddWithValue("@q", like);
                    c1.Parameters.AddWithValue("@lim", half);
                    using var r = c1.ExecuteReader();
                    while (r.Read())
                    {
                        string name = SafeStr(r, 1);
                        string dir = SafeStr(r, 2);
                        hits.Add(("私聊", r.GetInt64(0), name, dir == "outgoing" ? "我" : name, SafeStr(r, 3), SafeStr(r, 4)));
                    }
                }

                using (var c2 = _conn.CreateCommand())
                {
                    c2.CommandText = @"
                        SELECT m.group_id, g.group_name, m.sender_name, m.content, m.sent_at
                        FROM group_messages m JOIN groups g ON g.id = m.group_id
                        WHERE m.content LIKE @q ORDER BY m.id DESC LIMIT @lim";
                    c2.Parameters.AddWithValue("@q", like);
                    c2.Parameters.AddWithValue("@lim", half);
                    using var r = c2.ExecuteReader();
                    while (r.Read())
                    {
                        hits.Add(("群聊", r.GetInt64(0), SafeStr(r, 1), SafeStr(r, 2), SafeStr(r, 3), SafeStr(r, 4)));
                    }
                }
                return hits;
            }
        }

        private void TouchCustomerLastMessage(long customerId, string content, string ts, SqliteTransaction? tx = null)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE customers SET last_message = @msg, last_message_at = @ts, updated_at = @now WHERE id = @id";
            cmd.Parameters.AddWithValue("@msg", content.Length > 120 ? content[..120] : content);
            cmd.Parameters.AddWithValue("@ts", ts);
            cmd.Parameters.AddWithValue("@now", NowIso());
            cmd.Parameters.AddWithValue("@id", customerId);
            cmd.ExecuteNonQuery();
        }

        private void TouchGroupLastMessage(long groupId, string content, string ts, SqliteTransaction? tx = null)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE groups SET last_message = @msg, last_message_at = @ts, updated_at = @now WHERE id = @id";
            cmd.Parameters.AddWithValue("@msg", content.Length > 120 ? content[..120] : content);
            cmd.Parameters.AddWithValue("@ts", ts);
            cmd.Parameters.AddWithValue("@now", NowIso());
            cmd.Parameters.AddWithValue("@id", groupId);
            cmd.ExecuteNonQuery();
        }

        private static CustomerDto ReadCustomer(SqliteDataReader r) => new()
        {
            Id = r.GetInt64(0),
            OwnerWxid = SafeStr(r, 1),
            WechatRemark = SafeStr(r, 2),
            WechatName = SafeStr(r, 3),
            WechatAccount = SafeStr(r, 4),
            Gender = SafeStr(r, 5),
            AvatarUrl = SafeStr(r, 6),
            Description = SafeStr(r, 7),
            Tags = SafeStr(r, 8),
            FollowStatus = SafeStr(r, 9),
            LocalKey = SafeStr(r, 10),
            NativeId = SafeStr(r, 11),
            Note = SafeStr(r, 12),
            Region = SafeStr(r, 13),
            Phone = SafeStr(r, 14),
            Signature = SafeStr(r, 15),
            Source = SafeStr(r, 16),
            AddedDate = SafeStr(r, 17),
            LastMessage = SafeStr(r, 18),
            LastMessageAt = SafeStr(r, 19),
            CreatedAt = SafeStr(r, 20),
            UpdatedAt = SafeStr(r, 21)
        };

        private static GroupDto ReadGroup(SqliteDataReader r) => new()
        {
            Id = r.GetInt64(0),
            OwnerWxid = SafeStr(r, 1),
            GroupName = SafeStr(r, 2),
            GroupKey = SafeStr(r, 3),
            MyNickname = SafeStr(r, 4),
            AvatarUrl = SafeStr(r, 5),
            MemberCount = r.GetInt32(6),
            MembersText = SafeStr(r, 7),
            Announcement = SafeStr(r, 8),
            Note = SafeStr(r, 9),
            AutoReplyEnabled = r.GetInt32(10) != 0,
            WelcomeEnabled = r.GetInt32(11) != 0,
            WelcomeTemplate = SafeStr(r, 12),
            LastMessage = SafeStr(r, 13),
            LastMessageAt = SafeStr(r, 14),
            CreatedAt = SafeStr(r, 15),
            UpdatedAt = SafeStr(r, 16)
        };

        private static GroupMemberDto ReadGroupMember(SqliteDataReader r) => new()
        {
            Id = r.GetInt64(0),
            GroupId = r.GetInt64(1),
            LocalKey = SafeStr(r, 2),
            NativeId = SafeStr(r, 3),
            GroupNickname = SafeStr(r, 4),
            WechatName = SafeStr(r, 5),
            WechatRemark = SafeStr(r, 6),
            WechatAccount = SafeStr(r, 7),
            Gender = SafeStr(r, 8),
            AvatarUrl = SafeStr(r, 9),
            Region = SafeStr(r, 10),
            Phone = SafeStr(r, 11),
            Signature = SafeStr(r, 12),
            Source = SafeStr(r, 13),
            Role = SafeStr(r, 14),
            Note = SafeStr(r, 15)
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_dbLock)
            {
                try { _conn.Close(); } catch { }
                try { _conn.Dispose(); } catch { }
            }
        }
    }
}
