using System.Text;
using System.Text.Json;

namespace Client.Services.ZhimeiConnector
{
    /// <summary>
    /// Per-platform personal license slot persisted in local config.json.
    /// Each machine supports up to two independent slots: one for Personal WeChat ("wechat")
    /// and one for Enterprise WeCom ("wechat_work").
    /// </summary>
    public sealed class PlatformLicenseSlotConfig
    {
        public string PersonalLicense { get; set; } = string.Empty;
        public int ThirdAccountId { get; set; }
        public bool AutoStart { get; set; }
        public string BoundAccountId { get; set; } = string.Empty;
        public string BoundDisplayName { get; set; } = string.Empty;
        public string BoundCorpName { get; set; } = string.Empty;
        public string BoundAvatarUrl { get; set; } = string.Empty;
        public string ConnectorInstanceId { get; set; } = string.Empty;

        public bool IsConfigured => !string.IsNullOrWhiteSpace(PersonalLicense);

        public bool IsReadyForMode(bool requiresOrgLicense) =>
            IsConfigured && (requiresOrgLicense || ThirdAccountId > 0);

        public void Clear()
        {
            PersonalLicense = string.Empty;
            ThirdAccountId = 0;
            AutoStart = false;
            BoundAccountId = string.Empty;
            BoundDisplayName = string.Empty;
            BoundCorpName = string.Empty;
            BoundAvatarUrl = string.Empty;
        }
    }

    /// <summary>
    /// Per-machine local connector configuration persisted in config.json.
    /// Organization license and server endpoints are strictly compile-time constants
    /// baked from root build_config.ini and cannot be altered at runtime.
    /// </summary>
    public sealed class LocalConnectorConfig
    {
        public PlatformLicenseSlotConfig WeChat { get; set; } = new();
        public PlatformLicenseSlotConfig WeCom { get; set; } = new();
        public bool MinimizeToTrayOnClose { get; set; }
        public int MaxUploadFileMb { get; set; } = 10;
    }

    public sealed record BuildOrgDefaults(
        string OrgName,
        string OrgLicense,
        string ImWsUrl,
        string ImHttpBaseUrl,
        string ConnectorVersion);

    public sealed class ConnectorConfigService
    {
        private static BuildOrgDefaults _buildDefaults = new(string.Empty, string.Empty, string.Empty, string.Empty, "1.3.0");

        public static void ConfigureBuildDefaults(BuildOrgDefaults defaults)
        {
            _buildDefaults = defaults ?? throw new ArgumentNullException(nameof(defaults));
        }

        private readonly object _lock = new();
        private string _verifiedOrgName = string.Empty;

        public LocalConnectorConfig Local { get; private set; } = new();
        public string ConfigFilePath { get; }

        // Compile-time baked organization settings (immutable at runtime!)
        public string OrgName => !string.IsNullOrWhiteSpace(_verifiedOrgName)
            ? _verifiedOrgName
            : _buildDefaults.OrgName;
        public string OrgLicense => _buildDefaults.OrgLicense;
        public string ImWsUrl => _buildDefaults.ImWsUrl;
        public string ImHttpBaseUrl => _buildDefaults.ImHttpBaseUrl.TrimEnd('/');
        public string ImUploadUrl => string.IsNullOrWhiteSpace(ImHttpBaseUrl)
            ? string.Empty
            : ImHttpBaseUrl + "/files/upload";
        public string ConnectorVersion => string.IsNullOrWhiteSpace(_buildDefaults.ConnectorVersion)
            ? "1.3.0"
            : _buildDefaults.ConnectorVersion;
        public bool HasValidOrgLicense => !string.IsNullOrWhiteSpace(OrgLicense);
        /// <summary>
        /// True when compile-time build_config.ini specifies an OrgLicense (two-tier org+personal mode);
        /// false when OrgLicense is empty (direct standard §3.1 WS auth using third_account_id + connector_key).
        /// </summary>
        public bool RequiresOrgLicense => HasValidOrgLicense;

        public void SetVerifiedOrgName(string? serverOrgName)
        {
            string clean = (serverOrgName ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(clean))
            {
                _verifiedOrgName = clean;
            }
        }

        public bool HasAnyConfiguredLicense => Local.WeChat.IsConfigured || Local.WeCom.IsConfigured;

        public PlatformLicenseSlotConfig GetSlot(string platform) =>
            NormalizePlatform(platform) == "wechat_work" ? Local.WeCom : Local.WeChat;

        public ConnectorConfigService()
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            string? parentDir = Path.GetFileName(baseDir).Equals("app", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(baseDir)
                : null;

            string appConfig = Path.Combine(baseDir, "config.json");
            string rootConfig = !string.IsNullOrEmpty(parentDir) ? Path.Combine(parentDir, "config.json") : string.Empty;
            string appDataConfig = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "weixinORC",
                "config.json");

            if (!string.IsNullOrEmpty(rootConfig) && File.Exists(rootConfig))
            {
                ConfigFilePath = rootConfig;
            }
            else if (File.Exists(appConfig))
            {
                ConfigFilePath = appConfig;
            }
            else
            {
                ConfigFilePath = appDataConfig;
            }

            Load();
        }

        public void Load()
        {
            lock (_lock)
            {
                Local = LoadLocalConfigInternal();
                bool dirty = false;
                if (string.IsNullOrWhiteSpace(Local.WeChat.ConnectorInstanceId))
                {
                    Local.WeChat.ConnectorInstanceId = Guid.NewGuid().ToString("D");
                    dirty = true;
                }
                if (string.IsNullOrWhiteSpace(Local.WeCom.ConnectorInstanceId))
                {
                    Local.WeCom.ConnectorInstanceId = Guid.NewGuid().ToString("D");
                    dirty = true;
                }
                if (dirty)
                {
                    SaveInternal();
                }
            }
        }

        public void Save()
        {
            lock (_lock)
            {
                SaveInternal();
            }
        }

        public static string NormalizePlatform(string? raw)
        {
            string v = (raw ?? string.Empty).Trim().ToLowerInvariant();
            return v is "wechat_work" or "wecom" or "wxwork" ? "wechat_work" : "wechat";
        }

        public static string MaskSecret(string? secret)
        {
            string s = (secret ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(s)) return "未配置";
            if (s.Length <= 8) return new string('*', Math.Max(4, s.Length));
            return $"{s[..4]}****{s[^4..]}";
        }

        private LocalConnectorConfig LoadLocalConfigInternal()
        {
            var cfg = new LocalConnectorConfig();
            try
            {
                if (!File.Exists(ConfigFilePath)) return cfg;
                string json = File.ReadAllText(ConfigFilePath, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;

                cfg.MinimizeToTrayOnClose = GetBool(r, "minimize_to_tray_on_close", false);
                cfg.MaxUploadFileMb = Math.Clamp(GetInt(r, "max_upload_file_mb", 10), 1, 50);

                if (r.TryGetProperty("wechat", out var wxEl) && wxEl.ValueKind == JsonValueKind.Object)
                {
                    cfg.WeChat = ParseSlot(wxEl);
                }
                if (r.TryGetProperty("wechat_work", out var wcEl) && wcEl.ValueKind == JsonValueKind.Object)
                {
                    cfg.WeCom = ParseSlot(wcEl);
                }

                // Graceful one-time migration from legacy single-slot config.json
                if (!cfg.WeChat.IsConfigured && !cfg.WeCom.IsConfigured)
                {
                    string legacyKey = GetStr(r, "connector_key");
                    if (!string.IsNullOrWhiteSpace(legacyKey))
                    {
                        string legacyPlat = NormalizePlatform(GetStr(r, "platform", "wechat"));
                        var slot = legacyPlat == "wechat_work" ? cfg.WeCom : cfg.WeChat;
                        slot.PersonalLicense = legacyKey;
                        slot.ThirdAccountId = GetInt(r, "third_account_id", 0);
                        slot.AutoStart = GetBool(r, "auto_start_connector", false);
                        slot.BoundAccountId = GetStr(r, "last_bound_third_party_user_id");
                        slot.BoundDisplayName = GetStr(r, "last_bound_display_name");
                        slot.BoundAvatarUrl = GetStr(r, "last_bound_avatar_url");
                        slot.ConnectorInstanceId = GetStr(r, "connector_instance_id");
                    }
                }
            }
            catch
            {
            }
            return cfg;
        }

        private static PlatformLicenseSlotConfig ParseSlot(JsonElement el) => new()
        {
            PersonalLicense = GetStr(el, "personal_license", GetStr(el, "connector_key")),
            ThirdAccountId = GetInt(el, "third_account_id", 0),
            AutoStart = GetBool(el, "auto_start", false),
            BoundAccountId = GetStr(el, "bound_account_id"),
            BoundDisplayName = GetStr(el, "bound_display_name"),
            BoundCorpName = GetStr(el, "bound_corp_name"),
            BoundAvatarUrl = GetStr(el, "bound_avatar_url"),
            ConnectorInstanceId = GetStr(el, "connector_instance_id")
        };

        private void SaveInternal()
        {
            try
            {
                string? dir = Path.GetDirectoryName(ConfigFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    w.WriteStartObject();
                    w.WriteBoolean("minimize_to_tray_on_close", Local.MinimizeToTrayOnClose);
                    w.WriteNumber("max_upload_file_mb", Math.Clamp(Local.MaxUploadFileMb, 1, 50));

                    w.WritePropertyName("wechat");
                    WriteSlot(w, Local.WeChat);

                    w.WritePropertyName("wechat_work");
                    WriteSlot(w, Local.WeCom);

                    w.WriteEndObject();
                }

                string tmp = ConfigFilePath + ".tmp";
                File.WriteAllBytes(tmp, ms.ToArray());
                File.Move(tmp, ConfigFilePath, overwrite: true);
            }
            catch
            {
            }
        }

        private static void WriteSlot(Utf8JsonWriter w, PlatformLicenseSlotConfig slot)
        {
            w.WriteStartObject();
            w.WriteString("personal_license", slot.PersonalLicense.Trim());
            w.WriteNumber("third_account_id", slot.ThirdAccountId);
            w.WriteBoolean("auto_start", slot.AutoStart);
            w.WriteString("bound_account_id", slot.BoundAccountId.Trim());
            w.WriteString("bound_display_name", slot.BoundDisplayName.Trim());
            w.WriteString("bound_corp_name", slot.BoundCorpName.Trim());
            w.WriteString("bound_avatar_url", slot.BoundAvatarUrl.Trim());
            w.WriteString("connector_instance_id", slot.ConnectorInstanceId.Trim());
            w.WriteEndObject();
        }

        private static string GetStr(JsonElement el, string prop, string fallback = "") =>
            el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
                ? (v.GetString() ?? fallback).Trim()
                : fallback;

        private static int GetInt(JsonElement el, string prop, int fallback = 0)
        {
            if (!el.TryGetProperty(prop, out var v)) return fallback;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int s)) return s;
            return fallback;
        }

        private static bool GetBool(JsonElement el, string prop, bool fallback = false)
        {
            if (!el.TryGetProperty(prop, out var v)) return fallback;
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String when bool.TryParse(v.GetString(), out bool b) => b,
                _ => fallback
            };
        }
    }
}
