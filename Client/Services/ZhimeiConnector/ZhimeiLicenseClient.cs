using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Client.Services.ZhimeiConnector
{
    public sealed class LicenseStatusResult
    {
        public bool Success { get; init; }
        public int ErrorCode { get; init; }
        public string Message { get; init; } = string.Empty;
        public string OrgName { get; init; } = string.Empty;
        public int ThirdAccountId { get; init; }
        public string Label { get; init; } = string.Empty;
        public bool Bound { get; init; }
        public string Platform { get; init; } = string.Empty; // "" | "wechat" | "wechat_work"
        public string BoundUserId { get; init; } = string.Empty;
        public string BoundDisplayName { get; init; } = string.Empty;
        public string BoundAvatarUrl { get; init; } = string.Empty;
        public bool Disabled { get; init; }
        public bool IsNetworkError { get; init; }
    }

    /// <summary>
    /// Thin HTTP adapter for two-tier License status inspection and first-time binding.
    /// When Party A provides the official production License endpoints/fields,
    /// ONLY this single file needs to be adapted!
    /// </summary>
    public static class ZhimeiLicenseClient
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

        public static async Task<LicenseStatusResult> InspectStatusAsync(
            string httpBaseUrl,
            string orgLicense,
            string personalLicense,
            CancellationToken ct = default)
        {
            string baseUrl = (httpBaseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return new LicenseStatusResult { Success = false, Message = "服务端 HTTP 地址未在编译配置中指定。" };
            }

            string url = $"{baseUrl}/api/v1/license/status";
            try
            {
                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("org_license", (orgLicense ?? string.Empty).Trim());
                    w.WriteString("personal_license", (personalLicense ?? string.Empty).Trim());
                    w.WriteString("connector_key", (personalLicense ?? string.Empty).Trim());
                    w.WriteEndObject();
                }

                using var content = new ByteArrayContent(ms.ToArray());
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var resp = await Http.PostAsync(url, content, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);

                if (!resp.IsSuccessStatusCode)
                {
                    return new LicenseStatusResult
                    {
                        Success = false,
                        ErrorCode = (int)resp.StatusCode,
                        Message = $"查询 License 状态失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(body)}"
                    };
                }

                return ParseLicenseResponse(body);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new LicenseStatusResult
                {
                    Success = false,
                    IsNetworkError = true,
                    Message = $"无法连接授权服务端（{baseUrl}）：{ex.Message}"
                };
            }
        }

        public static async Task<LicenseStatusResult> BindAsync(
            string httpBaseUrl,
            string orgLicense,
            string personalLicense,
            string platform,
            string thirdPartyUserId,
            string displayName,
            string avatarUrl,
            CancellationToken ct = default)
        {
            string baseUrl = (httpBaseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return new LicenseStatusResult { Success = false, Message = "服务端 HTTP 地址未在编译配置中指定。" };
            }

            string url = $"{baseUrl}/api/v1/license/bind";
            try
            {
                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("org_license", (orgLicense ?? string.Empty).Trim());
                    w.WriteString("personal_license", (personalLicense ?? string.Empty).Trim());
                    w.WriteString("connector_key", (personalLicense ?? string.Empty).Trim());
                    w.WriteString("platform", ConnectorConfigService.NormalizePlatform(platform));
                    w.WriteString("third_party_user_id", (thirdPartyUserId ?? string.Empty).Trim());
                    w.WriteString("display_name", (displayName ?? string.Empty).Trim());
                    w.WriteString("avatar_url", (avatarUrl ?? string.Empty).Trim());
                    w.WriteEndObject();
                }

                using var content = new ByteArrayContent(ms.ToArray());
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var resp = await Http.PostAsync(url, content, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);

                if (!resp.IsSuccessStatusCode)
                {
                    return new LicenseStatusResult
                    {
                        Success = false,
                        ErrorCode = (int)resp.StatusCode,
                        Message = $"绑定 License 失败（HTTP {(int)resp.StatusCode}）：{TrimSnippet(body)}"
                    };
                }

                return ParseLicenseResponse(body);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new LicenseStatusResult
                {
                    Success = false,
                    IsNetworkError = true,
                    Message = $"无法连接授权服务端（{baseUrl}）：{ex.Message}"
                };
            }
        }

        private static LicenseStatusResult ParseLicenseResponse(string body)
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            var d = r.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object ? dataEl : r;

            bool ok = !r.TryGetProperty("success", out var okEl) || okEl.ValueKind != JsonValueKind.False;
            int errCode = ZhimeiImProtocol.GetInt(d, "error_code", ZhimeiImProtocol.GetInt(r, "error_code"));
            string msg = ZhimeiImProtocol.GetStr(d, "message", ZhimeiImProtocol.GetStr(r, "message", ZhimeiImProtocol.GetStr(d, "reason")));

            if (!ok || errCode > 0)
            {
                string finalMsg = !string.IsNullOrWhiteSpace(msg)
                    ? msg
                    : ZhimeiImProtocol.ClassifyAuthError(errCode, msg).Description;
                return new LicenseStatusResult
                {
                    Success = false,
                    ErrorCode = errCode,
                    Message = finalMsg,
                    Bound = ZhimeiImProtocol.GetBool(d, "bound", ZhimeiImProtocol.GetBool(r, "bound")),
                    Platform = ZhimeiImProtocol.GetStr(d, "platform", ZhimeiImProtocol.GetStr(r, "platform")),
                    BoundUserId = ZhimeiImProtocol.GetStr(d, "bound_user_id", ZhimeiImProtocol.GetStr(r, "bound_user_id")),
                    BoundDisplayName = ZhimeiImProtocol.GetStr(d, "bound_display_name", ZhimeiImProtocol.GetStr(r, "bound_display_name"))
                };
            }

            return new LicenseStatusResult
            {
                Success = true,
                ErrorCode = 0,
                Message = string.IsNullOrWhiteSpace(msg) ? "OK" : msg,
                OrgName = ZhimeiImProtocol.GetStr(d, "org_name", ZhimeiImProtocol.GetStr(r, "org_name")),
                ThirdAccountId = ZhimeiImProtocol.GetInt(d, "third_account_id", ZhimeiImProtocol.GetInt(r, "third_account_id")),
                Label = ZhimeiImProtocol.GetStr(d, "label", ZhimeiImProtocol.GetStr(r, "label")),
                Bound = ZhimeiImProtocol.GetBool(d, "bound", ZhimeiImProtocol.GetBool(r, "bound")),
                Platform = ZhimeiImProtocol.GetStr(d, "platform", ZhimeiImProtocol.GetStr(r, "platform")),
                BoundUserId = ZhimeiImProtocol.GetStr(d, "bound_user_id", ZhimeiImProtocol.GetStr(r, "bound_user_id")),
                BoundDisplayName = ZhimeiImProtocol.GetStr(d, "bound_display_name", ZhimeiImProtocol.GetStr(r, "bound_display_name")),
                BoundAvatarUrl = ZhimeiImProtocol.GetStr(d, "bound_avatar_url", ZhimeiImProtocol.GetStr(r, "bound_avatar_url")),
                Disabled = ZhimeiImProtocol.GetBool(d, "disabled", ZhimeiImProtocol.GetBool(r, "disabled"))
            };
        }

        private static string TrimSnippet(string s)
        {
            string clean = (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length <= 160 ? clean : clean[..160] + "...";
        }
    }
}
