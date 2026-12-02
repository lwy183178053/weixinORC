using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Client.Services.WeChat4Db;
using Client.Services.WeComDb;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace ClientE2E.Tests.Helpers;

public sealed class WeChat4DbFixture : IDisposable
{
    public string RootDir { get; }
    public string DecryptedDir { get; }
    public string AccountDir { get; }
    public string SelfWxid { get; }

    private readonly string _contactDbPath;
    private readonly string _sessionDbPath;
    private readonly List<string> _msgDbPaths = [];
    private readonly string _mediaDbPath;
    private readonly Dictionary<string, long> _name2IdMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _cacheDirsToCleanup = [];
    private long _nextLocalId = 100;
    private long _nextSortSeq = 1000;

    public WeChat4DbFixture(string baseTempDir, string selfWxid = "wxid_self_agent")
    {
        SelfWxid = selfWxid;
        RootDir = Path.Combine(baseTempDir, "wx4_" + Guid.NewGuid().ToString("N"));
        AccountDir = Path.Combine(RootDir, selfWxid);
        DecryptedDir = Path.Combine(AccountDir, "db_storage");
        Directory.CreateDirectory(DecryptedDir);
        Directory.CreateDirectory(AccountDir);

        _contactDbPath = Path.Combine(DecryptedDir, "contact.db");
        _sessionDbPath = Path.Combine(DecryptedDir, "session.db");
        _mediaDbPath = Path.Combine(DecryptedDir, "media_0.db");

        InitContactDb();
        InitSessionDb();
        AddMessageShard(0);
        InitMediaDb();
    }

    private static SqliteConnection OpenRw(string path)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        return conn;
    }

    private void InitContactDb()
    {
        using var conn = OpenRw(_contactDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE contact (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                username TEXT UNIQUE,
                alias TEXT DEFAULT '',
                nick_name TEXT DEFAULT '',
                remark TEXT DEFAULT '',
                description TEXT DEFAULT '',
                big_head_url TEXT DEFAULT '',
                small_head_url TEXT DEFAULT '',
                verify_flag INTEGER DEFAULT 0,
                local_type INTEGER DEFAULT 1,
                label_id_list TEXT DEFAULT '',
                extra_buffer BLOB
            );
            CREATE TABLE chat_room (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                username TEXT UNIQUE,
                owner TEXT DEFAULT '',
                ext_buffer BLOB,
                announcement_ TEXT DEFAULT '',
                nick_name TEXT DEFAULT '',
                remark TEXT DEFAULT '',
                name TEXT DEFAULT ''
            );
            CREATE TABLE chatroom_member (
                room_id INTEGER,
                member_id INTEGER
            );";
        cmd.ExecuteNonQuery();

        AddContact(SelfWxid, "我", "", isGroup: false);
    }

    private void InitSessionDb()
    {
        using var conn = OpenRw(_sessionDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE SessionTable (
                username TEXT PRIMARY KEY,
                summary TEXT DEFAULT '',
                draft TEXT DEFAULT '',
                unread_count INTEGER DEFAULT 0,
                unread_first_msg_srv_id INTEGER DEFAULT 0,
                is_hidden INTEGER DEFAULT 0,
                last_timestamp INTEGER DEFAULT 0,
                sort_timestamp INTEGER DEFAULT 0,
                last_msg_local_id INTEGER DEFAULT 0,
                is_top INTEGER DEFAULT 0
            );";
        cmd.ExecuteNonQuery();
    }

    public void AddMessageShard(int shardIndex)
    {
        while (_msgDbPaths.Count <= shardIndex)
        {
            int idx = _msgDbPaths.Count;
            string path = Path.Combine(DecryptedDir, $"message_{idx}.db");
            using var conn = OpenRw(path);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE Name2Id (
                    user_name TEXT UNIQUE
                );";
            cmd.ExecuteNonQuery();
            _msgDbPaths.Add(path);
        }
    }

    private void InitMediaDb()
    {
        using var conn = OpenRw(_mediaDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE Name2Id (
                user_name TEXT UNIQUE
            );
            CREATE TABLE VoiceInfo (
                chat_name_id INTEGER,
                svr_id INTEGER,
                create_time INTEGER,
                voice_data BLOB
            );";
        cmd.ExecuteNonQuery();
    }

    public long AddContact(string username, string nickName, string remark = "", bool isGroup = false)
    {
        using var conn = OpenRw(_contactDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT OR REPLACE INTO contact (username, nick_name, remark, local_type)
            VALUES (@u, @n, @r, @lt);
            SELECT id FROM contact WHERE username = @u;";
        cmd.Parameters.AddWithValue("@u", username);
        cmd.Parameters.AddWithValue("@n", nickName);
        cmd.Parameters.AddWithValue("@r", remark);
        cmd.Parameters.AddWithValue("@lt", isGroup ? 2 : 1);
        long id = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);

        if (isGroup)
        {
            using var gCmd = conn.CreateCommand();
            gCmd.CommandText = @"
                INSERT OR REPLACE INTO chat_room (username, owner, nick_name, remark, name)
                VALUES (@u, @owner, @n, @r, @n);";
            gCmd.Parameters.AddWithValue("@u", username);
            gCmd.Parameters.AddWithValue("@owner", SelfWxid);
            gCmd.Parameters.AddWithValue("@n", nickName);
            gCmd.Parameters.AddWithValue("@r", remark);
            gCmd.ExecuteNonQuery();
        }
        return id;
    }

    public void AddSession(string username, string summary = "", long lastTs = 0, bool isPinned = false)
    {
        using var conn = OpenRw(_sessionDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT OR REPLACE INTO SessionTable (username, summary, last_timestamp, sort_timestamp, is_top)
            VALUES (@u, @s, @ts, @sts, @top);";
        cmd.Parameters.AddWithValue("@u", username);
        cmd.Parameters.AddWithValue("@s", summary);
        cmd.Parameters.AddWithValue("@ts", lastTs);
        cmd.Parameters.AddWithValue("@sts", isPinned ? 4_200_000_000L : lastTs);
        cmd.Parameters.AddWithValue("@top", isPinned ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    private long EnsureName2Id(SqliteConnection conn, string username)
    {
        using var sel = conn.CreateCommand();
        sel.CommandText = "SELECT rowid FROM Name2Id WHERE user_name = @u LIMIT 1";
        sel.Parameters.AddWithValue("@u", username);
        object? existing = sel.ExecuteScalar();
        if (existing is long l) return l;

        using var ins = conn.CreateCommand();
        ins.CommandText = "INSERT INTO Name2Id (user_name) VALUES (@u); SELECT last_insert_rowid();";
        ins.Parameters.AddWithValue("@u", username);
        long rowid = Convert.ToInt64(ins.ExecuteScalar() ?? 0L);
        _name2IdMap[username] = rowid;
        return rowid;
    }

    private static void EnsureMsgTable(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            CREATE TABLE IF NOT EXISTS ""{tableName}"" (
                local_id INTEGER PRIMARY KEY,
                server_id INTEGER DEFAULT 0,
                local_type INTEGER DEFAULT 1,
                sort_seq INTEGER DEFAULT 0,
                real_sender_id INTEGER DEFAULT 0,
                create_time INTEGER DEFAULT 0,
                message_content TEXT,
                compress_content BLOB,
                packed_info_data BLOB,
                source TEXT
            );";
        cmd.ExecuteNonQuery();
    }

    public long InsertMessage(
        string sessionUsername,
        string senderWxid,
        string content,
        long localType = 1,
        long serverId = 0,
        long? localId = null,
        long? sortSeq = null,
        long? createTime = null,
        int shardIndex = 0,
        bool zstdCompress = false,
        string? sourceXml = null,
        byte[]? packedInfo = null)
    {
        AddMessageShard(shardIndex);
        string table = WeChat4Reader.MsgTableFor(sessionUsername);
        long lid = localId ?? (++_nextLocalId);
        long seq = sortSeq ?? (++_nextSortSeq);
        long ts = createTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        using var conn = OpenRw(_msgDbPaths[shardIndex]);
        EnsureMsgTable(conn, table);
        long senderId = EnsureName2Id(conn, senderWxid);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            INSERT INTO ""{table}""
                (local_id, server_id, local_type, sort_seq, real_sender_id, create_time, message_content, compress_content, packed_info_data, source)
            VALUES
                (@lid, @sid, @lt, @seq, @rsid, @ct, @mc, @cc, @pi, @src);";
        cmd.Parameters.AddWithValue("@lid", lid);
        cmd.Parameters.AddWithValue("@sid", serverId);
        cmd.Parameters.AddWithValue("@lt", localType);
        cmd.Parameters.AddWithValue("@seq", seq);
        cmd.Parameters.AddWithValue("@rsid", senderId);
        cmd.Parameters.AddWithValue("@ct", ts);

        if (zstdCompress)
        {
            using var comp = new Compressor();
            byte[] compressed = comp.Wrap(Encoding.UTF8.GetBytes(content)).ToArray();
            cmd.Parameters.AddWithValue("@mc", DBNull.Value);
            cmd.Parameters.AddWithValue("@cc", compressed);
        }
        else
        {
            cmd.Parameters.AddWithValue("@mc", content);
            cmd.Parameters.AddWithValue("@cc", DBNull.Value);
        }

        cmd.Parameters.AddWithValue("@pi", packedInfo is null ? DBNull.Value : packedInfo);
        cmd.Parameters.AddWithValue("@src", sourceXml is null ? DBNull.Value : sourceXml);
        cmd.ExecuteNonQuery();
        return lid;
    }

    public void UpdateMessageServerId(
        string sessionUsername,
        long localId,
        long newServerId,
        int shardIndex = 0,
        long? newCreateTime = null,
        long? newSortSeq = null)
    {
        string table = WeChat4Reader.MsgTableFor(sessionUsername);
        using var conn = OpenRw(_msgDbPaths[shardIndex]);
        using var cmd = conn.CreateCommand();
        var setClauses = new List<string> { "server_id = @sid" };
        cmd.Parameters.AddWithValue("@sid", newServerId);
        if (newCreateTime.HasValue)
        {
            setClauses.Add("create_time = @ct");
            cmd.Parameters.AddWithValue("@ct", newCreateTime.Value);
        }
        if (newSortSeq.HasValue)
        {
            setClauses.Add("sort_seq = @seq");
            cmd.Parameters.AddWithValue("@seq", newSortSeq.Value);
        }
        cmd.CommandText = $@"UPDATE ""{table}"" SET {string.Join(", ", setClauses)} WHERE local_id = @lid";
        cmd.Parameters.AddWithValue("@lid", localId);
        int rows = cmd.ExecuteNonQuery();
        if (rows != 1)
        {
            throw new InvalidOperationException($"Expected 1 row updated for {table} local_id={localId}, got {rows}");
        }
    }

    public long InsertImageMessage(
        string sessionUsername,
        string senderWxid,
        string md5Hex,
        byte[]? imageBytes = null,
        long serverId = 0,
        long? localId = null,
        long? sortSeq = null,
        long? createTime = null,
        int shardIndex = 0)
    {
        string cleanMd5 = md5Hex.Trim().ToLowerInvariant();
        string xml = $"<msg><img md5=\"{cleanMd5}\" length=\"{imageBytes?.Length ?? 1024}\" /></msg>";
        byte[] packed = BuildPackedInfoWithMd5(cleanMd5);
        long lid = InsertMessage(
            sessionUsername,
            senderWxid,
            xml,
            localType: 3,
            serverId: serverId,
            localId: localId,
            sortSeq: sortSeq,
            createTime: createTime,
            shardIndex: shardIndex,
            packedInfo: packed);

        if (imageBytes is { Length: > 0 })
        {
            string sessionHash = WeChat4Reader.MsgTableFor(sessionUsername)[4..];
            string attachDir = Path.Combine(AccountDir, "msg", "attach", sessionHash, "2026-12", "Img");
            Directory.CreateDirectory(attachDir);
            File.WriteAllBytes(Path.Combine(attachDir, $"{cleanMd5}.dat"), imageBytes);
        }
        return lid;
    }

    public long InsertFileMessage(
        string sessionUsername,
        string senderWxid,
        string fileName,
        long fileSize = 2048,
        byte[]? fileBytes = null,
        long serverId = 0,
        long? localId = null,
        long? sortSeq = null,
        long? createTime = null,
        int shardIndex = 0,
        string monthFolder = "2026-12")
    {
        string escName = System.Security.SecurityElement.Escape(fileName) ?? fileName;
        string xml = $"<msg><appmsg appid=\"\" sdkver=\"0\"><title>{escName}</title><type>6</type><appattach><totallen>{fileSize}</totallen><filename>{escName}</filename></appattach></appmsg></msg>";
        long lid = InsertMessage(
            sessionUsername,
            senderWxid,
            xml,
            localType: 49,
            serverId: serverId,
            localId: localId,
            sortSeq: sortSeq,
            createTime: createTime,
            shardIndex: shardIndex);

        if (fileBytes is { Length: > 0 })
        {
            string fileDir = Path.Combine(AccountDir, "msg", "file", monthFolder);
            Directory.CreateDirectory(fileDir);
            File.WriteAllBytes(Path.Combine(fileDir, Path.GetFileName(fileName)), fileBytes);
        }
        return lid;
    }

    public long InsertVideoMessage(
        string sessionUsername,
        string senderWxid,
        string md5Hex,
        int playLengthSeconds = 5,
        byte[]? coverBytes = null,
        byte[]? mp4Bytes = null,
        long serverId = 0,
        long? localId = null,
        long? sortSeq = null,
        long? createTime = null,
        int shardIndex = 0)
    {
        string cleanMd5 = md5Hex.Trim().ToLowerInvariant();
        string xml = $"<msg><videomsg md5=\"{cleanMd5}\" playlength=\"{playLengthSeconds}\" length=\"{mp4Bytes?.Length ?? 4096}\" /></msg>";
        byte[] packed = BuildPackedInfoWithMd5(cleanMd5);
        long lid = InsertMessage(
            sessionUsername,
            senderWxid,
            xml,
            localType: 43,
            serverId: serverId,
            localId: localId,
            sortSeq: sortSeq,
            createTime: createTime,
            shardIndex: shardIndex,
            packedInfo: packed);

        if (coverBytes is { Length: > 0 } || mp4Bytes is { Length: > 0 })
        {
            string videoDir = Path.Combine(AccountDir, "msg", "video", "2026-12");
            Directory.CreateDirectory(videoDir);
            if (coverBytes is { Length: > 0 })
            {
                File.WriteAllBytes(Path.Combine(videoDir, $"{cleanMd5}.jpg"), coverBytes);
            }
            if (mp4Bytes is { Length: > 0 })
            {
                File.WriteAllBytes(Path.Combine(videoDir, $"{cleanMd5}.mp4"), mp4Bytes);
            }
        }
        return lid;
    }

    private static byte[] BuildPackedInfoWithMd5(string md5Hex)
    {
        byte[] raw = Encoding.UTF8.GetBytes(md5Hex);
        using var ms = new MemoryStream();
        ms.WriteByte((1 << 3) | 2);
        ms.WriteByte((byte)raw.Length);
        ms.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    public void InsertVoiceInfo(string sessionUsername, long svrId, byte[] silkBytes, long? createTime = null)
    {
        using var conn = OpenRw(_mediaDbPath);
        long chatNameId;
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = "SELECT rowid FROM Name2Id WHERE user_name = @u LIMIT 1";
            sel.Parameters.AddWithValue("@u", sessionUsername);
            object? obj = sel.ExecuteScalar();
            if (obj is long l) chatNameId = l;
            else
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO Name2Id (user_name) VALUES (@u); SELECT last_insert_rowid();";
                ins.Parameters.AddWithValue("@u", sessionUsername);
                chatNameId = Convert.ToInt64(ins.ExecuteScalar() ?? 0L);
            }
        }

        using var vCmd = conn.CreateCommand();
        vCmd.CommandText = "INSERT INTO VoiceInfo (chat_name_id, svr_id, create_time, voice_data) VALUES (@cid, @sid, @ct, @data)";
        vCmd.Parameters.AddWithValue("@cid", chatNameId);
        vCmd.Parameters.AddWithValue("@sid", svrId);
        vCmd.Parameters.AddWithValue("@ct", createTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        vCmd.Parameters.AddWithValue("@data", silkBytes);
        vCmd.ExecuteNonQuery();
    }

    public WeChat4Reader OpenReader()
    {
        SqliteConnection.ClearAllPools();
        var asm = typeof(WeChat4Reader).Assembly;
        var bridgeType = asm.GetType("Client.Services.OcrFrameRuntimeBridge", throwOnError: true)!;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        string? cacheDir = bridgeType.GetMethod("GetCacheDirectory", flags)!.Invoke(null, [AccountDir, false]) as string;
        if (!string.IsNullOrWhiteSpace(cacheDir) && !_cacheDirsToCleanup.Contains(cacheDir, StringComparer.OrdinalIgnoreCase))
        {
            _cacheDirsToCleanup.Add(cacheDir);
        }

        var reqType = asm.GetType("Client.Services.Wx4SyncReq", throwOnError: true)!;
        object req = Activator.CreateInstance(reqType)!;
        reqType.GetProperty("AccountDir")!.SetValue(req, AccountDir);
        reqType.GetProperty("Mode")!.SetValue(req, 0);

        object? syncResp = bridgeType.GetMethod("Wx4Sync", flags)!.Invoke(null, [req, CancellationToken.None]);
        if (syncResp is null)
        {
            throw new InvalidOperationException("Wx4Sync returned null.");
        }
        bool ok = (bool)syncResp.GetType().GetProperty("Ok")!.GetValue(syncResp)!;
        if (!ok)
        {
            string detail = syncResp.GetType().GetProperty("Detail")?.GetValue(syncResp)?.ToString() ?? string.Empty;
            string error = syncResp.GetType().GetProperty("Error")?.GetValue(syncResp)?.ToString() ?? string.Empty;
            throw new InvalidOperationException($"Wx4Sync failed for {AccountDir}: {detail} {error}");
        }

        return new WeChat4Reader(AccountDir, SelfWxid);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (string dir in _cacheDirsToCleanup)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch { }
        }
        try
        {
            if (Directory.Exists(RootDir))
            {
                Directory.Delete(RootDir, recursive: true);
            }
        }
        catch
        {
            // ignore transient SQLite handle release delay
        }
    }
}

public sealed class WeComDbFixture : IDisposable
{
    public string RootDir { get; }
    public string DecryptedDir { get; }
    public string AccountDir { get; }
    public string CacheDir { get; }
    public string AccountId { get; }
    public string CorpId { get; }

    private readonly string _companyDbPath;
    private readonly string _userDbPath;
    private readonly string _sessionDbPath;
    private readonly string _messageDbPath;
    private long _nextMessageId = 1000;
    private long _nextSeq = 5000;

    public WeComDbFixture(string baseTempDir, string accountId = "16888500001234", string corpId = "19703250000001")
    {
        AccountId = accountId;
        CorpId = corpId;
        RootDir = Path.Combine(baseTempDir, "wecom_" + Guid.NewGuid().ToString("N"));
        DecryptedDir = Path.Combine(RootDir, "decrypted");
        AccountDir = Path.Combine(RootDir, accountId);
        CacheDir = Path.Combine(RootDir, "cache");
        Directory.CreateDirectory(DecryptedDir);
        Directory.CreateDirectory(AccountDir);
        Directory.CreateDirectory(CacheDir);

        _companyDbPath = Path.Combine(DecryptedDir, "company.db");
        _userDbPath = Path.Combine(DecryptedDir, "user.db");
        _sessionDbPath = Path.Combine(DecryptedDir, "session.db");
        _messageDbPath = Path.Combine(DecryptedDir, "message.db");

        InitSchemas();
    }

    private static SqliteConnection OpenRw(string path)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        return conn;
    }

    private void InitSchemas()
    {
        using (var cConn = OpenRw(_companyDbPath))
        using (var cmd = cConn.CreateCommand())
        {
            cmd.CommandText = @"
                CREATE TABLE external_company_table_v2 (
                    corpany_id TEXT PRIMARY KEY,
                    name TEXT DEFAULT '',
                    short_name TEXT DEFAULT '',
                    logo TEXT DEFAULT ''
                );
                INSERT INTO external_company_table_v2 (corpany_id, name, short_name, logo)
                VALUES (@cid, '智美测试企微公司', '智美企微', '');";
            cmd.Parameters.AddWithValue("@cid", CorpId);
            cmd.ExecuteNonQuery();
        }

        using (var uConn = OpenRw(_userDbPath))
        using (var cmd = uConn.CreateCommand())
        {
            cmd.CommandText = @"
                CREATE TABLE external_user_ids (value TEXT PRIMARY KEY);
                CREATE TABLE user_table (
                    id TEXT PRIMARY KEY,
                    name TEXT DEFAULT '',
                    english_name TEXT DEFAULT '',
                    real_name TEXT DEFAULT '',
                    account TEXT DEFAULT '',
                    mobile TEXT DEFAULT '',
                    phone TEXT DEFAULT '',
                    email TEXT DEFAULT '',
                    avator_url TEXT DEFAULT '',
                    corp_id TEXT DEFAULT '',
                    external_corp_name TEXT DEFAULT '',
                    position TEXT DEFAULT '',
                    unionid TEXT DEFAULT '',
                    gender INTEGER DEFAULT 0
                );
                INSERT INTO user_table (id, name, real_name, corp_id)
                VALUES (@self, '企微客服', '企微客服', @cid);";
            cmd.Parameters.AddWithValue("@self", AccountId);
            cmd.Parameters.AddWithValue("@cid", CorpId);
            cmd.ExecuteNonQuery();
        }

        using (var sConn = OpenRw(_sessionDbPath))
        using (var cmd = sConn.CreateCommand())
        {
            cmd.CommandText = @"
                CREATE TABLE conversation_table (
                    id TEXT PRIMARY KEY,
                    name TEXT DEFAULT '',
                    roomname_remark TEXT DEFAULT '',
                    create_user_id TEXT DEFAULT '',
                    notice_content TEXT DEFAULT '',
                    room_welcome_message TEXT DEFAULT '',
                    personal_room_avatar_url TEXT DEFAULT '',
                    is_sticked INTEGER DEFAULT 0,
                    customer_room_type INTEGER DEFAULT 0,
                    personal_room_type INTEGER DEFAULT 0,
                    flag INTEGER DEFAULT 0,
                    ex_owner TEXT DEFAULT '',
                    external_admin_switch INTEGER DEFAULT 0,
                    create_time INTEGER DEFAULT 0,
                    last_message_time INTEGER DEFAULT 0
                );
                CREATE TABLE conversation_user_table (
                    conversation_id TEXT,
                    user_id TEXT,
                    nick_name TEXT DEFAULT '',
                    is_admin INTEGER DEFAULT 0,
                    join_time INTEGER DEFAULT 0
                );";
            cmd.ExecuteNonQuery();
        }

        using (var mConn = OpenRw(_messageDbPath))
        using (var cmd = mConn.CreateCommand())
        {
            cmd.CommandText = @"
                CREATE TABLE message_table (
                    message_id INTEGER PRIMARY KEY,
                    server_id INTEGER DEFAULT 0,
                    sequence INTEGER DEFAULT 0,
                    sender_id TEXT DEFAULT '',
                    conversation_id TEXT DEFAULT '',
                    content_type INTEGER DEFAULT 0,
                    send_time INTEGER DEFAULT 0,
                    content BLOB,
                    extra_content BLOB
                );";
            cmd.ExecuteNonQuery();
        }
    }

    public string AddExternalCustomer(string userId, string name)
    {
        using (var uConn = OpenRw(_userDbPath))
        using (var cmd = uConn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT OR REPLACE INTO external_user_ids (value) VALUES (@id);
                INSERT OR REPLACE INTO user_table (id, name, real_name, corp_id)
                VALUES (@id, @name, @name, 'ext_corp_1');";
            cmd.Parameters.AddWithValue("@id", userId);
            cmd.Parameters.AddWithValue("@name", name);
            cmd.ExecuteNonQuery();
        }

        string convId = $"S:{AccountId}_{userId}";
        using (var sConn = OpenRw(_sessionDbPath))
        using (var cmd = sConn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT OR REPLACE INTO conversation_table (id, name, create_time, last_message_time)
                VALUES (@cid, @name, @ts, @ts);";
            cmd.Parameters.AddWithValue("@cid", convId);
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        return convId;
    }

    public long InsertTextMessage(string conversationId, string senderId, string text, long serverId = 0, long? sendTime = null)
    {
        long mid = ++_nextMessageId;
        long seq = ++_nextSeq;
        long ts = sendTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] pb = EncodeRichTextProtobuf(text);

        using var mConn = OpenRw(_messageDbPath);
        using var cmd = mConn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO message_table (message_id, server_id, sequence, sender_id, conversation_id, content_type, send_time, content)
            VALUES (@mid, @sid, @seq, @sender, @cid, 0, @ts, @blob);";
        cmd.Parameters.AddWithValue("@mid", mid);
        cmd.Parameters.AddWithValue("@sid", serverId);
        cmd.Parameters.AddWithValue("@seq", seq);
        cmd.Parameters.AddWithValue("@sender", senderId);
        cmd.Parameters.AddWithValue("@cid", conversationId);
        cmd.Parameters.AddWithValue("@ts", ts);
        cmd.Parameters.AddWithValue("@blob", pb);
        cmd.ExecuteNonQuery();
        return mid;
    }

    public long InsertImageMessage(
        string conversationId,
        string senderId,
        string fileName,
        long serverId = 0,
        long fileSize = 1024,
        long? sendTime = null)
    {
        long mid = ++_nextMessageId;
        long seq = ++_nextSeq;
        long ts = sendTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] pb = EncodeImageMediaProtobuf(fileName, fileSize);

        using var mConn = OpenRw(_messageDbPath);
        using var cmd = mConn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO message_table (message_id, server_id, sequence, sender_id, conversation_id, content_type, send_time, content)
            VALUES (@mid, @sid, @seq, @sender, @cid, 14, @ts, @blob);";
        cmd.Parameters.AddWithValue("@mid", mid);
        cmd.Parameters.AddWithValue("@sid", serverId);
        cmd.Parameters.AddWithValue("@seq", seq);
        cmd.Parameters.AddWithValue("@sender", senderId);
        cmd.Parameters.AddWithValue("@cid", conversationId);
        cmd.Parameters.AddWithValue("@ts", ts);
        cmd.Parameters.AddWithValue("@blob", pb);
        cmd.ExecuteNonQuery();
        return mid;
    }

    public static byte[] EncodeImageMediaProtobuf(string fileName, long fileSize = 1024)
    {
        using var ms = new MemoryStream();
        WriteBytesField(ms, 1, Encoding.UTF8.GetBytes("cdn_" + fileName));
        WriteBytesField(ms, 2, Encoding.UTF8.GetBytes(fileName));
        WriteVarintField(ms, 4, (ulong)Math.Max(1, fileSize));
        return ms.ToArray();
    }

    public static byte[] EncodeRichTextProtobuf(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        // Inner nested text: f1 = utf8
        byte[] innerText = WrapField(1, utf8);
        // Segment: f1(varint=0), f2=innerText
        using var segMs = new MemoryStream();
        WriteVarintField(segMs, 1, 0);
        WriteBytesField(segMs, 2, innerText);
        // Outer: f1 = segment
        return WrapField(1, segMs.ToArray());
    }

    private static byte[] WrapField(int fieldNo, byte[] payload)
    {
        using var ms = new MemoryStream();
        WriteBytesField(ms, fieldNo, payload);
        return ms.ToArray();
    }

    private static void WriteBytesField(Stream s, int fieldNo, byte[] payload)
    {
        WriteVarint(s, (ulong)((fieldNo << 3) | 2));
        WriteVarint(s, (ulong)payload.Length);
        s.Write(payload, 0, payload.Length);
    }

    private static void WriteVarintField(Stream s, int fieldNo, ulong val)
    {
        WriteVarint(s, (ulong)((fieldNo << 3) | 0));
        WriteVarint(s, val);
    }

    private static void WriteVarint(Stream s, ulong val)
    {
        while (val >= 0x80)
        {
            s.WriteByte((byte)((val & 0x7F) | 0x80));
            val >>= 7;
        }
        s.WriteByte((byte)val);
    }

    public WeComReader OpenReader()
    {
        SqliteConnection.ClearAllPools();
        var asm = typeof(WeComReader).Assembly;
        var bridgeType = asm.GetType("Client.Services.OcrFrameRuntimeBridge", throwOnError: true)!;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        var acctReqType = asm.GetType("Client.Services.WeComSyncAcctReq", throwOnError: true)!;
        object acctReq = Activator.CreateInstance(acctReqType)!;
        acctReqType.GetProperty("AccountId")!.SetValue(acctReq, AccountId);
        acctReqType.GetProperty("DataDir")!.SetValue(acctReq, DecryptedDir);
        acctReqType.GetProperty("CacheDir")!.SetValue(acctReq, CacheDir);

        var syncReqType = asm.GetType("Client.Services.WeComSyncReq", throwOnError: true)!;
        object syncReq = Activator.CreateInstance(syncReqType)!;
        var accountsList = (System.Collections.IList)syncReqType.GetProperty("Accounts")!.GetValue(syncReq)!;
        accountsList.Add(acctReq);
        syncReqType.GetProperty("UseKeyCache")!.SetValue(syncReq, false);
        syncReqType.GetProperty("IncludeSnapshot")!.SetValue(syncReq, true);
        syncReqType.GetProperty("RawKey16Base64")!.SetValue(syncReq, Convert.ToBase64String(new byte[16]));

        object? syncResp = bridgeType.GetMethod("WeComSync", flags)!.Invoke(null, [syncReq, CancellationToken.None]);
        if (syncResp is null)
        {
            throw new InvalidOperationException("WeComSync returned null.");
        }
        bool ok = (bool)syncResp.GetType().GetProperty("Ok")!.GetValue(syncResp)!;
        var results = (System.Collections.IList)syncResp.GetType().GetProperty("Results")!.GetValue(syncResp)!;
        if (!ok || results.Count == 0)
        {
            string err = syncResp.GetType().GetProperty("Error")?.GetValue(syncResp)?.ToString() ?? string.Empty;
            throw new InvalidOperationException($"WeComSync failed for {AccountId}: {err}");
        }

        object acctResp = results[0]!;
        bool acctOk = (bool)acctResp.GetType().GetProperty("Ok")!.GetValue(acctResp)!;
        if (!acctOk)
        {
            string detail = acctResp.GetType().GetProperty("Detail")?.GetValue(acctResp)?.ToString() ?? string.Empty;
            throw new InvalidOperationException($"WeComSync account failed for {AccountId}: {detail}");
        }

        var ctor = typeof(WeComReader).GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            [acctResp.GetType(), typeof(string), typeof(string), typeof(string)],
            null) ?? throw new MissingMethodException("WeComReader(WeComSyncAcctResp, string, string, string) not found.");

        return (WeComReader)ctor.Invoke([acctResp, AccountId, AccountDir, DecryptedDir]);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(RootDir))
            {
                Directory.Delete(RootDir, recursive: true);
            }
        }
        catch
        {
            // ignore
        }
    }
}
