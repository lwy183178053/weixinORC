using System.Net;
using Client.Models;

namespace Client.Services
{
    public sealed class ApiResult<T>
    {
        public bool IsSuccess { get; init; }
        public T? Data { get; init; }
        public HttpStatusCode StatusCode { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;

        public static ApiResult<T> Ok(T data, HttpStatusCode statusCode = HttpStatusCode.OK) =>
            new() { IsSuccess = true, Data = data, StatusCode = statusCode };

        public static ApiResult<T> Fail(string message, HttpStatusCode statusCode = 0) =>
            new() { IsSuccess = false, ErrorMessage = message, StatusCode = statusCode };
    }

    /// <summary>
    /// 100% local in-process workbench data &amp; direct LLM facade (replaces external Go HTTP backend).
    /// All customer/group/message/media storage runs directly on LocalWorkbenchStore (SQLite + local media folder),
    /// and all AI calls go directly from Client.exe to the user-configured OpenAI-compatible LLM via LocalDirectAiService.
    /// Zero dependency on any external server process or port.
    /// </summary>
    public sealed class BackendApiClient : IDisposable
    {
        private readonly BoundedLruCache<string, byte[]> _avatarCache = new(
            maxEntries: 400, maxTotalBytes: 24L * 1024 * 1024, sizeSelector: b => b.Length, comparer: StringComparer.Ordinal);
        private readonly BoundedLruCache<string, byte[]> _chatImageCache = new(
            maxEntries: 150, maxTotalBytes: 48L * 1024 * 1024, sizeSelector: b => b.Length, comparer: StringComparer.Ordinal);
        private readonly BoundedLruCache<string, byte[]> _chatAudioCache = new(
            maxEntries: 80, maxTotalBytes: 24L * 1024 * 1024, sizeSelector: b => b.Length, comparer: StringComparer.Ordinal);

        public LocalWorkbenchStore Store { get; }
        public LocalDirectAiService DirectAi { get; }

        public BackendApiClient()
        {
            Store = new LocalWorkbenchStore();
            DirectAi = new LocalDirectAiService(Store);
            RefreshLocalIdentity();
        }

        public string BaseUrl => "local://workbench";
        public string AdminWebUrl => string.Empty;
        public string? AccessToken => "local-single-exe";
        public EmployeeIdentity CurrentEmployee { get; private set; } = new()
        {
            EmployeeId = "local",
            Account = "local",
            DisplayName = "本地工作台"
        };
        public bool IsAuthenticated => true;

        public void SetBaseUrl(string rawUrl)
        {
            // No-op in standalone local mode (kept for backward compatibility)
        }

        public void RefreshLocalIdentity(string? customDisplayName = null)
        {
            string name = !string.IsNullOrWhiteSpace(customDisplayName)
                ? customDisplayName.Trim()
                : (!string.IsNullOrWhiteSpace(AppServices.Settings.Current.LocalOperatorName)
                    ? AppServices.Settings.Current.LocalOperatorName.Trim()
                    : "本地工作台");
            CurrentEmployee = new EmployeeIdentity
            {
                EmployeeId = "local",
                Account = Environment.UserName,
                DisplayName = name
            };
        }

        public Task<ApiResult<string>> CheckHealthAsync(CancellationToken ct = default) =>
            Task.FromResult(ApiResult<string>.Ok("本地单机引擎运行正常", HttpStatusCode.OK));

        public Task<ApiResult<LoginResponse>> LoginAsync(string account, string password, CancellationToken ct = default)
        {
            RefreshLocalIdentity(string.IsNullOrWhiteSpace(account) ? null : account);
            return Task.FromResult(ApiResult<LoginResponse>.Ok(new LoginResponse
            {
                Token = "local-single-exe",
                ExpiresAt = DateTimeOffset.UtcNow.AddYears(10),
                Employee = CurrentEmployee
            }));
        }

        public Task<ApiResult<bool>> LogoutAsync(CancellationToken ct = default) =>
            Task.FromResult(ApiResult<bool>.Ok(true));

        // ---- Customers ----

        public Task<ApiResult<CustomerListResponse>> ListCustomersAsync(int limit = 100, long cursor = 0, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<CustomerListResponse>.Ok(Store.ListCustomers(limit, cursor)), ct);

        public Task<List<CustomerDto>> ListAllCustomersAsync(int maxItems = 2000, CancellationToken ct = default) =>
            FetchAllPagesAsync(
                (cursor, token) => ListCustomersAsync(limit: 200, cursor: cursor, ct: token),
                d => d.Items,
                d => d.NextCursor,
                maxItems,
                ct);

        public Task<ApiResult<CustomerDto>> UpdateCustomerAsync(long customerId, CreateCustomerRequest payload, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var updated = Store.UpdateCustomer(customerId, payload);
                return updated is not null ? ApiResult<CustomerDto>.Ok(updated) : ApiResult<CustomerDto>.Fail("未找到该客户档案。", HttpStatusCode.NotFound);
            }, ct);

        public Task<ApiResult<bool>> DeleteCustomerAsync(long customerId, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<bool>.Ok(Store.DeleteCustomer(customerId)), ct);

        public Task<ApiResult<CustomerDto>> UploadCustomerAvatarAsync(long customerId, byte[] imageBytes, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                string url = Store.SaveMediaBytes("avatars", imageBytes);
                _avatarCache.Set(url, imageBytes);
                var dto = Store.SetCustomerAvatar(customerId, url);
                return dto is not null ? ApiResult<CustomerDto>.Ok(dto) : ApiResult<CustomerDto>.Fail("未找到客户档案。", HttpStatusCode.NotFound);
            }, ct);

        public Task<ApiResult<CustomerDto>> DeleteCustomerAvatarAsync(long customerId, string? oldAvatarUrl = null, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                if (!string.IsNullOrWhiteSpace(oldAvatarUrl)) _avatarCache.Remove(oldAvatarUrl);
                var dto = Store.SetCustomerAvatar(customerId, string.Empty);
                return dto is not null ? ApiResult<CustomerDto>.Ok(dto) : ApiResult<CustomerDto>.Fail("未找到客户档案。", HttpStatusCode.NotFound);
            }, ct);

        public Task<byte[]?> DownloadAvatarBytesAsync(string? avatarUrl, CancellationToken ct = default) =>
            ReadLocalMediaCachedAsync(avatarUrl, _avatarCache, ct);

        public Task<ApiResult<UploadChatImageResponse>> UploadChatImageAsync(byte[] imageBytes, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                string url = Store.SaveMediaBytes("images", imageBytes);
                _chatImageCache.Set(url, imageBytes);
                return ApiResult<UploadChatImageResponse>.Ok(new UploadChatImageResponse { ImageUrl = url });
            }, ct);

        public Task<byte[]?> DownloadChatImageBytesAsync(string? imageUrl, CancellationToken ct = default) =>
            ReadLocalMediaCachedAsync(imageUrl, _chatImageCache, ct);

        public Task<ApiResult<UploadChatAudioResponse>> UploadChatAudioAsync(byte[] audioBytes, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                string url = Store.SaveMediaBytes("audio", audioBytes, ".wav");
                _chatAudioCache.Set(url, audioBytes);
                return ApiResult<UploadChatAudioResponse>.Ok(new UploadChatAudioResponse { AudioUrl = url });
            }, ct);

        public Task<byte[]?> DownloadChatAudioBytesAsync(string? audioUrl, CancellationToken ct = default) =>
            ReadLocalMediaCachedAsync(audioUrl, _chatAudioCache, ct);

        public Task<string?> DownloadChatVideoToTempFileAsync(string? videoUrl, CancellationToken ct = default) =>
            Task.FromResult(Store.TryResolveMediaFilePath(videoUrl));

        private Task<byte[]?> ReadLocalMediaCachedAsync(string? mediaUrl, BoundedLruCache<string, byte[]> cache, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(mediaUrl)) return Task.FromResult<byte[]?>(null);
            if (cache.TryGetValue(mediaUrl, out var cached)) return Task.FromResult<byte[]?>(cached);
            return Task.Run(() =>
            {
                byte[]? bytes = Store.TryReadMediaBytes(mediaUrl);
                if (bytes is { Length: > 0 }) cache.Set(mediaUrl, bytes);
                return bytes;
            }, ct);
        }

        public Task<ApiResult<MessageListResponse>> ListCustomerMessagesAsync(long customerId, int limit = 100, long cursor = 0, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<MessageListResponse>.Ok(Store.ListCustomerMessages(customerId, limit, cursor)), ct);

        public Task<ApiResult<MessageDto>> CreateCustomerMessageAsync(
            long customerId, string direction, string content, string? imageUrl = null, string? sentAtIso = null, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<MessageDto>.Ok(
                Store.CreateCustomerMessage(customerId, direction, content.Trim(), imageUrl?.Trim() ?? string.Empty, sentAtIso)), ct);

        public Task<ApiResult<MessageDto>> UpdateCustomerMessageAsync(
            long customerId, long messageId, string direction, string content, string? imageUrl = null, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var dto = Store.UpdateCustomerMessage(customerId, messageId, direction, content.Trim(), imageUrl?.Trim() ?? string.Empty);
                return dto is not null ? ApiResult<MessageDto>.Ok(dto) : ApiResult<MessageDto>.Fail("未找到该消息。", HttpStatusCode.NotFound);
            }, ct);

        // ---- Groups ----

        public Task<ApiResult<GroupListResponse>> ListGroupsAsync(int limit = 100, long cursor = 0, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<GroupListResponse>.Ok(Store.ListGroups(limit, cursor)), ct);

        public Task<List<GroupDto>> ListAllGroupsAsync(int maxItems = 1000, CancellationToken ct = default) =>
            FetchAllPagesAsync(
                (cursor, token) => ListGroupsAsync(limit: 200, cursor: cursor, ct: token),
                d => d.Items,
                d => d.NextCursor,
                maxItems,
                ct);

        public Task<ApiResult<GroupDto>> UploadGroupAvatarAsync(long groupId, byte[] imageBytes, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                string url = Store.SaveMediaBytes("avatars", imageBytes);
                _avatarCache.Set(url, imageBytes);
                var dto = Store.SetGroupAvatar(groupId, url);
                return dto is not null ? ApiResult<GroupDto>.Ok(dto) : ApiResult<GroupDto>.Fail("未找到群组档案。", HttpStatusCode.NotFound);
            }, ct);

        public Task<ApiResult<GroupDto>> UpdateGroupAsync(long groupId, CreateGroupRequest payload, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var dto = Store.UpdateGroup(groupId, payload);
                return dto is not null ? ApiResult<GroupDto>.Ok(dto) : ApiResult<GroupDto>.Fail("未找到群组档案。", HttpStatusCode.NotFound);
            }, ct);

        public Task<ApiResult<GroupDto>> SetGroupAutoReplyAsync(long groupId, bool enabled, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var dto = Store.SetGroupAutoReply(groupId, enabled);
                return dto is not null ? ApiResult<GroupDto>.Ok(dto) : ApiResult<GroupDto>.Fail("未找到群组档案。", HttpStatusCode.NotFound);
            }, ct);

        public Task<ApiResult<GroupDto>> SetGroupWelcomeAsync(long groupId, bool enabled, string template, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var dto = Store.SetGroupWelcome(groupId, enabled, template?.Trim() ?? string.Empty);
                return dto is not null ? ApiResult<GroupDto>.Ok(dto) : ApiResult<GroupDto>.Fail("未找到群组档案。", HttpStatusCode.NotFound);
            }, ct);

        public Task<ApiResult<bool>> DeleteGroupAsync(long groupId, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<bool>.Ok(Store.DeleteGroup(groupId)), ct);

        public Task<ApiResult<GroupMemberListResponse>> ListGroupMembersAsync(long groupId, int limit = 100, long cursor = 0, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<GroupMemberListResponse>.Ok(Store.ListGroupMembers(groupId, limit, cursor)), ct);

        public Task<List<GroupMemberDto>> ListAllGroupMembersAsync(long groupId, int maxItems = 500, CancellationToken ct = default) =>
            FetchAllPagesAsync(
                (cursor, token) => ListGroupMembersAsync(groupId, limit: 200, cursor: cursor, ct: token),
                d => d.Items,
                d => d.NextCursor,
                maxItems,
                ct);

        public Task<ApiResult<GroupMemberDto>> UploadGroupMemberAvatarAsync(long groupId, long memberId, byte[] imageBytes, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                string url = Store.SaveMediaBytes("avatars", imageBytes);
                _avatarCache.Set(url, imageBytes);
                var dto = Store.SetGroupMemberAvatar(groupId, memberId, url);
                return dto is not null ? ApiResult<GroupMemberDto>.Ok(dto) : ApiResult<GroupMemberDto>.Fail("未找到群成员。", HttpStatusCode.NotFound);
            }, ct);

        public Task<ApiResult<GroupMessageListResponse>> ListGroupMessagesAsync(long groupId, int limit = 100, long cursor = 0, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<GroupMessageListResponse>.Ok(Store.ListGroupMessages(groupId, limit, cursor)), ct);

        public Task<ApiResult<GroupMessageDto>> CreateGroupMessageAsync(
            long groupId, string senderName, string direction, string content, string? imageUrl = null, string? sentAtIso = null, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<GroupMessageDto>.Ok(
                Store.CreateGroupMessage(groupId, senderName.Trim(), direction, content.Trim(), imageUrl?.Trim() ?? string.Empty, sentAtIso)), ct);

        public Task<ApiResult<GroupMessageDto>> UpdateGroupMessageAsync(
            long groupId, long messageId, string senderName, string direction, string content, string? imageUrl = null, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                var dto = Store.UpdateGroupMessage(groupId, messageId, senderName.Trim(), direction, content.Trim(), imageUrl?.Trim() ?? string.Empty);
                return dto is not null ? ApiResult<GroupMessageDto>.Ok(dto) : ApiResult<GroupMessageDto>.Fail("未找到群消息。", HttpStatusCode.NotFound);
            }, ct);

        // ---- Direct Local AI Gateway (Zero Go Backend, Zero Knowledge Base) ----

        public Task<ApiResult<AiStatusResponse>> GetAiStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(ApiResult<AiStatusResponse>.Ok(DirectAi.GetStatus()));

        public Task<ApiResult<AiCustomerSummaryResponse>> SummarizeCustomerWithAiAsync(long customerId, CancellationToken ct = default) =>
            DirectAi.SummarizeCustomerAsync(customerId, ct);

        public Task<ApiResult<AiChatResponse>> CustomerAiChatAsync(
            long customerId, IEnumerable<AiChatTurnDto> history, string message, IEnumerable<string>? images = null, CancellationToken ct = default) =>
            DirectAi.CustomerChatAsync(customerId, history, message, images, ct);

        public Task<ApiResult<AiCustomerSummaryResponse>> SummarizeGroupWithAiAsync(long groupId, CancellationToken ct = default) =>
            DirectAi.SummarizeGroupAsync(groupId, ct);

        public Task<ApiResult<AiChatResponse>> GroupAiChatAsync(
            long groupId, IEnumerable<AiChatTurnDto> history, string message, IEnumerable<string>? images = null, CancellationToken ct = default) =>
            DirectAi.GroupChatAsync(groupId, history, message, images, ct);

        public Task<ApiResult<AiChatResponse>> GenerateGroupAutoReplyAsync(
            long groupId,
            string senderName,
            string triggerMessage,
            string customPrompt,
            int maxReplyChars,
            IEnumerable<AutoReplyExamplePayload> examples,
            IEnumerable<string>? images = null,
            CancellationToken ct = default) =>
            DirectAi.GenerateGroupAutoReplyAsync(groupId, senderName, triggerMessage, customPrompt, maxReplyChars, examples, images, ct);

        public Task<ApiResult<AiChatResponse>> AgentAiChatAsync(
            IEnumerable<AiChatTurnDto> history, string message, IEnumerable<string>? images = null, CancellationToken ct = default) =>
            DirectAi.AgentChatAsync(history, message, images, ct);

        public Task<ApiResult<AiTranscribeResponse>> TranscribeChatAudioAsync(string audioUrl, CancellationToken ct = default) =>
            DirectAi.TranscribeAudioAsync(audioUrl, ct);

        // ---- WeChat Accounts & 4.x Direct Local Batch Sync ----

        public Task<List<WeChatAccountDto>> ListWeChatAccountsAsync(CancellationToken ct = default) =>
            Task.Run(() => Store.ListWeChatAccounts(), ct);

        public Task<ApiResult<WeChatAccountDto>> UpsertWeChatAccountAsync(
            string accountType, string wechatId, string nickname, string status = "online",
            string alias = "", string region = "", string signature = "", CancellationToken ct = default) =>
            Task.Run(() => ApiResult<WeChatAccountDto>.Ok(
                Store.UpsertWeChatAccount(accountType, wechatId, nickname, status, alias, region, signature)), ct);

        public Task<ApiResult<WeChatAccountDto>> UploadWeChatAccountAvatarAsync(long accountId, byte[] imageBytes, CancellationToken ct = default) =>
            Task.Run(() =>
            {
                string url = Store.SaveMediaBytes("avatars", imageBytes);
                _avatarCache.Set(url, imageBytes);
                var dto = Store.SetWeChatAccountAvatar(accountId, url);
                return dto is not null ? ApiResult<WeChatAccountDto>.Ok(dto) : ApiResult<WeChatAccountDto>.Fail("未找到微信账号。", HttpStatusCode.NotFound);
            }, ct);

        public Task<ApiResult<WeChatSyncCustomersResponse>> SyncWeChatCustomersAsync(
            List<WeChatSyncCustomerPayload> items, string ownerWxid = "", CancellationToken ct = default) =>
            Task.Run(() => ApiResult<WeChatSyncCustomersResponse>.Ok(Store.SyncWeChatCustomers(items, ownerWxid)), ct);

        public Task<ApiResult<WeChatSyncGroupsResponse>> SyncWeChatGroupsAsync(
            List<WeChatSyncGroupPayload> items, string ownerWxid = "", CancellationToken ct = default) =>
            Task.Run(() => ApiResult<WeChatSyncGroupsResponse>.Ok(Store.SyncWeChatGroups(items, ownerWxid)), ct);

        public Task<ApiResult<WeChatSyncMessagesResponse>> SyncCustomerMessagesAsync(
            long customerId, List<WeChatSyncMessagePayload> items, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<WeChatSyncMessagesResponse>.Ok(Store.SyncCustomerMessages(customerId, items)), ct);

        public Task<ApiResult<WeChatSyncMessagesResponse>> SyncGroupMessagesAsync(
            long groupId, List<WeChatSyncMessagePayload> items, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<WeChatSyncMessagesResponse>.Ok(Store.SyncGroupMessages(groupId, items)), ct);

        public Task<ApiResult<WeChatExistingIdsResponse>> CheckExistingMessageIdsAsync(
            string scope, long targetId, List<string> externalIds, CancellationToken ct = default) =>
            Task.Run(() => ApiResult<WeChatExistingIdsResponse>.Ok(Store.CheckExistingMessageIds(scope, targetId, externalIds)), ct);

        private static async Task<List<TItem>> FetchAllPagesAsync<TItem, TResp>(
            Func<long, CancellationToken, Task<ApiResult<TResp>>> fetchPage,
            Func<TResp, List<TItem>> getItems,
            Func<TResp, long> getNextCursor,
            int maxItems,
            CancellationToken ct)
        {
            var all = new List<TItem>();
            long cursor = 0;
            while (all.Count < maxItems)
            {
                var res = await fetchPage(cursor, ct);
                if (!res.IsSuccess || res.Data is null) break;
                var items = getItems(res.Data);
                if (items.Count == 0) break;
                all.AddRange(items);
                cursor = getNextCursor(res.Data);
                if (cursor <= 0) break;
            }
            return all;
        }

        public void Dispose()
        {
            Store.Dispose();
        }
    }
}
