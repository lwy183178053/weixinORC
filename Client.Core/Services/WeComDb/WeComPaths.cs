namespace Client.Services.WeComDb
{
    public static class WeComPaths
    {
        public static string? GetWXWorkRoot()
        {
            var resp = OcrFrameRuntimeBridge.WeComDiscover(new WeComDiscoverReq());
            return resp.Ok && !string.IsNullOrWhiteSpace(resp.WxworkRoot)
                ? resp.WxworkRoot
                : null;
        }

        public static List<WeComAccountDir> ListAccountDirs(string? customRootOrAccountDir = null)
        {
            var resp = OcrFrameRuntimeBridge.WeComDiscover(new WeComDiscoverReq
            {
                CustomRootOrAccountDir = customRootOrAccountDir?.Trim() ?? string.Empty,
            });
            if (!resp.Ok || resp.Accounts.Count == 0)
            {
                return [];
            }

            var results = new List<WeComAccountDir>(resp.Accounts.Count);
            foreach (var item in resp.Accounts)
            {
                if (string.IsNullOrWhiteSpace(item.AccountId) && string.IsNullOrWhiteSpace(item.DataDir))
                {
                    continue;
                }

                var lastModified = item.LastModifiedTicks > 0
                    ? new DateTimeOffset(item.LastModifiedTicks, TimeSpan.Zero).ToLocalTime()
                    : DateTimeOffset.MinValue;

                results.Add(new WeComAccountDir
                {
                    AccountId = item.AccountId ?? string.Empty,
                    AccountPath = item.AccountDir ?? string.Empty,
                    DataPath = item.DataDir ?? string.Empty,
                    CachePath = item.CachePath ?? string.Empty,
                    LastModified = lastModified,
                    DbCount = item.DbCount,
                });
            }

            return results
                .OrderByDescending(static x => x.LastModified)
                .ToList();
        }

        public static List<WeComProcessInfo> FindWXWorkProcesses()
        {
            var resp = OcrFrameRuntimeBridge.WeComDiscover(new WeComDiscoverReq());
            if (!resp.Ok || resp.Processes.Count == 0)
            {
                return [];
            }

            return resp.Processes
                .Select(static p => new WeComProcessInfo
                {
                    Pid = checked((int)p.Pid),
                    MemoryKb = checked((long)p.MemoryKb),
                    IsBroker = p.IsBroker,
                    ExePath = string.Empty,
                })
                .OrderByDescending(static x => x.MemoryKb)
                .ToList();
        }

        public static int GetPrimaryWXWorkPid()
        {
            var resp = OcrFrameRuntimeBridge.WeComDiscover(new WeComDiscoverReq());
            if (!resp.Ok) return 0;
            if (resp.PrimaryPid > 0) return checked((int)resp.PrimaryPid);
            if (resp.PrimaryBrokerPid > 0) return checked((int)resp.PrimaryBrokerPid);
            var first = resp.Processes.FirstOrDefault();
            return first is not null && first.Pid > 0 ? checked((int)first.Pid) : 0;
        }
    }
}
