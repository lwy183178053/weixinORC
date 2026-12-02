using System.Security.Cryptography;
using System.Text.Json;
using Client.Models;

namespace Client.Services
{
    /// <summary>
    /// Thread-safe, crash-safe JSON + content-addressed media file store for 100% standalone
    /// local operation without any external database server dependency.
    /// </summary>
    public sealed class LocalWorkbenchStore : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = false,
            PropertyNameCaseInsensitive = true,
        };

        private readonly ReaderWriterLockSlim _rwLock = new(LockRecursionPolicy.NoRecursion);
        private StoreSnapshot _state;
        private volatile bool _disposed;

        public string DataRootDir { get; }
        public string DatabasePath { get; }
        public string MediaRootDir { get; }
        private string BackupPath => DatabasePath + ".bak";

        public LocalWorkbenchStore() : this(null) { }

        public LocalWorkbenchStore(string? dataRootDir)
        {
            DataRootDir = string.IsNullOrWhiteSpace(dataRootDir)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ZhimeiAiWeChat",
                    "LocalWorkbench")
                : dataRootDir;

            Directory.CreateDirectory(DataRootDir);
            DatabasePath = Path.Combine(DataRootDir, "workbench.json");
            MediaRootDir = Path.Combine(DataRootDir, "media");
            Directory.CreateDirectory(MediaRootDir);

            _state = LoadOrRecoverState();
        }

        private StoreSnapshot LoadOrRecoverState()
        {
            var loaded = TryReadStateFile(DatabasePath);
            if (loaded is null && File.Exists(BackupPath))
            {
                loaded = TryReadStateFile(BackupPath);
                if (loaded is not null)
                {
                    try
                    {
                        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(loaded, JsonOptions);
                        WriteAtomicBytes(DatabasePath, BackupPath, bytes);
                    }
                    catch { }
                }
            }

            loaded ??= new StoreSnapshot();
            NormalizeSnapshotCounters(loaded);
            return loaded;
        }

        private static StoreSnapshot? TryReadStateFile(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                byte[] raw = File.ReadAllBytes(path);
                if (raw.Length == 0) return null;
                return JsonSerializer.Deserialize<StoreSnapshot>(raw, JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        private static void NormalizeSnapshotCounters(StoreSnapshot s)
        {
            s.Customers ??= [];
            s.CustomerMessages ??= [];
            s.Groups ??= [];
            s.GroupMembers ??= [];
            s.GroupMessages ??= [];
            s.WeChatAccounts ??= [];
            s.WeComVoiceTranscripts ??= [];

            s.NextCustomerId = Math.Max(s.NextCustomerId, (s.Customers.Count > 0 ? s.Customers.Max(static x => x.Id) : 0) + 1);
            s.NextCustomerMessageId = Math.Max(s.NextCustomerMessageId, (s.CustomerMessages.Count > 0 ? s.CustomerMessages.Max(static x => x.Id) : 0) + 1);
            s.NextGroupId = Math.Max(s.NextGroupId, (s.Groups.Count > 0 ? s.Groups.Max(static x => x.Id) : 0) + 1);
            s.NextGroupMemberId = Math.Max(s.NextGroupMemberId, (s.GroupMembers.Count > 0 ? s.GroupMembers.Max(static x => x.Id) : 0) + 1);
            s.NextGroupMessageId = Math.Max(s.NextGroupMessageId, (s.GroupMessages.Count > 0 ? s.GroupMessages.Max(static x => x.Id) : 0) + 1);
            s.NextWeChatAccountId = Math.Max(s.NextWeChatAccountId, (s.WeChatAccounts.Count > 0 ? s.WeChatAccounts.Max(static x => x.Id) : 0) + 1);
        }

        private void PersistUnlocked()
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(_state, JsonOptions);
            WriteAtomicBytes(DatabasePath, BackupPath, payload);
        }

        private static void WriteAtomicBytes(string targetPath, string backupPath, byte[] payload)
        {
            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            string tmpPath = targetPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                using (var fs = new FileStream(
                    tmpPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 65536,
                    FileOptions.WriteThrough))
                {
                    fs.Write(payload);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(targetPath))
                {
                    try
                    {
                        File.Replace(tmpPath, targetPath, backupPath, ignoreMetadataErrors: true);
                    }
                    catch (IOException)
                    {
                        try { File.Copy(targetPath, backupPath, overwrite: true); } catch { }
                        File.Move(tmpPath, targetPath, overwrite: true);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        try { File.Copy(targetPath, backupPath, overwrite: true); } catch { }
                        File.Move(tmpPath, targetPath, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tmpPath, targetPath, overwrite: true);
                }
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }

        // ---- Local media persistence (content-addressed SHA256 files) ----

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
                string tmpPath = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(bytes);
                        fs.Flush(flushToDisk: true);
                    }
                    File.Move(tmpPath, fullPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(fullPath)) { }
                catch (UnauthorizedAccessException) when (File.Exists(fullPath)) { }
                finally
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                }
            }
            return $"/local-media/{category}/{fileName}";
        }

        public string? TryResolveMediaFilePath(string? mediaUrl)
        {
            if (string.IsNullOrWhiteSpace(mediaUrl)) return null;
            string clean = mediaUrl.Trim();
            if (!clean.StartsWith("/local-media/", StringComparison.OrdinalIgnoreCase)) return null;
            string rel = clean["/local-media/".Length..].Replace('/', Path.DirectorySeparatorChar);
            try
            {
                string mediaRootFull = Path.GetFullPath(MediaRootDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string candidate = Path.GetFullPath(Path.Combine(mediaRootFull, rel));
                if (!candidate.StartsWith(mediaRootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return null;
                return File.Exists(candidate) ? candidate : null;
            }
            catch { return null; }
        }

        public byte[]? TryReadMediaBytes(string? mediaUrl)
        {
            string? path = TryResolveMediaFilePath(mediaUrl);
            if (path is null) return null;
            try { return File.ReadAllBytes(path); } catch { return null; }
        }

        private static string DetectMediaExtension(string category, byte[] bytes)
        {
            if (category.Contains("audio", StringComparison.OrdinalIgnoreCase)) return ".wav";
            if (category.Contains("video", StringComparison.OrdinalIgnoreCase)) return ".mp4";
            if (bytes.Length >= 12)
            {
                if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
                if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return ".gif";
                if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46)
                {
                    if (bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return ".webp";
                    if (bytes[8] == 0x57 && bytes[9] == 0x41 && bytes[10] == 0x56 && bytes[11] == 0x45) return ".wav";
                }
                if (bytes[0] == 0xFF && bytes[1] == 0xD8) return ".jpg";
            }
            return ".jpg";
        }

        // ---- Customers & Messages ----

        public CustomerListResponse ListCustomers(int limit = 100, long cursor = 0)
        {
            int safeLimit = Math.Clamp(limit, 1, 1000);
            _rwLock.EnterReadLock();
            try
            {
                var query = cursor > 0
                    ? _state.Customers.Where(c => c.Id < cursor)
                    : _state.Customers;

                var items = query
                    .OrderByDescending(static c => c.Id)
                    .Take(safeLimit + 1)
                    .Select(CloneCustomer)
                    .ToList();

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new CustomerListResponse { Items = items, NextCursor = nextCursor };
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public CustomerDto? GetCustomer(long id)
        {
            _rwLock.EnterReadLock();
            try
            {
                var match = _state.Customers.FirstOrDefault(c => c.Id == id);
                return match is not null ? CloneCustomer(match) : null;
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public bool DeleteCustomer(long id)
        {
            _rwLock.EnterWriteLock();
            try
            {
                int removed = _state.Customers.RemoveAll(c => c.Id == id);
                if (removed <= 0) return false;
                _state.CustomerMessages.RemoveAll(m => m.CustomerId == id);
                PersistUnlocked();
                return true;
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public CustomerDto? SetCustomerAvatar(long id, string avatarUrl)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var c = _state.Customers.FirstOrDefault(x => x.Id == id);
                if (c is null) return null;
                c.AvatarUrl = avatarUrl ?? string.Empty;
                c.UpdatedAt = NowIso();
                PersistUnlocked();
                return CloneCustomer(c);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public MessageListResponse ListCustomerMessages(long customerId, int limit = 100, long cursor = 0)
        {
            int safeLimit = Math.Clamp(limit, 1, 1000);
            _rwLock.EnterReadLock();
            try
            {
                var query = _state.CustomerMessages.Where(m => m.CustomerId == customerId);
                if (cursor > 0) query = query.Where(m => m.Id < cursor);

                var items = query
                    .OrderByDescending(static m => m.Id)
                    .Take(safeLimit + 1)
                    .Select(ToMessageDto)
                    .ToList();

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new MessageListResponse { Items = items, NextCursor = nextCursor };
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public MessageDto? UpdateCustomerMessage(long customerId, long messageId, string direction, string content, string imageUrl)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var msg = _state.CustomerMessages.FirstOrDefault(m => m.Id == messageId && m.CustomerId == customerId);
                if (msg is null) return null;

                msg.Direction = direction ?? "incoming";
                msg.Content = content ?? string.Empty;
                msg.ImageUrl = imageUrl ?? string.Empty;

                long latestId = _state.CustomerMessages
                    .Where(m => m.CustomerId == customerId)
                    .Select(static m => m.Id)
                    .DefaultIfEmpty(0)
                    .Max();
                if (latestId == messageId)
                {
                    var cust = _state.Customers.FirstOrDefault(c => c.Id == customerId);
                    if (cust is not null)
                    {
                        cust.LastMessage = TruncatePreview(content ?? string.Empty, 120);
                        cust.UpdatedAt = NowIso();
                    }
                }

                PersistUnlocked();
                return ToMessageDto(msg);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public MessageDto? UpdateCustomerMessageContent(long customerId, long messageId, string content)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var msg = _state.CustomerMessages.FirstOrDefault(m => m.Id == messageId && m.CustomerId == customerId);
                if (msg is null) return null;

                msg.Content = content ?? string.Empty;

                long latestId = _state.CustomerMessages
                    .Where(m => m.CustomerId == customerId)
                    .Select(static m => m.Id)
                    .DefaultIfEmpty(0)
                    .Max();
                if (latestId == messageId)
                {
                    var cust = _state.Customers.FirstOrDefault(c => c.Id == customerId);
                    if (cust is not null)
                    {
                        cust.LastMessage = TruncatePreview(content ?? string.Empty, 120);
                        cust.UpdatedAt = NowIso();
                    }
                }

                PersistUnlocked();
                return ToMessageDto(msg);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        // ---- Groups, Members & Messages ----

        public GroupListResponse ListGroups(int limit = 100, long cursor = 0)
        {
            int safeLimit = Math.Clamp(limit, 1, 1000);
            _rwLock.EnterReadLock();
            try
            {
                var query = cursor > 0
                    ? _state.Groups.Where(g => g.Id < cursor)
                    : _state.Groups;

                var items = query
                    .OrderByDescending(static g => g.Id)
                    .Take(safeLimit + 1)
                    .Select(CloneGroup)
                    .ToList();

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new GroupListResponse { Items = items, NextCursor = nextCursor };
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public GroupDto? GetGroup(long id)
        {
            _rwLock.EnterReadLock();
            try
            {
                var match = _state.Groups.FirstOrDefault(g => g.Id == id);
                return match is not null ? CloneGroup(match) : null;
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public GroupDto? SetGroupAvatar(long id, string avatarUrl)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var g = _state.Groups.FirstOrDefault(x => x.Id == id);
                if (g is null) return null;
                g.AvatarUrl = avatarUrl ?? string.Empty;
                g.UpdatedAt = NowIso();
                PersistUnlocked();
                return CloneGroup(g);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public bool DeleteGroup(long id)
        {
            _rwLock.EnterWriteLock();
            try
            {
                int removed = _state.Groups.RemoveAll(g => g.Id == id);
                if (removed <= 0) return false;
                _state.GroupMembers.RemoveAll(m => m.GroupId == id);
                _state.GroupMessages.RemoveAll(m => m.GroupId == id);
                PersistUnlocked();
                return true;
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public GroupMemberListResponse ListGroupMembers(long groupId, int limit = 100, long cursor = 0)
        {
            int safeLimit = Math.Clamp(limit, 1, 2000);
            _rwLock.EnterReadLock();
            try
            {
                var query = _state.GroupMembers.Where(m => m.GroupId == groupId);
                if (cursor > 0) query = query.Where(m => m.Id > cursor);

                var items = query
                    .OrderBy(static m => m.Id)
                    .Take(safeLimit + 1)
                    .Select(CloneGroupMember)
                    .ToList();

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new GroupMemberListResponse { Items = items, NextCursor = nextCursor };
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public GroupMemberDto? SetGroupMemberAvatar(long groupId, long memberId, string avatarUrl)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var member = _state.GroupMembers.FirstOrDefault(m => m.Id == memberId && m.GroupId == groupId);
                if (member is null) return null;
                member.AvatarUrl = avatarUrl ?? string.Empty;
                member.UpdatedAt = NowIso();
                PersistUnlocked();
                return CloneGroupMember(member);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public GroupMessageListResponse ListGroupMessages(long groupId, int limit = 100, long cursor = 0)
        {
            int safeLimit = Math.Clamp(limit, 1, 1000);
            _rwLock.EnterReadLock();
            try
            {
                var query = _state.GroupMessages.Where(m => m.GroupId == groupId);
                if (cursor > 0) query = query.Where(m => m.Id < cursor);

                var items = query
                    .OrderByDescending(static m => m.Id)
                    .Take(safeLimit + 1)
                    .Select(ToGroupMessageDto)
                    .ToList();

                long nextCursor = 0;
                if (items.Count > safeLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = items[^1].Id;
                }
                return new GroupMessageListResponse { Items = items, NextCursor = nextCursor };
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public GroupMessageDto? UpdateGroupMessage(long groupId, long messageId, string senderName, string direction, string content, string imageUrl)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var msg = _state.GroupMessages.FirstOrDefault(m => m.Id == messageId && m.GroupId == groupId);
                if (msg is null) return null;

                msg.SenderName = senderName ?? string.Empty;
                msg.Direction = direction ?? "incoming";
                msg.Content = content ?? string.Empty;
                msg.ImageUrl = imageUrl ?? string.Empty;

                long latestId = _state.GroupMessages
                    .Where(m => m.GroupId == groupId)
                    .Select(static m => m.Id)
                    .DefaultIfEmpty(0)
                    .Max();
                if (latestId == messageId)
                {
                    var grp = _state.Groups.FirstOrDefault(g => g.Id == groupId);
                    if (grp is not null)
                    {
                        grp.LastMessage = TruncatePreview(content ?? string.Empty, 120);
                        grp.UpdatedAt = NowIso();
                    }
                }

                PersistUnlocked();
                return ToGroupMessageDto(msg);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public GroupMessageDto? UpdateGroupMessageContent(long groupId, long messageId, string content)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var msg = _state.GroupMessages.FirstOrDefault(m => m.Id == messageId && m.GroupId == groupId);
                if (msg is null) return null;

                msg.Content = content ?? string.Empty;

                long latestId = _state.GroupMessages
                    .Where(m => m.GroupId == groupId)
                    .Select(static m => m.Id)
                    .DefaultIfEmpty(0)
                    .Max();
                if (latestId == messageId)
                {
                    var grp = _state.Groups.FirstOrDefault(g => g.Id == groupId);
                    if (grp is not null)
                    {
                        grp.LastMessage = TruncatePreview(content ?? string.Empty, 120);
                        grp.UpdatedAt = NowIso();
                    }
                }

                PersistUnlocked();
                return ToGroupMessageDto(msg);
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public void SaveWeComVoiceTranscript(string accountId, string conversationId, long messageId, string content)
        {
            if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(conversationId) || messageId <= 0)
            {
                return;
            }
            _rwLock.EnterWriteLock();
            try
            {
                var existing = _state.WeComVoiceTranscripts.FirstOrDefault(v =>
                    string.Equals(v.AccountId, accountId, StringComparison.Ordinal) &&
                    string.Equals(v.ConversationId, conversationId, StringComparison.Ordinal) &&
                    v.MessageId == messageId);
                string now = NowIso();
                if (existing is not null)
                {
                    existing.Content = content ?? string.Empty;
                    existing.UpdatedAt = now;
                }
                else
                {
                    _state.WeComVoiceTranscripts.Add(new WeComVoiceTranscriptRecord
                    {
                        AccountId = accountId,
                        ConversationId = conversationId,
                        MessageId = messageId,
                        Content = content ?? string.Empty,
                        UpdatedAt = now,
                    });
                }
                PersistUnlocked();
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public Dictionary<long, string> LoadWeComVoiceTranscripts(string accountId, string conversationId)
        {
            var result = new Dictionary<long, string>();
            if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(conversationId))
            {
                return result;
            }
            _rwLock.EnterReadLock();
            try
            {
                foreach (var item in _state.WeComVoiceTranscripts)
                {
                    if (string.Equals(item.AccountId, accountId, StringComparison.Ordinal) &&
                        string.Equals(item.ConversationId, conversationId, StringComparison.Ordinal))
                    {
                        result[item.MessageId] = item.Content;
                    }
                }
                return result;
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        // ---- WeChat Accounts ----

        public List<WeChatAccountDto> ListWeChatAccounts()
        {
            _rwLock.EnterReadLock();
            try
            {
                return _state.WeChatAccounts
                    .OrderBy(static a => string.Equals(a.Status, "online", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenByDescending(static a => a.UpdatedAt, StringComparer.Ordinal)
                    .Select(a =>
                    {
                        var dto = CloneWeChatAccount(a);
                        dto.CustomerCount = _state.Customers.Count(c => string.Equals(c.OwnerWxid, a.WechatId, StringComparison.Ordinal));
                        dto.GroupCount = _state.Groups.Count(g => string.Equals(g.OwnerWxid, a.WechatId, StringComparison.Ordinal));
                        return dto;
                    })
                    .ToList();
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public WeChatAccountDto UpsertWeChatAccount(
            string accountType, string wechatId, string nickname, string status, string alias, string region, string signature)
        {
            _rwLock.EnterWriteLock();
            try
            {
                string now = NowIso();
                string type = string.IsNullOrWhiteSpace(accountType) ? "personal" : accountType;
                string wid = wechatId ?? string.Empty;
                if (string.Equals(status, "online", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var other in _state.WeChatAccounts)
                    {
                        if (string.Equals(other.AccountType, type, StringComparison.Ordinal))
                        {
                            other.Status = "offline";
                        }
                    }
                }

                var acc = _state.WeChatAccounts.FirstOrDefault(a =>
                    string.Equals(a.AccountType, type, StringComparison.Ordinal) &&
                    string.Equals(a.WechatId, wid, StringComparison.Ordinal));

                if (acc is null)
                {
                    acc = new WeChatAccountDto
                    {
                        Id = _state.NextWeChatAccountId++,
                        AccountType = type,
                        WechatId = wid,
                        Nickname = nickname ?? string.Empty,
                        Status = status ?? "offline",
                        Alias = alias ?? string.Empty,
                        Region = region ?? string.Empty,
                        Signature = signature ?? string.Empty,
                        LastHeartbeatAt = now,
                        CreatedAt = now,
                        UpdatedAt = now,
                    };
                    _state.WeChatAccounts.Add(acc);
                }
                else
                {
                    acc.Nickname = FirstNonEmpty(nickname, acc.Nickname);
                    acc.Status = string.IsNullOrWhiteSpace(status) ? acc.Status : status;
                    acc.Alias = FirstNonEmpty(alias, acc.Alias);
                    acc.Region = FirstNonEmpty(region, acc.Region);
                    acc.Signature = FirstNonEmpty(signature, acc.Signature);
                    acc.LastHeartbeatAt = now;
                    acc.UpdatedAt = now;
                }

                PersistUnlocked();
                var dto = CloneWeChatAccount(acc);
                dto.CustomerCount = _state.Customers.Count(c => string.Equals(c.OwnerWxid, acc.WechatId, StringComparison.Ordinal));
                dto.GroupCount = _state.Groups.Count(g => string.Equals(g.OwnerWxid, acc.WechatId, StringComparison.Ordinal));
                return dto;
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public WeChatAccountDto? SetWeChatAccountAvatar(long accountId, string avatarUrl)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var acc = _state.WeChatAccounts.FirstOrDefault(a => a.Id == accountId);
                if (acc is null) return null;
                acc.AvatarUrl = avatarUrl ?? string.Empty;
                acc.UpdatedAt = NowIso();
                PersistUnlocked();
                var dto = CloneWeChatAccount(acc);
                dto.CustomerCount = _state.Customers.Count(c => string.Equals(c.OwnerWxid, acc.WechatId, StringComparison.Ordinal));
                dto.GroupCount = _state.Groups.Count(g => string.Equals(g.OwnerWxid, acc.WechatId, StringComparison.Ordinal));
                return dto;
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        // ---- Batch Sync Upserts ----

        public WeChatSyncCustomersResponse SyncWeChatCustomers(List<WeChatSyncCustomerPayload> items, string defaultOwnerWxid)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var resp = new WeChatSyncCustomersResponse();
                string now = NowIso();
                foreach (var it in items)
                {
                    string owner = !string.IsNullOrWhiteSpace(it.OwnerWxid) ? it.OwnerWxid : (defaultOwnerWxid ?? string.Empty);
                    CustomerDto? existing = null;
                    if (!string.IsNullOrWhiteSpace(it.NativeId))
                    {
                        existing = _state.Customers.FirstOrDefault(c =>
                            string.Equals(c.OwnerWxid, owner, StringComparison.Ordinal) &&
                            string.Equals(c.NativeId, it.NativeId, StringComparison.Ordinal));
                    }
                    if (existing is null && !string.IsNullOrWhiteSpace(it.LocalKey))
                    {
                        existing = _state.Customers.FirstOrDefault(c =>
                            string.Equals(c.OwnerWxid, owner, StringComparison.Ordinal) &&
                            string.Equals(c.LocalKey, it.LocalKey, StringComparison.Ordinal));
                    }

                    bool created = false;
                    if (existing is null)
                    {
                        created = true;
                        existing = new CustomerDto
                        {
                            Id = _state.NextCustomerId++,
                            OwnerWxid = owner,
                            NativeId = it.NativeId ?? string.Empty,
                            LocalKey = it.LocalKey ?? string.Empty,
                            WechatRemark = it.WechatRemark ?? string.Empty,
                            WechatName = it.WechatName ?? string.Empty,
                            WechatAccount = it.WechatAccount ?? string.Empty,
                            Gender = it.Gender ?? string.Empty,
                            Description = it.Description ?? string.Empty,
                            Tags = it.Tags ?? string.Empty,
                            FollowStatus = "active",
                            Region = it.Region ?? string.Empty,
                            Phone = it.Phone ?? string.Empty,
                            Signature = it.Signature ?? string.Empty,
                            Source = it.Source ?? string.Empty,
                            AddedDate = it.AddedDate ?? string.Empty,
                            CreatedAt = now,
                            UpdatedAt = now,
                        };
                        _state.Customers.Add(existing);
                        resp.Created++;
                    }
                    else
                    {
                        existing.NativeId = FirstNonEmpty(it.NativeId, existing.NativeId);
                        existing.LocalKey = FirstNonEmpty(it.LocalKey, existing.LocalKey);
                        existing.WechatRemark = FirstNonEmpty(it.WechatRemark, existing.WechatRemark);
                        existing.WechatName = FirstNonEmpty(it.WechatName, existing.WechatName);
                        existing.WechatAccount = FirstNonEmpty(it.WechatAccount, existing.WechatAccount);
                        existing.Gender = FirstNonEmpty(it.Gender, existing.Gender);
                        existing.Description = FirstNonEmpty(it.Description, existing.Description);
                        existing.Tags = FirstNonEmpty(it.Tags, existing.Tags);
                        existing.Region = FirstNonEmpty(it.Region, existing.Region);
                        existing.Phone = FirstNonEmpty(it.Phone, existing.Phone);
                        existing.Signature = FirstNonEmpty(it.Signature, existing.Signature);
                        existing.Source = FirstNonEmpty(it.Source, existing.Source);
                        existing.AddedDate = FirstNonEmpty(it.AddedDate, existing.AddedDate);
                        existing.UpdatedAt = now;
                        resp.Updated++;
                    }

                    resp.Items.Add(new WeChatSyncCustomerResultDto
                    {
                        NativeId = !string.IsNullOrEmpty(existing.NativeId) ? existing.NativeId : (it.NativeId ?? string.Empty),
                        Id = existing.Id,
                        Created = created,
                        AvatarUrl = existing.AvatarUrl,
                    });
                }

                PersistUnlocked();
                return resp;
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public WeChatSyncGroupsResponse SyncWeChatGroups(List<WeChatSyncGroupPayload> items, string defaultOwnerWxid)
        {
            _rwLock.EnterWriteLock();
            try
            {
                var resp = new WeChatSyncGroupsResponse();
                string now = NowIso();
                foreach (var it in items)
                {
                    string owner = !string.IsNullOrWhiteSpace(it.OwnerWxid) ? it.OwnerWxid : (defaultOwnerWxid ?? string.Empty);
                    var grp = !string.IsNullOrWhiteSpace(it.GroupKey)
                        ? _state.Groups.FirstOrDefault(g =>
                            string.Equals(g.OwnerWxid, owner, StringComparison.Ordinal) &&
                            string.Equals(g.GroupKey, it.GroupKey, StringComparison.Ordinal))
                        : null;

                    int memberCount = Math.Max(it.MemberCount, it.Members.Count);
                    bool grpCreated = false;
                    if (grp is null)
                    {
                        grpCreated = true;
                        grp = new GroupDto
                        {
                            Id = _state.NextGroupId++,
                            OwnerWxid = owner,
                            GroupKey = it.GroupKey ?? string.Empty,
                            GroupName = it.GroupName ?? string.Empty,
                            MyNickname = it.MyNickname ?? string.Empty,
                            MemberCount = memberCount,
                            MembersText = it.MembersText ?? string.Empty,
                            Announcement = it.Announcement ?? string.Empty,
                            CreatedAt = now,
                            UpdatedAt = now,
                        };
                        _state.Groups.Add(grp);
                        resp.Created++;
                    }
                    else
                    {
                        grp.GroupName = FirstNonEmpty(it.GroupName, grp.GroupName);
                        grp.MyNickname = FirstNonEmpty(it.MyNickname, grp.MyNickname);
                        grp.MemberCount = memberCount > 0 ? memberCount : grp.MemberCount;
                        grp.MembersText = FirstNonEmpty(it.MembersText, grp.MembersText);
                        grp.Announcement = FirstNonEmpty(it.Announcement, grp.Announcement);
                        grp.UpdatedAt = now;
                        resp.Updated++;
                    }

                    var grpResult = new WeChatSyncGroupResultDto
                    {
                        GroupKey = it.GroupKey ?? string.Empty,
                        Id = grp.Id,
                        Created = grpCreated,
                        AvatarUrl = grp.AvatarUrl,
                    };

                    foreach (var m in it.Members)
                    {
                        GroupMemberRecord? existingMember = null;
                        if (!string.IsNullOrWhiteSpace(m.NativeId))
                        {
                            existingMember = _state.GroupMembers.FirstOrDefault(x =>
                                x.GroupId == grp.Id &&
                                string.Equals(x.NativeId, m.NativeId, StringComparison.Ordinal));
                        }
                        if (existingMember is null && !string.IsNullOrWhiteSpace(m.LocalKey))
                        {
                            existingMember = _state.GroupMembers.FirstOrDefault(x =>
                                x.GroupId == grp.Id &&
                                string.Equals(x.LocalKey, m.LocalKey, StringComparison.Ordinal));
                        }

                        bool memCreated = false;
                        if (existingMember is null)
                        {
                            memCreated = true;
                            existingMember = new GroupMemberRecord
                            {
                                Id = _state.NextGroupMemberId++,
                                GroupId = grp.Id,
                                NativeId = m.NativeId ?? string.Empty,
                                LocalKey = m.LocalKey ?? string.Empty,
                                GroupNickname = m.GroupNickname ?? string.Empty,
                                WechatName = m.WechatName ?? string.Empty,
                                WechatRemark = m.WechatRemark ?? string.Empty,
                                WechatAccount = m.WechatAccount ?? string.Empty,
                                Gender = m.Gender ?? string.Empty,
                                Region = m.Region ?? string.Empty,
                                Signature = m.Signature ?? string.Empty,
                                Role = m.Role ?? string.Empty,
                                CreatedAt = now,
                                UpdatedAt = now,
                            };
                            _state.GroupMembers.Add(existingMember);
                        }
                        else
                        {
                            existingMember.NativeId = FirstNonEmpty(m.NativeId, existingMember.NativeId);
                            existingMember.LocalKey = FirstNonEmpty(m.LocalKey, existingMember.LocalKey);
                            existingMember.GroupNickname = FirstNonEmpty(m.GroupNickname, existingMember.GroupNickname);
                            existingMember.WechatName = FirstNonEmpty(m.WechatName, existingMember.WechatName);
                            existingMember.WechatRemark = FirstNonEmpty(m.WechatRemark, existingMember.WechatRemark);
                            existingMember.WechatAccount = FirstNonEmpty(m.WechatAccount, existingMember.WechatAccount);
                            existingMember.Gender = FirstNonEmpty(m.Gender, existingMember.Gender);
                            existingMember.Region = FirstNonEmpty(m.Region, existingMember.Region);
                            existingMember.Signature = FirstNonEmpty(m.Signature, existingMember.Signature);
                            existingMember.Role = FirstNonEmpty(m.Role, existingMember.Role);
                            existingMember.UpdatedAt = now;
                        }

                        grpResult.Members.Add(new WeChatSyncGroupMemberResultDto
                        {
                            NativeId = !string.IsNullOrEmpty(existingMember.NativeId) ? existingMember.NativeId : (m.NativeId ?? string.Empty),
                            Id = existingMember.Id,
                            Created = memCreated,
                            AvatarUrl = existingMember.AvatarUrl,
                        });
                    }

                    resp.Items.Add(grpResult);
                }

                PersistUnlocked();
                return resp;
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public WeChatSyncMessagesResponse SyncCustomerMessages(long customerId, List<WeChatSyncMessagePayload> items)
        {
            _rwLock.EnterWriteLock();
            try
            {
                int inserted = 0, skipped = 0;
                string latestContent = string.Empty, latestAt = string.Empty;

                HashSet<string>? existingExtIds = null;
                foreach (var it in items)
                {
                    string extId = it.ExternalId ?? string.Empty;
                    if (!string.IsNullOrEmpty(extId))
                    {
                        existingExtIds ??= _state.CustomerMessages
                            .Where(m => m.CustomerId == customerId && !string.IsNullOrEmpty(m.ExternalId))
                            .Select(static m => m.ExternalId)
                            .ToHashSet(StringComparer.Ordinal);
                        if (!existingExtIds.Add(extId))
                        {
                            skipped++;
                            continue;
                        }
                    }

                    string sentAt = string.IsNullOrWhiteSpace(it.SentAt) ? NowIso() : it.SentAt;
                    _state.CustomerMessages.Add(new CustomerMessageRecord
                    {
                        Id = _state.NextCustomerMessageId++,
                        CustomerId = customerId,
                        ExternalId = extId,
                        Direction = it.Direction ?? "incoming",
                        Content = it.Content ?? string.Empty,
                        ImageUrl = it.ImageUrl ?? string.Empty,
                        AudioUrl = it.AudioUrl ?? string.Empty,
                        VideoUrl = it.VideoUrl ?? string.Empty,
                        SentAt = sentAt,
                    });
                    inserted++;

                    if (string.CompareOrdinal(sentAt, latestAt) >= 0)
                    {
                        latestAt = sentAt;
                        latestContent = !string.IsNullOrWhiteSpace(it.Content)
                            ? it.Content
                            : !string.IsNullOrEmpty(it.ImageUrl) ? "[图片]"
                            : !string.IsNullOrEmpty(it.AudioUrl) ? "[语音]"
                            : !string.IsNullOrEmpty(it.VideoUrl) ? "[视频]" : string.Empty;
                    }
                }

                if (inserted > 0 && !string.IsNullOrEmpty(latestAt))
                {
                    var cust = _state.Customers.FirstOrDefault(c => c.Id == customerId);
                    if (cust is not null &&
                        (string.IsNullOrEmpty(cust.LastMessageAt) || string.CompareOrdinal(latestAt, cust.LastMessageAt) >= 0))
                    {
                        cust.LastMessage = TruncatePreview(latestContent, 120);
                        cust.LastMessageAt = latestAt;
                        cust.UpdatedAt = NowIso();
                    }
                }

                PersistUnlocked();
                return new WeChatSyncMessagesResponse { Inserted = inserted, Skipped = skipped };
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public WeChatSyncMessagesResponse SyncGroupMessages(long groupId, List<WeChatSyncMessagePayload> items)
        {
            _rwLock.EnterWriteLock();
            try
            {
                int inserted = 0, skipped = 0;
                string latestContent = string.Empty, latestAt = string.Empty;

                HashSet<string>? existingExtIds = null;
                foreach (var it in items)
                {
                    string extId = it.ExternalId ?? string.Empty;
                    if (!string.IsNullOrEmpty(extId))
                    {
                        existingExtIds ??= _state.GroupMessages
                            .Where(m => m.GroupId == groupId && !string.IsNullOrEmpty(m.ExternalId))
                            .Select(static m => m.ExternalId)
                            .ToHashSet(StringComparer.Ordinal);
                        if (!existingExtIds.Add(extId))
                        {
                            skipped++;
                            continue;
                        }
                    }

                    string sentAt = string.IsNullOrWhiteSpace(it.SentAt) ? NowIso() : it.SentAt;
                    _state.GroupMessages.Add(new GroupMessageRecord
                    {
                        Id = _state.NextGroupMessageId++,
                        GroupId = groupId,
                        ExternalId = extId,
                        SenderName = it.SenderName ?? string.Empty,
                        Direction = it.Direction ?? "incoming",
                        Content = it.Content ?? string.Empty,
                        ImageUrl = it.ImageUrl ?? string.Empty,
                        AudioUrl = it.AudioUrl ?? string.Empty,
                        VideoUrl = it.VideoUrl ?? string.Empty,
                        SentAt = sentAt,
                    });
                    inserted++;

                    if (string.CompareOrdinal(sentAt, latestAt) >= 0)
                    {
                        latestAt = sentAt;
                        latestContent = !string.IsNullOrWhiteSpace(it.Content)
                            ? it.Content
                            : !string.IsNullOrEmpty(it.ImageUrl) ? "[图片]"
                            : !string.IsNullOrEmpty(it.AudioUrl) ? "[语音]"
                            : !string.IsNullOrEmpty(it.VideoUrl) ? "[视频]" : string.Empty;
                    }
                }

                if (inserted > 0 && !string.IsNullOrEmpty(latestAt))
                {
                    var grp = _state.Groups.FirstOrDefault(g => g.Id == groupId);
                    if (grp is not null &&
                        (string.IsNullOrEmpty(grp.LastMessageAt) || string.CompareOrdinal(latestAt, grp.LastMessageAt) >= 0))
                    {
                        grp.LastMessage = TruncatePreview(latestContent, 120);
                        grp.LastMessageAt = latestAt;
                        grp.UpdatedAt = NowIso();
                    }
                }

                PersistUnlocked();
                return new WeChatSyncMessagesResponse { Inserted = inserted, Skipped = skipped };
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        public WeChatExistingIdsResponse CheckExistingMessageIds(string scope, long targetId, List<string> externalIds)
        {
            var found = new List<string>();
            if (externalIds is null || externalIds.Count == 0)
            {
                return new WeChatExistingIdsResponse { ExistingIds = found };
            }

            _rwLock.EnterReadLock();
            try
            {
                bool isGroup = string.Equals(scope, "group", StringComparison.OrdinalIgnoreCase);
                var existingSet = isGroup
                    ? _state.GroupMessages
                        .Where(m => m.GroupId == targetId && !string.IsNullOrEmpty(m.ExternalId))
                        .Select(static m => m.ExternalId)
                        .ToHashSet(StringComparer.Ordinal)
                    : _state.CustomerMessages
                        .Where(m => m.CustomerId == targetId && !string.IsNullOrEmpty(m.ExternalId))
                        .Select(static m => m.ExternalId)
                        .ToHashSet(StringComparer.Ordinal);

                foreach (var ext in externalIds.Where(static s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal))
                {
                    if (existingSet.Contains(ext))
                    {
                        found.Add(ext);
                    }
                }
                return new WeChatExistingIdsResponse { ExistingIds = found };
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public (int Customers, int Groups, int CustomerMessages, int GroupMessages) GetWorkspaceCounts()
        {
            _rwLock.EnterReadLock();
            try
            {
                return (
                    _state.Customers.Count,
                    _state.Groups.Count,
                    _state.CustomerMessages.Count,
                    _state.GroupMessages.Count);
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        // ---- Helpers ----

        private static string NowIso() => DateTimeOffset.UtcNow.ToString("O");

        private static string FirstNonEmpty(string? a, string? b) =>
            !string.IsNullOrWhiteSpace(a) ? a : (b ?? string.Empty);

        private static string TruncatePreview(string text, int maxLen)
        {
            string clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length > maxLen ? clean[..(maxLen - 1)] + "…" : clean;
        }

        private static CustomerDto CloneCustomer(CustomerDto c) => new()
        {
            Id = c.Id,
            OwnerWxid = c.OwnerWxid,
            WechatRemark = c.WechatRemark,
            WechatName = c.WechatName,
            WechatAccount = c.WechatAccount,
            Gender = c.Gender,
            AvatarUrl = c.AvatarUrl,
            Description = c.Description,
            Tags = c.Tags,
            FollowStatus = c.FollowStatus,
            LocalKey = c.LocalKey,
            NativeId = c.NativeId,
            Note = c.Note,
            Region = c.Region,
            Phone = c.Phone,
            Signature = c.Signature,
            Source = c.Source,
            AddedDate = c.AddedDate,
            LastMessage = c.LastMessage,
            LastMessageAt = c.LastMessageAt,
            CreatedAt = c.CreatedAt,
            UpdatedAt = c.UpdatedAt,
        };

        private static MessageDto ToMessageDto(CustomerMessageRecord m) => new()
        {
            Id = m.Id,
            CustomerId = m.CustomerId,
            Direction = m.Direction,
            Content = m.Content,
            ImageUrl = m.ImageUrl,
            AudioUrl = m.AudioUrl,
            VideoUrl = m.VideoUrl,
            SentAt = m.SentAt,
        };

        private static GroupDto CloneGroup(GroupDto g) => new()
        {
            Id = g.Id,
            OwnerWxid = g.OwnerWxid,
            GroupName = g.GroupName,
            GroupKey = g.GroupKey,
            MyNickname = g.MyNickname,
            AvatarUrl = g.AvatarUrl,
            MemberCount = g.MemberCount,
            MembersText = g.MembersText,
            Announcement = g.Announcement,
            Note = g.Note,
            AutoReplyEnabled = g.AutoReplyEnabled,
            WelcomeEnabled = g.WelcomeEnabled,
            WelcomeTemplate = g.WelcomeTemplate,
            LastMessage = g.LastMessage,
            LastMessageAt = g.LastMessageAt,
            CreatedAt = g.CreatedAt,
            UpdatedAt = g.UpdatedAt,
        };

        private static GroupMemberDto CloneGroupMember(GroupMemberRecord m) => new()
        {
            Id = m.Id,
            GroupId = m.GroupId,
            LocalKey = m.LocalKey,
            NativeId = m.NativeId,
            GroupNickname = m.GroupNickname,
            WechatName = m.WechatName,
            WechatRemark = m.WechatRemark,
            WechatAccount = m.WechatAccount,
            Gender = m.Gender,
            AvatarUrl = m.AvatarUrl,
            Region = m.Region,
            Phone = m.Phone,
            Signature = m.Signature,
            Source = m.Source,
            Role = m.Role,
            Note = m.Note,
        };

        private static GroupMessageDto ToGroupMessageDto(GroupMessageRecord m) => new()
        {
            Id = m.Id,
            GroupId = m.GroupId,
            SenderName = m.SenderName,
            Direction = m.Direction,
            Content = m.Content,
            ImageUrl = m.ImageUrl,
            AudioUrl = m.AudioUrl,
            VideoUrl = m.VideoUrl,
            SentAt = m.SentAt,
        };

        private static WeChatAccountDto CloneWeChatAccount(WeChatAccountDto a) => new()
        {
            Id = a.Id,
            AccountType = a.AccountType,
            WechatId = a.WechatId,
            Alias = a.Alias,
            Nickname = a.Nickname,
            AvatarUrl = a.AvatarUrl,
            Region = a.Region,
            Signature = a.Signature,
            Status = a.Status,
            CustomerCount = a.CustomerCount,
            GroupCount = a.GroupCount,
            LastHeartbeatAt = a.LastHeartbeatAt,
            CreatedAt = a.CreatedAt,
            UpdatedAt = a.UpdatedAt,
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _rwLock.Dispose();
        }

        private sealed class StoreSnapshot
        {
            public long NextCustomerId { get; set; } = 1;
            public long NextCustomerMessageId { get; set; } = 1;
            public long NextGroupId { get; set; } = 1;
            public long NextGroupMemberId { get; set; } = 1;
            public long NextGroupMessageId { get; set; } = 1;
            public long NextWeChatAccountId { get; set; } = 1;

            public List<CustomerDto> Customers { get; set; } = [];
            public List<CustomerMessageRecord> CustomerMessages { get; set; } = [];
            public List<GroupDto> Groups { get; set; } = [];
            public List<GroupMemberRecord> GroupMembers { get; set; } = [];
            public List<GroupMessageRecord> GroupMessages { get; set; } = [];
            public List<WeChatAccountDto> WeChatAccounts { get; set; } = [];
            public List<WeComVoiceTranscriptRecord> WeComVoiceTranscripts { get; set; } = [];
        }

        private sealed class CustomerMessageRecord
        {
            public long Id { get; set; }
            public long CustomerId { get; set; }
            public string ExternalId { get; set; } = string.Empty;
            public string Direction { get; set; } = "incoming";
            public string Content { get; set; } = string.Empty;
            public string ImageUrl { get; set; } = string.Empty;
            public string AudioUrl { get; set; } = string.Empty;
            public string VideoUrl { get; set; } = string.Empty;
            public string SentAt { get; set; } = string.Empty;
        }

        private sealed class GroupMemberRecord
        {
            public long Id { get; set; }
            public long GroupId { get; set; }
            public string LocalKey { get; set; } = string.Empty;
            public string NativeId { get; set; } = string.Empty;
            public string GroupNickname { get; set; } = string.Empty;
            public string WechatName { get; set; } = string.Empty;
            public string WechatRemark { get; set; } = string.Empty;
            public string WechatAccount { get; set; } = string.Empty;
            public string Gender { get; set; } = string.Empty;
            public string AvatarUrl { get; set; } = string.Empty;
            public string Region { get; set; } = string.Empty;
            public string Phone { get; set; } = string.Empty;
            public string Signature { get; set; } = string.Empty;
            public string Source { get; set; } = string.Empty;
            public string Role { get; set; } = string.Empty;
            public string Note { get; set; } = string.Empty;
            public string CreatedAt { get; set; } = string.Empty;
            public string UpdatedAt { get; set; } = string.Empty;
        }

        private sealed class GroupMessageRecord
        {
            public long Id { get; set; }
            public long GroupId { get; set; }
            public string ExternalId { get; set; } = string.Empty;
            public string SenderName { get; set; } = string.Empty;
            public string Direction { get; set; } = "incoming";
            public string Content { get; set; } = string.Empty;
            public string ImageUrl { get; set; } = string.Empty;
            public string AudioUrl { get; set; } = string.Empty;
            public string VideoUrl { get; set; } = string.Empty;
            public string SentAt { get; set; } = string.Empty;
        }

        private sealed class WeComVoiceTranscriptRecord
        {
            public string AccountId { get; set; } = string.Empty;
            public string ConversationId { get; set; } = string.Empty;
            public long MessageId { get; set; }
            public string Content { get; set; } = string.Empty;
            public string UpdatedAt { get; set; } = string.Empty;
        }
    }
}
