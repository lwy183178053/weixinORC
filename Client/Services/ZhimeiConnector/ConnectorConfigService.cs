using System.Text;
using System.Text.Json;

namespace Client.Services.ZhimeiConnector
{
    /// <summary>
    /// Pre-baked organization-level configuration (org_preset.json placed next to Client.exe during org packaging).
    /// Allows one org package to be shared across employees while each employee enters their own account licence.
    /// </summary>
    public sealed class OrgPresetConfig
    {
        public string OrgName { get; set; } = string.Empty;
        public string OrgLicence { get; set; } = string.Empty;
        public string ImWsUrl { get; set; } = "wss://www.zhimeiai.net/api-im/platform/ws";
        public string ImHttpBaseUrl { get; set; } = "https://www.zhimeiai.net/api-im";
        public string PlatformMode { get; set; } = "both"; // "wechat", "wechat_work", or "both"
        public string ConnectorVersion { get; set; } = "1.3.0";
        public string PreAuthHttpUrl { get; set; } = string.Empty;
        public string OrgLicenceFieldName { get; set; } = "org_licence";
        public string AvatarFieldName { get; set; } = "avatar_url";
        public bool LoadedFromFile { get; set; }
    }

    /// <summary>
    /// Per-machine/per-employee local configuration persisted in config.json.
    /// Never write raw secrets to UI/logs; always pass through ConnectorConfigService.MaskSecret.
    /// </summary>
    public sealed class LocalConnectorConfig
    {
        public string ConnectorKey { get; set; } = string.Empty; // Account licence = connector_key
        public int ThirdAccountId { get; set; }
        public string Platform { get; set; } = "wechat"; // "wechat" or "wechat_work"
        public string OrgLicenceOverride { get; set; } = string.Empty;
        public string ImWsUrlOverride { get; set; } = string.Empty;
        public string ImHttpBaseUrlOverride { get; set; } = string.Empty;
        public string PreAuthHttpUrlOverride { get; set; } = string.Empty;
        public string ConnectorInstanceId { get; set; } = string.Empty;
        public bool AutoStartConnector { get; set; } = false;
        public bool MinimizeToTrayOnClose { get; set; } = false;
        public int MaxUploadFileMb { get; set; } = 10;
        public bool EnableHistoryBackfill { get; set; } = false;
        public string LastBoundThirdPartyUserId { get; set; } = string.Empty;
        public string LastBoundDisplayName { get; set; } = string.Empty;
        public string LastBoundAvatarUrl { get; set; } = string.Empty;
    }

    /// <summary>
    /// Loads org_preset.json (next to executable) and local config.json (portable ./config.json if present,
    /// otherwise %LOCALAPPDATA%\weixinORC\config.json). Uses Utf8JsonWriter + JsonDocument (100% PublishTrimmed-safe).
    /// </summary>
    public sealed class ConnectorConfigService
    {
        private readonly object _lock = new();

        public OrgPresetConfig OrgPreset { get; private set; } = new();
        public LocalConnectorConfig Local { get; private set; } = new();
        public string OrgPresetPath { get; }
        public string ConfigFilePath { get; }

        public string EffectiveOrgLicence =>
            !string.IsNullOrWhiteSpace(Local.OrgLicenceOverride) ? Local.OrgLicenceOverride.Trim() : OrgPreset.OrgLicence.Trim();

        public string EffectiveImWsUrl =>
            !string.IsNullOrWhiteSpace(Local.ImWsUrlOverride) ? Local.ImWsUrlOverride.Trim() : OrgPreset.ImWsUrl.Trim();

        public string EffectiveImHttpBaseUrl =>
            !string.IsNullOrWhiteSpace(Local.ImHttpBaseUrlOverride)
                ? Local.ImHttpBaseUrlOverride.Trim().TrimEnd('/')
                : OrgPreset.ImHttpBaseUrl.Trim().TrimEnd('/');

        public string EffectivePreAuthHttpUrl =>
            !string.IsNullOrWhiteSpace(Local.PreAuthHttpUrlOverride)
                ? Local.PreAuthHttpUrlOverride.Trim()
                : OrgPreset.PreAuthHttpUrl.Trim();

        public string EffectivePlatform => NormalizePlatform(
            OrgPreset.PlatformMode is "wechat" or "wechat_work" ? OrgPreset.PlatformMode : Local.Platform);

        public ConnectorConfigService()
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            string? parentDir = Path.GetFileName(baseDir).Equals("app", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(baseDir)
                : null;

            string appOrgPreset = Path.Combine(baseDir, "org_preset.json");
            string rootOrgPreset = !string.IsNullOrEmpty(parentDir) ? Path.Combine(parentDir, "org_preset.json") : string.Empty;
            OrgPresetPath = (!string.IsNullOrEmpty(rootOrgPreset) && File.Exists(rootOrgPreset))
                ? rootOrgPreset
                : appOrgPreset;

            string appConfig = Path.Combine(baseDir, "config.json");
            string rootConfig = !string.IsNullOrEmpty(parentDir) ? Path.Combine(parentDir, "config.json") : string.Empty;
            string appDataConfig = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "weixinORC",
                "config.json");

            // Support portable config.json either in the clean root folder (next to 智美工作台.exe / org_preset.json) or inside app\
            if (!string.IsNullOrEmpty(rootConfig) && (File.Exists(rootConfig) || (!string.IsNullOrEmpty(rootOrgPreset) && File.Exists(rootOrgPreset))))
            {
                ConfigFilePath = rootConfig;
            }
            else if (File.Exists(appConfig) || File.Exists(appOrgPreset))
            {
                ConfigFilePath = appConfig;
            }
            else
            {
                ConfigFilePath = appDataConfig;
            }

            Load();
        }

        public static string NormalizePlatform(string? platform) =>
            string.Equals(platform?.Trim(), "wechat_work", StringComparison.OrdinalIgnoreCase)
                ? "wechat_work"
                : "wechat";

        /// <summary>
        /// Masks licences / connector keys so full secrets never appear in UI, console, or log files.
        /// </summary>
        public static string MaskSecret(string? secret)
        {
            string s = (secret ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(s)) return "(未配置)";
            if (s.Length <= 6) return "******";
            if (s.Length <= 10) return $"{s[..2]}****{s[^2..]}";
            return $"{s[..3]}****{s[^3..]}";
        }

        public void Load()
        {
            lock (_lock)
            {
                OrgPreset = LoadOrgPreset(OrgPresetPath);
                Local = LoadLocalConfig(ConfigFilePath);

                if (string.IsNullOrWhiteSpace(Local.ConnectorInstanceId))
                {
                    Local.ConnectorInstanceId = Guid.NewGuid().ToString("D");
                    SaveInternal();
                }

                if (OrgPreset.PlatformMode is "wechat" or "wechat_work")
                {
                    Local.Platform = OrgPreset.PlatformMode;
                }
                else
                {
                    Local.Platform = NormalizePlatform(Local.Platform);
                }

                if (Local.MaxUploadFileMb is <= 0 or > 100)
                {
                    Local.MaxUploadFileMb = 10;
                }
            }
        }

        public void Save()
        {
            lock (_lock)
            {
                if (string.IsNullOrWhiteSpace(Local.ConnectorInstanceId))
                {
                    Local.ConnectorInstanceId = Guid.NewGuid().ToString("D");
                }
                Local.Platform = NormalizePlatform(Local.Platform);
                if (Local.MaxUploadFileMb is <= 0 or > 100)
                {
                    Local.MaxUploadFileMb = 10;
                }
                SaveInternal();
            }
        }

        private void SaveInternal()
        {
            try
            {
                string? dir = Path.GetDirectoryName(ConfigFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
                {
                    Indented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }))
                {
                    w.WriteStartObject();
                    w.WriteString("connector_key", Local.ConnectorKey ?? string.Empty);
                    w.WriteNumber("third_account_id", Local.ThirdAccountId);
                    w.WriteString("platform", NormalizePlatform(Local.Platform));
                    w.WriteString("org_licence_override", Local.OrgLicenceOverride ?? string.Empty);
                    w.WriteString("im_ws_url_override", Local.ImWsUrlOverride ?? string.Empty);
                    w.WriteString("im_http_base_url_override", Local.ImHttpBaseUrlOverride ?? string.Empty);
                    w.WriteString("pre_auth_http_url_override", Local.PreAuthHttpUrlOverride ?? string.Empty);
                    w.WriteString("connector_instance_id", Local.ConnectorInstanceId ?? string.Empty);
                    w.WriteBoolean("auto_start_connector", Local.AutoStartConnector);
                    w.WriteBoolean("minimize_to_tray_on_close", Local.MinimizeToTrayOnClose);
                    w.WriteNumber("max_upload_file_mb", Local.MaxUploadFileMb);
                    w.WriteBoolean("enable_history_backfill", Local.EnableHistoryBackfill);
                    w.WriteString("last_bound_third_party_user_id", Local.LastBoundThirdPartyUserId ?? string.Empty);
                    w.WriteString("last_bound_display_name", Local.LastBoundDisplayName ?? string.Empty);
                    w.WriteString("last_bound_avatar_url", Local.LastBoundAvatarUrl ?? string.Empty);
                    w.WriteEndObject();
                }

                string tmp = ConfigFilePath + ".tmp";
                File.WriteAllBytes(tmp, ms.ToArray());
                File.Move(tmp, ConfigFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM-CFG", $"保存 config.json 失败：{ex.Message}");
            }
        }

        private static OrgPresetConfig LoadOrgPreset(string path)
        {
            var cfg = new OrgPresetConfig();
            if (!File.Exists(path)) return cfg;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                var root = doc.RootElement;
                cfg.OrgName = ReadStr(root, "org_name");
                cfg.OrgLicence = ReadStr(root, "org_licence", "institution_licence");
                string ws = ReadStr(root, "im_ws_url", "ws_url");
                if (!string.IsNullOrWhiteSpace(ws)) cfg.ImWsUrl = ws;
                string http = ReadStr(root, "im_http_base_url", "http_base_url");
                if (!string.IsNullOrWhiteSpace(http)) cfg.ImHttpBaseUrl = http;
                string mode = ReadStr(root, "platform_mode", "platform").ToLowerInvariant();
                if (mode is "wechat" or "wechat_work" or "both") cfg.PlatformMode = mode;
                string ver = ReadStr(root, "connector_version", "version");
                if (!string.IsNullOrWhiteSpace(ver)) cfg.ConnectorVersion = ver;
                cfg.PreAuthHttpUrl = ReadStr(root, "pre_auth_http_url");
                string orgField = ReadStr(root, "org_licence_field_name");
                if (!string.IsNullOrWhiteSpace(orgField)) cfg.OrgLicenceFieldName = orgField;
                string avatarField = ReadStr(root, "avatar_field_name");
                if (!string.IsNullOrWhiteSpace(avatarField)) cfg.AvatarFieldName = avatarField;
                cfg.LoadedFromFile = true;
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM-CFG", $"读取 org_preset.json 失败：{ex.Message}");
            }
            return cfg;
        }

        private static LocalConnectorConfig LoadLocalConfig(string path)
        {
            var cfg = new LocalConnectorConfig();
            if (!File.Exists(path)) return cfg;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                var root = doc.RootElement;
                cfg.ConnectorKey = ReadStr(root, "connector_key", "account_licence");
                cfg.ThirdAccountId = ReadInt(root, "third_account_id");
                cfg.Platform = NormalizePlatform(ReadStr(root, "platform"));
                cfg.OrgLicenceOverride = ReadStr(root, "org_licence_override");
                cfg.ImWsUrlOverride = ReadStr(root, "im_ws_url_override");
                cfg.ImHttpBaseUrlOverride = ReadStr(root, "im_http_base_url_override");
                cfg.PreAuthHttpUrlOverride = ReadStr(root, "pre_auth_http_url_override");
                cfg.ConnectorInstanceId = ReadStr(root, "connector_instance_id");
                cfg.AutoStartConnector = ReadBool(root, "auto_start_connector");
                cfg.MinimizeToTrayOnClose = ReadBool(root, "minimize_to_tray_on_close");
                int maxMb = ReadInt(root, "max_upload_file_mb");
                if (maxMb > 0) cfg.MaxUploadFileMb = maxMb;
                cfg.EnableHistoryBackfill = ReadBool(root, "enable_history_backfill");
                cfg.LastBoundThirdPartyUserId = ReadStr(root, "last_bound_third_party_user_id");
                cfg.LastBoundDisplayName = ReadStr(root, "last_bound_display_name");
                cfg.LastBoundAvatarUrl = ReadStr(root, "last_bound_avatar_url");
            }
            catch (Exception ex)
            {
                AppServices.Logs.Warn("IM-CFG", $"读取 config.json 失败：{ex.Message}");
            }
            return cfg;
        }

        private static string ReadStr(JsonElement root, params string[] keys)
        {
            foreach (string k in keys)
            {
                if (root.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String)
                {
                    return (el.GetString() ?? string.Empty).Trim();
                }
            }
            return string.Empty;
        }

        private static int ReadInt(JsonElement root, string key)
        {
            if (root.TryGetProperty(key, out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
                if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int sv)) return sv;
            }
            return 0;
        }

        private static bool ReadBool(JsonElement root, string key) =>
            root.TryGetProperty(key, out var el) && el.ValueKind is JsonValueKind.True;
    }
}
