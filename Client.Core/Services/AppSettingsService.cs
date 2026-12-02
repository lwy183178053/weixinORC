using System.Text.Json;

namespace Client.Services
{
    public sealed class AppSettingsData
    {
        public string Theme { get; set; } = "light";
        public string AccentPalette { get; set; } = "violet";
        public string LocalOperatorName { get; set; } = "本地工作台";
        public string WeChatExecutablePath { get; set; } = string.Empty;
        public List<string> CollapsedCustomerTags { get; set; } = [];
        public string WeChatSyncAccountDir { get; set; } = string.Empty;
        public bool WeChatAutoSyncEnabled { get; set; } = true;
        public int WeChatSyncMaxMessagesPerSession { get; set; } = 500;
        public bool WeChatSyncIncludeImages { get; set; } = true;
        public bool WeChatSyncIncludeAvatars { get; set; } = true;
        public string LastWorkbenchSection { get; set; } = "customers";
        public long LastSelectedCustomerId { get; set; }
        public long LastSelectedGroupId { get; set; }
        public string WeComAccountDir { get; set; } = string.Empty;
        public List<string> ImportedWeComContactKeys { get; set; } = [];
        public List<string> ImportedWeComGroupKeys { get; set; } = [];
        public bool AutoAcceptFriendEnabled { get; set; } = true;
        public bool AutoAcceptDefaultMigrated { get; set; } = false;
        public string AutoAcceptTriggerMode { get; set; } = "smart";
        public string AutoAcceptRemarkPrefix { get; set; } = string.Empty;
        public string AutoAcceptAutoTag { get; set; } = string.Empty;
        public string AutoAcceptKeywordFilter { get; set; } = string.Empty;
        public bool AutoAcceptChatOnlyPermission { get; set; } = false;
        public bool AutoAcceptReturnToChatTab { get; set; } = true;
        public bool AutoAcceptShowClickOverlay { get; set; } = true;
        public bool AutoAcceptIncludeExpired { get; set; } = false;
        public int AutoAcceptTotalAcceptedCount { get; set; } = 0;
        public bool AutoBootstrapVirtualCableOnStartup { get; set; } = true;
        public string VirtualAudioDeviceName { get; set; } = string.Empty;
        public bool PreferNativeWeChatVoiceBubble { get; set; } = true;
        public bool AutoSwitchDefaultMicOnVoiceSend { get; set; } = true;
        public bool RpaSlowStableMode { get; set; } = false;
        public bool RpaShowClickOverlay { get; set; } = true;
        public bool RpaShowOcrOverlay { get; set; } = true;
        public bool RpaRestoreClipboardAfterSend { get; set; } = true;
        public bool RpaAutoPopoutActiveChats { get; set; } = true;
        public int RpaMaxPopoutWindows { get; set; } = 15;
        public bool RpaAutoOcrRead { get; set; } = true;
    }

    public sealed class AppSettingsService
    {
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private static readonly HashSet<string> ValidPalettes = new(StringComparer.OrdinalIgnoreCase)
        {
            "violet", "peach", "blue", "amber", "sage"
        };

        private static readonly HashSet<string> ValidWorkbenchSections = new(StringComparer.OrdinalIgnoreCase)
        {
            "customers", "groups", "wecom_contacts", "wecom_groups", "bridge"
        };

        private readonly object _saveLock = new();
        private readonly string _settingsPath;

        public static Action<bool, string>? ThemeVisualApplier { get; set; }

        public AppSettingsData Current { get; private set; } = new();
        public bool IsDarkMode => string.Equals(Current.Theme, "dark", StringComparison.OrdinalIgnoreCase);
        public string CurrentPalette => ValidPalettes.Contains(Current.AccentPalette)
            ? Current.AccentPalette.ToLowerInvariant()
            : "violet";

        public event Action<bool>? ThemeChanged;

        public AppSettingsService()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "weixinORC");
            _settingsPath = Path.Combine(dir, "settings.json");
            Load();
        }

        public void Load()
        {
            try
            {
                if (File.Exists(_settingsPath))
                {
                    string json = File.ReadAllText(_settingsPath);
                    var parsed = JsonSerializer.Deserialize<AppSettingsData>(json, JsonOpts);
                    if (parsed is not null)
                    {
                        Current = parsed;
                    }
                }
            }
            catch
            {
                Current = new AppSettingsData();
            }

            if (string.IsNullOrWhiteSpace(Current.LocalOperatorName))
            {
                Current.LocalOperatorName = "本地工作台";
            }
            if (string.IsNullOrWhiteSpace(Current.AccentPalette) || !ValidPalettes.Contains(Current.AccentPalette))
            {
                Current.AccentPalette = "violet";
            }
            Current.CollapsedCustomerTags ??= [];
            Current.LastWorkbenchSection = NormalizeWorkbenchSection(Current.LastWorkbenchSection);
            Current.WeComAccountDir ??= string.Empty;
            Current.ImportedWeComContactKeys ??= [];
            Current.ImportedWeComGroupKeys ??= [];
            if (Current.AutoAcceptTriggerMode is not ("smart" or "interval_30" or "interval_60" or "interval_120"))
            {
                Current.AutoAcceptTriggerMode = "smart";
            }
            Current.AutoAcceptRemarkPrefix ??= string.Empty;
            Current.AutoAcceptAutoTag ??= string.Empty;
            Current.AutoAcceptKeywordFilter ??= string.Empty;
            if (Current.AutoAcceptTotalAcceptedCount < 0) Current.AutoAcceptTotalAcceptedCount = 0;
            Current.RpaMaxPopoutWindows = Math.Clamp(Current.RpaMaxPopoutWindows, 0, 30);

            if (!Current.AutoAcceptDefaultMigrated)
            {
                Current.WeChatAutoSyncEnabled = true;
                Current.WeChatSyncIncludeImages = true;
                Current.WeChatSyncIncludeAvatars = true;
                Current.AutoAcceptFriendEnabled = true;
                Current.AutoAcceptDefaultMigrated = true;
                Save();
            }
        }

        public static string NormalizeWorkbenchSection(string? tag)
        {
            if (string.Equals(tag, "ocr", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "autoreply", StringComparison.OrdinalIgnoreCase))
            {
                return "bridge";
            }
            return !string.IsNullOrWhiteSpace(tag) && ValidWorkbenchSections.Contains(tag)
                ? tag.ToLowerInvariant()
                : "customers";
        }

        public void Save()
        {
            lock (_saveLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(_settingsPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    string json = JsonSerializer.Serialize(Current, JsonOpts);
                    string tmpPath = _settingsPath + ".tmp";
                    File.WriteAllText(tmpPath, json);
                    File.Move(tmpPath, _settingsPath, overwrite: true);
                }
                catch
                {
                    // Best-effort persistence
                }
            }
        }

        public void ToggleTheme()
        {
            ApplyTheme(!IsDarkMode, save: true);
        }

        public void SetPalette(string paletteKey, bool save = true)
        {
            string normalized = ValidPalettes.Contains(paletteKey) ? paletteKey.ToLowerInvariant() : "violet";
            Current.AccentPalette = normalized;
            if (save)
            {
                Save();
            }

            ThemeVisualApplier?.Invoke(IsDarkMode, CurrentPalette);
            ThemeChanged?.Invoke(IsDarkMode);
        }

        public void ApplyTheme(bool isDark, bool save = true)
        {
            Current.Theme = isDark ? "dark" : "light";
            if (save)
            {
                Save();
            }

            ThemeVisualApplier?.Invoke(isDark, CurrentPalette);
            ThemeChanged?.Invoke(isDark);
        }
    }
}
