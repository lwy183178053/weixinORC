using System.Text;
using System.Text.Json;

namespace Client.Services.ZhimeiConnector
{
    public sealed class ImAuthResult
    {
        public bool Success { get; init; }
        public int ThirdAccountId { get; init; }
        public string ConnectorId { get; init; } = string.Empty;
        public string Platform { get; init; } = string.Empty;
        public int ErrorCode { get; init; }
        public string Message { get; init; } = string.Empty;
        public bool IsFatalStop { get; init; }
    }

    public sealed class ImDownlinkMessage
    {
        public string OriginalMessageId { get; init; } = string.Empty;
        public string ExternalId { get; init; } = string.Empty;
        public string TargetType { get; init; } = "person"; // "person" or "group"
        public string ContentType { get; init; } = "text";  // text/image/file/audio/video
        public string Content { get; init; } = string.Empty;
        public string FileUrl { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public List<string> AtList { get; init; } = [];
        public string RawJson { get; init; } = string.Empty;
    }

    public sealed class ImSystemCommand
    {
        public string CommandName { get; init; } = string.Empty;
        public string MessageId { get; init; } = string.Empty;
        public string GroupExternalId { get; init; } = string.Empty;
        public string TargetType { get; init; } = string.Empty;
        public List<string> MemberIds { get; init; } = [];
        public List<(string ExternalId, string TargetType)> AvatarTargets { get; init; } = [];
        public string RawJson { get; init; } = string.Empty;
    }

    public sealed class ImUploadFileResult
    {
        public bool Success { get; init; }
        public string FileId { get; init; } = string.Empty;
        public string FileUrl { get; init; } = string.Empty;
        public string OriginalFilename { get; init; } = string.Empty;
        public long FileSize { get; init; }
        public string FileCategory { get; init; } = string.Empty;
        public string MimeType { get; init; } = string.Empty;
        public string ErrorMessage { get; init; } = string.Empty;
    }

    /// <summary>
    /// Zhimei IM WebSocket &amp; File Transfer protocol codec (Chapters 3-5 of 接口文档.md + 2026-11-29 additions).
    /// 100% Utf8JsonWriter + JsonDocument (PublishTrimmed-safe, zero reflection).
    /// </summary>
    public static class ZhimeiImProtocol
    {
        public static string NewMessageId() =>
            $"msg_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}";

        public static string FormatIsoNow() =>
            DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss");

        public static string BuildAuthWebSocketUrl(
            string baseWsUrl,
            int thirdAccountId,
            string connectorKey,
            string thirdPartyUserId,
            string platform,
            string version,
            string connectorInstanceId,
            string? orgLicence = null,
            string orgLicenceFieldName = "org_license",
            string? avatarUrl = null,
            string avatarFieldName = "avatar_url")
        {
            var qp = new List<string>(10);
            if (thirdAccountId > 0)
            {
                qp.Add($"third_account_id={Uri.EscapeDataString(thirdAccountId.ToString())}");
            }
            qp.Add($"connector_key={Uri.EscapeDataString(connectorKey ?? string.Empty)}");
            if (!string.IsNullOrWhiteSpace(thirdPartyUserId))
            {
                qp.Add($"third_party_user_id={Uri.EscapeDataString(thirdPartyUserId)}");
            }
            qp.Add($"platform={Uri.EscapeDataString(ConnectorConfigService.NormalizePlatform(platform))}");
            qp.Add($"version={Uri.EscapeDataString(string.IsNullOrWhiteSpace(version) ? "1.3.0" : version)}");
            qp.Add("connector_type=windows");
            if (!string.IsNullOrWhiteSpace(connectorInstanceId))
            {
                qp.Add($"connector_instance_id={Uri.EscapeDataString(connectorInstanceId)}");
            }
            if (!string.IsNullOrWhiteSpace(orgLicence))
            {
                string key = string.IsNullOrWhiteSpace(orgLicenceFieldName) ? "org_license" : orgLicenceFieldName.Trim();
                qp.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(orgLicence.Trim())}");
            }
            if (!string.IsNullOrWhiteSpace(avatarUrl))
            {
                string key = string.IsNullOrWhiteSpace(avatarFieldName) ? "avatar_url" : avatarFieldName.Trim();
                qp.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(avatarUrl.Trim())}");
            }

            string sep = baseWsUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            return baseWsUrl + sep + string.Join("&", qp);
        }

        public static string MaskAuthUrlForLog(string fullUrl)
        {
            if (string.IsNullOrWhiteSpace(fullUrl)) return string.Empty;
            try
            {
                var uri = new Uri(fullUrl);
                string query = uri.Query.TrimStart('?');
                if (string.IsNullOrEmpty(query)) return fullUrl;
                var maskedParts = new List<string>();
                foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) { maskedParts.Add(part); continue; }
                    string k = part[..eq];
                    string v = Uri.UnescapeDataString(part[(eq + 1)..]);
                    if (k.Contains("key", StringComparison.OrdinalIgnoreCase) ||
                        k.Contains("licence", StringComparison.OrdinalIgnoreCase) ||
                        k.Contains("license", StringComparison.OrdinalIgnoreCase) ||
                        k.Contains("token", StringComparison.OrdinalIgnoreCase))
                    {
                        maskedParts.Add($"{k}={ConnectorConfigService.MaskSecret(v)}");
                    }
                    else
                    {
                        maskedParts.Add(part);
                    }
                }
                return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}?{string.Join("&", maskedParts)}";
            }
            catch
            {
                return "(masked-ws-url)";
            }
        }

        public static (string Description, bool IsFatalStop) ClassifyAuthError(int errorCode, string? serverReason)
        {
            string fallback = string.IsNullOrWhiteSpace(serverReason) ? $"认证失败(错误码 {errorCode})" : serverReason.Trim();
            return errorCode switch
            {
                2001 => ($"[2001] 机构 License 无效或已停用，请确认编译配置 build_config.ini：{fallback}", true),
                2002 => ($"[2002] 账号不存在或已停用：{fallback}", true),
                2003 => ($"[2003] 个人 License 无效或不属于当前机构：{fallback}", true),
                2005 => ($"[2005] 平台类型与授权不匹配：{fallback}", true),
                2006 => ($"[2006] 当前登录账号与该 License 已绑定账号不一致，已停止运行以防串号：{fallback}", true),
                2007 => ($"[2007] 无法获取当前微信/企微账号标识：{fallback}", false),
                2008 => ($"[2008] 连接器已被新实例替换或当前版本不可抢占，已停止重连：{fallback}", true),
                2305 => ($"[2305] 服务端认证暂时异常，将按退避策略重试：{fallback}", false),
                _ => ($"[{errorCode}] {fallback}", false)
            };
        }

        public static byte[] BuildEnvelope(
            string type,
            Action<Utf8JsonWriter> writeData,
            string? messageId = null,
            string? connectorId = null,
            int? thirdAccountId = null,
            bool requiresAck = false)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }))
            {
                w.WriteStartObject();
                w.WriteString("type", type);
                w.WriteString("message_id", string.IsNullOrWhiteSpace(messageId) ? NewMessageId() : messageId);
                w.WriteString("timestamp", FormatIsoNow());
                if (!string.IsNullOrWhiteSpace(connectorId)) w.WriteString("connector_id", connectorId);
                else w.WriteNull("connector_id");
                if (thirdAccountId is > 0) w.WriteNumber("third_account_id", thirdAccountId.Value);
                else w.WriteNull("third_account_id");
                w.WritePropertyName("data");
                writeData(w);
                w.WriteBoolean("requires_ack", requiresAck);
                w.WriteEndObject();
            }
            return ms.ToArray();
        }

        public static byte[] BuildPing(string? thirdPartyUserId, string? connectorId, int? thirdAccountId) =>
            BuildEnvelope("ping", w =>
            {
                w.WriteStartObject();
                w.WriteNumber("timestamp", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
                if (!string.IsNullOrWhiteSpace(thirdPartyUserId))
                    w.WriteString("third_party_user_id", thirdPartyUserId);
                else
                    w.WriteNull("third_party_user_id");
                w.WriteEndObject();
            }, connectorId: connectorId, thirdAccountId: thirdAccountId, requiresAck: false);

        public static byte[] BuildPong(string? connectorId, int? thirdAccountId) =>
            BuildEnvelope("pong", w =>
            {
                w.WriteStartObject();
                w.WriteNumber("timestamp", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
                w.WriteEndObject();
            }, connectorId: connectorId, thirdAccountId: thirdAccountId, requiresAck: false);

        public static byte[] BuildPlatformEvent(
            string eventType,
            string? wxId,
            Action<Utf8JsonWriter> writeExtra,
            string? connectorId,
            int? thirdAccountId) =>
            BuildEnvelope("platform_event", w =>
            {
                w.WriteStartObject();
                w.WriteString("event_type", eventType);
                if (!string.IsNullOrWhiteSpace(wxId)) w.WriteString("wx_id", wxId);
                else w.WriteNull("wx_id");
                w.WritePropertyName("extra");
                writeExtra(w);
                w.WriteEndObject();
            }, connectorId: connectorId, thirdAccountId: thirdAccountId, requiresAck: false);

        public static byte[] BuildWeChatReadyChanged(
            bool ready,
            string? reason,
            string? wxId,
            string? connectorId,
            int? thirdAccountId) =>
            BuildPlatformEvent("wechat_ready_changed", wxId, w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("ready", ready);
                if (!string.IsNullOrWhiteSpace(reason)) w.WriteString("reason", reason);
                else w.WriteNull("reason");
                w.WriteEndObject();
            }, connectorId, thirdAccountId);

        public static byte[] BuildDownlinkReceipt(
            string originalMessageId,
            bool success,
            string? errorMessage,
            string? connectorId,
            int? thirdAccountId) =>
            BuildEnvelope(
                success ? "message_connector_sent" : "message_connector_failed",
                w =>
                {
                    w.WriteStartObject();
                    w.WriteString("original_message_id", originalMessageId);
                    w.WriteString("status", success ? "sent" : "failed");
                    if (!success)
                        w.WriteString("error_message", string.IsNullOrWhiteSpace(errorMessage) ? "处理消息失败" : errorMessage);
                    else
                        w.WriteNull("error_message");
                    w.WriteString("timestamp", FormatIsoNow());
                    w.WriteEndObject();
                },
                messageId: originalMessageId,
                connectorId: connectorId,
                thirdAccountId: thirdAccountId,
                requiresAck: false);

        public static byte[] BuildContactUpdate(
            string externalId,
            string name,
            string remarkName,
            string notes,
            string avatarUrl,
            string phone,
            string wechat,
            string email,
            int gender,
            Action<Utf8JsonWriter>? writeAdditionalInfo,
            string? connectorId,
            int? thirdAccountId) =>
            BuildEnvelope("contact_update", w =>
            {
                w.WriteStartObject();
                w.WriteString("external_id", externalId);
                w.WriteString("name", name ?? string.Empty);
                w.WriteString("remark_name", remarkName ?? string.Empty);
                w.WriteString("notes", notes ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(avatarUrl)) w.WriteString("avatar_url", avatarUrl); else w.WriteNull("avatar_url");
                if (!string.IsNullOrWhiteSpace(phone)) w.WriteString("phone", phone); else w.WriteNull("phone");
                if (!string.IsNullOrWhiteSpace(wechat)) w.WriteString("wechat", wechat); else w.WriteNull("wechat");
                if (!string.IsNullOrWhiteSpace(email)) w.WriteString("email", email); else w.WriteNull("email");
                w.WriteNumber("gender", gender);
                w.WritePropertyName("additional_info");
                if (writeAdditionalInfo is not null)
                {
                    writeAdditionalInfo(w);
                }
                else
                {
                    w.WriteStartObject();
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }, connectorId: connectorId, thirdAccountId: thirdAccountId, requiresAck: false);

        public static byte[] BuildUpstreamMessage(
            string externalId,
            string targetType,
            string content,
            string contentType,
            string thirdPartyMsgId,
            string senderType,
            string? senderExternalId,
            IReadOnlyList<string>? atList,
            DateTimeOffset timestamp,
            Action<Utf8JsonWriter>? writeContactInfo,
            Action<Utf8JsonWriter>? writeContentAttributes,
            Action<Utf8JsonWriter>? writeExtra,
            string? connectorId,
            int? thirdAccountId) =>
            BuildEnvelope("message", w =>
            {
                w.WriteStartObject();
                w.WriteString("external_id", externalId);
                w.WriteString("target_type", string.IsNullOrWhiteSpace(targetType) ? "person" : targetType);
                w.WriteString("content", content ?? string.Empty);
                w.WriteString("content_type", string.IsNullOrWhiteSpace(contentType) ? "text" : contentType);
                w.WriteString("message_id", thirdPartyMsgId ?? string.Empty);
                w.WriteString("conversation_id", externalId);
                w.WritePropertyName("original_content_json");
                w.WriteStartObject();
                w.WriteString("msg_id", thirdPartyMsgId ?? string.Empty);
                w.WriteString("source", "zhimei_hookless_connector");
                w.WriteEndObject();

                if (writeContactInfo is not null)
                {
                    w.WritePropertyName("contact_info");
                    writeContactInfo(w);
                }
                if (writeContentAttributes is not null)
                {
                    w.WritePropertyName("content_attributes");
                    writeContentAttributes(w);
                }

                w.WriteString("timestamp", timestamp.ToLocalTime().ToString("yyyy-MM-ddTHH:mm:ss"));
                w.WriteString("sender_type", string.IsNullOrWhiteSpace(senderType) ? "customer" : senderType);
                if (!string.IsNullOrWhiteSpace(senderExternalId))
                    w.WriteString("sender_external_id", senderExternalId);
                else
                    w.WriteNull("sender_external_id");

                w.WritePropertyName("at_list");
                w.WriteStartArray();
                if (atList is not null)
                {
                    foreach (string a in atList)
                    {
                        if (!string.IsNullOrWhiteSpace(a)) w.WriteStringValue(a);
                    }
                }
                w.WriteEndArray();

                w.WritePropertyName("extra");
                if (writeExtra is not null) writeExtra(w);
                else { w.WriteStartObject(); w.WriteEndObject(); }

                w.WriteEndObject();
            }, connectorId: connectorId, thirdAccountId: thirdAccountId, requiresAck: true);

        public static ImAuthResult? TryParseAuthFrame(JsonElement root)
        {
            string type = GetStr(root, "type").ToLowerInvariant();
            if (type == "auth_success")
            {
                var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
                return new ImAuthResult
                {
                    Success = true,
                    ThirdAccountId = GetInt(data, "third_account_id", GetInt(root, "third_account_id")),
                    ConnectorId = GetStr(data, "connector_id", GetStr(root, "connector_id")),
                    Platform = GetStr(data, "platform"),
                    Message = GetStr(data, "message", "认证成功")
                };
            }
            if (type == "auth_failed")
            {
                var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
                int code = GetInt(data, "error_code");
                string reason = GetStr(data, "reason", GetStr(data, "message", "认证失败"));
                var (desc, fatal) = ClassifyAuthError(code, reason);
                return new ImAuthResult
                {
                    Success = false,
                    ErrorCode = code,
                    Message = desc,
                    IsFatalStop = fatal
                };
            }
            return null;
        }

        public static ImDownlinkMessage? TryParseDownlinkMessage(JsonElement root, string rawJson)
        {
            string type = GetStr(root, "type").ToLowerInvariant();
            if (type is not ("message" or "send_message" or "downlink_message")) return null;

            var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
            string origId = GetStr(root, "message_id");
            string dataMsgId = GetStr(data, "original_message_id", GetStr(data, "message_id", GetStr(data, "id")));
            if (string.IsNullOrWhiteSpace(origId) || origId.StartsWith("srv_", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(dataMsgId)) origId = dataMsgId;
            }
            if (string.IsNullOrWhiteSpace(origId)) origId = NewMessageId();

            string extId = GetStr(data, "external_id",
                GetStr(data, "target_external_id",
                GetStr(data, "chat_room_id",
                GetStr(data, "wx_id",
                GetStr(data, "user_id",
                GetStr(data, "to_id"))))));

            string targetType = GetStr(data, "target_type").ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(targetType))
            {
                bool looksGroup = extId.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) ||
                                  extId.EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase) ||
                                  extId.StartsWith("R:", StringComparison.OrdinalIgnoreCase) ||
                                  data.TryGetProperty("chat_room_id", out _);
                targetType = looksGroup ? "group" : "person";
            }

            string contentType = NormalizeContentType(GetStr(data, "content_type", "text"));
            string content = GetStr(data, "content", GetStr(data, "msg", GetStr(data, "text")));
            string fileUrl = GetStr(data, "file_url", GetStr(data, "url"));
            string fileName = GetStr(data, "original_filename", GetStr(data, "filename", GetStr(data, "file_name")));

            if (data.TryGetProperty("content_attributes", out var attr) && attr.ValueKind == JsonValueKind.Object)
            {
                string attrUrl = GetStr(attr, "file_url",
                    GetStr(attr, "url",
                    GetStr(attr, "media_url",
                    GetStr(attr, "audio_url",
                    GetStr(attr, "voice_url",
                    GetStr(attr, "image_url"))))));
                if (!string.IsNullOrWhiteSpace(attrUrl)) fileUrl = attrUrl;

                string attrName = GetStr(attr, "original_filename", GetStr(attr, "filename", GetStr(attr, "file_name")));
                if (!string.IsNullOrWhiteSpace(attrName)) fileName = attrName;
            }
            if (string.IsNullOrWhiteSpace(fileUrl) && contentType is "image" or "file" or "video" or "audio")
            {
                if (content.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    content.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    fileUrl = content;
                }
            }

            var atList = new List<string>();
            if (data.TryGetProperty("at_list", out var atEl) && atEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in atEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string s = (item.GetString() ?? string.Empty).Trim();
                        if (!string.IsNullOrWhiteSpace(s)) atList.Add(s);
                    }
                }
            }

            return new ImDownlinkMessage
            {
                OriginalMessageId = origId,
                ExternalId = extId,
                TargetType = targetType,
                ContentType = contentType,
                Content = content,
                FileUrl = fileUrl,
                FileName = fileName,
                AtList = atList,
                RawJson = rawJson
            };
        }

        public static ImSystemCommand? TryParseSystemCommand(JsonElement root, string rawJson)
        {
            string topType = GetStr(root, "type").ToLowerInvariant();
            var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
            string cmdName = topType;

            if (topType is "command" or "system_command" or "platform_command" or "platform_event")
            {
                string sub = GetStr(data, "command", GetStr(data, "action", GetStr(data, "event_type", GetStr(data, "type")))).ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(sub)) cmdName = sub;
            }

            if (cmdName is not ("sync_account_profile" or "sync_contacts" or "sync_group_list"
                or "get_group_info" or "sync_group_members" or "get_group_member_names" or "sync_group_member_names"
                or "sync_avatar" or "sync_avatars" or "sync_all" or "prepare_chat"))
            {
                return null;
            }
            if (cmdName == "sync_group_member_names") cmdName = "get_group_member_names";

            string groupId = GetStr(data, "group_external_id",
                GetStr(data, "chat_room_id",
                GetStr(data, "group_id",
                GetStr(data, "external_id"))));
            string targetType = GetStr(data, "target_type").ToLowerInvariant();

            var memberIds = new List<string>();
            foreach (string k in new[] { "wx_id_list", "member_ids", "user_ids" })
            {
                if (data.TryGetProperty(k, out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var it in arr.EnumerateArray())
                    {
                        if (it.ValueKind == JsonValueKind.String)
                        {
                            string s = (it.GetString() ?? string.Empty).Trim();
                            if (!string.IsNullOrWhiteSpace(s)) memberIds.Add(s);
                        }
                    }
                    break;
                }
            }

            var avatarTargets = new List<(string ExternalId, string TargetType)>();
            if (data.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in itemsEl.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object) continue;
                    string ext = GetStr(it, "external_id", GetStr(it, "group_external_id"));
                    string tt = GetStr(it, "target_type", "person").ToLowerInvariant();
                    if (!string.IsNullOrWhiteSpace(ext))
                    {
                        avatarTargets.Add((ext, tt == "group" ? "group" : "person"));
                    }
                }
            }
            if (cmdName == "sync_avatar" && !string.IsNullOrWhiteSpace(groupId))
            {
                string resolvedType = targetType is "group" or "person"
                    ? targetType
                    : ((groupId.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) ||
                        groupId.EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase) ||
                        groupId.StartsWith("R:", StringComparison.OrdinalIgnoreCase))
                        ? "group"
                        : "person");
                avatarTargets.Add((groupId, resolvedType));
            }

            return new ImSystemCommand
            {
                CommandName = cmdName,
                MessageId = GetStr(root, "message_id"),
                GroupExternalId = groupId,
                TargetType = targetType,
                MemberIds = memberIds,
                AvatarTargets = avatarTargets,
                RawJson = rawJson
            };
        }

        public static ImUploadFileResult ParseUploadResponse(string json, int statusCode)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                bool ok = r.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
                string url = GetStr(r, "file_url", GetStr(r, "url"));
                if (ok && !string.IsNullOrWhiteSpace(url))
                {
                    return new ImUploadFileResult
                    {
                        Success = true,
                        FileId = GetStr(r, "file_id"),
                        FileUrl = url,
                        OriginalFilename = GetStr(r, "original_filename"),
                        FileSize = GetLong(r, "file_size"),
                        FileCategory = GetStr(r, "file_category"),
                        MimeType = GetStr(r, "mime_type")
                    };
                }
                return new ImUploadFileResult
                {
                    Success = false,
                    ErrorMessage = GetStr(r, "detail", GetStr(r, "message", $"上传失败(HTTP {statusCode})"))
                };
            }
            catch (Exception ex)
            {
                return new ImUploadFileResult
                {
                    Success = false,
                    ErrorMessage = $"解析上传响应失败(HTTP {statusCode})：{ex.Message}"
                };
            }
        }

        public static string NormalizeContentType(string? rawType) =>
            (rawType ?? "text").Trim().ToLowerInvariant() switch
            {
                "image" or "img" or "picture" or "photo" => "image",
                "audio" or "voice" => "audio",
                "video" => "video",
                "file" or "doc" or "document" or "attachment" => "file",
                _ => "text"
            };

        public static string GuessMimeType(string? fileName, ReadOnlySpan<byte> sniffBytes = default)
        {
            if (sniffBytes.Length >= 4)
            {
                if (sniffBytes[0] == 0x89 && sniffBytes[1] == 0x50 && sniffBytes[2] == 0x4E && sniffBytes[3] == 0x47)
                    return "image/png";
                if (sniffBytes[0] == 0xFF && sniffBytes[1] == 0xD8 && sniffBytes[2] == 0xFF)
                    return "image/jpeg";
                if (sniffBytes[0] == (byte)'G' && sniffBytes[1] == (byte)'I' && sniffBytes[2] == (byte)'F' && sniffBytes[3] == (byte)'8')
                    return "image/gif";
                if (sniffBytes.Length >= 12 &&
                    sniffBytes[0] == (byte)'R' && sniffBytes[1] == (byte)'I' && sniffBytes[2] == (byte)'F' && sniffBytes[3] == (byte)'F')
                {
                    if (sniffBytes[8] == (byte)'W' && sniffBytes[9] == (byte)'E' && sniffBytes[10] == (byte)'B' && sniffBytes[11] == (byte)'P')
                        return "image/webp";
                    if (sniffBytes[8] == (byte)'W' && sniffBytes[9] == (byte)'A' && sniffBytes[10] == (byte)'V' && sniffBytes[11] == (byte)'E')
                        return "audio/wav";
                }
                if (sniffBytes[0] == (byte)'B' && sniffBytes[1] == (byte)'M')
                    return "image/bmp";
                if (sniffBytes[0] == (byte)'O' && sniffBytes[1] == (byte)'g' && sniffBytes[2] == (byte)'g' && sniffBytes[3] == (byte)'S')
                    return "audio/ogg";
            }

            return Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".wav" => "audio/wav",
                ".mp3" => "audio/mpeg",
                ".m4a" => "audio/mp4",
                ".aac" => "audio/aac",
                ".ogg" => "audio/ogg",
                ".amr" => "audio/amr",
                ".silk" => "audio/silk",
                ".mp4" => "video/mp4",
                ".mov" => "video/quicktime",
                ".pdf" => "application/pdf",
                ".txt" => "text/plain",
                _ => "application/octet-stream"
            };
        }

        public static string GuessExtensionFromMime(string? mimeType, string contentType)
        {
            string m = (mimeType ?? string.Empty).Trim().ToLowerInvariant();
            int semi = m.IndexOf(';');
            if (semi >= 0) m = m[..semi].Trim();

            string byMime = m switch
            {
                "image/png" => ".png",
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                "image/bmp" => ".bmp",
                "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
                "audio/mpeg" or "audio/mp3" => ".mp3",
                "audio/mp4" or "audio/x-m4a" or "audio/m4a" => ".m4a",
                "audio/ogg" => ".ogg",
                "audio/amr" => ".amr",
                "audio/aac" => ".aac",
                "audio/silk" => ".silk",
                "video/mp4" => ".mp4",
                "video/quicktime" => ".mov",
                "application/pdf" => ".pdf",
                _ => string.Empty
            };
            if (!string.IsNullOrEmpty(byMime)) return byMime;

            return contentType switch
            {
                "image" => ".jpg",
                "video" => ".mp4",
                "audio" => ".wav",
                _ => ".bin"
            };
        }

        public static string GuessFileCategory(string? fileName, string? mime)
        {
            string m = (mime ?? string.Empty).Trim();
            if (m.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return "image";
            if (m.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return "audio";
            if (m.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return "video";
            string ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
            if (ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp") return "image";
            if (ext is ".wav" or ".mp3" or ".m4a" or ".silk" or ".amr" or ".ogg" or ".aac") return "audio";
            if (ext is ".mp4" or ".mov" or ".avi" or ".webm") return "video";
            return "file";
        }

        public static void WriteMediaContentAttributes(
            Utf8JsonWriter w,
            ImUploadFileResult uploaded,
            int durationSeconds = 0,
            int originalMsgType = 0,
            string? cdnKey = null,
            string? aesKey = null)
        {
            w.WriteStartObject();
            w.WriteString("file_url", uploaded.FileUrl);
            if (!string.IsNullOrWhiteSpace(uploaded.OriginalFilename))
            {
                w.WriteString("filename", uploaded.OriginalFilename);
                w.WriteString("original_filename", uploaded.OriginalFilename);
            }
            if (uploaded.FileSize > 0) w.WriteNumber("file_size", uploaded.FileSize);
            if (!string.IsNullOrWhiteSpace(uploaded.FileCategory)) w.WriteString("file_category", uploaded.FileCategory);
            if (!string.IsNullOrWhiteSpace(uploaded.MimeType)) w.WriteString("mime_type", uploaded.MimeType);
            if (durationSeconds > 0) w.WriteNumber("duration", durationSeconds);
            if (originalMsgType > 0) w.WriteNumber("original_msg_type", originalMsgType);
            if (!string.IsNullOrWhiteSpace(cdnKey)) w.WriteString("cdn_key", cdnKey);
            if (!string.IsNullOrWhiteSpace(aesKey)) w.WriteString("aes_key", aesKey);
            w.WriteEndObject();
        }

        public static string GetStr(JsonElement el, string key, string fallback = "")
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String) return (prop.GetString() ?? string.Empty).Trim();
                if (prop.ValueKind == JsonValueKind.Number) return prop.GetRawText();
            }
            return fallback;
        }

        public static int GetInt(JsonElement el, string key, int fallback = 0)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v)) return v;
                if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out int sv)) return sv;
            }
            return fallback;
        }

        public static long GetLong(JsonElement el, string key, long fallback = 0)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long v)) return v;
                if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out long sv)) return sv;
            }
            return fallback;
        }

        public static bool GetBool(JsonElement el, string key, bool fallback = false)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.True) return true;
                if (prop.ValueKind == JsonValueKind.False) return false;
                if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out bool b)) return b;
            }
            return fallback;
        }
    }
}
