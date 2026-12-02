using System.Text;

namespace Client.Services.ZhimeiConnector
{
    public sealed class SlotPrecheckResult
    {
        public bool Ok { get; init; }
        public bool NeedsBindConfirmation { get; init; }
        public bool ActivatedImmediately { get; init; }
        public string Message { get; init; } = string.Empty;
        public string PersonalLicense { get; init; } = string.Empty;
        public string Platform { get; init; } = string.Empty;
        public PlatformIdentity? LocalIdentity { get; init; }
        public LicenseStatusResult? ServerStatus { get; init; }
    }

    /// <summary>
    /// Dual-channel Zhimei IM Connector Manager:
    /// Hosts one independent channel for Personal WeChat ("wechat") and one for Enterprise WeCom ("wechat_work")
    /// on the same machine, backed by compile-time Organization License and per-slot Personal Licenses.
    /// </summary>
    public sealed class ZhimeiImConnectorService : IDisposable
    {
        private readonly object _logLock = new();
        private readonly LinkedList<ConnectorLogEntry> _mergedLogs = new();
        private bool _disposed;

        public ConnectorConfigService Config { get; } = new();
        public ZhimeiPlatformChannel WeChat { get; }
        public ZhimeiPlatformChannel WeCom { get; }

        public bool IsRunning => WeChat.IsRunning || WeCom.IsRunning;

        public string SummaryStateText
        {
            get
            {
                bool wx = WeChat.State == ImConnectorState.Running;
                bool wc = WeCom.State == ImConnectorState.Running;
                if (wx && wc) return "双通道在线运行中";
                if (wx) return "个微运行中";
                if (wc) return "企微运行中";
                if (WeChat.IsRunning || WeCom.IsRunning) return "连接/校验中";
                if (WeChat.State == ImConnectorState.AuthBlocked || WeCom.State == ImConnectorState.AuthBlocked) return "存在授权拦截";
                return "待机";
            }
        }

        public event Action? StateChanged;
        public event Action<ConnectorLogEntry>? LogAdded;
        public event Action<string>? OrgRevoked;

        public ZhimeiImConnectorService()
        {
            WeChat = new ZhimeiPlatformChannel("wechat", Config);
            WeCom = new ZhimeiPlatformChannel("wechat_work", Config);

            WeChat.StateChanged += () => StateChanged?.Invoke();
            WeCom.StateChanged += () => StateChanged?.Invoke();
            WeChat.LogAdded += OnChannelLogAdded;
            WeCom.LogAdded += OnChannelLogAdded;
            WeChat.OrgRevoked += reason => OrgRevoked?.Invoke(reason);
            WeCom.OrgRevoked += reason => OrgRevoked?.Invoke(reason);
        }

        public ZhimeiPlatformChannel GetChannel(string platform) =>
            ConnectorConfigService.NormalizePlatform(platform) == "wechat_work" ? WeCom : WeChat;

        public void StartIfConfigured()
        {
            WeChat.StartIfConfigured();
            WeCom.StartIfConfigured();
        }

        public void StartAllConfigured()
        {
            if (Config.Local.WeChat.IsReadyForMode(Config.RequiresOrgLicense)) WeChat.Start();
            if (Config.Local.WeCom.IsReadyForMode(Config.RequiresOrgLicense)) WeCom.Start();
        }

        /// <summary>
        /// Direct standard IM connection setup (when OrgLicense is omitted in build_config.ini):
        /// skips /api/v1/license/* HTTP endpoints and connects directly via Chapter 3.1 WS query parameters
        /// (third_account_id + connector_key + third_party_user_id + platform).
        /// </summary>
        public async Task<(bool Ok, string Message)> ConfigureDirectSlotAsync(
            string platform,
            int thirdAccountId,
            string rawConnectorKey,
            string? preferredWeComAccountId = null,
            CancellationToken ct = default)
        {
            string normPlat = ConnectorConfigService.NormalizePlatform(platform);
            string platLabel = normPlat == "wechat_work" ? "企业微信" : "个人微信";
            string otherPlat = normPlat == "wechat_work" ? "wechat" : "wechat_work";
            string key = (rawConnectorKey ?? string.Empty).Trim();

            if (thirdAccountId <= 0)
            {
                return (false, $"请输入有效的{platLabel} third_account_id（正整数，如 18）。");
            }
            if (string.IsNullOrWhiteSpace(key))
            {
                return (false, $"请输入{platLabel}对应的 Connector Key。");
            }

            var otherSlot = Config.GetSlot(otherPlat);
            if (otherSlot.IsConfigured && string.Equals(otherSlot.PersonalLicense, key, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "个人微信与企业微信不能共用同一个 Connector Key，请分别填写。");
            }

            var channel = GetChannel(normPlat);
            var local = await channel.DetectLocalLoginAsync(
                ct,
                preferredAccountId: normPlat == "wechat_work" ? preferredWeComAccountId : null,
                allowHeavyRefresh: true);
            if (!local.Found)
            {
                return (false, local.Message);
            }

            var slot = Config.GetSlot(normPlat);
            if (channel.IsRunning) channel.Stop("direct_config_updated");
            slot.ThirdAccountId = thirdAccountId;
            slot.PersonalLicense = key;
            // Pin chosen WeCom enterprise immediately; for WeChat wait for server auth_success to confirm binding
            slot.BoundAccountId = normPlat == "wechat_work" ? local.ThirdPartyUserId : string.Empty;
            slot.BoundDisplayName = local.DisplayName;
            slot.BoundCorpName = local.CorpName;
            slot.BoundAvatarUrl = (local.AvatarUrl ?? string.Empty).Trim();
            slot.AutoStart = true;
            Config.Save();
            channel.SyncBindingSnapshotFromSlot();
            channel.Start();

            string summary = normPlat == "wechat_work" && !string.IsNullOrWhiteSpace(local.CorpName)
                ? $"{local.CorpName} · {local.DisplayName}"
                : local.DisplayName;
            AddSystemLog("OK", "WS", $"[{platLabel}] 已保存直连配置（third_account_id={thirdAccountId}，当前账号={summary}），正在连接智美 IM...");
            return (true, $"✓ 已保存直连配置（ID={thirdAccountId}），正在连接{platLabel}通道...");
        }

        public void StopAll(string reason = "connector_stopped")
        {
            if (WeChat.IsRunning) WeChat.Stop(reason);
            if (WeCom.IsRunning) WeCom.Stop(reason);
            StateChanged?.Invoke();
        }

        /// <summary>
        /// Step 1 of interactive License setup for either the WeChat or WeCom slot:
        /// 1) Verifies compile-time OrgLicense &amp; non-empty PersonalLicense
        /// 2) Prevents using the exact same PersonalLicense in both slots
        /// 3) Enforces that the target desktop client (WeChat / WeCom) is currently logged in
        /// 4) Queries IM server for current binding status:
        ///    - Unused -&gt; returns NeedsBindConfirmation=true so UI asks user to confirm permanent binding
        ///    - Already bound &amp; matches platform+account -&gt; saves slot &amp; starts channel immediately
        ///    - Already bound to another platform or another account -&gt; blocks with explicit reason
        /// </summary>
        public async Task<SlotPrecheckResult> InspectLicenseForSlotAsync(
            string platform,
            string rawPersonalLicense,
            string? preferredWeComAccountId = null,
            CancellationToken ct = default)
        {
            string normPlat = ConnectorConfigService.NormalizePlatform(platform);
            string platLabel = normPlat == "wechat_work" ? "企业微信" : "个人微信";
            string otherPlat = normPlat == "wechat_work" ? "wechat" : "wechat_work";
            string key = (rawPersonalLicense ?? string.Empty).Trim();

            if (!Config.HasValidOrgLicense)
            {
                return Fail(normPlat, key, "当前客户端未在编译期注入有效的机构 License，请检查根目录 build_config.ini 后重新编译。");
            }
            if (string.IsNullOrWhiteSpace(key))
            {
                return Fail(normPlat, key, $"请先输入{platLabel}对应的个人 License。");
            }

            // Guard against filling the exact same license into both WeChat & WeCom slots
            var otherSlot = Config.GetSlot(otherPlat);
            if (otherSlot.IsConfigured && string.Equals(otherSlot.PersonalLicense, key, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(normPlat, key, "个人微信与企业微信不能共用同一个个人 License，请分别填入不同的个人 License。");
            }

            var channel = GetChannel(normPlat);

            // Must be logged into desktop WeChat / WeCom BEFORE inspecting/binding
            var local = await channel.DetectLocalLoginAsync(
                ct,
                preferredAccountId: normPlat == "wechat_work" ? preferredWeComAccountId : null,
                allowHeavyRefresh: true);
            if (!local.Found)
            {
                return Fail(normPlat, key, local.Message);
            }

            // Query IM server binding state
            var status = await ZhimeiLicenseClient.InspectStatusAsync(
                Config.ImHttpBaseUrl,
                Config.OrgLicense,
                key,
                ct);

            if (!status.Success)
            {
                AddSystemLog("ERR", "LICENSE", $"[{platLabel}] 校验个人 License 失败：{status.Message}");
                return Fail(normPlat, key, status.Message);
            }

            // Case A: Unused new personal license -> ask user for lightweight confirmation before permanent bind
            if (!status.Bound)
            {
                string targetLabel = normPlat == "wechat_work" && !string.IsNullOrWhiteSpace(local.CorpName)
                    ? $"{local.CorpName} · {local.DisplayName}"
                    : local.DisplayName;
                return new SlotPrecheckResult
                {
                    Ok = true,
                    NeedsBindConfirmation = true,
                    PersonalLicense = key,
                    Platform = normPlat,
                    LocalIdentity = local,
                    ServerStatus = status,
                    Message = $"该个人 License 尚未使用，确认后将永久绑定到当前{platLabel}【{targetLabel}】。"
                };
            }

            // Case B: Already bound -> verify platform matches
            string boundPlat = ConnectorConfigService.NormalizePlatform(status.Platform);
            if (!string.Equals(boundPlat, normPlat, StringComparison.OrdinalIgnoreCase))
            {
                string boundPlatLabel = boundPlat == "wechat_work" ? "企业微信" : "个人微信";
                string targetName = string.IsNullOrWhiteSpace(status.BoundDisplayName) ? status.BoundUserId : status.BoundDisplayName;
                string err = $"该个人 License 已永久绑定【{boundPlatLabel}：{targetName}】，不能用于{platLabel}通道（请改填到{boundPlatLabel}通道）。";
                AddSystemLog("ERR", "LICENSE", err);
                return Fail(normPlat, key, err);
            }

            // Case C: Already bound & same platform -> verify currently logged-in account/enterprise matches strictly!
            // For WeCom (1-License = 1-Enterprise), check whether the EXACT bound enterprise is logged into current WXWork.exe
            var effectiveLocal = local;
            bool accountMatches = string.Equals(local.ThirdPartyUserId, status.BoundUserId, StringComparison.OrdinalIgnoreCase);
            if (!accountMatches && normPlat == "wechat_work" && channel.MatchesAnyLoggedInWeComAccount(status.BoundUserId))
            {
                var matchedLocal = await channel.DetectLocalLoginAsync(ct, preferredAccountId: status.BoundUserId, allowHeavyRefresh: false);
                if (matchedLocal.Found && string.Equals(matchedLocal.ThirdPartyUserId, status.BoundUserId, StringComparison.OrdinalIgnoreCase))
                {
                    effectiveLocal = matchedLocal;
                    accountMatches = true;
                }
            }

            if (!accountMatches)
            {
                string expectedName = string.IsNullOrWhiteSpace(status.BoundDisplayName) ? status.BoundUserId : status.BoundDisplayName;
                string currentLabel = normPlat == "wechat_work" && !string.IsNullOrWhiteSpace(local.CorpName)
                    ? $"{local.CorpName} · {local.DisplayName}"
                    : local.DisplayName;
                string err = normPlat == "wechat_work"
                    ? $"该个人 License 已永久绑定企业微信【{expectedName}】，未在当前登录的企微企业中匹配到（当前选择：【{currentLabel}】），请确认已登录对应企业。"
                    : $"该个人 License 已绑定{platLabel}账号【{expectedName}】，与本机当前登录账号【{currentLabel}】不一致，请切换账号后再试。";
                AddSystemLog("ERR", "LICENSE", err);
                return Fail(normPlat, key, err);
            }

            // All checks passed for existing bound license -> save & start channel!
            var slot = Config.GetSlot(normPlat);
            if (channel.IsRunning) channel.Stop("license_reconfigured");
            slot.PersonalLicense = key;
            slot.ThirdAccountId = status.ThirdAccountId;
            slot.BoundAccountId = effectiveLocal.ThirdPartyUserId;
            slot.BoundDisplayName = effectiveLocal.DisplayName;
            slot.BoundCorpName = effectiveLocal.CorpName;
            slot.BoundAvatarUrl = !string.IsNullOrWhiteSpace(effectiveLocal.AvatarUrl) ? effectiveLocal.AvatarUrl : status.BoundAvatarUrl;
            slot.AutoStart = true;
            Config.Save();
            channel.SyncBindingSnapshotFromSlot();
            channel.Start();

            string matchedSummary = normPlat == "wechat_work" && !string.IsNullOrWhiteSpace(effectiveLocal.CorpName)
                ? $"{effectiveLocal.CorpName} · {effectiveLocal.DisplayName}"
                : effectiveLocal.DisplayName;
            AddSystemLog("OK", "LICENSE", $"[{platLabel}] 原绑定 License 校验通过（{matchedSummary}），通道已自动启动。");
            return new SlotPrecheckResult
            {
                Ok = true,
                ActivatedImmediately = true,
                PersonalLicense = key,
                Platform = normPlat,
                LocalIdentity = effectiveLocal,
                ServerStatus = status,
                Message = $"✓ 校验通过！已匹配原绑定{platLabel}【{matchedSummary}】，通道已启动。"
            };
        }

        /// <summary>
        /// Step 2 (only for brand-new unused personal licenses after user confirms the dialog):
        /// Uploads self avatar best-effort, permanently binds on IM server, persists local slot, and starts channel.
        /// </summary>
        public async Task<(bool Ok, string Message)> ConfirmBindAndStartSlotAsync(
            string platform,
            string rawPersonalLicense,
            PlatformIdentity localIdentity,
            CancellationToken ct = default)
        {
            string normPlat = ConnectorConfigService.NormalizePlatform(platform);
            string platLabel = normPlat == "wechat_work" ? "企业微信" : "个人微信";
            string key = (rawPersonalLicense ?? string.Empty).Trim();
            var channel = GetChannel(normPlat);

            string avatarUrl = await channel.UploadSelfAvatarIfNeededAsync(localIdentity, ct);
            string bindDisplayName = ZhimeiPlatformChannel.FormatServerBindDisplayName(
                normPlat,
                localIdentity.DisplayName,
                localIdentity.CorpName);
            var bindRes = await ZhimeiLicenseClient.BindAsync(
                Config.ImHttpBaseUrl,
                Config.OrgLicense,
                key,
                normPlat,
                localIdentity.ThirdPartyUserId,
                bindDisplayName,
                avatarUrl,
                ct);

            if (!bindRes.Success)
            {
                AddSystemLog("ERR", "BIND", $"[{platLabel}] 首次绑定失败：{bindRes.Message}");
                return (false, bindRes.Message);
            }

            var slot = Config.GetSlot(normPlat);
            if (channel.IsRunning) channel.Stop("license_first_bind");
            slot.PersonalLicense = key;
            slot.ThirdAccountId = bindRes.ThirdAccountId;
            slot.BoundAccountId = localIdentity.ThirdPartyUserId;
            slot.BoundDisplayName = localIdentity.DisplayName;
            slot.BoundCorpName = localIdentity.CorpName;
            slot.BoundAvatarUrl = !string.IsNullOrWhiteSpace(avatarUrl) ? avatarUrl : bindRes.BoundAvatarUrl;
            slot.AutoStart = true;
            Config.Save();
            channel.SyncBindingSnapshotFromSlot();
            channel.Start();

            string boundSummary = normPlat == "wechat_work" && !string.IsNullOrWhiteSpace(localIdentity.CorpName)
                ? $"{localIdentity.CorpName} · {localIdentity.DisplayName}"
                : localIdentity.DisplayName;
            AddSystemLog("OK", "BIND", $"[{platLabel}] 首次永久绑定成功（{boundSummary}），通道已启动。");
            return (true, $"✓ 首次绑定成功！已永久绑定{platLabel}【{boundSummary}】并启动通道。");
        }

        /// <summary>
        /// Stops the channel and clears ONLY this machine's local config slot so another employee's
        /// personal license can be entered (does NOT unbind the old license on the IM server).
        /// </summary>
        public void ClearSlotLicense(string platform)
        {
            string normPlat = ConnectorConfigService.NormalizePlatform(platform);
            var channel = GetChannel(normPlat);
            channel.Stop("local_license_cleared");
            Config.GetSlot(normPlat).Clear();
            Config.Save();
            channel.SyncBindingSnapshotFromSlot();
            AddSystemLog("INFO", "LICENSE", $"已清除本机{(normPlat == "wechat_work" ? "企业微信" : "个人微信")}通道本地配置（不影响服务端已绑定关系）。");
            StateChanged?.Invoke();
        }

        public IReadOnlyList<ConnectorLogEntry> GetRecentLogs()
        {
            lock (_logLock) return _mergedLogs.ToList();
        }

        public void ClearLogs()
        {
            WeChat.ClearLogs();
            WeCom.ClearLogs();
            lock (_logLock) _mergedLogs.Clear();
        }

        public string ExportLogsToFile(string? targetPath = null)
        {
            string path = string.IsNullOrWhiteSpace(targetPath)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "weixinORC",
                    $"connector_logs_{DateTime.Now:yyyyMMdd_HHmmss}.log")
                : targetPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var lines = GetRecentLogs().Reverse().Select(l => l.FormattedLine);
            File.WriteAllLines(path, lines, Encoding.UTF8);
            return path;
        }

        private void OnChannelLogAdded(ConnectorLogEntry entry)
        {
            lock (_logLock)
            {
                _mergedLogs.AddFirst(entry);
                while (_mergedLogs.Count > 300) _mergedLogs.RemoveLast();
            }
            LogAdded?.Invoke(entry);
        }

        private void AddSystemLog(string level, string category, string message)
        {
            var entry = new ConnectorLogEntry
            {
                Time = DateTimeOffset.Now,
                PlatformTag = "系统",
                Level = level,
                Category = category,
                Message = message
            };
            OnChannelLogAdded(entry);

            if (level == "ERR") AppServices.Logs.Error($"IM-{category}", message);
            else if (level == "WARN") AppServices.Logs.Warn($"IM-{category}", message);
            else if (level == "OK") AppServices.Logs.Success($"IM-{category}", message);
            else AppServices.Logs.Info($"IM-{category}", message);
        }

        private static SlotPrecheckResult Fail(string platform, string key, string message) => new()
        {
            Ok = false,
            Platform = platform,
            PersonalLicense = key,
            Message = message
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { WeChat.Dispose(); } catch { }
            try { WeCom.Dispose(); } catch { }
        }
    }
}
