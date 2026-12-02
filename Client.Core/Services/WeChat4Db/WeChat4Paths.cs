namespace Client.Services.WeChat4Db
{
    internal static class WeChat4Paths
    {
        public static string ResolveWeChatFilesRoot(string customPath = "")
        {
            if (!string.IsNullOrWhiteSpace(customPath))
            {
                return customPath.Trim();
            }

            var resp = OcrFrameRuntimeBridge.Wx4Discover(string.Empty);
            if (resp.Ok && resp.Accounts.Count > 0 && !string.IsNullOrWhiteSpace(resp.Accounts[0].AccountDir))
            {
                return Path.GetDirectoryName(resp.Accounts[0].AccountDir) ?? string.Empty;
            }

            return string.Empty;
        }

        public static List<WeChat4AccountDir> ListAccountDirs(string customPath = "")
        {
            var resp = OcrFrameRuntimeBridge.Wx4Discover(customPath ?? string.Empty);
            if (!resp.Ok || resp.Accounts.Count == 0)
            {
                return [];
            }

            var results = new List<WeChat4AccountDir>(resp.Accounts.Count);
            foreach (var item in resp.Accounts)
            {
                var accountPath = item.AccountDir ?? string.Empty;
                if (string.IsNullOrWhiteSpace(accountPath))
                {
                    continue;
                }

                var dirName = !string.IsNullOrWhiteSpace(item.DirName)
                    ? item.DirName
                    : Path.GetFileName(accountPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var wxid = !string.IsNullOrWhiteSpace(item.Wxid) ? item.Wxid : SplitWxid(dirName);

                var lastModified = item.LastModifiedTicks > 0
                    ? new DateTimeOffset(item.LastModifiedTicks, TimeSpan.Zero).ToLocalTime()
                    : item.LastModifiedUnixMs > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(item.LastModifiedUnixMs).ToLocalTime()
                        : DateTimeOffset.MinValue;

                results.Add(new WeChat4AccountDir
                {
                    DirName = dirName,
                    Wxid = wxid,
                    AccountPath = accountPath,
                    DataDir = !string.IsNullOrWhiteSpace(item.DataDir) ? item.DataDir : accountPath,
                    LastModified = lastModified,
                });
            }

            return results
                .OrderByDescending(static x => x.LastModified)
                .ToList();
        }

        public static (List<WeChat4AccountDir> Candidates, WeChat4AccountDir? Selected) ResolveSelectedDirs(
            string customPath = "",
            string? preferredWxid = null)
        {
            var candidates = ListAccountDirs(customPath);
            if (candidates.Count == 0)
            {
                return (candidates, null);
            }

            if (!string.IsNullOrWhiteSpace(preferredWxid))
            {
                var exact = candidates.FirstOrDefault(x =>
                    string.Equals(x.Wxid, preferredWxid, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x.DirName, preferredWxid, StringComparison.OrdinalIgnoreCase));
                if (exact is not null)
                {
                    return (candidates, exact);
                }
            }

            return (candidates, candidates[0]);
        }

        public static List<WeChat4ProcessInfo> FindWeixinProcesses()
        {
            var resp = OcrFrameRuntimeBridge.Wx4Discover(string.Empty);
            if (!resp.Ok || resp.Processes.Count == 0)
            {
                return [];
            }

            return resp.Processes
                .Select(static p => new WeChat4ProcessInfo
                {
                    Pid = checked((int)p.Pid),
                    Name = string.IsNullOrWhiteSpace(p.Name) ? "Weixin" : p.Name,
                    MemoryKb = p.MemoryKb > 0
                        ? checked((long)p.MemoryKb)
                        : checked((long)(p.WorkingSetMb * 1024UL)),
                })
                .OrderByDescending(static x => x.MemoryKb)
                .ToList();
        }

        public static string SplitWxid(string dirName)
        {
            if (string.IsNullOrWhiteSpace(dirName))
            {
                return string.Empty;
            }

            if (dirName.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase))
            {
                var lastUnderscore = dirName.LastIndexOf('_');
                if (lastUnderscore > "wxid_".Length)
                {
                    var suffix = dirName[(lastUnderscore + 1)..];
                    if (suffix.Length == 4 && suffix.All(static c => char.IsAsciiHexDigit(c)))
                    {
                        return dirName[..lastUnderscore];
                    }
                }

                return dirName;
            }

            var idx = dirName.LastIndexOf('_');
            if (idx > 0)
            {
                var suffix = dirName[(idx + 1)..];
                if (suffix.Length == 4 && suffix.All(static c => char.IsAsciiHexDigit(c)))
                {
                    return dirName[..idx];
                }
            }

            return dirName;
        }
    }
}
