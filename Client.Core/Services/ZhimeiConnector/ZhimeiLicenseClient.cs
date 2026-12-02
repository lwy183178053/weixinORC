using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Client.Services.ZhimeiConnector
{
    public sealed class OrgVerifyResult
    {
        public bool Success { get; init; }
        public int ErrorCode { get; init; }
        public string Message { get; init; } = string.Empty;
        public string OrgName { get; init; } = string.Empty;
        public string OrgLicense { get; init; } = string.Empty;
        public bool Disabled { get; init; }
        public bool IsNetworkError { get; init; }
        public bool IsOrgRevoked => !Success && !IsNetworkError && ErrorCode == 2001;
    }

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

        public static async Task<OrgVerifyResult> VerifyOrgAsync(
            string httpBaseUrl,
            string orgLicense,
            string connectorVersion = "1.3.0",
            CancellationToken ct = default)
        {
            string baseUrl = (httpBaseUrl ?? string.Empty).Trim().TrimEnd('/');
            string cleanOrg = (orgLicense ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return new OrgVerifyResult
                {
                    Success = false,
                    ErrorCode = 2001,
                    Message = "客户端未在编译配置中指定认证服务端地址，无法进行机构认证。"
                };
            }
            if (string.IsNullOrWhiteSpace(cleanOrg))
            {
                return new OrgVerifyResult
                {
                    Success = false,
                    ErrorCode = 2001,
                    Message = "客户端未在编译配置中注入有效的机构 License，无法使用本软件。"
                };
            }

            string url = $"{baseUrl}/api/v1/license/org/verify";
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("org_license", cleanOrg);
                    w.WriteString("connector_version", string.IsNullOrWhiteSpace(connectorVersion) ? "1.3.0" : connectorVersion.Trim());
                    w.WriteEndObject();
                }

                using var content = new ByteArrayContent(ms.ToArray());
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var resp = await Http.PostAsync(url, content, timeoutCts.Token);
                string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);

                if (!resp.IsSuccessStatusCode)
                {
                    return new OrgVerifyResult
                    {
                        Success = false,
                        ErrorCode = (int)resp.StatusCode,
                        IsNetworkError = (int)resp.StatusCode >= 500,
                        Message = $"机构认证服务返回异常（HTTP {(int)resp.StatusCode}）：{TrimSnippet(body)}"
                    };
                }

                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                var d = r.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object ? dataEl : r;
                bool ok = !r.TryGetProperty("success", out var okEl) || okEl.ValueKind != JsonValueKind.False;
                int errCode = ZhimeiImProtocol.GetInt(d, "error_code", ZhimeiImProtocol.GetInt(r, "error_code"));
                string msg = ZhimeiImProtocol.GetStr(d, "message", ZhimeiImProtocol.GetStr(r, "message", ZhimeiImProtocol.GetStr(d, "reason")));
                string orgName = ZhimeiImProtocol.GetStr(d, "org_name", ZhimeiImProtocol.GetStr(r, "org_name"));
                bool disabled = ZhimeiImProtocol.GetBool(d, "disabled", ZhimeiImProtocol.GetBool(r, "disabled"));

                if (!ok || errCode > 0 || disabled)
                {
                    return new OrgVerifyResult
                    {
                        Success = false,
                        ErrorCode = errCode > 0 ? errCode : 2001,
                        OrgLicense = cleanOrg,
                        OrgName = orgName,
                        Disabled = disabled,
                        Message = !string.IsNullOrWhiteSpace(msg)
                            ? msg
                            : (disabled ? "所属机构授权已被停用，请联系管理员。" : "机构授权不存在或已被服务端删除，无法使用本客户端。")
                    };
                }

                return new OrgVerifyResult
                {
                    Success = true,
                    ErrorCode = 0,
                    OrgLicense = cleanOrg,
                    OrgName = orgName,
                    Message = string.IsNullOrWhiteSpace(msg) ? "机构认证通过" : msg
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new OrgVerifyResult
                {
                    Success = false,
                    IsNetworkError = true,
                    Message = $"连接认证服务器超时（{baseUrl}），请检查网络连接或确认服务端运行正常。"
                };
            }
            catch (Exception ex)
            {
                return new OrgVerifyResult
                {
                    Success = false,
                    IsNetworkError = true,
                    Message = $"无法连接认证服务器（{baseUrl}）：{ex.Message}"
                };
            }
        }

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
