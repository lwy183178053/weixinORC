using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Client.Models;
using Client.Services.ZhimeiConnector;

namespace Client.Services
{
    public sealed class LocalAiSettingsData
    {
        public bool Enabled { get; set; } = true;
        public string BaseUrl { get; set; } = "https://api.openai.com/v1";
        public string ApiKey { get; set; } = string.Empty;
        public string Model { get; set; } = "gpt-4o-mini";
        public string SystemPrompt { get; set; } = DefaultSystemPrompt;
        public int TimeoutSec { get; set; } = 90;

        public const string DefaultSystemPrompt =
            "你是智美员工工作台内置的智能客户助理。请基于本地客户档案、群聊上下文与当前对话，给出专业、清晰、自然、可直接参考的中文回复与跟进建议。不要编造未提及的事实或报价。";
    }

    /// <summary>
    /// 100% local in-process OpenAI-compatible AI engine (direct from Client.exe, zero Go backend, zero knowledge base):
    /// - Encrypts API Key at rest with Windows DPAPI (CryptProtectData / CurrentUser scope)
    /// - 3-attempt automatic retry + backoff on transient 429/5xx/empty-content/timeout errors
    /// - Multimodal vision support with automatic text-only fallback on 400
    /// - Built-in local SQLite workspace tools (customers, groups, chat search, recent conversations, stats)
    ///   with graceful degradation to direct no-tools completion
    /// - 100% Utf8JsonWriter + JsonDocument (PublishTrimmed-safe)
    /// </summary>
    public sealed partial class LocalDirectAiService
    {
        private static readonly HttpClient LlmHttp = new() { Timeout = TimeSpan.FromSeconds(160) };
        private readonly object _cfgLock = new();
        private readonly LocalWorkbenchStore _store;
        private readonly string _configPath;

        public LocalAiSettingsData Current { get; private set; } = new();
        public string ConfigFilePath => _configPath;
        public bool IsConfigured =>
            Current.Enabled &&
            !string.IsNullOrWhiteSpace(Current.BaseUrl) &&
            !string.IsNullOrWhiteSpace(Current.ApiKey) &&
            !string.IsNullOrWhiteSpace(Current.Model);

        public event Action? SettingsChanged;

        public LocalDirectAiService(LocalWorkbenchStore store)
        {
            _store = store;
            _configPath = Path.Combine(store.DataRootDir, "ai_settings.json");
            Load();
        }

        public void Load()
        {
            lock (_cfgLock)
            {
                var cfg = new LocalAiSettingsData();
                if (File.Exists(_configPath))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllBytes(_configPath));
                        var r = doc.RootElement;
                        if (r.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            cfg.Enabled = en.GetBoolean();
                        string baseUrl = ReadStr(r, "base_url");
                        if (!string.IsNullOrWhiteSpace(baseUrl)) cfg.BaseUrl = baseUrl;
                        string model = ReadStr(r, "model");
                        if (!string.IsNullOrWhiteSpace(model)) cfg.Model = model;
                        string sys = ReadStr(r, "system_prompt");
                        if (!string.IsNullOrWhiteSpace(sys)) cfg.SystemPrompt = sys;
                        int to = ReadInt(r, "timeout_sec");
                        if (to is >= 15 and <= 180) cfg.TimeoutSec = to;

                        string protectedKey = ReadStr(r, "api_key_dpapi");
                        if (!string.IsNullOrWhiteSpace(protectedKey))
                        {
                            cfg.ApiKey = UnprotectString(protectedKey);
                        }
                        else
                        {
                            string plainKey = ReadStr(r, "api_key");
                            if (!string.IsNullOrWhiteSpace(plainKey)) cfg.ApiKey = plainKey;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppServices.Logs.Warn("AI", $"读取本地大模型配置失败：{ex.Message}");
                    }
                }
                Current = cfg;
            }
        }

        public void Save(LocalAiSettingsData updated)
        {
            lock (_cfgLock)
            {
                updated.BaseUrl = (updated.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
                updated.ApiKey = (updated.ApiKey ?? string.Empty).Trim();
                updated.Model = (updated.Model ?? string.Empty).Trim();
                updated.SystemPrompt = string.IsNullOrWhiteSpace(updated.SystemPrompt)
                    ? LocalAiSettingsData.DefaultSystemPrompt
                    : updated.SystemPrompt.Trim();
                updated.TimeoutSec = Math.Clamp(updated.TimeoutSec <= 0 ? 90 : updated.TimeoutSec, 15, 180);
                Current = updated;

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
                    string protectedKey = string.IsNullOrWhiteSpace(updated.ApiKey)
                        ? string.Empty
                        : ProtectString(updated.ApiKey);

                    using var ms = new MemoryStream();
                    using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
                    {
                        Indented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    }))
                    {
                        w.WriteStartObject();
                        w.WriteBoolean("enabled", updated.Enabled);
                        w.WriteString("base_url", updated.BaseUrl);
                        w.WriteString("api_key_dpapi", protectedKey);
                        w.WriteString("model", updated.Model);
                        w.WriteString("system_prompt", updated.SystemPrompt);
                        w.WriteNumber("timeout_sec", updated.TimeoutSec);
                        w.WriteEndObject();
                    }
                    string tmp = _configPath + ".tmp";
                    File.WriteAllBytes(tmp, ms.ToArray());
                    File.Move(tmp, _configPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("AI", $"保存本地大模型配置失败：{ex.Message}");
                }
            }
            SettingsChanged?.Invoke();
        }

        public AiStatusResponse GetStatus()
        {
            var cfg = Current;
            return new AiStatusResponse
            {
                Enabled = cfg.Enabled,
                Configured = IsConfigured,
                Model = cfg.Model,
                BaseUrl = cfg.BaseUrl,
                Skills =
                [
                    new() { Id = "get_current_time", Name = "当前时间", Description = "获取本机当前日期时间与星期", Category = "基础", Scope = "all", ScopeLabel = "通用" },
                    new() { Id = "get_workspace_stats", Name = "工作台统计", Description = "统计本地已建档客户、群聊与消息数", Category = "工作台", Scope = "agent", ScopeLabel = "本地数据" },
                    new() { Id = "list_customers", Name = "筛选客户", Description = "按姓名、备注、标签检索本地客户档案", Category = "客户", Scope = "agent", ScopeLabel = "本地数据" },
                    new() { Id = "get_customer_detail", Name = "查阅客户", Description = "查看指定客户资料与近期私聊记录", Category = "客户", Scope = "agent", ScopeLabel = "本地数据" },
                    new() { Id = "list_groups", Name = "筛选群组", Description = "浏览或搜索本地已建档微信群组", Category = "群聊", Scope = "agent", ScopeLabel = "本地数据" },
                    new() { Id = "get_group_messages", Name = "查阅群聊", Description = "读取指定群聊近期消息与公告", Category = "群聊", Scope = "agent", ScopeLabel = "本地数据" },
                    new() { Id = "search_chat_messages", Name = "检索聊天", Description = "按关键字全文搜索本地私聊和群聊记录", Category = "检索", Scope = "agent", ScopeLabel = "本地数据" },
                    new() { Id = "get_recent_conversations", Name = "近期活跃会话", Description = "汇总最近有消息往来的客户和群聊", Category = "工作台", Scope = "agent", ScopeLabel = "本地数据" }
                ]
            };
        }

        public async Task<(bool Ok, long ElapsedMs, string Message)> TestConnectionAsync(CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            if (!TryValidateConfig(out var cfg, out var err))
            {
                return (false, 0, err);
            }

            try
            {
                var msgs = new List<LlmMsg>
                {
                    new("user", "请仅回复 OK 两个字母。")
                };
                var res = await CallChatCompletionWithRetryAsync(cfg, msgs, toolsJson: null, maxTokens: 32, timeoutSec: 30, ct: ct);
                sw.Stop();
                if (res.Success)
                {
                    AppServices.Logs.Success("AI", $"大模型连通测试通过（model={cfg.Model}, {sw.ElapsedMilliseconds}ms）");
                    return (true, sw.ElapsedMilliseconds, $"✓ 连接成功（模型：{cfg.Model}，响应：{res.Content.Trim()}，耗时 {sw.ElapsedMilliseconds} ms）");
                }
                return (false, sw.ElapsedMilliseconds, $"✕ 连接失败：{res.Error}");
            }
            catch (Exception ex)
            {
                sw.Stop();
                return (false, sw.ElapsedMilliseconds, $"✕ 连接异常：{ex.Message}");
            }
        }

        // =========================================================================
        // High-Level AI Operations (Customer Summary/Chat, Group Summary/Chat/AutoReply, Agent Chat, Transcribe)
        // =========================================================================

        public async Task<ApiResult<AiCustomerSummaryResponse>> SummarizeCustomerAsync(long customerId, CancellationToken ct)
        {
            if (!TryValidateConfig(out var cfg, out var err)) return ApiResult<AiCustomerSummaryResponse>.Fail(err);
            var cust = _store.GetCustomer(customerId);
            if (cust is null) return ApiResult<AiCustomerSummaryResponse>.Fail("未找到该客户档案。");

            var msgs = _store.ListCustomerMessages(customerId, limit: 60).Items;
            msgs.Reverse();
            var sb = new StringBuilder();
            sb.AppendLine($"客户称呼：{cust.DisplayName}（备注：{cust.WechatRemark}，昵称：{cust.WechatName}，地区：{cust.Region}，标签：{cust.Tags}，电话：{cust.Phone}）");
            if (!string.IsNullOrWhiteSpace(cust.Note)) sb.AppendLine($"员工备注：{cust.Note}");
            sb.AppendLine("近期聊天记录：");
            foreach (var m in msgs)
            {
                sb.AppendLine($"[{(m.IsOutgoing ? "我" : cust.DisplayName)}] {m.Content}");
            }

            var sw = Stopwatch.StartNew();
            var res = await CallChatCompletionWithRetryAsync(cfg,
            [
                new("system", cfg.SystemPrompt + "\n请用简洁清晰的 Markdown 要点总结该客户的：1) 核心需求与意向；2) 沟通关键点与顾虑；3) 下一步跟进建议。"),
                new("user", sb.ToString())
            ], null, maxTokens: 2048, timeoutSec: cfg.TimeoutSec, ct: ct);
            sw.Stop();

            if (!res.Success) return ApiResult<AiCustomerSummaryResponse>.Fail(res.Error);
            return ApiResult<AiCustomerSummaryResponse>.Ok(new AiCustomerSummaryResponse
            {
                Summary = CleanModelText(res.Content),
                Model = cfg.Model,
                LatencyMs = sw.ElapsedMilliseconds,
                MessageCount = msgs.Count
            });
        }

        public async Task<ApiResult<AiCustomerSummaryResponse>> SummarizeGroupAsync(long groupId, CancellationToken ct)
        {
            if (!TryValidateConfig(out var cfg, out var err)) return ApiResult<AiCustomerSummaryResponse>.Fail(err);
            var grp = _store.GetGroup(groupId);
            if (grp is null) return ApiResult<AiCustomerSummaryResponse>.Fail("未找到该群组档案。");

            var msgs = _store.ListGroupMessages(groupId, limit: 80).Items;
            msgs.Reverse();
            var sb = new StringBuilder();
            sb.AppendLine($"群名称：{grp.GroupName}（成员数：{grp.MemberCount}）");
            if (!string.IsNullOrWhiteSpace(grp.Announcement)) sb.AppendLine($"群公告：{grp.Announcement}");
            if (!string.IsNullOrWhiteSpace(grp.Note)) sb.AppendLine($"备注：{grp.Note}");
            sb.AppendLine("近期群聊记录：");
            foreach (var m in msgs)
            {
                string who = m.IsOutgoing ? "我" : (string.IsNullOrWhiteSpace(m.SenderName) ? "群成员" : m.SenderName);
                sb.AppendLine($"[{who}] {m.Content}");
            }

            var sw = Stopwatch.StartNew();
            var res = await CallChatCompletionWithRetryAsync(cfg,
            [
                new("system", cfg.SystemPrompt + "\n请用简洁清晰的 Markdown 要点总结该群组的：1) 近期核心议题与客户诉求；2) 关键参与人动态；3) 待跟进事项。"),
                new("user", sb.ToString())
            ], null, maxTokens: 2048, timeoutSec: cfg.TimeoutSec, ct: ct);
            sw.Stop();

            if (!res.Success) return ApiResult<AiCustomerSummaryResponse>.Fail(res.Error);
            return ApiResult<AiCustomerSummaryResponse>.Ok(new AiCustomerSummaryResponse
            {
                Summary = CleanModelText(res.Content),
                Model = cfg.Model,
                LatencyMs = sw.ElapsedMilliseconds,
                MessageCount = msgs.Count
            });
        }

        public async Task<ApiResult<AiChatResponse>> CustomerChatAsync(
            long customerId, IEnumerable<AiChatTurnDto> history, string message, IEnumerable<string>? images, CancellationToken ct)
        {
            if (!TryValidateConfig(out var cfg, out var err)) return ApiResult<AiChatResponse>.Fail(err);
            var cust = _store.GetCustomer(customerId);
            var msgs = cust is not null ? _store.ListCustomerMessages(customerId, limit: 35).Items : [];
            msgs.Reverse();

            var ctx = new StringBuilder();
            ctx.AppendLine(cfg.SystemPrompt);
            ctx.AppendLine(CurrentTimeLine());
            if (cust is not null)
            {
                ctx.AppendLine($"\n【当前正在讨论的客户】{cust.DisplayName}（微信号：{cust.WechatAccount}，标签：{cust.Tags}，地区：{cust.Region}，备注：{cust.Note}）");
                if (msgs.Count > 0)
                {
                    ctx.AppendLine("【近期聊天记录】");
                    foreach (var m in msgs) ctx.AppendLine($"[{(m.IsOutgoing ? "我" : cust.DisplayName)}] {Truncate(m.Content, 240)}");
                }
            }

            return await RunDirectMultimodalChatAsync(cfg, ctx.ToString(), history, message, images, maxTokens: 2400, ct);
        }

        public async Task<ApiResult<AiChatResponse>> GroupChatAsync(
            long groupId, IEnumerable<AiChatTurnDto> history, string message, IEnumerable<string>? images, CancellationToken ct)
        {
            if (!TryValidateConfig(out var cfg, out var err)) return ApiResult<AiChatResponse>.Fail(err);
            var grp = _store.GetGroup(groupId);
            var msgs = grp is not null ? _store.ListGroupMessages(groupId, limit: 40).Items : [];
            msgs.Reverse();

            var ctx = new StringBuilder();
            ctx.AppendLine(cfg.SystemPrompt);
            ctx.AppendLine(CurrentTimeLine());
            if (grp is not null)
            {
                ctx.AppendLine($"\n【当前正在讨论的微信群】{grp.GroupName}（成员数：{grp.MemberCount}）");
                if (!string.IsNullOrWhiteSpace(grp.Announcement)) ctx.AppendLine($"【群公告】{grp.Announcement}");
                if (msgs.Count > 0)
                {
                    ctx.AppendLine("【近期群聊记录】");
                    foreach (var m in msgs)
                    {
                        string who = m.IsOutgoing ? "我" : (string.IsNullOrWhiteSpace(m.SenderName) ? "群成员" : m.SenderName);
                        ctx.AppendLine($"[{who}] {Truncate(m.Content, 240)}");
                    }
                }
            }

            return await RunDirectMultimodalChatAsync(cfg, ctx.ToString(), history, message, images, maxTokens: 2400, ct);
        }

        public async Task<ApiResult<AiChatResponse>> GenerateGroupAutoReplyAsync(
            long groupId,
            string senderName,
            string triggerMessage,
            string customPrompt,
            int maxReplyChars,
            IEnumerable<AutoReplyExamplePayload> examples,
            IEnumerable<string>? images,
            CancellationToken ct)
        {
            if (!TryValidateConfig(out var cfg, out var err)) return ApiResult<AiChatResponse>.Fail(err);
            var grp = _store.GetGroup(groupId);
            var recent = grp is not null ? _store.ListGroupMessages(groupId, limit: 30).Items : [];
            recent.Reverse();

            int charLimit = Math.Clamp(maxReplyChars <= 0 ? 260 : maxReplyChars, 40, 1200);
            int maxTokens = Math.Max(2048, charLimit * 4);

            var sys = new StringBuilder();
            sys.AppendLine(!string.IsNullOrWhiteSpace(customPrompt) ? customPrompt.Trim() : cfg.SystemPrompt);
            sys.AppendLine();
            sys.AppendLine(CurrentTimeLine());
            sys.AppendLine();
            sys.AppendLine("【微信群自动回复硬性约束】");
            sys.AppendLine($"1. 直接输出要发到群里的中文纯文本回复，严禁 Markdown 标题/加粗/代码块，严禁自称 AI 或解释思考过程。");
            sys.AppendLine($"2. 尽量控制在 {charLimit} 字以内；简单寒暄简短自然，业务/咨询问题有条理讲清楚。");
            sys.AppendLine("3. 仅结合下方群公告、群聊上下文与参考话术自然回应，禁止编造未提及的价格、承诺或无关信息。");

            if (grp is not null)
            {
                sys.AppendLine($"\n【当前群组】{grp.GroupName}");
                if (!string.IsNullOrWhiteSpace(grp.Announcement)) sys.AppendLine($"【群公告】{Truncate(grp.Announcement, 500)}");
                if (!string.IsNullOrWhiteSpace(grp.Note)) sys.AppendLine($"【群备注】{Truncate(grp.Note, 300)}");
            }

            var exList = examples?.Where(e => !string.IsNullOrWhiteSpace(e.QuestionPattern) && !string.IsNullOrWhiteSpace(e.AnswerExample)).Take(12).ToList() ?? [];
            if (exList.Count > 0)
            {
                sys.AppendLine("\n【参考问答话术（优先对齐口吻与口径）】");
                foreach (var ex in exList)
                {
                    sys.AppendLine($"- 问：{Truncate(ex.QuestionPattern, 160)}\n  答：{Truncate(ex.AnswerExample, 260)}");
                }
            }

            if (recent.Count > 0)
            {
                sys.AppendLine("\n【本群最近聊天记录】");
                foreach (var m in recent)
                {
                    string who = m.IsOutgoing ? "我" : (string.IsNullOrWhiteSpace(m.SenderName) ? "群成员" : m.SenderName);
                    sys.AppendLine($"[{who}] {Truncate(m.Content, 240)}");
                }
            }

            string userPrompt = $"群成员「{(string.IsNullOrWhiteSpace(senderName) ? "群友" : senderName)}」刚刚发来消息：\n{triggerMessage}\n\n请直接写出要发送到群里的回复正文：";
            return await RunDirectMultimodalChatAsync(cfg, sys.ToString(), [], userPrompt, images, maxTokens, ct);
        }

        public async Task<ApiResult<AiChatResponse>> AgentChatAsync(
            IEnumerable<AiChatTurnDto> history, string message, IEnumerable<string>? images, CancellationToken ct)
        {
            if (!TryValidateConfig(out var cfg, out var err)) return ApiResult<AiChatResponse>.Fail(err);

            var sw = Stopwatch.StartNew();
            var trace = new List<AiToolTraceDto>();
            var cleanImages = CleanDataImages(images);

            string sysPrompt = cfg.SystemPrompt + "\n\n" + CurrentTimeLine() +
                "\n你可以调用本地工作台工具（list_customers / get_customer_detail / list_groups / get_group_messages / search_chat_messages / get_recent_conversations / get_workspace_stats）查询本机已归档的微信客户与群聊信息，再准确回答员工问题。若无需查库可直接作答。";

            var reqMsgs = new List<LlmMsg> { new("system", sysPrompt) };
            foreach (var h in history ?? [])
            {
                string r = (h.Role ?? string.Empty).Trim().ToLowerInvariant();
                if (r is "user" or "assistant" && !string.IsNullOrWhiteSpace(h.Content))
                {
                    reqMsgs.Add(new LlmMsg(r, Truncate(h.Content, 2500)));
                }
            }
            reqMsgs.Add(new LlmMsg("user", message.Trim(), Images: cleanImages));

            string toolsJson = BuildLocalWorkspaceToolsJson();
            bool visionRetried = false;

            for (int round = 0; round < 4; round++)
            {
                var res = await CallChatCompletionWithRetryAsync(cfg, reqMsgs, toolsJson, maxTokens: 2800, timeoutSec: Math.Min(cfg.TimeoutSec, 60), ct: ct);
                if (!res.Success)
                {
                    if (round == 0 && cleanImages.Count > 0 && !visionRetried && LooksLikeVisionUnsupported(res.Error))
                    {
                        visionRetried = true;
                        cleanImages = [];
                        reqMsgs[^1] = new LlmMsg("user", message.Trim());
                        round--;
                        continue;
                    }
                    if (round == 0)
                    {
                        // Graceful fallback without tools
                        var direct = await CallChatCompletionWithRetryAsync(cfg, reqMsgs, null, maxTokens: 2800, timeoutSec: cfg.TimeoutSec, ct: ct);
                        sw.Stop();
                        if (!direct.Success) return ApiResult<AiChatResponse>.Fail(res.Error);
                        return ApiResult<AiChatResponse>.Ok(new AiChatResponse
                        {
                            Reply = CleanModelText(direct.Content),
                            Model = cfg.Model,
                            LatencyMs = sw.ElapsedMilliseconds,
                            ToolTrace = trace
                        });
                    }
                    break;
                }

                if (res.ToolCalls.Count == 0)
                {
                    sw.Stop();
                    string cleaned = CleanModelText(res.Content);
                    if (string.IsNullOrWhiteSpace(cleaned) && round == 0)
                    {
                        var direct = await CallChatCompletionWithRetryAsync(cfg, reqMsgs, null, maxTokens: 2800, timeoutSec: 45, ct: ct);
                        if (direct.Success) cleaned = CleanModelText(direct.Content);
                    }
                    return ApiResult<AiChatResponse>.Ok(new AiChatResponse
                    {
                        Reply = cleaned,
                        Model = cfg.Model,
                        LatencyMs = sw.ElapsedMilliseconds,
                        ToolTrace = trace
                    });
                }

                reqMsgs.Add(new LlmMsg("assistant", res.Content, ToolCalls: res.ToolCalls));
                foreach (var tc in res.ToolCalls.Take(5))
                {
                    var (toolJson, target, summary, ok) = ExecuteLocalSkill(tc.Name, tc.Arguments);
                    trace.Add(new AiToolTraceDto
                    {
                        SkillId = tc.Name,
                        SkillName = SkillDisplayName(tc.Name),
                        Target = target,
                        Summary = summary,
                        Ok = ok
                    });
                    reqMsgs.Add(new LlmMsg("tool", toolJson, ToolCallId: tc.Id));
                }
            }

            // Final synthesis turn without tools
            var finalRes = await CallChatCompletionWithRetryAsync(cfg, reqMsgs, null, maxTokens: 2800, timeoutSec: 45, ct: ct);
            sw.Stop();
            if (!finalRes.Success) return ApiResult<AiChatResponse>.Fail(finalRes.Error);
            return ApiResult<AiChatResponse>.Ok(new AiChatResponse
            {
                Reply = CleanModelText(finalRes.Content),
                Model = cfg.Model,
                LatencyMs = sw.ElapsedMilliseconds,
                ToolTrace = trace
            });
        }

        public async Task<ApiResult<AiTranscribeResponse>> TranscribeAudioAsync(string audioUrl, CancellationToken ct)
        {
            if (!TryValidateConfig(out var cfg, out var err)) return ApiResult<AiTranscribeResponse>.Fail(err);
            byte[]? wav = _store.TryReadMediaBytes(audioUrl);
            if (wav is null || wav.Length < 44) return ApiResult<AiTranscribeResponse>.Fail("本地音频文件不存在或为空。");

            var sw = Stopwatch.StartNew();
            string endpoint = BuildAudioTranscriptionEndpoint(cfg.BaseUrl);
            try
            {
                using var form = new MultipartFormDataContent();
                var fc = new ByteArrayContent(wav);
                fc.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(fc, "file", "voice.wav");
                form.Add(new StringContent("whisper-1"), "model");
                form.Add(new StringContent("zh"), "language");

                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);
                using var resp = await LlmHttp.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                sw.Stop();
                if (!resp.IsSuccessStatusCode)
                {
                    return ApiResult<AiTranscribeResponse>.Fail($"语音转写接口返回 HTTP {(int)resp.StatusCode}", resp.StatusCode);
                }
                using var doc = JsonDocument.Parse(body);
                string text = ReadStr(doc.RootElement, "text");
                if (string.IsNullOrWhiteSpace(text)) return ApiResult<AiTranscribeResponse>.Fail("语音转写结果为空。");
                return ApiResult<AiTranscribeResponse>.Ok(new AiTranscribeResponse
                {
                    Text = text,
                    Engine = "OpenAI Whisper",
                    LatencyMs = sw.ElapsedMilliseconds
                });
            }
            catch (Exception ex)
            {
                return ApiResult<AiTranscribeResponse>.Fail(ex.Message);
            }
        }

        // =========================================================================
        // Direct Multimodal Chat + OpenAI HTTP Client with 3-Attempt Retry
        // =========================================================================

        private async Task<ApiResult<AiChatResponse>> RunDirectMultimodalChatAsync(
            LocalAiSettingsData cfg,
            string systemPrompt,
            IEnumerable<AiChatTurnDto> history,
            string userMessage,
            IEnumerable<string>? images,
            int maxTokens,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var cleanImages = CleanDataImages(images);
            var msgs = new List<LlmMsg> { new("system", systemPrompt) };
            foreach (var h in history ?? [])
            {
                string r = (h.Role ?? string.Empty).Trim().ToLowerInvariant();
                if (r is "user" or "assistant" && !string.IsNullOrWhiteSpace(h.Content))
                {
                    msgs.Add(new LlmMsg(r, Truncate(h.Content, 2500)));
                }
            }
            msgs.Add(new LlmMsg("user", userMessage, Images: cleanImages));

            var res = await CallChatCompletionWithRetryAsync(cfg, msgs, null, maxTokens, cfg.TimeoutSec, ct);
            if (!res.Success && cleanImages.Count > 0 && LooksLikeVisionUnsupported(res.Error))
            {
                msgs[^1] = new LlmMsg("user", userMessage);
                res = await CallChatCompletionWithRetryAsync(cfg, msgs, null, maxTokens, cfg.TimeoutSec, ct);
            }

            sw.Stop();
            if (!res.Success) return ApiResult<AiChatResponse>.Fail(res.Error, res.StatusCode);
            return ApiResult<AiChatResponse>.Ok(new AiChatResponse
            {
                Reply = CleanModelText(res.Content),
                Model = cfg.Model,
                LatencyMs = sw.ElapsedMilliseconds
            });
        }

        private sealed record LlmToolCall(string Id, string Name, string Arguments);

        private sealed record LlmMsg(
            string Role,
            string Content,
            List<string>? Images = null,
            List<LlmToolCall>? ToolCalls = null,
            string? ToolCallId = null);

        private sealed record LlmRawResult(
            bool Success,
            string Content,
            List<LlmToolCall> ToolCalls,
            string Error,
            HttpStatusCode StatusCode,
            bool IsRetryable);

        private async Task<LlmRawResult> CallChatCompletionWithRetryAsync(
            LocalAiSettingsData cfg,
            List<LlmMsg> messages,
            string? toolsJson,
            int maxTokens,
            int timeoutSec,
            CancellationToken ct)
        {
            string endpoint = BuildChatCompletionsEndpoint(cfg.BaseUrl);
            byte[] payload = SerializeChatRequest(cfg.Model, messages, toolsJson, maxTokens);
            int[] backoffsMs = [750, 1650];

            LlmRawResult last = new(false, "", [], "未发起请求", 0, false);
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                last = await CallChatCompletionOnceAsync(endpoint, cfg.ApiKey, payload, timeoutSec, ct);
                if (last.Success || !last.IsRetryable || attempt == 3 || ct.IsCancellationRequested)
                {
                    return last;
                }
                AppServices.Logs.Warn("AI", $"大模型第 {attempt}/3 次请求遇到瞬时错误（{last.Error}），将在 {backoffsMs[attempt - 1]}ms 后自动重试...");
                await Task.Delay(backoffsMs[attempt - 1], ct);
            }
            return last;
        }

        private static async Task<LlmRawResult> CallChatCompletionOnceAsync(
            string endpoint,
            string apiKey,
            byte[] payload,
            int timeoutSec,
            CancellationToken ct)
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 15, 150)));
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new ByteArrayContent(payload)
                };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                using var resp = await LlmHttp.SendAsync(req, reqCts.Token);
                string body = await resp.Content.ReadAsStringAsync(reqCts.Token);

                if (!resp.IsSuccessStatusCode)
                {
                    int code = (int)resp.StatusCode;
                    bool retryable = code is 408 or 429 or 500 or 502 or 503 or 504 or 520 or 522 or 524;
                    string preview = body.Length > 220 ? body[..220] : body;
                    return new LlmRawResult(false, "", [], $"HTTP {code}: {preview}", resp.StatusCode, retryable);
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                {
                    return new LlmRawResult(false, "", [], "模型响应缺少 choices 字段", resp.StatusCode, IsRetryable: true);
                }

                var msg = choices[0].GetProperty("message");
                string content = string.Empty;
                if (msg.TryGetProperty("content", out var cEl))
                {
                    if (cEl.ValueKind == JsonValueKind.String) content = cEl.GetString() ?? string.Empty;
                    else if (cEl.ValueKind == JsonValueKind.Array)
                    {
                        var parts = new StringBuilder();
                        foreach (var p in cEl.EnumerateArray())
                        {
                            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                                parts.Append(t.GetString());
                        }
                        content = parts.ToString();
                    }
                }

                var toolCalls = new List<LlmToolCall>();
                if (msg.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcArr.EnumerateArray())
                    {
                        string id = ReadStr(tc, "id");
                        if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                        {
                            string name = ReadStr(fn, "name");
                            string args = ReadStr(fn, "arguments");
                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                toolCalls.Add(new LlmToolCall(string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N")[..8] : id, name, args));
                            }
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(content) && toolCalls.Count == 0)
                {
                    return new LlmRawResult(false, "", [], "模型返回空内容", resp.StatusCode, IsRetryable: true);
                }

                return new LlmRawResult(true, content, toolCalls, "", resp.StatusCode, false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new LlmRawResult(false, "", [], $"模型请求超时 ({timeoutSec}s)", HttpStatusCode.RequestTimeout, IsRetryable: true);
            }
            catch (HttpRequestException ex)
            {
                return new LlmRawResult(false, "", [], $"网络异常：{ex.Message}", 0, IsRetryable: true);
            }
            catch (Exception ex)
            {
                return new LlmRawResult(false, "", [], $"请求异常：{ex.Message}", 0, IsRetryable: false);
            }
        }

        private static byte[] SerializeChatRequest(string model, List<LlmMsg> messages, string? toolsJson, int maxTokens)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }))
            {
                w.WriteStartObject();
                w.WriteString("model", model);
                w.WriteNumber("max_tokens", maxTokens);
                w.WritePropertyName("messages");
                w.WriteStartArray();
                foreach (var m in messages)
                {
                    w.WriteStartObject();
                    w.WriteString("role", m.Role);
                    if (m.Images is { Count: > 0 } && m.Role == "user")
                    {
                        w.WritePropertyName("content");
                        w.WriteStartArray();
                        if (!string.IsNullOrWhiteSpace(m.Content))
                        {
                            w.WriteStartObject();
                            w.WriteString("type", "text");
                            w.WriteString("text", m.Content);
                            w.WriteEndObject();
                        }
                        foreach (string img in m.Images)
                        {
                            w.WriteStartObject();
                            w.WriteString("type", "image_url");
                            w.WritePropertyName("image_url");
                            w.WriteStartObject();
                            w.WriteString("url", img);
                            w.WriteEndObject();
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    else
                    {
                        w.WriteString("content", m.Content ?? string.Empty);
                    }

                    if (!string.IsNullOrWhiteSpace(m.ToolCallId))
                    {
                        w.WriteString("tool_call_id", m.ToolCallId);
                    }
                    if (m.ToolCalls is { Count: > 0 })
                    {
                        w.WritePropertyName("tool_calls");
                        w.WriteStartArray();
                        foreach (var tc in m.ToolCalls)
                        {
                            w.WriteStartObject();
                            w.WriteString("id", tc.Id);
                            w.WriteString("type", "function");
                            w.WritePropertyName("function");
                            w.WriteStartObject();
                            w.WriteString("name", tc.Name);
                            w.WriteString("arguments", string.IsNullOrWhiteSpace(tc.Arguments) ? "{}" : tc.Arguments);
                            w.WriteEndObject();
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();

                if (!string.IsNullOrWhiteSpace(toolsJson))
                {
                    w.WritePropertyName("tools");
                    using var tDoc = JsonDocument.Parse(toolsJson);
                    tDoc.RootElement.WriteTo(w);
                    w.WriteString("tool_choice", "auto");
                }
                w.WriteEndObject();
            }
            return ms.ToArray();
        }

        // =========================================================================
        // Built-in Local Workspace Skills (Zero Knowledge Base)
        // =========================================================================

        private static string BuildLocalWorkspaceToolsJson() => """
        [
          {"type":"function","function":{"name":"get_current_time","description":"获取当前本机日期、时间与星期","parameters":{"type":"object","properties":{}}}},
          {"type":"function","function":{"name":"get_workspace_stats","description":"统计本机已建档客户数、群组数与消息数","parameters":{"type":"object","properties":{}}}},
          {"type":"function","function":{"name":"list_customers","description":"按关键字或标签筛选本地微信客户档案","parameters":{"type":"object","properties":{"keyword":{"type":"string"},"tag":{"type":"string"},"limit":{"type":"integer"}}}}},
          {"type":"function","function":{"name":"get_customer_detail","description":"查看某位客户的详细档案和近期私聊记录","parameters":{"type":"object","properties":{"customer_id":{"type":"integer"},"name":{"type":"string"}}}}},
          {"type":"function","function":{"name":"list_groups","description":"列出或搜索本地已建档微信群组","parameters":{"type":"object","properties":{"keyword":{"type":"string"},"limit":{"type":"integer"}}}}},
          {"type":"function","function":{"name":"get_group_messages","description":"查看指定微信群的近期群聊记录和群公告","parameters":{"type":"object","properties":{"group_id":{"type":"integer"},"group_name":{"type":"string"},"limit":{"type":"integer"}}}}},
          {"type":"function","function":{"name":"search_chat_messages","description":"按关键字搜索本地全部私聊和群聊记录","parameters":{"type":"object","properties":{"keyword":{"type":"string"},"limit":{"type":"integer"}},"required":["keyword"]}}},
          {"type":"function","function":{"name":"get_recent_conversations","description":"查看最近活跃的私聊客户和群聊列表","parameters":{"type":"object","properties":{"limit":{"type":"integer"}}}}}
        ]
        """;

        private static string SkillDisplayName(string id) => id switch
        {
            "get_current_time" => "当前时间",
            "get_workspace_stats" => "工作台统计",
            "list_customers" => "筛选客户",
            "get_customer_detail" => "查阅客户",
            "list_groups" => "筛选群组",
            "get_group_messages" => "查阅群聊",
            "search_chat_messages" => "检索聊天",
            "get_recent_conversations" => "近期活跃会话",
            _ => id
        };

        private (string Json, string Target, string Summary, bool Ok) ExecuteLocalSkill(string name, string rawArgs)
        {
            JsonElement args = default;
            try
            {
                if (!string.IsNullOrWhiteSpace(rawArgs))
                {
                    using var d = JsonDocument.Parse(rawArgs);
                    args = d.RootElement.Clone();
                }
            }
            catch { }

            try
            {
                switch (name)
                {
                    case "get_current_time":
                    {
                        string now = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss (dddd)");
                        return (WriteSimpleObj(w => w.WriteString("now", now)), "本机时间", now, true);
                    }
                    case "get_workspace_stats":
                    {
                        var (c, g, cm, gm) = _store.GetWorkspaceCounts();
                        string json = WriteSimpleObj(w =>
                        {
                            w.WriteNumber("customers", c);
                            w.WriteNumber("groups", g);
                            w.WriteNumber("customer_messages", cm);
                            w.WriteNumber("group_messages", gm);
                        });
                        return (json, "本地库", $"客户 {c} · 群聊 {g} · 消息 {cm + gm}", true);
                    }
                    case "list_customers":
                    {
                        string kw = ReadStr(args, "keyword");
                        string tag = ReadStr(args, "tag");
                        int lim = Math.Clamp(ReadInt(args, "limit", 20), 1, 50);
                        var all = _store.ListCustomers(300).Items;
                        var filtered = all.Where(c =>
                            (string.IsNullOrWhiteSpace(kw) ||
                             c.DisplayName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                             c.WechatAccount.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                             c.Note.Contains(kw, StringComparison.OrdinalIgnoreCase)) &&
                            (string.IsNullOrWhiteSpace(tag) ||
                             c.Tags.Contains(tag, StringComparison.OrdinalIgnoreCase))).Take(lim).ToList();
                        string json = WriteSimpleObj(w =>
                        {
                            w.WritePropertyName("items");
                            w.WriteStartArray();
                            foreach (var c in filtered)
                            {
                                w.WriteStartObject();
                                w.WriteNumber("id", c.Id);
                                w.WriteString("name", c.DisplayName);
                                w.WriteString("tags", c.Tags);
                                w.WriteString("region", c.Region);
                                w.WriteString("last_message", Truncate(c.LastMessage, 80));
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        });
                        return (json, string.IsNullOrWhiteSpace(kw) ? "全部客户" : kw, $"命中 {filtered.Count} 位客户", true);
                    }
                    case "get_customer_detail":
                    {
                        long cid = ReadInt(args, "customer_id");
                        string cname = ReadStr(args, "name");
                        CustomerDto? cust = cid > 0 ? _store.GetCustomer(cid) : null;
                        if (cust is null && !string.IsNullOrWhiteSpace(cname))
                        {
                            cust = _store.ListCustomers(300).Items.FirstOrDefault(c =>
                                c.DisplayName.Contains(cname, StringComparison.OrdinalIgnoreCase) ||
                                c.WechatName.Contains(cname, StringComparison.OrdinalIgnoreCase));
                        }
                        if (cust is null) return ("""{"error":"not_found"}""", cname, "未找到客户", false);

                        var msgs = _store.ListCustomerMessages(cust.Id, 25).Items;
                        msgs.Reverse();
                        string json = WriteSimpleObj(w =>
                        {
                            w.WriteNumber("id", cust.Id);
                            w.WriteString("name", cust.DisplayName);
                            w.WriteString("tags", cust.Tags);
                            w.WriteString("phone", cust.Phone);
                            w.WriteString("region", cust.Region);
                            w.WriteString("note", cust.Note);
                            w.WritePropertyName("messages");
                            w.WriteStartArray();
                            foreach (var m in msgs)
                            {
                                w.WriteStartObject();
                                w.WriteString("from", m.IsOutgoing ? "我" : cust.DisplayName);
                                w.WriteString("content", Truncate(m.Content, 200));
                                w.WriteString("sent_at", m.SentAt);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        });
                        return (json, cust.DisplayName, $"读取 {msgs.Count} 条记录", true);
                    }
                    case "list_groups":
                    {
                        string kw = ReadStr(args, "keyword");
                        int lim = Math.Clamp(ReadInt(args, "limit", 20), 1, 50);
                        var list = _store.ListGroups(300).Items
                            .Where(g => string.IsNullOrWhiteSpace(kw) || g.GroupName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                            .Take(lim).ToList();
                        string json = WriteSimpleObj(w =>
                        {
                            w.WritePropertyName("items");
                            w.WriteStartArray();
                            foreach (var g in list)
                            {
                                w.WriteStartObject();
                                w.WriteNumber("id", g.Id);
                                w.WriteString("group_name", g.GroupName);
                                w.WriteNumber("member_count", g.MemberCount);
                                w.WriteString("last_message", Truncate(g.LastMessage, 80));
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        });
                        return (json, string.IsNullOrWhiteSpace(kw) ? "全部群组" : kw, $"命中 {list.Count} 个群", true);
                    }
                    case "get_group_messages":
                    {
                        long gid = ReadInt(args, "group_id");
                        string gname = ReadStr(args, "group_name");
                        int lim = Math.Clamp(ReadInt(args, "limit", 30), 1, 60);
                        GroupDto? grp = gid > 0 ? _store.GetGroup(gid) : null;
                        if (grp is null && !string.IsNullOrWhiteSpace(gname))
                        {
                            grp = _store.ListGroups(300).Items.FirstOrDefault(g =>
                                g.GroupName.Contains(gname, StringComparison.OrdinalIgnoreCase));
                        }
                        if (grp is null) return ("""{"error":"not_found"}""", gname, "未找到群组", false);

                        var msgs = _store.ListGroupMessages(grp.Id, lim).Items;
                        msgs.Reverse();
                        string json = WriteSimpleObj(w =>
                        {
                            w.WriteNumber("id", grp.Id);
                            w.WriteString("group_name", grp.GroupName);
                            w.WriteString("announcement", grp.Announcement);
                            w.WritePropertyName("messages");
                            w.WriteStartArray();
                            foreach (var m in msgs)
                            {
                                w.WriteStartObject();
                                w.WriteString("sender", m.IsOutgoing ? "我" : m.SenderName);
                                w.WriteString("content", Truncate(m.Content, 200));
                                w.WriteString("sent_at", m.SentAt);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        });
                        return (json, grp.GroupName, $"读取 {msgs.Count} 条群消息", true);
                    }
                    case "search_chat_messages":
                    {
                        string kw = ReadStr(args, "keyword");
                        int lim = Math.Clamp(ReadInt(args, "limit", 20), 1, 40);
                        var hits = _store.SearchChatMessages(kw, lim);
                        string json = WriteSimpleObj(w =>
                        {
                            w.WritePropertyName("hits");
                            w.WriteStartArray();
                            foreach (var h in hits)
                            {
                                w.WriteStartObject();
                                w.WriteString("scope", h.Scope);
                                w.WriteString("target", h.TargetName);
                                w.WriteString("sender", h.Sender);
                                w.WriteString("content", Truncate(h.Content, 180));
                                w.WriteString("sent_at", h.SentAt);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        });
                        return (json, kw, $"命中 {hits.Count} 条记录", true);
                    }
                    case "get_recent_conversations":
                    {
                        int lim = Math.Clamp(ReadInt(args, "limit", 15), 1, 30);
                        var custs = _store.ListCustomers(50).Items
                            .OrderByDescending(c => c.LastMessageAt).Take(lim / 2 + 1).ToList();
                        var grps = _store.ListGroups(50).Items
                            .OrderByDescending(g => g.LastMessageAt).Take(lim / 2 + 1).ToList();
                        string json = WriteSimpleObj(w =>
                        {
                            w.WritePropertyName("customers");
                            w.WriteStartArray();
                            foreach (var c in custs)
                            {
                                w.WriteStartObject();
                                w.WriteNumber("id", c.Id);
                                w.WriteString("name", c.DisplayName);
                                w.WriteString("last_message", Truncate(c.LastMessage, 80));
                                w.WriteString("last_message_at", c.LastMessageAt);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                            w.WritePropertyName("groups");
                            w.WriteStartArray();
                            foreach (var g in grps)
                            {
                                w.WriteStartObject();
                                w.WriteNumber("id", g.Id);
                                w.WriteString("group_name", g.GroupName);
                                w.WriteString("last_message", Truncate(g.LastMessage, 80));
                                w.WriteString("last_message_at", g.LastMessageAt);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        });
                        return (json, "近期会话", $"客户 {custs.Count} · 群聊 {grps.Count}", true);
                    }
                    default:
                        return ("""{"error":"unknown_skill"}""", name, "未知工具", false);
                }
            }
            catch (Exception ex)
            {
                return (WriteSimpleObj(w => w.WriteString("error", ex.Message)), name, "执行失败", false);
            }
        }

        // =========================================================================
        // Helpers & Windows DPAPI API-Key Encryption
        // =========================================================================

        private bool TryValidateConfig(out LocalAiSettingsData cfg, out string error)
        {
            cfg = Current;
            if (!cfg.Enabled)
            {
                error = "本地大模型开关已关闭，请前往左下角「设置 → 大模型」开启。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(cfg.BaseUrl) || string.IsNullOrWhiteSpace(cfg.ApiKey) || string.IsNullOrWhiteSpace(cfg.Model))
            {
                error = "尚未配置本地大模型，请前往左下角「设置 → 大模型」填写 Base URL、API Key 与模型名称。";
                return false;
            }
            error = string.Empty;
            return true;
        }

        public static string BuildChatCompletionsEndpoint(string baseUrl)
        {
            string u = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (u.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return u;
            if (u.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return u + "/chat/completions";
            return u + "/v1/chat/completions";
        }

        private static string BuildAudioTranscriptionEndpoint(string baseUrl)
        {
            string u = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (u.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                u = u[..^"/chat/completions".Length];
            if (u.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return u + "/audio/transcriptions";
            return u + "/v1/audio/transcriptions";
        }

        private static bool LooksLikeVisionUnsupported(string err) =>
            !string.IsNullOrWhiteSpace(err) &&
            (err.Contains("image_url", StringComparison.OrdinalIgnoreCase) ||
             err.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
             err.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
             err.Contains("HTTP 400", StringComparison.OrdinalIgnoreCase));

        private static List<string> CleanDataImages(IEnumerable<string>? images) =>
            images is null
                ? []
                : images.Where(s => !string.IsNullOrWhiteSpace(s) && s.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                        .Take(4).ToList();

        private static string CleanModelText(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            return ThinkTagRegex().Replace(raw, string.Empty).Trim();
        }

        private static string CurrentTimeLine() =>
            $"【当前时间】{DateTimeOffset.Now:yyyy年MM月dd日 HH:mm:ss dddd}";

        private static string Truncate(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            string t = s.Trim();
            return t.Length <= max ? t : t[..max] + "…";
        }

        private static string WriteSimpleObj(Action<Utf8JsonWriter> body)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }))
            {
                w.WriteStartObject();
                body(w);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static string ReadStr(JsonElement el, string key) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String
                ? (p.GetString() ?? string.Empty).Trim()
                : string.Empty;

        private static int ReadInt(JsonElement el, string key, int fallback = 0)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)) return v;
                if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out int sv)) return sv;
            }
            return fallback;
        }

        [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
        private static partial Regex ThinkTagRegex();

        // ---- Pure Win32 DPAPI (CurrentUser scope, zero extra NuGet packages) ----

        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public nint pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn, string? szDataDescr, nint pOptionalEntropy, nint pvReserved,
            nint pPromptStruct, uint dwFlags, out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn, nint ppszDataDescr, nint pOptionalEntropy, nint pvReserved,
            nint pPromptStruct, uint dwFlags, out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll")]
        private static extern nint LocalFree(nint hMem);

        private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        public static string ProtectString(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return string.Empty;
            byte[] src = Encoding.UTF8.GetBytes(plain);
            var inBlob = new DATA_BLOB { cbData = src.Length, pbData = Marshal.AllocHGlobal(src.Length) };
            DATA_BLOB outBlob = default;
            try
            {
                Marshal.Copy(src, 0, inBlob.pbData, src.Length);
                if (!CryptProtectData(ref inBlob, "ZhimeiLocalAiKey", 0, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                {
                    return string.Empty;
                }
                byte[] enc = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, enc, 0, enc.Length);
                return Convert.ToBase64String(enc);
            }
            finally
            {
                if (inBlob.pbData != 0) Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != 0) LocalFree(outBlob.pbData);
            }
        }

        public static string UnprotectString(string base64Cipher)
        {
            if (string.IsNullOrWhiteSpace(base64Cipher)) return string.Empty;
            byte[] src;
            try { src = Convert.FromBase64String(base64Cipher.Trim()); }
            catch { return string.Empty; }
            var inBlob = new DATA_BLOB { cbData = src.Length, pbData = Marshal.AllocHGlobal(src.Length) };
            DATA_BLOB outBlob = default;
            try
            {
                Marshal.Copy(src, 0, inBlob.pbData, src.Length);
                if (!CryptUnprotectData(ref inBlob, 0, 0, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                {
                    return string.Empty;
                }
                byte[] dec = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, dec, 0, dec.Length);
                return Encoding.UTF8.GetString(dec);
            }
            finally
            {
                if (inBlob.pbData != 0) Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != 0) LocalFree(outBlob.pbData);
            }
        }
    }
}
