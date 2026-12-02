using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Client.Services
{
    internal sealed class OcrBridgeRequest
    {
        public OcrBridgeRequest(
            string sourceDir,
            string cacheDir = "",
            string key = "",
            bool isEnterprise = false,
            string accountPath = "",
            byte mode = 0,
            bool useCache = true,
            int retries = 3,
            IReadOnlyCollection<string>? onlyRelPaths = null,
            bool probeLiveOnly = false)
        {
            SourceDir = sourceDir ?? string.Empty;
            CacheDir = cacheDir ?? string.Empty;
            Key = key ?? string.Empty;
            IsEnterprise = isEnterprise;
            AccountPath = accountPath ?? string.Empty;
            Mode = mode;
            UseCache = useCache;
            Retries = retries;
            OnlyRelPaths = onlyRelPaths;
            ProbeLiveOnly = probeLiveOnly;
        }

        public string SourceDir { get; }
        public string CacheDir { get; }
        public string Key { get; }
        public bool IsEnterprise { get; }
        public string AccountPath { get; }
        public byte Mode { get; }
        public bool UseCache { get; }
        public int Retries { get; }
        public IReadOnlyCollection<string>? OnlyRelPaths { get; }
        public bool ProbeLiveOnly { get; }
    }

    // ---- WeChat 4.x JSON IPC DTOs (0x40 - 0x48) ----

    internal sealed class Wx4DiscoverReq
    {
        public string CustomPath { get; init; } = string.Empty;
    }

    internal sealed class Wx4ProcDto
    {
        private string _name = string.Empty;

        public uint Pid { get; init; }
        public string Name { get => _name; init => _name = value ?? string.Empty; }
        public ulong WorkingSetMb { get; init; }
        public ulong MemoryKb { get; init; }
    }

    internal sealed class Wx4AccountDirDto
    {
        private string _accountDir = string.Empty;
        private string _dirName = string.Empty;
        private string _wxid = string.Empty;
        private string _displayName = string.Empty;
        private string _dataDir = string.Empty;

        public string AccountDir { get => _accountDir; init => _accountDir = value ?? string.Empty; }
        public string DirName { get => _dirName; init => _dirName = value ?? string.Empty; }
        public string Wxid { get => _wxid; init => _wxid = value ?? string.Empty; }
        public string DisplayName { get => _displayName; init => _displayName = value ?? string.Empty; }
        public string DataDir { get => _dataDir; init => _dataDir = value ?? string.Empty; }
        public long LastModifiedUnixMs { get; init; }
        public long LastModifiedTicks { get; init; }
        public bool IsRunning { get; init; }
    }

    internal sealed class Wx4DiscoverResp
    {
        private string _error = string.Empty;
        private List<Wx4ProcDto> _processes = [];
        private List<Wx4AccountDirDto> _accounts = [];

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public List<Wx4ProcDto> Processes { get => _processes; init => _processes = value ?? []; }
        public List<Wx4AccountDirDto> Accounts { get => _accounts; init => _accounts = value ?? []; }
    }

    internal sealed class Wx4CheckDeltaReq
    {
        public string AccountDir { get; init; } = string.Empty;
        public bool OnlyMessageShards { get; init; }
        public bool? IncludeWriteFingerprints { get; init; } = true;
        public Dictionary<string, string>? ShardTokens { get; init; }
    }

    internal sealed class Wx4CheckDeltaResp
    {
        private string _error = string.Empty;
        private List<string> _changedScopes = [];
        private string _dbFingerprint = string.Empty;
        private string _contactWriteFingerprint = string.Empty;
        private string _generalWriteFingerprint = string.Empty;
        private Dictionary<string, string> _keyPrefixes = new(StringComparer.OrdinalIgnoreCase);

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public bool AnyChanged { get; init; }
        public List<string> ChangedScopes { get => _changedScopes; init => _changedScopes = value ?? []; }
        public string DbFingerprint { get => _dbFingerprint; init => _dbFingerprint = value ?? string.Empty; }
        public string ContactWriteFingerprint { get => _contactWriteFingerprint; init => _contactWriteFingerprint = value ?? string.Empty; }
        public string GeneralWriteFingerprint { get => _generalWriteFingerprint; init => _generalWriteFingerprint = value ?? string.Empty; }
        public int MessageShardCount { get; init; }
        public Dictionary<string, string> KeyPrefixes
        {
            get => _keyPrefixes;
            init => _keyPrefixes = value is not null
                ? new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        public bool HasCachedKeys { get; init; }
    }

    internal sealed class Wx4SyncReq
    {
        public string AccountDir { get; init; } = string.Empty;
        public string ManualKeyHex { get; init; } = string.Empty;
        public int Mode { get; init; }
        public bool? UseKeyCache { get; init; } = true;
        public int Retries { get; init; } = 3;
        public List<string>? OnlyScopes { get; init; }
    }

    internal sealed class Wx4FailedScopeDto
    {
        private string _scope = string.Empty;
        private string _error = string.Empty;

        public string Scope { get => _scope; init => _scope = value ?? string.Empty; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
    }

    internal sealed class Wx4SyncResp
    {
        private string _error = string.Empty;
        private string _keySource = string.Empty;
        private string _detail = string.Empty;
        private string _cacheDir = string.Empty;
        private List<string> _changedScopes = [];
        private List<string> _updatedScopes = [];
        private List<string> _walPatchedScopes = [];
        private List<string> _reusedScopes = [];
        private List<Wx4FailedScopeDto> _failedScopes = [];
        private Dictionary<string, string> _keyPrefixes = new(StringComparer.OrdinalIgnoreCase);

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public bool KeyFound { get; init; }
        public string KeySource { get => _keySource; init => _keySource = value ?? string.Empty; }
        public string Detail { get => _detail; init => _detail = value ?? string.Empty; }
        public string CacheDir { get => _cacheDir; init => _cacheDir = value ?? string.Empty; }
        public List<string> ChangedScopes { get => _changedScopes; init => _changedScopes = value ?? []; }
        public List<string> UpdatedScopes { get => _updatedScopes; init => _updatedScopes = value ?? []; }
        public List<string> WalPatchedScopes { get => _walPatchedScopes; init => _walPatchedScopes = value ?? []; }
        public List<string> ReusedScopes { get => _reusedScopes; init => _reusedScopes = value ?? []; }
        public List<Wx4FailedScopeDto> FailedScopes { get => _failedScopes; init => _failedScopes = value ?? []; }
        public Dictionary<string, string> KeyPrefixes
        {
            get => _keyPrefixes;
            init => _keyPrefixes = value is not null
                ? new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        public Wx4ContactDto? SelfInfo { get; init; }
    }

    internal sealed class Wx4GetSnapshotReq
    {
        public string AccountDir { get; init; } = string.Empty;
        public bool? IncludeContacts { get; init; } = true;
        public bool? IncludeLabels { get; init; } = true;
        public bool? IncludeChatRooms { get; init; } = true;
        public bool? IncludeSessions { get; init; } = true;
    }

    internal sealed class Wx4LabelDto
    {
        private string _id = string.Empty;
        private string _name = string.Empty;

        public string Id { get => _id; init => _id = value ?? string.Empty; }
        public string Name { get => _name; init => _name = value ?? string.Empty; }
    }

    internal sealed class Wx4ContactDto
    {
        private string _username = string.Empty;
        private string _alias = string.Empty;
        private string _nickName = string.Empty;
        private string _remark = string.Empty;
        private string _displayName = string.Empty;
        private string _gender = string.Empty;
        private string _region = string.Empty;
        private string _signature = string.Empty;
        private string _description = string.Empty;
        private string _tags = string.Empty;
        private List<string> _tagList = [];
        private string _phone = string.Empty;
        private string _bigHeadUrl = string.Empty;
        private string _smallHeadUrl = string.Empty;
        private string _avatarUrl = string.Empty;
        private string _nativeIdKind = string.Empty;
        private string _lastMessageSummary = string.Empty;
        private string _draft = string.Empty;

        public string Username { get => _username; init => _username = value ?? string.Empty; }
        public string Alias { get => _alias; init => _alias = value ?? string.Empty; }
        public string NickName { get => _nickName; init => _nickName = value ?? string.Empty; }
        public string Remark { get => _remark; init => _remark = value ?? string.Empty; }
        public string DisplayName { get => _displayName; init => _displayName = value ?? string.Empty; }
        public string Gender { get => _gender; init => _gender = value ?? string.Empty; }
        public string Region { get => _region; init => _region = value ?? string.Empty; }
        public string Signature { get => _signature; init => _signature = value ?? string.Empty; }
        public string Description { get => _description; init => _description = value ?? string.Empty; }
        public string Tags { get => _tags; init => _tags = value ?? string.Empty; }
        public List<string> TagList { get => _tagList; init => _tagList = value ?? []; }
        public string Phone { get => _phone; init => _phone = value ?? string.Empty; }
        public string BigHeadUrl { get => _bigHeadUrl; init => _bigHeadUrl = value ?? string.Empty; }
        public string SmallHeadUrl { get => _smallHeadUrl; init => _smallHeadUrl = value ?? string.Empty; }
        public string AvatarUrl { get => _avatarUrl; init => _avatarUrl = value ?? string.Empty; }
        public int VerifyFlag { get; init; }
        public int LocalType { get; init; }
        public bool IsFriend { get; init; }
        public bool IsGroup { get; init; }
        public bool IsWeComContact { get; init; }
        public bool IsWeComGroup { get; init; }
        public bool IsOfficial { get; init; }
        public bool IsSystem { get; init; }
        public string NativeIdKind { get => _nativeIdKind; init => _nativeIdKind = value ?? string.Empty; }
        public bool HasMessages { get; init; }
        public int EstimatedMessageCount { get; init; }
        public string LastMessageSummary { get => _lastMessageSummary; init => _lastMessageSummary = value ?? string.Empty; }
        public long LastMessageTime { get; init; }
        public int UnreadCount { get; init; }
        public bool IsHidden { get; init; }
        public bool IsPinned { get; init; }
        public string Draft { get => _draft; init => _draft = value ?? string.Empty; }
    }

    internal sealed class Wx4GroupMemberDto
    {
        private string _username = string.Empty;
        private string _alias = string.Empty;
        private string _nickName = string.Empty;
        private string _remark = string.Empty;
        private string _groupNickname = string.Empty;
        private string _displayName = string.Empty;
        private string _gender = string.Empty;
        private string _region = string.Empty;
        private string _signature = string.Empty;
        private string _role = string.Empty;
        private string _avatarUrl = string.Empty;
        private string _nativeIdKind = string.Empty;

        public string Username { get => _username; init => _username = value ?? string.Empty; }
        public string Alias { get => _alias; init => _alias = value ?? string.Empty; }
        public string NickName { get => _nickName; init => _nickName = value ?? string.Empty; }
        public string Remark { get => _remark; init => _remark = value ?? string.Empty; }
        public string GroupNickname { get => _groupNickname; init => _groupNickname = value ?? string.Empty; }
        public string DisplayName { get => _displayName; init => _displayName = value ?? string.Empty; }
        public string Gender { get => _gender; init => _gender = value ?? string.Empty; }
        public string Region { get => _region; init => _region = value ?? string.Empty; }
        public string Signature { get => _signature; init => _signature = value ?? string.Empty; }
        public string Role { get => _role; init => _role = value ?? string.Empty; }
        public string AvatarUrl { get => _avatarUrl; init => _avatarUrl = value ?? string.Empty; }
        public bool IsFriend { get; init; }
        public bool IsWeComContact { get; init; }
        public string NativeIdKind { get => _nativeIdKind; init => _nativeIdKind = value ?? string.Empty; }
    }

    internal sealed class Wx4GroupDto
    {
        private string _username = string.Empty;
        private string _groupName = string.Empty;
        private string _myNickname = string.Empty;
        private string _announcement = string.Empty;
        private string _avatarUrl = string.Empty;
        private string _snapshotNote = string.Empty;
        private string _lastMessageSummary = string.Empty;
        private string _draft = string.Empty;
        private List<Wx4GroupMemberDto> _members = [];

        public string Username { get => _username; init => _username = value ?? string.Empty; }
        public string GroupName { get => _groupName; init => _groupName = value ?? string.Empty; }
        public string MyNickname { get => _myNickname; init => _myNickname = value ?? string.Empty; }
        public string Announcement { get => _announcement; init => _announcement = value ?? string.Empty; }
        public string AvatarUrl { get => _avatarUrl; init => _avatarUrl = value ?? string.Empty; }
        public int MemberCount { get; init; }
        public bool IsWeComGroup { get; init; }
        public bool HasWeComMembers { get; init; }
        public bool IsFullSnapshot { get; init; }
        public string SnapshotNote { get => _snapshotNote; init => _snapshotNote = value ?? string.Empty; }
        public bool HasMessages { get; init; }
        public int EstimatedMessageCount { get; init; }
        public string LastMessageSummary { get => _lastMessageSummary; init => _lastMessageSummary = value ?? string.Empty; }
        public long LastMessageTime { get; init; }
        public int UnreadCount { get; init; }
        public bool IsHidden { get; init; }
        public bool IsPinned { get; init; }
        public string Draft { get => _draft; init => _draft = value ?? string.Empty; }
        public List<Wx4GroupMemberDto> Members { get => _members; init => _members = value ?? []; }
    }

    internal sealed class Wx4SessionDto
    {
        private string _username = string.Empty;
        private string _draft = string.Empty;
        private string _summary = string.Empty;

        public string Username { get => _username; init => _username = value ?? string.Empty; }
        public int UnreadCount { get; init; }
        public long UnreadFirstMsgSvrId { get; init; }
        public bool IsHidden { get; init; }
        public bool IsPinned { get; init; }
        public string Draft { get => _draft; init => _draft = value ?? string.Empty; }
        public string Summary { get => _summary; init => _summary = value ?? string.Empty; }
        public long LastTimestamp { get; init; }
        public long SortTimestamp { get; init; }
        public long LastMsgLocalId { get; init; }
    }

    internal sealed class Wx4GetSnapshotResp
    {
        private string _error = string.Empty;
        private string _selfWxid = string.Empty;
        private List<string> _messageShardRelPaths = [];
        private List<Wx4LabelDto> _labels = [];
        private List<Wx4ContactDto> _contacts = [];
        private List<Wx4GroupDto> _chatRooms = [];
        private List<Wx4SessionDto> _sessions = [];

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public string SelfWxid { get => _selfWxid; init => _selfWxid = value ?? string.Empty; }
        public Wx4ContactDto? SelfContact { get; init; }
        public int MessageShardCount { get; init; }
        public List<string> MessageShardRelPaths { get => _messageShardRelPaths; init => _messageShardRelPaths = value ?? []; }
        public List<Wx4LabelDto> Labels { get => _labels; init => _labels = value ?? []; }
        public List<Wx4ContactDto> Contacts { get => _contacts; init => _contacts = value ?? []; }
        public List<Wx4GroupDto> ChatRooms { get => _chatRooms; init => _chatRooms = value ?? []; }
        public List<Wx4SessionDto> Sessions { get => _sessions; init => _sessions = value ?? []; }
    }

    internal sealed class Wx4DeliveryWatermarkDto
    {
        public bool DbReady { get; init; }
        public int ShardIndex { get; init; }
        public long MaxSortSeq { get; init; }
        public long MaxLocalId { get; init; }
    }

    internal sealed class Wx4OutgoingMatchReq
    {
        public string ExpectedText { get; init; } = string.Empty;
        public long MinCreateTimeUnix { get; init; }
        public int ExpectedMediaBaseType { get; init; }
        public Wx4DeliveryWatermarkDto? Watermark { get; init; }
    }

    internal sealed class Wx4QueryMessagesReq
    {
        public string AccountDir { get; init; } = string.Empty;
        public string SessionUsername { get; init; } = string.Empty;
        public int Limit { get; init; }
        public bool? SkipSystem { get; init; } = true;
        public long BeforeSortSeq { get; init; }
        public long AfterSortSeq { get; init; }
        public long AfterLocalId { get; init; }
        public bool CountOnly { get; init; }
        public bool DeliveryWatermarkOnly { get; init; }
        public string FindServerId { get; init; } = string.Empty;
        public Wx4OutgoingMatchReq? OutgoingMatch { get; init; }
    }

    internal sealed class Wx4MessageDto
    {
        private string _externalId = string.Empty;
        private string _serverId = string.Empty;
        private string _kind = "text";
        private string _senderWxid = string.Empty;
        private string _senderName = string.Empty;
        private List<string> _atUsernames = [];
        private string _referencedServerId = string.Empty;
        private string _referencedSenderName = string.Empty;
        private string _referencedContent = string.Empty;
        private List<string> _joinedMembers = [];
        private string _content = string.Empty;
        private List<string> _mediaHints = [];

        public string ExternalId { get => _externalId; init => _externalId = value ?? string.Empty; }
        public long LocalId { get; init; }
        public string ServerId { get => _serverId; init => _serverId = value ?? string.Empty; }
        public int Shard { get; init; }
        public long SortSeq { get; init; }
        public int BaseType { get; init; }
        public string Kind { get => _kind; init => _kind = string.IsNullOrWhiteSpace(value) ? "text" : value; }
        public string SenderWxid { get => _senderWxid; init => _senderWxid = value ?? string.Empty; }
        public string SenderName { get => _senderName; init => _senderName = value ?? string.Empty; }
        public bool IsOutgoing { get; init; }
        public bool MentionedSelf { get; init; }
        public bool MentionedAll { get; init; }
        public List<string> AtUsernames { get => _atUsernames; init => _atUsernames = value ?? []; }
        public bool IsSystemEvent { get; init; }
        public string ReferencedServerId { get => _referencedServerId; init => _referencedServerId = value ?? string.Empty; }
        public int ReferencedMsgType { get; init; }
        public string ReferencedSenderName { get => _referencedSenderName; init => _referencedSenderName = value ?? string.Empty; }
        public string ReferencedContent { get => _referencedContent; init => _referencedContent = value ?? string.Empty; }
        public List<string> JoinedMembers { get => _joinedMembers; init => _joinedMembers = value ?? []; }
        public string Content { get => _content; init => _content = value ?? string.Empty; }
        public List<string> MediaHints { get => _mediaHints; init => _mediaHints = value ?? []; }
        public long CreateTime { get; init; }
    }

    internal sealed class Wx4OutgoingMatchDto
    {
        private string _serverId = string.Empty;

        public int Shard { get; init; }
        public long LocalId { get; init; }
        public long SortSeq { get; init; }
        public string ServerId { get => _serverId; init => _serverId = value ?? string.Empty; }
        public long CreateTime { get; init; }
    }

    internal sealed class Wx4QueryMessagesResp
    {
        private string _error = string.Empty;
        private List<Wx4OutgoingMatchDto> _outgoingMatches = [];
        private List<Wx4MessageDto> _messages = [];

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public int TotalCount { get; init; }
        public Wx4DeliveryWatermarkDto? Watermark { get; init; }
        public List<Wx4OutgoingMatchDto> OutgoingMatches { get => _outgoingMatches; init => _outgoingMatches = value ?? []; }
        public List<Wx4MessageDto> Messages { get => _messages; init => _messages = value ?? []; }
    }

    internal sealed class Wx4GetVoiceBlobReq
    {
        public string AccountDir { get; init; } = string.Empty;
        public string SessionUsername { get; init; } = string.Empty;
        public string MsgSvrId { get; init; } = string.Empty;
        public string VoiceName { get; init; } = string.Empty;
    }

    internal sealed class Wx4GetVoiceBlobResp
    {
        private string _error = string.Empty;
        private string _dataBase64 = string.Empty;
        private string _format = string.Empty;

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public string DataBase64 { get => _dataBase64; init => _dataBase64 = value ?? string.Empty; }
        public string Format { get => _format; init => _format = value ?? string.Empty; }
    }

    internal sealed class Wx4GetAvatarReq
    {
        public string AccountDir { get; init; } = string.Empty;
        public string Username { get; init; } = string.Empty;
    }

    internal sealed class Wx4GetAvatarResp
    {
        private string _error = string.Empty;
        private string _dataBase64 = string.Empty;
        private string _ext = string.Empty;

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public string DataBase64 { get => _dataBase64; init => _dataBase64 = value ?? string.Empty; }
        public string Ext { get => _ext; init => _ext = value ?? string.Empty; }
    }

    internal sealed class Wx4GetFriendTicketFpReq
    {
        public string AccountDir { get; init; } = string.Empty;
        public bool RefreshIfChanged { get; init; }
    }

    internal sealed class Wx4GetFriendTicketFpResp
    {
        private string _error = string.Empty;
        private string _fingerprint = string.Empty;

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public string Fingerprint { get => _fingerprint; init => _fingerprint = value ?? string.Empty; }
    }

    internal sealed class Wx4ResolveMediaReq
    {
        public string Mode { get; init; } = string.Empty;
        public string AccountDir { get; init; } = string.Empty;
        public string Wxid { get; init; } = string.Empty;
        public string SessionUsername { get; init; } = string.Empty;
        public List<string>? MediaHints { get; init; }
        public string FileName { get; init; } = string.Empty;
        public string RawPayloadBase64 { get; init; } = string.Empty;
        public bool? AllowProcessScan { get; init; } = true;
    }

    internal sealed class Wx4ResolveMediaResp
    {
        private string _error = string.Empty;
        private string _dataBase64 = string.Empty;
        private string _coverDataBase64 = string.Empty;
        private string _ext = string.Empty;
        private string _resolvedPath = string.Empty;

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public string DataBase64 { get => _dataBase64; init => _dataBase64 = value ?? string.Empty; }
        public string CoverDataBase64 { get => _coverDataBase64; init => _coverDataBase64 = value ?? string.Empty; }
        public string Ext { get => _ext; init => _ext = value ?? string.Empty; }
        public string ResolvedPath { get => _resolvedPath; init => _resolvedPath = value ?? string.Empty; }
    }

    // ---- WeCom JSON IPC DTOs (0x50 - 0x54) ----

    internal sealed class WeComDiscoverReq
    {
        public string CustomRootOrAccountDir { get; init; } = string.Empty;
    }

    internal sealed class WeComProcDto
    {
        public uint Pid { get; init; }
        public ulong MemoryKb { get; init; }
        public bool IsBroker { get; init; }
    }

    internal sealed class WeComAccountDirDto
    {
        private string _accountId = string.Empty;
        private string _accountDir = string.Empty;
        private string _dataDir = string.Empty;
        private string _cachePath = string.Empty;

        public string AccountId { get => _accountId; init => _accountId = value ?? string.Empty; }
        public string AccountDir { get => _accountDir; init => _accountDir = value ?? string.Empty; }
        public string DataDir { get => _dataDir; init => _dataDir = value ?? string.Empty; }
        public string CachePath { get => _cachePath; init => _cachePath = value ?? string.Empty; }
        public long LastModifiedTicks { get; init; }
        public int DbCount { get; init; }
        public bool IsRunning { get; init; }
    }

    internal sealed class WeComDiscoverResp
    {
        private string _error = string.Empty;
        private string _wxworkRoot = string.Empty;
        private List<uint> _pids = [];
        private List<WeComProcDto> _processes = [];
        private List<WeComAccountDirDto> _accounts = [];

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public string WxworkRoot { get => _wxworkRoot; init => _wxworkRoot = value ?? string.Empty; }
        public uint PrimaryBrokerPid { get; init; }
        public uint PrimaryPid { get; init; }
        public List<uint> Pids { get => _pids; init => _pids = value ?? []; }
        public List<WeComProcDto> Processes { get => _processes; init => _processes = value ?? []; }
        public List<WeComAccountDirDto> Accounts { get => _accounts; init => _accounts = value ?? []; }
    }

    internal sealed class WeComCheckDeltaReq
    {
        public string AccountId { get; init; } = string.Empty;
        public string DataDir { get; init; } = string.Empty;
        public string CacheDir { get; init; } = string.Empty;
        public bool? UseKeyCache { get; init; } = true;
        public string RawKey16Base64 { get; init; } = string.Empty;
    }

    internal sealed class WeComCheckDeltaResp
    {
        private string _error = string.Empty;
        private string _cacheDir = string.Empty;
        private string _fingerprint = string.Empty;

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool Changed { get; init; }
        public bool KeyFound { get; init; }
        public bool AccessDenied { get; init; }
        public string CacheDir { get => _cacheDir; init => _cacheDir = value ?? string.Empty; }
        public string Fingerprint { get => _fingerprint; init => _fingerprint = value ?? string.Empty; }
    }

    internal sealed class WeComSyncAcctReq
    {
        public string AccountId { get; init; } = string.Empty;
        public string DataDir { get; init; } = string.Empty;
        public string CacheDir { get; init; } = string.Empty;
    }

    internal sealed class WeComSyncReq
    {
        private List<WeComSyncAcctReq> _accounts = [];

        public List<WeComSyncAcctReq> Accounts { get => _accounts; init => _accounts = value ?? []; }
        public bool? UseKeyCache { get; init; } = true;
        public bool ProbeLiveOnly { get; init; }
        public bool? IncludeSnapshot { get; init; } = true;
        public int Retries { get; init; } = 3;
        public string RawKey16Base64 { get; init; } = string.Empty;
        public int UserOffset { get; init; }
        public int UserLimit { get; init; }
        public int GroupOffset { get; init; }
        public int GroupLimit { get; init; }
    }

    internal sealed class WeComFailedDbDto
    {
        private string _dbName = string.Empty;
        private string _error = string.Empty;

        public string DbName { get => _dbName; init => _dbName = value ?? string.Empty; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
    }

    internal sealed class WeComCorpDto
    {
        private string _corpId = string.Empty;
        private string _name = string.Empty;
        private string _shortName = string.Empty;
        private string _logoUrl = string.Empty;
        private string _wwCorpId = string.Empty;
        private string _displayName = string.Empty;

        public string CorpId { get => _corpId; init => _corpId = value ?? string.Empty; }
        public string Name { get => _name; init => _name = value ?? string.Empty; }
        public string ShortName { get => _shortName; init => _shortName = value ?? string.Empty; }
        public string LogoUrl { get => _logoUrl; init => _logoUrl = value ?? string.Empty; }
        public string WwCorpId { get => _wwCorpId; init => _wwCorpId = value ?? string.Empty; }
        public string DisplayName { get => _displayName; init => _displayName = value ?? string.Empty; }
    }

    internal sealed class WeComUserDto
    {
        private string _userId = string.Empty;
        private string _name = string.Empty;
        private string _englishName = string.Empty;
        private string _realName = string.Empty;
        private string _remark = string.Empty;
        private string _description = string.Empty;
        private string _account = string.Empty;
        private string _mobile = string.Empty;
        private string _phone = string.Empty;
        private string _email = string.Empty;
        private string _avatarUrl = string.Empty;
        private string _corpId = string.Empty;
        private string _externalCorpName = string.Empty;
        private string _position = string.Empty;
        private string _unionId = string.Empty;
        private string _contactCategory = string.Empty;
        private string _conversationId = string.Empty;
        private string _lastMessageSummary = string.Empty;
        private string _ownerAccountId = string.Empty;
        private string _ownerCorpId = string.Empty;
        private string _ownerCorpName = string.Empty;
        private string _displayName = string.Empty;
        private string _publicMentionName = string.Empty;

        public string UserId { get => _userId; init => _userId = value ?? string.Empty; }
        public string Name { get => _name; init => _name = value ?? string.Empty; }
        public string EnglishName { get => _englishName; init => _englishName = value ?? string.Empty; }
        public string RealName { get => _realName; init => _realName = value ?? string.Empty; }
        public string Remark { get => _remark; init => _remark = value ?? string.Empty; }
        public string Description { get => _description; init => _description = value ?? string.Empty; }
        public string Account { get => _account; init => _account = value ?? string.Empty; }
        public string Mobile { get => _mobile; init => _mobile = value ?? string.Empty; }
        public string Phone { get => _phone; init => _phone = value ?? string.Empty; }
        public string Email { get => _email; init => _email = value ?? string.Empty; }
        public string AvatarUrl { get => _avatarUrl; init => _avatarUrl = value ?? string.Empty; }
        public string CorpId { get => _corpId; init => _corpId = value ?? string.Empty; }
        public string ExternalCorpName { get => _externalCorpName; init => _externalCorpName = value ?? string.Empty; }
        public string Position { get => _position; init => _position = value ?? string.Empty; }
        public string UnionId { get => _unionId; init => _unionId = value ?? string.Empty; }
        public int Gender { get; init; }
        public bool IsExternal { get; init; }
        public string ContactCategory { get => _contactCategory; init => _contactCategory = value ?? string.Empty; }
        public long AddTime { get; init; }
        public string ConversationId { get => _conversationId; init => _conversationId = value ?? string.Empty; }
        public long LastMessageTime { get; init; }
        public string LastMessageSummary { get => _lastMessageSummary; init => _lastMessageSummary = value ?? string.Empty; }
        public int MessageCount { get; init; }
        public string OwnerAccountId { get => _ownerAccountId; init => _ownerAccountId = value ?? string.Empty; }
        public string OwnerCorpId { get => _ownerCorpId; init => _ownerCorpId = value ?? string.Empty; }
        public string OwnerCorpName { get => _ownerCorpName; init => _ownerCorpName = value ?? string.Empty; }
        public string DisplayName { get => _displayName; init => _displayName = value ?? string.Empty; }
        public string PublicMentionName { get => _publicMentionName; init => _publicMentionName = value ?? string.Empty; }
    }

    internal sealed class WeComGroupMemberDto
    {
        private string _userId = string.Empty;
        private string _groupNickname = string.Empty;
        private string _name = string.Empty;
        private string _remark = string.Empty;
        private string _avatarUrl = string.Empty;
        private string _unionId = string.Empty;
        private string _corpId = string.Empty;
        private string _displayName = string.Empty;
        private string _publicMentionName = string.Empty;

        public string UserId { get => _userId; init => _userId = value ?? string.Empty; }
        public string GroupNickname { get => _groupNickname; init => _groupNickname = value ?? string.Empty; }
        public string Name { get => _name; init => _name = value ?? string.Empty; }
        public string Remark { get => _remark; init => _remark = value ?? string.Empty; }
        public string AvatarUrl { get => _avatarUrl; init => _avatarUrl = value ?? string.Empty; }
        public string UnionId { get => _unionId; init => _unionId = value ?? string.Empty; }
        public string CorpId { get => _corpId; init => _corpId = value ?? string.Empty; }
        public bool IsExternal { get; init; }
        public bool IsFriend { get; init; }
        public bool IsAdmin { get; init; }
        public long JoinTime { get; init; }
        public string DisplayName { get => _displayName; init => _displayName = value ?? string.Empty; }
        public string PublicMentionName { get => _publicMentionName; init => _publicMentionName = value ?? string.Empty; }
    }

    internal sealed class WeComGroupDto
    {
        private string _conversationId = string.Empty;
        private string _roomId = string.Empty;
        private string _name = string.Empty;
        private string _remark = string.Empty;
        private string _ownerUserId = string.Empty;
        private string _announcement = string.Empty;
        private string _welcomeMessage = string.Empty;
        private string _avatarUrl = string.Empty;
        private string _groupCategory = string.Empty;
        private string _lastMessageSummary = string.Empty;
        private string _ownerAccountId = string.Empty;
        private string _ownerCorpId = string.Empty;
        private string _ownerCorpName = string.Empty;
        private string _displayName = string.Empty;
        private List<WeComGroupMemberDto> _members = [];

        public string ConversationId { get => _conversationId; init => _conversationId = value ?? string.Empty; }
        public string RoomId { get => _roomId; init => _roomId = value ?? string.Empty; }
        public string Name { get => _name; init => _name = value ?? string.Empty; }
        public string Remark { get => _remark; init => _remark = value ?? string.Empty; }
        public string OwnerUserId { get => _ownerUserId; init => _ownerUserId = value ?? string.Empty; }
        public string Announcement { get => _announcement; init => _announcement = value ?? string.Empty; }
        public string WelcomeMessage { get => _welcomeMessage; init => _welcomeMessage = value ?? string.Empty; }
        public string AvatarUrl { get => _avatarUrl; init => _avatarUrl = value ?? string.Empty; }
        public bool IsPinned { get; init; }
        public int CustomerRoomType { get; init; }
        public int PersonalRoomType { get; init; }
        public long RoomFlag { get; init; }
        public bool IsExternalGroup { get; init; }
        public bool IsFullSnapshot { get; init; }
        public string GroupCategory { get => _groupCategory; init => _groupCategory = value ?? string.Empty; }
        public long CreateTime { get; init; }
        public long LastMessageTime { get; init; }
        public string LastMessageSummary { get => _lastMessageSummary; init => _lastMessageSummary = value ?? string.Empty; }
        public int MessageCount { get; init; }
        public string OwnerAccountId { get => _ownerAccountId; init => _ownerAccountId = value ?? string.Empty; }
        public string OwnerCorpId { get => _ownerCorpId; init => _ownerCorpId = value ?? string.Empty; }
        public string OwnerCorpName { get => _ownerCorpName; init => _ownerCorpName = value ?? string.Empty; }
        public string DisplayName { get => _displayName; init => _displayName = value ?? string.Empty; }
        public List<WeComGroupMemberDto> Members { get => _members; init => _members = value ?? []; }
    }

    internal sealed class WeComSyncAcctResp
    {
        private string _accountId = string.Empty;
        private string _accountDir = string.Empty;
        private string _cacheDir = string.Empty;
        private List<string> _updated = [];
        private List<string> _reused = [];
        private List<WeComFailedDbDto> _failed = [];
        private string _detail = string.Empty;
        private string _selfCorpId = string.Empty;
        private string _selfCorpName = string.Empty;
        private string _selfCorpLogoUrl = string.Empty;
        private List<WeComCorpDto> _companies = [];
        private List<WeComUserDto> _users = [];
        private List<WeComGroupDto> _sessions = [];

        public string AccountId { get => _accountId; init => _accountId = value ?? string.Empty; }
        public string AccountDir { get => _accountDir; init => _accountDir = value ?? string.Empty; }
        public string CacheDir { get => _cacheDir; init => _cacheDir = value ?? string.Empty; }
        public bool Ok { get; init; }
        public bool KeyFound { get; init; }
        public bool LiveInProcess { get; init; }
        public List<string> Updated { get => _updated; init => _updated = value ?? []; }
        public List<string> Reused { get => _reused; init => _reused = value ?? []; }
        public List<WeComFailedDbDto> Failed { get => _failed; init => _failed = value ?? []; }
        public string Detail { get => _detail; init => _detail = value ?? string.Empty; }
        public string SelfCorpId { get => _selfCorpId; init => _selfCorpId = value ?? string.Empty; }
        public string SelfCorpName { get => _selfCorpName; init => _selfCorpName = value ?? string.Empty; }
        public string SelfCorpLogoUrl { get => _selfCorpLogoUrl; init => _selfCorpLogoUrl = value ?? string.Empty; }
        public WeComUserDto? SelfUser { get; init; }
        public List<WeComCorpDto> Companies { get => _companies; init => _companies = value ?? []; }
        public List<WeComUserDto> Users { get => _users; init => _users = value ?? []; }
        public List<WeComGroupDto> Sessions { get => _sessions; init => _sessions = value ?? []; }
        public long LatestMessageId { get; init; }
        public int TotalUsers { get; init; }
        public int TotalGroups { get; init; }
        public bool HasMoreUsers { get; init; }
        public bool HasMoreGroups { get; init; }
        public bool SnapshotTruncated { get; init; }
    }

    internal sealed class WeComSyncResp
    {
        private string _error = string.Empty;
        private List<WeComSyncAcctResp> _results = [];

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public bool AccessDenied { get; init; }
        public List<WeComSyncAcctResp> Results { get => _results; init => _results = value ?? []; }
    }

    internal sealed class WeComOutgoingMatchReq
    {
        public bool Enabled { get; init; }
        public string ExpectedText { get; init; } = string.Empty;
        public long MinUnixSeconds { get; init; }
        public long MinExclusiveMessageId { get; init; }
    }

    internal sealed class WeComLocateMediaReq
    {
        public string Md5 { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public string CdnKey { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
    }

    internal sealed class WeComQueryMessagesReq
    {
        public string AccountId { get; init; } = string.Empty;
        public string DataDir { get; init; } = string.Empty;
        public string CacheDir { get; init; } = string.Empty;
        public string ConvId { get; init; } = string.Empty;
        public string PeerUserId { get; init; } = string.Empty;
        public int Limit { get; init; }
        public long BeforeId { get; init; }
        public long AfterId { get; init; }
        public long AfterLocalId { get; init; }
        public bool LatestOnly { get; init; }
        public bool BuildSingleConvId { get; init; }
        public bool AnnotateStats { get; init; }
        public WeComOutgoingMatchReq? OutgoingMatch { get; init; }
        public WeComLocateMediaReq? LocateMedia { get; init; }
    }

    internal sealed class WeComMessageDto
    {
        private string _conversationId = string.Empty;
        private string _peerId = string.Empty;
        private string _senderId = string.Empty;
        private string _senderName = string.Empty;
        private string _kind = "text";
        private string _content = string.Empty;
        private List<string> _atUserIds = [];
        private string _fileName = string.Empty;
        private string _fileMd5 = string.Empty;
        private string _cdnKey = string.Empty;
        private string _aesKey = string.Empty;
        private string _mediaUrl = string.Empty;
        private string _localFilePath = string.Empty;

        public long MessageId { get; init; }
        public long ServerId { get; init; }
        public long Sequence { get; init; }
        public string ConversationId { get => _conversationId; init => _conversationId = value ?? string.Empty; }
        public bool IsGroup { get; init; }
        public string PeerId { get => _peerId; init => _peerId = value ?? string.Empty; }
        public string SenderId { get => _senderId; init => _senderId = value ?? string.Empty; }
        public string SenderName { get => _senderName; init => _senderName = value ?? string.Empty; }
        public bool IsOutgoing { get; init; }
        public int ContentType { get; init; }
        public string Kind { get => _kind; init => _kind = string.IsNullOrWhiteSpace(value) ? "text" : value; }
        public string Content { get => _content; init => _content = value ?? string.Empty; }
        public long SendTime { get; init; }
        public List<string> AtUserIds { get => _atUserIds; init => _atUserIds = value ?? []; }
        public string FileName { get => _fileName; init => _fileName = value ?? string.Empty; }
        public long FileSize { get; init; }
        public string FileMd5 { get => _fileMd5; init => _fileMd5 = value ?? string.Empty; }
        public string CdnKey { get => _cdnKey; init => _cdnKey = value ?? string.Empty; }
        public string AesKey { get => _aesKey; init => _aesKey = value ?? string.Empty; }
        public string MediaUrl { get => _mediaUrl; init => _mediaUrl = value ?? string.Empty; }
        public string LocalFilePath { get => _localFilePath; init => _localFilePath = value ?? string.Empty; }
    }

    internal sealed class WeComConvStatsDto
    {
        private string _convId = string.Empty;
        private string _lastSummary = string.Empty;

        public string ConvId { get => _convId; init => _convId = value ?? string.Empty; }
        public int Count { get; init; }
        public long LastSendTime { get; init; }
        public string LastSummary { get => _lastSummary; init => _lastSummary = value ?? string.Empty; }
    }

    internal sealed class WeComQueryMessagesResp
    {
        private string _error = string.Empty;
        private string _builtConvId = string.Empty;
        private string _resolvedMediaPath = string.Empty;
        private List<WeComConvStatsDto> _stats = [];
        private List<WeComMessageDto> _messages = [];

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public long LatestId { get; init; }
        public string BuiltConvId { get => _builtConvId; init => _builtConvId = value ?? string.Empty; }
        public bool MatchedOutgoing { get; init; }
        public WeComMessageDto? MatchedMessage { get; init; }
        public string ResolvedMediaPath { get => _resolvedMediaPath; init => _resolvedMediaPath = value ?? string.Empty; }
        public List<WeComConvStatsDto> Stats { get => _stats; init => _stats = value ?? []; }
        public List<WeComMessageDto> Messages { get => _messages; init => _messages = value ?? []; }
    }

    internal sealed class WeComGetAvatarReq
    {
        public string AccountId { get; init; } = string.Empty;
        public string DataDir { get; init; } = string.Empty;
        public string UserId { get; init; } = string.Empty;
        public string ConvId { get; init; } = string.Empty;
        public string AvatarUrl { get; init; } = string.Empty;
    }

    internal sealed class WeComGetAvatarResp
    {
        private string _error = string.Empty;
        private string _dataBase64 = string.Empty;
        private string _ext = string.Empty;
        private string _resolvedUrl = string.Empty;
        private string _source = string.Empty;

        public bool Ok { get; init; }
        public string Error { get => _error; init => _error = value ?? string.Empty; }
        public string DataBase64 { get => _dataBase64; init => _dataBase64 = value ?? string.Empty; }
        public string Ext { get => _ext; init => _ext = value ?? string.Empty; }
        public string ResolvedUrl { get => _resolvedUrl; init => _resolvedUrl = value ?? string.Empty; }
        public string Source { get => _source; init => _source = value ?? string.Empty; }
    }

    internal sealed class OcrFrameRuntimeBridge : IDisposable
    {
        private const uint FrameArenaBytes = 4 * 1024 * 1024;
        private const int HeaderSize = 64;
        private const int MaxChunkSize = (int)FrameArenaBytes - HeaderSize;
        private const int MaxTotalPayload = 64 * 1024 * 1024;

        private const uint FrameMagic = 0x4F43524Cu;
        private const ushort FrameVersion = 1;
        private const ushort FlagMoreChunks = 0x01;
        private const ushort FlagChunkAck = 0x02;
        private const ushort FlagEncoded = 0x04;

        private const uint OpPing = 0x01;
        private const uint OpShutdown = 0x02;
        private const uint OpGetWx4CacheDir = 0x10;
        private const uint OpNormalizeMediaFrame = 0x30;

        private const uint OpWx4Discover = 0x40;
        private const uint OpWx4CheckDelta = 0x41;
        private const uint OpWx4Sync = 0x42;
        private const uint OpWx4GetSnapshot = 0x43;
        private const uint OpWx4QueryMessages = 0x44;
        private const uint OpWx4GetVoiceBlob = 0x45;
        private const uint OpWx4GetAvatar = 0x46;
        private const uint OpWx4GetFriendTicketFp = 0x47;
        private const uint OpWx4ResolveMedia = 0x48;

        private const uint OpWeComDiscover = 0x50;
        private const uint OpWeComCheckDelta = 0x51;
        private const uint OpWeComSync = 0x52;
        private const uint OpWeComQueryMessages = 0x53;
        private const uint OpWeComGetAvatar = 0x54;

        private const uint PageReadWrite = 0x04;
        private const uint ArenaMapAccess = 0x000F001F;
        private const uint WaitSignaled = 0x00000000;
        private const uint WaitTimedOut = 0x00000102;

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        // Compact ASCII descriptor tables for layout runtime binding
        private static readonly byte[] LblHostMod = [0x0F, 0xA0, 0x3A, 0x31, 0x25, 0x34, 0x38, 0x0C, 0x50, 0x54, 0x47, 0x08, 0x03, 0x1E];
        private static readonly byte[] LblSlotAlloc = [0x36, 0xA6, 0x2B, 0x1F, 0x17, 0x16, 0x08, 0xE4, 0xC0, 0xE2, 0xFC, 0xF0, 0xD7, 0xFE, 0xD4, 0xD9, 0xC7, 0xDD, 0xDF, 0xEA];
        private static readonly byte[] LblSlotMap = [0x24, 0xA4, 0x37, 0xE0, 0xF8, 0xD9, 0xFF, 0xF8, 0xD3, 0xE4, 0xD4, 0xFF, 0xA9, 0xAB, 0xAB];
        private static readonly byte[] LblSlotUnmap = [0xD0, 0xAA, 0xDB, 0xF9, 0xCD, 0xC8, 0xC2, 0xED, 0xAD, 0xA8, 0xA1, 0x90, 0x8E, 0xB7, 0x93, 0x6F, 0x69];
        private static readonly byte[] LblEventNew = [0xFE, 0xA8, 0xE3, 0xD9, 0xD3, 0xA0, 0xB8, 0xB2, 0xA7, 0x9B, 0x9D, 0x6D, 0x7A, 0x4E];
        private static readonly byte[] LblEventSet = [0xEC, 0xAE, 0xE1, 0xDA, 0xB8, 0x9C, 0x90, 0x96, 0x6E, 0x79];
        private static readonly byte[] LblEventWait = [0xE0, 0xAC, 0xE9, 0xAC, 0xB5, 0x9F, 0xBC, 0x66, 0x6A, 0x74, 0x5F, 0x2B, 0x33, 0x0F, 0x17, 0xCE, 0xF2, 0xF5, 0xCB, 0xDE, 0xB8];
        private static readonly byte[] LblHandleClose = [0x92, 0xB2, 0x8F, 0xB1, 0x81, 0x8C, 0x75, 0x69, 0x53, 0x2D, 0x30, 0x09, 0x13];
        private static readonly byte[] LblSlotPrefix = [0x86, 0xB0, 0x94, 0x84, 0x9D, 0x70, 0x48, 0x6B, 0x3F, 0x34, 0x2F];
        private static readonly byte[] LblArgHost = [0xB4, 0xB6, 0xC7, 0xD2, 0x7C, 0x46, 0x4D, 0x27, 0x45, 0x0D, 0xFB, 0xC3];
        private static readonly byte[] LblArgToken = [0xA2, 0xB4, 0xD1, 0x3E, 0x59, 0x2D, 0x37, 0x1B];
        private static readonly byte[] LblPayloadSuffix = [0x18, 0xBA, 0x29, 0x3C, 0x0A, 0xCE, 0xC6, 0xA2, 0xA5, 0x9A, 0x7B, 0x53, 0x1F, 0x3C, 0x1C, 0xEC, 0xCD, 0xD3, 0xB3, 0xC1, 0x6A, 0x48, 0x54];
        private static readonly byte[] LblHostExe = [0x00, 0xB8, 0x31, 0x1A, 0xE6, 0xF0, 0xA6, 0x84, 0x79, 0x74, 0x43, 0x25, 0x33, 0xE2, 0xCC, 0xDA, 0xB1, 0x9D, 0x6B, 0x07, 0x21, 0x27, 0x1F];
        private static readonly byte[] LblGuardPrefix = [0x2A, 0xBE, 0x38, 0xFE, 0xCD, 0xAA, 0x84, 0x59, 0x55, 0x47, 0x33, 0x0B, 0xF5, 0xEC, 0xA2, 0x99, 0x55];

        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate nint ProcSlotAlloc(
            nint hFile,
            nint lpAttributes,
            uint flProtect,
            uint dwMaxHigh,
            uint dwMaxLow,
            [MarshalAs(UnmanagedType.LPWStr)] string lpName);

        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate nint ProcSlotMap(
            nint hArena,
            uint dwDesiredAccess,
            uint dwOffsetHigh,
            uint dwOffsetLow,
            nuint dwBytesToMap);

        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private delegate bool ProcSlotUnmap(nint lpBaseAddress);

        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate nint ProcEventNew(
            nint lpAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
            [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
            [MarshalAs(UnmanagedType.LPWStr)] string lpName);

        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private delegate bool ProcEventSet(nint hEvent);

        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate uint ProcEventWait(nint hHandle, uint dwMilliseconds);

        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private delegate bool ProcHandleClose(nint hObject);

        private sealed class HostApiTable
        {
            public required ProcSlotAlloc SlotAlloc { get; init; }
            public required ProcSlotMap SlotMap { get; init; }
            public required ProcSlotUnmap SlotUnmap { get; init; }
            public required ProcEventNew EventNew { get; init; }
            public required ProcEventSet EventSet { get; init; }
            public required ProcEventWait EventWait { get; init; }
            public required ProcHandleClose HandleClose { get; init; }
        }

        private static readonly Lazy<HostApiTable> HostApi = new(LoadHostApi, isThreadSafe: true);
        internal static OcrFrameRuntimeBridge Instance { get; } = new();

        static OcrFrameRuntimeBridge()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { Instance.Dispose(); } catch { }
            };
        }

        private readonly SemaphoreSlim _ipcGate = new(1, 1);
        private readonly CancellationTokenSource _disposeCts = new();
        private string? _hostBinaryPath;
        private Process? _hostProc;
        private nint _hArena;
        private nint _frameBufferPtr;
        private nint _hReqEvent;
        private nint _hRespEvent;
        private nint _hReadyEvent;
        private byte[] _sessionFrameSeed = [];
        private ulong _seqId;
        private int _disposedState;

        private OcrFrameRuntimeBridge()
        {
        }

        // =====================================================================
        // Core layout synchronization and asset normalization entry points
        // =====================================================================

        internal static (bool Ok, bool Changed, int StatusCode, string Detail, List<string> ChangedRelPaths) EnsureSnapshotSync(OcrBridgeRequest request)
        {
            if (request is null)
            {
                return (false, false, -1, "invalid request", []);
            }

            if (string.IsNullOrWhiteSpace(request.SourceDir) || !Directory.Exists(request.SourceDir))
            {
                return (false, false, -1, "source directory missing", []);
            }

            if (request.IsEnterprise)
            {
                string trimmedAccountPath = (request.AccountPath ?? string.Empty).Trim();
                string rawAccountId = "default";
                if (!string.IsNullOrWhiteSpace(trimmedAccountPath))
                {
                    rawAccountId = trimmedAccountPath;
                    if (!trimmedAccountPath.Contains("..", StringComparison.Ordinal) &&
                        Directory.Exists(trimmedAccountPath))
                    {
                        string leaf = Path.GetFileName(trimmedAccountPath.TrimEnd('\\', '/'));
                        if (!string.IsNullOrWhiteSpace(leaf))
                        {
                            rawAccountId = leaf;
                        }
                    }
                }
                string accountId = SanitizeEnterpriseAccountSegment(rawAccountId);

                byte[]? rawOverride = TryParseHexBytes(request.Key, 16);
                var snap = WeComSync(new WeComSyncReq
                {
                    Accounts =
                    [
                        new WeComSyncAcctReq
                        {
                            AccountId = accountId,
                            DataDir = request.SourceDir,
                            CacheDir = request.CacheDir
                        }
                    ],
                    UseKeyCache = request.UseCache,
                    ProbeLiveOnly = request.ProbeLiveOnly,
                    IncludeSnapshot = false,
                    Retries = request.Retries,
                    RawKey16Base64 = rawOverride is not null ? Convert.ToBase64String(rawOverride) : string.Empty
                });

                var acc = snap.Results.FirstOrDefault();
                if (acc is null)
                {
                    return (false, false, snap.AccessDenied ? 5 : 4, !string.IsNullOrEmpty(snap.Error) ? snap.Error : "no enterprise snapshot result", []);
                }

                bool changed = acc.Updated.Count > 0;
                int status = acc.Ok ? 0 : (snap.AccessDenied ? 5 : 4);
                return (acc.Ok, changed, status, acc.Detail, acc.Updated);
            }

            string accountDir = string.IsNullOrWhiteSpace(request.AccountPath) ? request.SourceDir : request.AccountPath;
            var res = Wx4Sync(new Wx4SyncReq
            {
                AccountDir = accountDir,
                ManualKeyHex = request.Key,
                Mode = request.Mode,
                UseKeyCache = request.UseCache,
                Retries = request.Retries,
                OnlyScopes = request.OnlyRelPaths is { Count: > 0 } ? request.OnlyRelPaths.ToList() : null
            });

            if (res.Ok)
            {
                bool changed = res.ChangedScopes.Count > 0 || res.UpdatedScopes.Count > 0;
                return (true, changed, 0, res.Detail, res.ChangedScopes);
            }

            string detail = !string.IsNullOrWhiteSpace(res.Detail) ? res.Detail : res.Error;
            return (false, false, res.AccessDenied ? 5 : 4, detail, res.ChangedScopes);
        }

        internal static (bool Changed, List<string> RelPaths) CheckDeltaChanged(string sourceDir, string cacheDir, string token)
        {
            string cleanTok = (token ?? string.Empty).Trim();
            byte[]? rawOverride = TryParseHexBytes(cleanTok, 16);
            if (cleanTok.Length == 32 && rawOverride is not null)
            {
                var chk = WeComCheckDelta(new WeComCheckDeltaReq
                {
                    AccountId = string.Empty,
                    DataDir = sourceDir ?? string.Empty,
                    CacheDir = cacheDir ?? string.Empty,
                    UseKeyCache = false,
                    RawKey16Base64 = Convert.ToBase64String(rawOverride)
                });
                return (chk.Changed, chk.Changed && !string.IsNullOrWhiteSpace(chk.Fingerprint) ? [chk.Fingerprint] : []);
            }

            var wxChk = Wx4CheckDelta(new Wx4CheckDeltaReq
            {
                AccountDir = sourceDir ?? string.Empty,
                OnlyMessageShards = false,
                IncludeWriteFingerprints = false
            });
            if (wxChk.Ok && wxChk.HasCachedKeys)
            {
                return (wxChk.AnyChanged, wxChk.ChangedScopes);
            }

            if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
            {
                return (false, []);
            }

            var probe = Wx4Sync(new Wx4SyncReq
            {
                AccountDir = sourceDir,
                ManualKeyHex = cleanTok,
                Mode = 1,
                UseKeyCache = true,
                Retries = 1
            });
            return (probe.Ok && probe.ChangedScopes.Count > 0, probe.ChangedScopes);
        }

        private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private static string SanitizeEnterpriseAccountSegment(string? scopeKey)
        {
            string trimmed = (scopeKey ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                return "default";
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(trimmed.Length);
            foreach (char c in trimmed)
            {
                if (c is '\\' or '/' or ':' || Array.IndexOf(invalid, c) >= 0)
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(c);
                }
            }

            string clean = sb.ToString();
            while (clean.Contains("..", StringComparison.Ordinal))
            {
                clean = clean.Replace("..", "__", StringComparison.Ordinal);
            }

            clean = clean.TrimEnd('.', ' ');
            if (clean.Length == 0 || clean == ".")
            {
                return "acct_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed)))[..12];
            }

            int dotIdx = clean.IndexOf('.');
            string stem = dotIdx >= 0 ? clean[..dotIdx] : clean;
            if (WindowsReservedDeviceNames.Contains(stem))
            {
                clean = "_" + clean;
            }

            if (clean.Length > 128)
            {
                string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed)))[..8];
                clean = string.Concat(clean.AsSpan(0, 119), "_", hash);
            }

            return clean;
        }

        internal static string GetCacheDirectory(string scopeKey, bool isEnterprise)
        {
            if (isEnterprise)
            {
                string safeScope = SanitizeEnterpriseAccountSegment(scopeKey);
                var resp = WeComCheckDelta(new WeComCheckDeltaReq
                {
                    AccountId = safeScope,
                    DataDir = string.Empty,
                    CacheDir = string.Empty,
                    UseKeyCache = false,
                    RawKey16Base64 = "AAAAAAAAAAAAAAAAAAAAAA=="
                });
                return resp.CacheDir;
            }

            return Instance.GetWx4CacheDirCore(scopeKey ?? string.Empty);
        }

        internal static (bool Ok, byte[] ImageBytes, string Ext) ResolveMediaAssetBytes(byte[] rawPayload, string accountId, string sourcePath)
        {
            return ResolveMediaAssetDetailed(rawPayload, accountDir: string.Empty, wxid: accountId ?? string.Empty, allowProcessScan: false);
        }

        // =====================================================================
        // Typed JSON IPC Operations (0x40 - 0x48, 0x50 - 0x54)
        // =====================================================================

        internal static Wx4DiscoverResp Wx4Discover(string customPath = "", CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4DiscoverReq, Wx4DiscoverResp>(OpWx4Discover, new Wx4DiscoverReq { CustomPath = customPath ?? string.Empty }, ct);

        internal static Wx4CheckDeltaResp Wx4CheckDelta(Wx4CheckDeltaReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4CheckDeltaReq, Wx4CheckDeltaResp>(OpWx4CheckDelta, req, ct);

        internal static Wx4SyncResp Wx4Sync(Wx4SyncReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4SyncReq, Wx4SyncResp>(OpWx4Sync, req, ct);

        internal static Wx4GetSnapshotResp Wx4GetSnapshot(Wx4GetSnapshotReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4GetSnapshotReq, Wx4GetSnapshotResp>(OpWx4GetSnapshot, req, ct);

        internal static Wx4QueryMessagesResp Wx4QueryMessages(Wx4QueryMessagesReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4QueryMessagesReq, Wx4QueryMessagesResp>(OpWx4QueryMessages, req, ct);

        internal static Wx4GetVoiceBlobResp Wx4GetVoiceBlob(Wx4GetVoiceBlobReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4GetVoiceBlobReq, Wx4GetVoiceBlobResp>(OpWx4GetVoiceBlob, req, ct);

        internal static Wx4GetAvatarResp Wx4GetAvatar(Wx4GetAvatarReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4GetAvatarReq, Wx4GetAvatarResp>(OpWx4GetAvatar, req, ct);

        internal static Wx4GetFriendTicketFpResp Wx4GetFriendTicketFp(Wx4GetFriendTicketFpReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4GetFriendTicketFpReq, Wx4GetFriendTicketFpResp>(OpWx4GetFriendTicketFp, req, ct);

        internal static Wx4ResolveMediaResp Wx4ResolveMedia(Wx4ResolveMediaReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<Wx4ResolveMediaReq, Wx4ResolveMediaResp>(OpWx4ResolveMedia, req, ct);

        internal static WeComDiscoverResp WeComDiscover(WeComDiscoverReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<WeComDiscoverReq, WeComDiscoverResp>(OpWeComDiscover, req, ct);

        internal static WeComCheckDeltaResp WeComCheckDelta(WeComCheckDeltaReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<WeComCheckDeltaReq, WeComCheckDeltaResp>(OpWeComCheckDelta, req, ct);

        internal static WeComSyncResp WeComSync(WeComSyncReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<WeComSyncReq, WeComSyncResp>(OpWeComSync, req, ct);

        internal static WeComQueryMessagesResp WeComQueryMessages(WeComQueryMessagesReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<WeComQueryMessagesReq, WeComQueryMessagesResp>(OpWeComQueryMessages, req, ct);

        internal static WeComGetAvatarResp WeComGetAvatar(WeComGetAvatarReq req, CancellationToken ct = default) =>
            Instance.InvokeJson<WeComGetAvatarReq, WeComGetAvatarResp>(OpWeComGetAvatar, req, ct);

        private TResp InvokeJson<TReq, TResp>(uint opcode, TReq request, CancellationToken ct)
        {
            byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonOpts);
            byte[] respBytes = InvokeOpcode(opcode, reqBytes, ct);
            return JsonSerializer.Deserialize<TResp>(respBytes, JsonOpts)
                ?? throw new InvalidDataException($"Empty JSON response for opcode 0x{opcode:X2}.");
        }

        // =====================================================================
        // Platform-specific layout frame helpers
        // =====================================================================

        internal static (uint WorkerPid, ulong WorkerTicks) PingWorker(CancellationToken ct = default)
        {
            var req = new List<byte>(8);
            WriteU64(req, (ulong)DateTime.UtcNow.Ticks);
            byte[] resp = Instance.InvokeOpcode(OpPing, req.ToArray(), ct);
            int pos = 0;
            uint pid = ReadU32(resp, ref pos);
            ulong ticks = ReadU64(resp, ref pos);
            return (pid, ticks);
        }

        internal static void ShutdownWorker()
        {
            Instance.ShutdownSession();
        }

        internal static (bool Ok, byte[] ImageBytes, string Ext) ResolveMediaAssetDetailed(
            byte[] rawPayload,
            string accountDir,
            string wxid,
            bool allowProcessScan,
            CancellationToken ct = default)
        {
            if (rawPayload is null || rawPayload.Length == 0 || rawPayload.Length > MaxTotalPayload)
            {
                return (false, [], string.Empty);
            }

            string safeAccountDir = accountDir ?? string.Empty;
            string safeWxid = wxid ?? string.Empty;
            long framedSize = 4L + rawPayload.Length
                + 4L + Encoding.UTF8.GetByteCount(safeAccountDir)
                + 4L + Encoding.UTF8.GetByteCount(safeWxid)
                + 1L;
            if (framedSize > MaxTotalPayload)
            {
                return (false, [], string.Empty);
            }

            var req = new List<byte>((int)framedSize);
            WriteBytes(req, rawPayload);
            WriteString(req, safeAccountDir);
            WriteString(req, safeWxid);
            WriteBool(req, allowProcessScan);

            byte[] resp = Instance.InvokeOpcode(OpNormalizeMediaFrame, req.ToArray(), ct);
            int pos = 0;
            bool ok = ReadBool(resp, ref pos);
            byte[] img = ReadBytes(resp, ref pos);
            string ext = ReadString(resp, ref pos);
            if (!ok || !IsValidNormalizedMediaFrame(img, ext))
            {
                return (false, [], string.Empty);
            }
            return (true, img, ext);
        }

        internal static bool IsValidWebRasterFrame(ReadOnlySpan<byte> data) =>
            IsValidPngFrame(data) || IsValidJpegFrame(data) || IsValidGifFrame(data) || IsValidWebpFrame(data);

        private static bool IsValidNormalizedMediaFrame(ReadOnlySpan<byte> data, string ext)
        {
            if (data.IsEmpty)
            {
                return false;
            }

            if (string.Equals(ext, ".bmp", StringComparison.OrdinalIgnoreCase) ||
                (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M'))
            {
                return IsValidBmpFrame(data);
            }

            if (string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase))
            {
                return IsValidPngFrame(data);
            }

            if (string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                return IsValidJpegFrame(data);
            }

            if (string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase))
            {
                return IsValidGifFrame(data);
            }

            if (string.Equals(ext, ".webp", StringComparison.OrdinalIgnoreCase))
            {
                return IsValidWebpFrame(data);
            }

            return true;
        }

        internal static bool IsValidBmpFrame(ReadOnlySpan<byte> data)
        {
            if (data.Length < 26 || data[0] != (byte)'B' || data[1] != (byte)'M')
            {
                return false;
            }

            uint bfSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(2, 4));
            uint bfReserved = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(6, 4));
            if (bfReserved != 0)
            {
                return false;
            }

            uint bfOffBits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(10, 4));
            uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(14, 4));
            if (biSize is not (12u or 40u or 52u or 56u or 108u or 124u))
            {
                return false;
            }

            long headerEnd = 14L + biSize;
            if (data.Length < headerEnd || bfOffBits < (uint)headerEnd || bfOffBits > (uint)data.Length)
            {
                return false;
            }

            if (bfSize <= bfOffBits || bfSize > (uint)data.Length)
            {
                return false;
            }

            if (biSize == 12u)
            {
                ushort width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2));
                ushort height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(20, 2));
                ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(22, 2));
                ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(24, 2));
                if (width == 0 || height == 0 || planes != 1 || bpp is not (1 or 4 or 8 or 16 or 24 or 32))
                {
                    return false;
                }

                long rowStride12 = (((long)width * bpp + 31L) / 32L) * 4L;
                long required12 = rowStride12 * height;
                return (long)bfSize - bfOffBits >= required12 && (long)data.Length - bfOffBits >= required12;
            }

            int biWidth = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
            int biHeight = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
            ushort biPlanes = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2));
            ushort biBitCount = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2));
            uint biCompression = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(30, 4));
            if (biWidth <= 0 || biHeight == 0 || biPlanes != 1 || biBitCount is not (1 or 4 or 8 or 16 or 24 or 32))
            {
                return false;
            }

            if (biCompression == 0u)
            {
                long absHeight = biHeight < 0 ? -(long)biHeight : biHeight;
                long rowStride = (((long)biWidth * biBitCount + 31L) / 32L) * 4L;
                if (rowStride <= 0 || absHeight > long.MaxValue / rowStride)
                {
                    return false;
                }

                long requiredPixels = rowStride * absHeight;
                long availHeader = (long)bfSize - bfOffBits;
                long availBuffer = (long)data.Length - bfOffBits;
                if (availHeader < requiredPixels || availBuffer < requiredPixels)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsValidPngFrame(ReadOnlySpan<byte> data)
        {
            if (data.Length < 45 ||
                data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47 ||
                data[4] != 0x0D || data[5] != 0x0A || data[6] != 0x1A || data[7] != 0x0A)
            {
                return false;
            }

            bool hasIhdrTag = data[12] == (byte)'I' && data[13] == (byte)'H' && data[14] == (byte)'D' && data[15] == (byte)'R';
            if (data.Length < 64 || hasIhdrTag)
            {
                if (!hasIhdrTag)
                {
                    return false;
                }

                uint ihdrLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
                int width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
                int height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
                if (ihdrLen != 13u || width <= 0 || height <= 0)
                {
                    return false;
                }

                ReadOnlySpan<byte> iend = [0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
                return data[^8..].SequenceEqual(iend) || data.Slice(33).LastIndexOf(iend) >= 0;
            }

            return data.Slice(8, 16).ContainsAnyExcept((byte)0);
        }

        private static bool IsValidJpegFrame(ReadOnlySpan<byte> data)
        {
            if (data.Length < 16 || data[0] != 0xFF || data[1] != 0xD8 || data[2] != 0xFF)
            {
                return false;
            }

            ReadOnlySpan<byte> eoi = [0xFF, 0xD9];
            return data[^2..].SequenceEqual(eoi) || data.Slice(3).IndexOf(eoi) >= 0;
        }

        private static bool IsValidGifFrame(ReadOnlySpan<byte> data)
        {
            if (data.Length < 14 || data[0] != (byte)'G' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'8' ||
                (data[4] != (byte)'7' && data[4] != (byte)'9') || data[5] != (byte)'a')
            {
                return false;
            }

            return data[^1] == 0x3B || data.Slice(13).IndexOf((byte)0x3B) >= 0;
        }

        private static bool IsValidWebpFrame(ReadOnlySpan<byte> data)
        {
            if (data.Length < 20 ||
                data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F' ||
                data[8] != (byte)'W' || data[9] != (byte)'E' || data[10] != (byte)'B' || data[11] != (byte)'P')
            {
                return false;
            }

            uint riffLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            return riffLen >= 12u && (long)riffLen + 8L <= data.Length;
        }

        // =====================================================================
        // Internal frame host helpers
        // =====================================================================

        private string GetWx4CacheDirCore(string accountPath)
        {
            var req = new List<byte>(128);
            WriteString(req, accountPath);
            byte[] resp = InvokeOpcode(OpGetWx4CacheDir, req.ToArray(), CancellationToken.None);
            int pos = 0;
            return ReadString(resp, ref pos);
        }

        // =====================================================================
        // Serialized frame channel and layout host lifecycle
        // =====================================================================

        private byte[] InvokeOpcode(uint opcode, byte[] reqPayload, CancellationToken ct)
        {
            if (reqPayload.Length > MaxTotalPayload)
            {
                throw new InvalidOperationException("Request payload exceeds 64 MiB limit.");
            }
            if (Volatile.Read(ref _disposedState) != 0)
            {
                throw new ObjectDisposedException(nameof(OcrFrameRuntimeBridge));
            }

            CancellationTokenSource linkedCts;
            try
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            }
            catch (ObjectDisposedException)
            {
                throw new ObjectDisposedException(nameof(OcrFrameRuntimeBridge));
            }

            using (linkedCts)
            {
                CancellationToken effectiveCt = linkedCts.Token;
                try
                {
                    _ipcGate.Wait(effectiveCt);
                }
                catch (ObjectDisposedException)
                {
                    throw new ObjectDisposedException(nameof(OcrFrameRuntimeBridge));
                }

                try
                {
                    if (Volatile.Read(ref _disposedState) != 0)
                    {
                        throw new ObjectDisposedException(nameof(OcrFrameRuntimeBridge));
                    }

                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        try
                        {
                            EnsureSessionActive(effectiveCt);
                            return TransactUnlocked(opcode, reqPayload, effectiveCt);
                        }
                        catch (OperationCanceledException)
                        {
                            ResetSessionUnlocked();
                            throw;
                        }
                        catch (Exception) when (attempt == 0 && !effectiveCt.IsCancellationRequested && Volatile.Read(ref _disposedState) == 0)
                        {
                            ResetSessionUnlocked();
                        }
                    }

                    throw new InvalidOperationException("Layout host failed after retry.");
                }
                finally
                {
                    try { _ipcGate.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        private byte[] TransactUnlocked(uint opcode, byte[] reqPayload, CancellationToken ct)
        {
            var api = HostApi.Value;
            ulong seqId = ++_seqId;
            int totalLen = reqPayload.Length;
            int chunkCount = totalLen == 0 ? 1 : (totalLen + MaxChunkSize - 1) / MaxChunkSize;

            byte[] hdr = new byte[HeaderSize];
            byte[] chunkBuf = new byte[Math.Min(Math.Max(totalLen, 1), MaxChunkSize)];
            Span<byte> tag = stackalloc byte[12];

            for (int idx = 0; idx < chunkCount; idx++)
            {
                int offset = idx * MaxChunkSize;
                int chunkLen = totalLen == 0 ? 0 : Math.Min(MaxChunkSize, totalLen - offset);
                uint crc = 0;
                if (chunkLen > 0)
                {
                    ReadOnlySpan<byte> plain = reqPayload.AsSpan(offset, chunkLen);
                    crc = ComputeCrc32(plain);
                    plain.CopyTo(chunkBuf.AsSpan(0, chunkLen));
                    BuildChunkCursor(seqId, (uint)idx, dir: 0, tag);
                    ApplyFrameCodec(_sessionFrameSeed, tag, 1, chunkBuf.AsSpan(0, chunkLen));
                }

                ushort flags = FlagEncoded;
                if (idx < chunkCount - 1)
                {
                    flags |= FlagMoreChunks;
                }

                WriteHeader(hdr, flags, opcode, 0, seqId, (uint)idx, (uint)chunkLen, (ulong)totalLen, crc);
                Marshal.Copy(hdr, 0, _frameBufferPtr, HeaderSize);
                if (chunkLen > 0)
                {
                    Marshal.Copy(chunkBuf, 0, _frameBufferPtr + HeaderSize, chunkLen);
                }

                if (!api.EventSet(_hReqEvent))
                {
                    throw new InvalidOperationException("Failed to signal request event.");
                }

                if (idx < chunkCount - 1)
                {
                    WaitForSignalWithWatchdog(api, _hRespEvent, timeoutMs: 30_000, ct);
                    Marshal.Copy(_frameBufferPtr, hdr, 0, HeaderSize);
                    ReadHeader(hdr, out uint ackMagic, out ushort ackVer, out ushort ackFlags, out _, out uint ackStatus, out ulong ackSeq, out uint ackIdx, out _, out _, out _);
                    if (ackMagic != FrameMagic || ackVer != FrameVersion || ackSeq != seqId || ackIdx != (uint)idx || (ackFlags & FlagChunkAck) == 0)
                    {
                        throw new InvalidOperationException($"Invalid chunk ACK (status={ackStatus}).");
                    }
                }
            }

            byte[]? respPayload = null;
            int respOffset = 0;
            uint expectedChunkIdx = 0;
            uint finalStatus = 0;

            while (true)
            {
                WaitForSignalWithWatchdog(api, _hRespEvent, timeoutMs: 90_000, ct);
                Marshal.Copy(_frameBufferPtr, hdr, 0, HeaderSize);
                ReadHeader(hdr, out uint magic, out ushort ver, out ushort rFlags, out uint rOp, out uint rStatus, out ulong rSeq, out uint rIdx, out uint rChunkLen, out ulong rTotalLen, out uint rCrc);

                if (magic != FrameMagic || ver != FrameVersion || rSeq != seqId || rIdx != expectedChunkIdx || rOp != opcode)
                {
                    throw new InvalidOperationException("Corrupted response frame header.");
                }
                if (rTotalLen > MaxTotalPayload || rChunkLen > MaxChunkSize)
                {
                    throw new InvalidOperationException("Response payload exceeds frame bounds.");
                }

                respPayload ??= new byte[(int)rTotalLen];
                finalStatus = rStatus;

                if (rChunkLen > 0)
                {
                    if (respOffset + (int)rChunkLen > respPayload.Length)
                    {
                        throw new InvalidOperationException("Response chunk overflows declared total length.");
                    }
                    Marshal.Copy(_frameBufferPtr + HeaderSize, respPayload, respOffset, (int)rChunkLen);
                    Span<byte> chunkSpan = respPayload.AsSpan(respOffset, (int)rChunkLen);
                    if ((rFlags & FlagEncoded) != 0)
                    {
                        BuildChunkCursor(seqId, rIdx, dir: 1, tag);
                        ApplyFrameCodec(_sessionFrameSeed, tag, 1, chunkSpan);
                    }
                    if (ComputeCrc32(chunkSpan) != rCrc)
                    {
                        throw new InvalidOperationException("Response chunk CRC mismatch.");
                    }
                    respOffset += (int)rChunkLen;
                }

                if ((rFlags & FlagMoreChunks) != 0)
                {
                    WriteHeader(hdr, FlagChunkAck, opcode, 0, seqId, expectedChunkIdx, 0, 0, 0);
                    Marshal.Copy(hdr, 0, _frameBufferPtr, HeaderSize);
                    if (!api.EventSet(_hReqEvent))
                    {
                        throw new InvalidOperationException("Failed to signal chunk ACK.");
                    }
                    expectedChunkIdx++;
                }
                else
                {
                    break;
                }
            }

            if (finalStatus != 0)
            {
                throw new InvalidOperationException($"Layout host returned error status {finalStatus}.");
            }

            if (respPayload is not null && respOffset != respPayload.Length)
            {
                throw new InvalidDataException("Incomplete frame payload.");
            }

            return respPayload ?? [];
        }

        private void EnsureSessionActive(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_hostProc is not null && !_hostProc.HasExited && _hArena != 0 && _frameBufferPtr != 0)
            {
                return;
            }

            ResetSessionUnlocked();

            string exePath = PrepareLayoutHostBinary();
            var api = HostApi.Value;

            byte[] slotBytes = RandomNumberGenerator.GetBytes(8);
            string slotHex = Convert.ToHexString(slotBytes).ToLowerInvariant();
            _sessionFrameSeed = ComputeFrameSeed(slotBytes);

            int hostPid = Environment.ProcessId;
            string mapName = FormatSlotHandleName(hostPid, slotBytes, 0x01);
            string reqName = FormatSlotHandleName(hostPid, slotBytes, 0x02);
            string respName = FormatSlotHandleName(hostPid, slotBytes, 0x03);
            string readyName = FormatSlotHandleName(hostPid, slotBytes, 0x04);

            nint hArena = api.SlotAlloc(new nint(-1), 0, PageReadWrite, 0, FrameArenaBytes, mapName);
            if (hArena == 0)
            {
                throw new InvalidOperationException("Failed to allocate layout buffer.");
            }

            nint frameView = api.SlotMap(hArena, ArenaMapAccess, 0, 0, FrameArenaBytes);
            if (frameView == 0)
            {
                api.HandleClose(hArena);
                throw new InvalidOperationException("Failed to map layout buffer.");
            }

            nint hReq = api.EventNew(0, bManualReset: false, bInitialState: false, reqName);
            nint hResp = api.EventNew(0, bManualReset: false, bInitialState: false, respName);
            nint hReady = api.EventNew(0, bManualReset: true, bInitialState: false, readyName);
            if (hReq == 0 || hResp == 0 || hReady == 0)
            {
                if (hReady != 0) api.HandleClose(hReady);
                if (hResp != 0) api.HandleClose(hResp);
                if (hReq != 0) api.HandleClose(hReq);
                api.SlotUnmap(frameView);
                api.HandleClose(hArena);
                throw new InvalidOperationException("Failed to create synchronization objects.");
            }

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
            };
            psi.ArgumentList.Add(UnpackLabelBytes(LblArgHost));
            psi.ArgumentList.Add(hostPid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(UnpackLabelBytes(LblArgToken));
            psi.ArgumentList.Add(slotHex);

            Process? proc = null;
            try
            {
                proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start layout host process.");

                var sw = Stopwatch.StartNew();
                bool ready = false;
                while (sw.ElapsedMilliseconds < 10_000)
                {
                    ct.ThrowIfCancellationRequested();
                    if (proc.HasExited)
                    {
                        throw new InvalidOperationException($"Layout host exited early with code {proc.ExitCode}.");
                    }
                    uint wait = api.EventWait(hReady, 50);
                    if (wait == WaitSignaled)
                    {
                        ready = true;
                        break;
                    }
                    if (proc.HasExited)
                    {
                        throw new InvalidOperationException($"Layout host exited early with code {proc.ExitCode}.");
                    }
                }

                if (!ready)
                {
                    throw new TimeoutException("Timed out waiting for layout host readiness.");
                }

                _hostProc = proc;
                _hArena = hArena;
                _frameBufferPtr = frameView;
                _hReqEvent = hReq;
                _hRespEvent = hResp;
                _hReadyEvent = hReady;
                _seqId = 0;
            }
            catch
            {
                if (proc is not null)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    try { proc.Dispose(); } catch { }
                }
                api.HandleClose(hReady);
                api.HandleClose(hResp);
                api.HandleClose(hReq);
                api.SlotUnmap(frameView);
                api.HandleClose(hArena);
                throw;
            }
        }

        private void WaitForSignalWithWatchdog(HostApiTable api, nint hEvent, int timeoutMs, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                uint wait = api.EventWait(hEvent, 100);
                if (wait == WaitSignaled)
                {
                    return;
                }
                if (wait != WaitTimedOut)
                {
                    throw new InvalidOperationException("Wait failed on frame signal.");
                }
                if (_hostProc is null || _hostProc.HasExited)
                {
                    throw new InvalidOperationException("Layout host exited unexpectedly.");
                }
                if (sw.ElapsedMilliseconds >= timeoutMs)
                {
                    throw new TimeoutException("Layout host operation timed out.");
                }
            }
        }

        private void ResetSessionUnlocked()
        {
            try
            {
                var api = HostApi.IsValueCreated ? HostApi.Value : null;
                if (_hostProc is not null)
                {
                    try { if (!_hostProc.HasExited) _hostProc.Kill(entireProcessTree: true); } catch { }
                    try { _hostProc.Dispose(); } catch { }
                    _hostProc = null;
                }
                if (api is not null)
                {
                    if (_hReadyEvent != 0) { api.HandleClose(_hReadyEvent); _hReadyEvent = 0; }
                    if (_hRespEvent != 0) { api.HandleClose(_hRespEvent); _hRespEvent = 0; }
                    if (_hReqEvent != 0) { api.HandleClose(_hReqEvent); _hReqEvent = 0; }
                    if (_frameBufferPtr != 0) { api.SlotUnmap(_frameBufferPtr); _frameBufferPtr = 0; }
                    if (_hArena != 0) { api.HandleClose(_hArena); _hArena = 0; }
                }
            }
            catch { }
        }

        private void ShutdownSession()
        {
            if (Volatile.Read(ref _disposedState) != 0) return;
            bool locked = false;
            try
            {
                locked = _ipcGate.Wait(2000);
                if (!locked) return;
                if (Volatile.Read(ref _disposedState) != 0) return;

                if (_hostProc is not null && !_hostProc.HasExited && _frameBufferPtr != 0)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(1000);
                        TransactUnlocked(OpShutdown, [], cts.Token);
                        _hostProc.WaitForExit(500);
                    }
                    catch { }
                }
                ResetSessionUnlocked();
            }
            catch (ObjectDisposedException) { }
            catch { }
            finally
            {
                if (locked)
                {
                    try { _ipcGate.Release(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposedState, 1) != 0) return;

            try { _disposeCts.Cancel(); } catch { }

            bool locked = false;
            try
            {
                locked = _ipcGate.Wait(3000);
                if (!locked)
                {
                    return;
                }

                if (_hostProc is not null && !_hostProc.HasExited && _frameBufferPtr != 0)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(1000);
                        TransactUnlocked(OpShutdown, [], cts.Token);
                        _hostProc.WaitForExit(500);
                    }
                    catch { }
                }
                ResetSessionUnlocked();
            }
            catch (ObjectDisposedException) { }
            catch { }
            finally
            {
                if (locked)
                {
                    try { _ipcGate.Release(); } catch { }
                    try { _ipcGate.Dispose(); } catch { }
                    try { _disposeCts.Dispose(); } catch { }
                }
            }
        }

        // =====================================================================
        // Embedded layout host binary preparation
        // =====================================================================

        private string PrepareLayoutHostBinary()
        {
            if (!string.IsNullOrEmpty(_hostBinaryPath) && File.Exists(_hostBinaryPath))
            {
                return _hostBinaryPath;
            }

            Assembly asm = typeof(OcrFrameRuntimeBridge).Assembly;
            string suffix = UnpackLabelBytes(LblPayloadSuffix);
            string? resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(resName))
            {
                throw new InvalidOperationException("Embedded layout engine payload not found.");
            }

            using Stream resStream = asm.GetManifestResourceStream(resName)
                ?? throw new InvalidOperationException("Unable to open embedded layout engine payload.");
            using var ms = new MemoryStream();
            resStream.CopyTo(ms);
            byte[] packedPayload = ms.ToArray();
            if (packedPayload.Length <= 16)
            {
                throw new InvalidDataException("Embedded layout engine payload is truncated.");
            }

            ReadOnlySpan<byte> salt = packedPayload.AsSpan(0, 16);
            Span<byte> seedA = stackalloc byte[16];
            CombineLayoutWeights(
                0x82BB76FAu, 0x6240A224u, 0xFD9807F5u, 0xCFDD6A5Eu,
                0xA55A3C69u, 0xB44B2D78u, 0xC33C1E87u, 0xD22D0F96u,
                seedA);

            Span<byte> seedMaterial = stackalloc byte[32];
            seedA.CopyTo(seedMaterial[..16]);
            salt.CopyTo(seedMaterial[16..]);
            Span<byte> frameSeed = stackalloc byte[32];
            SHA256.HashData(seedMaterial, frameSeed);

            byte[] binBytes = new byte[packedPayload.Length - 16];
            packedPayload.AsSpan(16).CopyTo(binBytes);
            ApplyFrameCodec(frameSeed, salt[..12], 1, binBytes);

            Span<byte> binHash = stackalloc byte[32];
            SHA256.HashData(binBytes, binHash);
            string hex8 = Convert.ToHexString(binHash)[..8].ToLowerInvariant();

            string rtDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "weixinORC",
                "rt",
                hex8);
            string exeName = UnpackLabelBytes(LblHostExe);
            string exePath = Path.Combine(rtDir, exeName);
            string mutexName = UnpackLabelBytes(LblGuardPrefix) + hex8;

            using var mutex = new Mutex(false, mutexName);
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
                catch (AbandonedMutexException) { acquired = true; }

                bool needWrite = true;
                if (File.Exists(exePath))
                {
                    var fi = new FileInfo(exePath);
                    if (fi.Length == binBytes.Length)
                    {
                        using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        Span<byte> existingHash = stackalloc byte[32];
                        SHA256.HashData(fs, existingHash);
                        if (CryptographicOperations.FixedTimeEquals(existingHash, binHash))
                        {
                            needWrite = false;
                        }
                    }
                }

                if (needWrite)
                {
                    Directory.CreateDirectory(rtDir);
                    string tmp = exePath + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
                    try
                    {
                        File.WriteAllBytes(tmp, binBytes);
                        File.Move(tmp, exePath, overwrite: true);
                    }
                    finally
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    }
                }
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }

            _hostBinaryPath = exePath;
            return exePath;
        }

        // =====================================================================
        // Frame codec, checksum, and host binding helpers
        // =====================================================================

        private static HostApiTable LoadHostApi()
        {
            nint lib = NativeLibrary.Load(UnpackLabelBytes(LblHostMod));
            return new HostApiTable
            {
                SlotAlloc = ResolveHostProc<ProcSlotAlloc>(lib, LblSlotAlloc),
                SlotMap = ResolveHostProc<ProcSlotMap>(lib, LblSlotMap),
                SlotUnmap = ResolveHostProc<ProcSlotUnmap>(lib, LblSlotUnmap),
                EventNew = ResolveHostProc<ProcEventNew>(lib, LblEventNew),
                EventSet = ResolveHostProc<ProcEventSet>(lib, LblEventSet),
                EventWait = ResolveHostProc<ProcEventWait>(lib, LblEventWait),
                HandleClose = ResolveHostProc<ProcHandleClose>(lib, LblHandleClose)
            };
        }

        private static T ResolveHostProc<T>(nint lib, ReadOnlySpan<byte> packedLabel) where T : Delegate
        {
            nint addr = NativeLibrary.GetExport(lib, UnpackLabelBytes(packedLabel));
            return Marshal.GetDelegateForFunctionPointer<T>(addr);
        }

        private static string UnpackLabelBytes(ReadOnlySpan<byte> packed)
        {
            byte seed = (byte)(packed[0] ^ 0x5E);
            byte stride = (byte)(packed[1] ^ 0xA3);
            Span<char> chars = stackalloc char[packed.Length - 2];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = (char)(packed[i + 2] ^ (byte)(seed + i * stride));
            }
            return new string(chars);
        }

        private static void CombineLayoutWeights(
            uint a0, uint a1, uint a2, uint a3,
            uint m0, uint m1, uint m2, uint m3,
            Span<byte> dst)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dst[..4], a0 ^ m0);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), a1 ^ m1);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8, 4), a2 ^ m2);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(12, 4), a3 ^ m3);
        }

        private static byte[] ComputeFrameSeed(ReadOnlySpan<byte> slotBytes)
        {
            Span<byte> seedWords = stackalloc byte[16];
            CombineLayoutWeights(
                0xDE0CB594u, 0x5147CE3Eu, 0x6B1DFAD8u, 0x7ECF1F0Au,
                0x3A719C25u, 0x4B82AD36u, 0x5C93BE47u, 0x6DA4CF58u,
                seedWords);
            Span<byte> input = stackalloc byte[24];
            seedWords.CopyTo(input[..16]);
            slotBytes.CopyTo(input[16..24]);
            return SHA256.HashData(input);
        }

        private static string FormatSlotHandleName(int hostPid, ReadOnlySpan<byte> slotBytes, byte kind)
        {
            Span<byte> slotSalt = stackalloc byte[16];
            CombineLayoutWeights(
                0x9830840Au, 0xA40C725Bu, 0xED9523E0u, 0x7FE3AEE6u,
                0x11223344u, 0x55667788u, 0x99AABBCCu, 0xDDEEFF00u,
                slotSalt);

            Span<byte> input = stackalloc byte[29];
            slotSalt.CopyTo(input[..16]);
            BinaryPrimitives.WriteUInt32LittleEndian(input.Slice(16, 4), unchecked((uint)hostPid));
            slotBytes.CopyTo(input.Slice(20, 8));
            input[28] = kind;

            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(input, digest);
            string hex16 = Convert.ToHexString(digest[..16]).ToLowerInvariant();
            return UnpackLabelBytes(LblSlotPrefix) + hex16;
        }

        private static void BuildChunkCursor(ulong seqId, uint chunkIdx, uint dir, Span<byte> tag12)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(tag12[..8], seqId);
            BinaryPrimitives.WriteUInt32LittleEndian(tag12.Slice(8, 4), (chunkIdx << 1) | dir);
        }

        private static void ApplyFrameCodec(ReadOnlySpan<byte> seed32, ReadOnlySpan<byte> iv12, uint counter, Span<byte> data)
        {
            Span<uint> init = stackalloc uint[16];
            init[0] = 0x7E5E4529u ^ 0x1F2E3D4Cu;
            init[1] = 0x191B2833u ^ 0x2A3B4C5Du;
            init[2] = 0x4C247A5Au ^ 0x35465768u;
            init[3] = 0x2B710707u ^ 0x40516273u;
            for (int i = 0; i < 8; i++)
            {
                init[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(seed32.Slice(i * 4, 4));
            }
            init[12] = counter;
            init[13] = BinaryPrimitives.ReadUInt32LittleEndian(iv12[..4]);
            init[14] = BinaryPrimitives.ReadUInt32LittleEndian(iv12.Slice(4, 4));
            init[15] = BinaryPrimitives.ReadUInt32LittleEndian(iv12.Slice(8, 4));

            Span<uint> x = stackalloc uint[16];
            Span<byte> block = stackalloc byte[64];

            int offset = 0;
            while (offset < data.Length)
            {
                init.CopyTo(x);
                for (int r = 0; r < 10; r++)
                {
                    MixFrameQuad(ref x[0], ref x[4], ref x[8], ref x[12]);
                    MixFrameQuad(ref x[1], ref x[5], ref x[9], ref x[13]);
                    MixFrameQuad(ref x[2], ref x[6], ref x[10], ref x[14]);
                    MixFrameQuad(ref x[3], ref x[7], ref x[11], ref x[15]);
                    MixFrameQuad(ref x[0], ref x[5], ref x[10], ref x[15]);
                    MixFrameQuad(ref x[1], ref x[6], ref x[11], ref x[12]);
                    MixFrameQuad(ref x[2], ref x[7], ref x[8], ref x[13]);
                    MixFrameQuad(ref x[3], ref x[4], ref x[9], ref x[14]);
                }

                for (int i = 0; i < 16; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(i * 4, 4), unchecked(x[i] + init[i]));
                }

                int take = Math.Min(64, data.Length - offset);
                for (int i = 0; i < take; i++)
                {
                    data[offset + i] ^= block[i];
                }

                offset += take;
                init[12] = unchecked(init[12] + 1);
            }
        }

        private static void MixFrameQuad(ref uint a, ref uint b, ref uint c, ref uint d)
        {
            a = unchecked(a + b); d = BitOperations.RotateLeft(d ^ a, 16);
            c = unchecked(c + d); b = BitOperations.RotateLeft(b ^ c, 12);
            a = unchecked(a + b); d = BitOperations.RotateLeft(d ^ a, 8);
            c = unchecked(c + d); b = BitOperations.RotateLeft(b ^ c, 7);
        }

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }

        private static uint ComputeCrc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            uint[] table = Crc32Table;
            for (int i = 0; i < data.Length; i++)
            {
                crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        // =====================================================================
        // Frame header and binary primitive serialization
        // =====================================================================

        private static void WriteHeader(
            byte[] hdr,
            ushort flags,
            uint opcode,
            uint status,
            ulong seqId,
            uint chunkIdx,
            uint chunkLen,
            ulong totalLen,
            uint crc32)
        {
            Array.Clear(hdr, 0, HeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), FrameMagic);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(4, 2), FrameVersion);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(6, 2), flags);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), opcode);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), status);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(16, 8), seqId);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(24, 4), chunkIdx);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(28, 4), chunkLen);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(32, 8), totalLen);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(40, 4), crc32);
        }

        private static void ReadHeader(
            ReadOnlySpan<byte> hdr,
            out uint magic,
            out ushort version,
            out ushort flags,
            out uint opcode,
            out uint status,
            out ulong seqId,
            out uint chunkIdx,
            out uint chunkLen,
            out ulong totalLen,
            out uint crc32)
        {
            magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]);
            version = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(4, 2));
            flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(6, 2));
            opcode = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            status = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4));
            seqId = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(16, 8));
            chunkIdx = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(24, 4));
            chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(28, 4));
            totalLen = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(32, 8));
            crc32 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(40, 4));
        }

        private static void WriteBool(List<byte> buf, bool v) => buf.Add(v ? (byte)1 : (byte)0);

        private static void WriteU64(List<byte> buf, ulong v)
        {
            Span<byte> tmp = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, v);
            buf.AddRange(tmp);
        }

        private static void WriteU32(List<byte> buf, uint v)
        {
            Span<byte> tmp = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, v);
            buf.AddRange(tmp);
        }

        private static void WriteBytes(List<byte> buf, ReadOnlySpan<byte> bytes)
        {
            WriteU32(buf, (uint)bytes.Length);
            buf.AddRange(bytes);
        }

        private static void WriteString(List<byte> buf, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                WriteU32(buf, 0);
                return;
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            WriteU32(buf, (uint)utf8.Length);
            buf.AddRange(utf8);
        }

        private static bool ReadBool(ReadOnlySpan<byte> buf, ref int pos)
        {
            if (pos >= buf.Length) throw new InvalidDataException("Unexpected end of frame.");
            return buf[pos++] != 0;
        }

        private static uint ReadU32(ReadOnlySpan<byte> buf, ref int pos)
        {
            if (pos + 4 > buf.Length) throw new InvalidDataException("Unexpected end of frame.");
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(pos, 4));
            pos += 4;
            return v;
        }

        private static ulong ReadU64(ReadOnlySpan<byte> buf, ref int pos)
        {
            if (pos + 8 > buf.Length) throw new InvalidDataException("Unexpected end of frame.");
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(pos, 8));
            pos += 8;
            return v;
        }

        private static byte[] ReadBytes(ReadOnlySpan<byte> buf, ref int pos)
        {
            uint len = ReadU32(buf, ref pos);
            if (len > MaxTotalPayload || pos + (int)len > buf.Length)
            {
                throw new InvalidDataException("Invalid byte array length in frame.");
            }
            byte[] res = buf.Slice(pos, (int)len).ToArray();
            pos += (int)len;
            return res;
        }

        private static string ReadString(ReadOnlySpan<byte> buf, ref int pos)
        {
            uint len = ReadU32(buf, ref pos);
            if (len > MaxTotalPayload || pos + (int)len > buf.Length)
            {
                throw new InvalidDataException("Invalid string length in frame.");
            }
            if (len == 0) return string.Empty;
            string s = Encoding.UTF8.GetString(buf.Slice(pos, (int)len));
            pos += (int)len;
            return s;
        }

        private static byte[]? TryParseHexBytes(string? hex, int expectedByteLen)
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;
            string clean = hex.Trim();
            if (clean.Length != expectedByteLen * 2) return null;
            try
            {
                return Convert.FromHexString(clean);
            }
            catch
            {
                return null;
            }
        }
    }
}
