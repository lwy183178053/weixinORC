using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Client.Services
{
    public enum AppLogLevel
    {
        Info,
        Success,
        Warning,
        Error
    }

    /// <summary>
    /// Canonical top-level log categories displayed and filtered inside Settings -> 运行日志.
    /// Every module tag emitted anywhere in the client maps to exactly one category here.
    /// </summary>
    public enum AppLogCategory
    {
        Im,         // 接口通道（个微/企微 WS、授权绑定、上下行与同步）
        AutoReply,  // 自动回复（触发、AI 生成、生图）
        Sync,       // 双端同步（个微/企微数据库与监听）
        Friend,     // 好友通过（OCR 自动同意好友）
        Automation, // 操控与语音（OCR/RPA 外发、虚拟声卡）
        System      // 系统（启动、设置、托盘、异常）
    }

    public sealed class AppLogEntry
    {
        public DateTime Timestamp { get; init; } = DateTime.Now;
        public AppLogLevel Level { get; init; } = AppLogLevel.Info;
        public string Module { get; init; } = "SYS";
        public AppLogCategory Category { get; init; } = AppLogCategory.System;
        public string CategoryLabel => AppLogService.GetCategoryLabel(Category);
        public string Message { get; init; } = string.Empty;

        public string TimeText => Timestamp.ToString("HH:mm:ss");

        public string LevelTag => Level switch
        {
            AppLogLevel.Success => "OK  ",
            AppLogLevel.Warning => "WARN",
            AppLogLevel.Error => "ERR ",
            _ => "INFO"
        };

        public string FormattedLine => $"[{TimeText}] [{LevelTag}] [{CategoryLabel}] {Message}";
        public string FileLine => $"[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{LevelTag}] [{CategoryLabel}/{Module}] {Message}";
    }

    /// <summary>
    /// Centralized diagnostic log service (single source of truth for the entire application):
    /// - Maps all module tags into 6 clean categories defined in one place
    /// - Suppresses back-to-back duplicate Info spam within 3 seconds
    /// - Keeps a 2,000-entry in-memory ring buffer rendered directly inside Settings -> 运行日志
    /// - Persists daily rolling UTF-8 log files under %LocalAppData%\weixinORC\logs\app-YYYY-MM-DD.log (14-day retention)
    /// </summary>
    public sealed class AppLogService
    {
        private const int MaxEntries = 2000;
        private const int RetentionDays = 14;

        private readonly object _gate = new();
        private readonly LinkedList<AppLogEntry> _entries = new();
        private readonly ConcurrentQueue<string> _fileQueue = new();
        private readonly AutoResetEvent _fileWake = new(false);
        private string _lastInfoDedupeKey = string.Empty;
        private DateTime _lastInfoDedupeTime = DateTime.MinValue;

        public string LogDirectory { get; }
        public string CurrentLogFilePath => Path.Combine(LogDirectory, $"app-{DateTime.Now:yyyy-MM-dd}.log");

        public event EventHandler<AppLogEntry>? LogAdded;
        public event EventHandler? LogsCleared;

        public AppLogService()
        {
            LogDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "weixinORC",
                "logs");

            try
            {
                Directory.CreateDirectory(LogDirectory);
            }
            catch { }

            var writerThread = new Thread(FileWriterLoop)
            {
                IsBackground = true,
                Name = "AppLogFileWriterThread"
            };
            writerThread.Start();

            _ = Task.Run(PruneOldLogFiles);
            Info("SYS", $"智美工作台已启动（PID={Environment.ProcessId}）");
        }

        public static AppLogCategory ResolveCategory(string? rawModule)
        {
            string m = (rawModule ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(m)) return AppLogCategory.System;

            if (m.StartsWith("IM", StringComparison.Ordinal) ||
                m is "WS" or "LICENSE" or "BIND" or "BRIDGE-WX" or "IM-DOWN")
            {
                return AppLogCategory.Im;
            }
            if (m is "REPLY" or "AGENT" or "AI" or "IMG")
            {
                return AppLogCategory.AutoReply;
            }
            if (m.StartsWith("WX4", StringComparison.Ordinal) || m == "WECOM")
            {
                return AppLogCategory.Sync;
            }
            if (m == "FRIEND")
            {
                return AppLogCategory.Friend;
            }
            if (m is "AUTO" or "WECOM-RPA" or "OCR" or "CLICK" or "VOICE" or "AUDIO" or "WIN" or "WIN32" or "OUTBOUND")
            {
                return AppLogCategory.Automation;
            }
            return AppLogCategory.System;
        }

        public static string GetCategoryLabel(AppLogCategory category) => category switch
        {
            AppLogCategory.Im => "接口通道",
            AppLogCategory.AutoReply => "自动回复",
            AppLogCategory.Sync => "双端同步",
            AppLogCategory.Friend => "好友通过",
            AppLogCategory.Automation => "操控与语音",
            _ => "系统"
        };

        public static bool TryParseCategoryTag(string? tag, out AppLogCategory category)
        {
            switch ((tag ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "im": category = AppLogCategory.Im; return true;
                case "autoreply": category = AppLogCategory.AutoReply; return true;
                case "sync": category = AppLogCategory.Sync; return true;
                case "friend": category = AppLogCategory.Friend; return true;
                case "automation": category = AppLogCategory.Automation; return true;
                case "system": category = AppLogCategory.System; return true;
                default: category = AppLogCategory.System; return false;
            }
        }

        public void Info(string module, string message) => Write(AppLogLevel.Info, module, message);
        public void Success(string module, string message) => Write(AppLogLevel.Success, module, message);
        public void Warn(string module, string message) => Write(AppLogLevel.Warning, module, message);
        public void Error(string module, string message) => Write(AppLogLevel.Error, module, message);

        public void Write(AppLogLevel level, string module, string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            string normalizedMessage = message.Replace("\r\n", " | ").Replace('\n', ' ').Trim();
            string cleanModule = string.IsNullOrWhiteSpace(module) ? "SYS" : module.Trim().ToUpperInvariant();
            AppLogCategory category = ResolveCategory(cleanModule);
            DateTime now = DateTime.Now;

            var entry = new AppLogEntry
            {
                Timestamp = now,
                Level = level,
                Module = cleanModule,
                Category = category,
                Message = normalizedMessage
            };

            lock (_gate)
            {
                // Suppress rapid consecutive duplicate Info lines (3s window) to keep logs concise
                if (level == AppLogLevel.Info)
                {
                    string dedupeKey = $"{category}|{normalizedMessage}";
                    if (string.Equals(dedupeKey, _lastInfoDedupeKey, StringComparison.Ordinal) &&
                        (now - _lastInfoDedupeTime).TotalSeconds < 3.0)
                    {
                        return;
                    }
                    _lastInfoDedupeKey = dedupeKey;
                    _lastInfoDedupeTime = now;
                }

                _entries.AddLast(entry);
                while (_entries.Count > MaxEntries)
                {
                    _entries.RemoveFirst();
                }
            }

            _fileQueue.Enqueue(entry.FileLine);
            _fileWake.Set();

            var handlers = LogAdded;
            if (handlers is not null)
            {
                foreach (Delegate d in handlers.GetInvocationList())
                {
                    try
                    {
                        ((EventHandler<AppLogEntry>)d)(this, entry);
                    }
                    catch
                    {
                    }
                }
            }
        }

        public List<AppLogEntry> GetSnapshot()
        {
            lock (_gate)
            {
                return new List<AppLogEntry>(_entries);
            }
        }

        public string ExportToFile(IEnumerable<AppLogEntry>? subset = null)
        {
            Directory.CreateDirectory(LogDirectory);
            string path = Path.Combine(LogDirectory, $"export-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            var items = subset?.ToList() ?? GetSnapshot();
            var sb = new StringBuilder(items.Count * 96);
            foreach (var item in items)
            {
                sb.AppendLine(item.FileLine);
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return path;
        }

        public void Clear()
        {
            lock (_gate)
            {
                _entries.Clear();
                _lastInfoDedupeKey = string.Empty;
            }

            var handlers = LogsCleared;
            if (handlers is not null)
            {
                foreach (Delegate d in handlers.GetInvocationList())
                {
                    try
                    {
                        ((EventHandler)d)(this, EventArgs.Empty);
                    }
                    catch
                    {
                    }
                }
            }
        }

        /// <summary>
        /// Synchronously drains pending queued log lines to disk (called on app shutdown / crash).
        /// </summary>
        public void Flush()
        {
            var batch = new StringBuilder(2048);
            while (_fileQueue.TryDequeue(out string? line))
            {
                batch.AppendLine(line);
            }
            if (batch.Length == 0) return;

            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(CurrentLogFilePath, batch.ToString(), Encoding.UTF8);
            }
            catch
            {
            }
        }

        public bool OpenLogDirectory()
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                Process.Start(new ProcessStartInfo
                {
                    FileName = LogDirectory,
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                Warn("SYS", $"打开日志目录失败：{ex.Message}");
                return false;
            }
        }

        private void FileWriterLoop()
        {
            var batch = new StringBuilder(4096);
            while (true)
            {
                _fileWake.WaitOne(1500);
                batch.Clear();
                while (_fileQueue.TryDequeue(out string? line))
                {
                    batch.AppendLine(line);
                    if (batch.Length >= 32768) break;
                }
                if (batch.Length == 0) continue;

                try
                {
                    Directory.CreateDirectory(LogDirectory);
                    File.AppendAllText(CurrentLogFilePath, batch.ToString(), Encoding.UTF8);
                }
                catch
                {
                }
            }
        }

        private void PruneOldLogFiles()
        {
            try
            {
                if (!Directory.Exists(LogDirectory)) return;
                DateTime cutoff = DateTime.Now.AddDays(-RetentionDays);
                foreach (string file in Directory.EnumerateFiles(LogDirectory, "*.log"))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff)
                        {
                            File.Delete(file);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
    }
}
