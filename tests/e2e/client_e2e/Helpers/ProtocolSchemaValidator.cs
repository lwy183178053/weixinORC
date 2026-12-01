using System.Text.Json;
using NUnit.Framework;

namespace ClientE2E.Tests.Helpers;

/// <summary>
/// Strict schema validator aligned with doc/接口文档.md §3.1–§3.8, §4.1 and doc/系统架构与使用说明.md §5.1–§5.2.
/// Rejects custom unapproved wire fields or null at_list arrays.
/// </summary>
public static class ProtocolSchemaValidator
{
    private static readonly HashSet<string> AllowedEnvelopeKeys = new(StringComparer.Ordinal)
    {
        "type", "message_id", "timestamp", "connector_id", "third_account_id", "data", "requires_ack"
    };

    private static readonly HashSet<string> AllowedMessageDataKeys = new(StringComparer.Ordinal)
    {
        "external_id", "target_type", "content", "content_type", "content_attributes",
        "message_id", "conversation_id", "original_content_json", "contact_info",
        "timestamp", "sender_type", "sender_external_id", "at_list", "extra"
    };

    private static readonly HashSet<string> AllowedReceiptDataKeys = new(StringComparer.Ordinal)
    {
        "original_message_id", "status", "error_message", "timestamp"
    };

    private static readonly HashSet<string> AllowedPlatformEventDataKeys = new(StringComparer.Ordinal)
    {
        "event_type", "wx_id", "extra"
    };

    private static readonly HashSet<string> AllowedContactUpdateDataKeys = new(StringComparer.Ordinal)
    {
        "external_id", "name", "remark_name", "notes", "avatar_url",
        "phone", "wechat", "email", "gender", "additional_info"
    };

    private static readonly HashSet<string> AllowedPingDataKeys = new(StringComparer.Ordinal)
    {
        "timestamp", "third_party_user_id"
    };

    private static readonly HashSet<string> AllowedPongDataKeys = new(StringComparer.Ordinal)
    {
        "timestamp"
    };

    public static void AssertValidWsEnvelope(JsonElement root, string expectedType)
    {
        Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object), "WS envelope must be JSON object");

        foreach (var prop in root.EnumerateObject())
        {
            Assert.That(AllowedEnvelopeKeys.Contains(prop.Name), Is.True,
                $"Unexpected non-standard top-level envelope key '{prop.Name}'");
        }

        Assert.That(root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String, Is.True, "Missing envelope type");
        Assert.That(typeEl.GetString(), Is.EqualTo(expectedType));

        Assert.That(root.TryGetProperty("message_id", out var msgIdEl) && msgIdEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(msgIdEl.GetString()),
            Is.True, "Envelope message_id must be non-empty string");
        Assert.That(root.TryGetProperty("timestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tsEl.GetString()),
            Is.True, "Envelope timestamp must be non-empty ISO string");
        Assert.That(root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object,
            Is.True, "Envelope data must be JSON object");

        switch (expectedType)
        {
            case "message":
                AssertValidMessageData(dataEl);
                break;
            case "message_connector_sent":
            case "message_connector_failed":
                AssertValidReceiptData(dataEl, expectedType == "message_connector_sent");
                break;
            case "platform_event":
                AssertOnlyAllowedKeys(dataEl, AllowedPlatformEventDataKeys, "platform_event.data");
                Assert.That(dataEl.TryGetProperty("event_type", out var evEl) && evEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(evEl.GetString()), Is.True);
                break;
            case "contact_update":
                AssertOnlyAllowedKeys(dataEl, AllowedContactUpdateDataKeys, "contact_update.data");
                Assert.That(dataEl.TryGetProperty("external_id", out var cidEl) && cidEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cidEl.GetString()), Is.True);
                break;
            case "ping":
                AssertOnlyAllowedKeys(dataEl, AllowedPingDataKeys, "ping.data");
                break;
            case "pong":
                AssertOnlyAllowedKeys(dataEl, AllowedPongDataKeys, "pong.data");
                break;
        }
    }

    public static void AssertValidMessageData(JsonElement data)
    {
        AssertOnlyAllowedKeys(data, AllowedMessageDataKeys, "message.data");
        Assert.That(data.TryGetProperty("external_id", out var extEl) && extEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(extEl.GetString()),
            Is.True, "message.data.external_id must be non-empty string");
        Assert.That(data.TryGetProperty("content", out var contEl) && contEl.ValueKind == JsonValueKind.String,
            Is.True, "message.data.content must be string");
        Assert.That(data.TryGetProperty("content_type", out var ctEl) && ctEl.ValueKind == JsonValueKind.String,
            Is.True, "message.data.content_type must be string");
        Assert.That(data.TryGetProperty("target_type", out var ttEl) && ttEl.ValueKind == JsonValueKind.String &&
                    (ttEl.GetString() is "person" or "group"),
            Is.True, "message.data.target_type must be person or group");
        Assert.That(data.TryGetProperty("at_list", out var atEl) && atEl.ValueKind == JsonValueKind.Array,
            Is.True, "message.data.at_list MUST be a JSON array (never null)");
    }

    public static void AssertValidReceiptData(JsonElement data, bool expectSent)
    {
        AssertOnlyAllowedKeys(data, AllowedReceiptDataKeys, "receipt.data");
        Assert.That(data.TryGetProperty("original_message_id", out var oid) && oid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(oid.GetString()),
            Is.True, "receipt.data.original_message_id required");
        Assert.That(data.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String, Is.True);
        Assert.That(st.GetString(), Is.EqualTo(expectSent ? "sent" : "failed"));
        if (!expectSent)
        {
            Assert.That(data.TryGetProperty("error_message", out var err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(err.GetString()),
                Is.True, "failed receipt must include non-empty error_message");
        }
    }

    public static void AssertValidUploadResponse(JsonElement root)
    {
        Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object));
        Assert.That(root.GetProperty("success").GetBoolean(), Is.True);
        foreach (string key in new[] { "file_id", "file_url", "original_filename", "file_category", "mime_type", "upload_time" })
        {
            Assert.That(root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()),
                Is.True, $"Upload response missing non-empty string '{key}'");
        }
        Assert.That(root.TryGetProperty("file_size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.GetInt64() > 0,
            Is.True, "Upload response file_size must be > 0");
    }

    private static void AssertOnlyAllowedKeys(JsonElement obj, HashSet<string> allowed, string label)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            Assert.That(allowed.Contains(prop.Name), Is.True,
                $"Unapproved wire field '{prop.Name}' found inside {label} (violates doc/接口文档.md)");
        }
    }
}
