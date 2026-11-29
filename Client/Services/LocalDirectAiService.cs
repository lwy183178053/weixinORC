using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Client.Models;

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
            "你是智美员工工作台内置的智能群回复助手。请基于当前群聊上下文与参考话术，给出专业、清晰、自然、可直接发到群里的中文回复。不要编造未提及的事实或报价。";
    }

    /// <summary>
    /// 100% local in-process OpenAI-compatible AI engine (direct from Client.exe, zero external backend):
    /// - Encrypts API Key at rest with Windows DPAPI (CryptProtectData / CurrentUser scope)
    /// - 3-attempt automatic retry + backoff on transient 429/5xx/empty-content/timeout errors
    /// - Multimodal vision support with automatic text-only fallback on 400
    /// - Powers Group @ Auto-Reply and voice-to-text transcription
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
                var res = await CallChatCompletionWithRetryAsync(cfg, msgs, maxTokens: 32, timeoutSec: 30, ct: ct);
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
        // Group @ Auto-Reply & Voice Transcription
        // =========================================================================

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
            sys.AppendLine("1. 直接输出要发到群里的中文纯文本回复，严禁 Markdown 标题/加粗/代码块，严禁自称 AI 或解释思考过程。");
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

            var sw = Stopwatch.StartNew();
            var cleanImages = CleanDataImages(images);
            var msgs = new List<LlmMsg>
            {
                new("system", sys.ToString()),
                new("user", userPrompt, Images: cleanImages)
            };

            var res = await CallChatCompletionWithRetryAsync(cfg, msgs, maxTokens, cfg.TimeoutSec, ct);
            if (!res.Success && cleanImages.Count > 0 && LooksLikeVisionUnsupported(res.Error))
            {
                msgs[^1] = new LlmMsg("user", userPrompt);
                res = await CallChatCompletionWithRetryAsync(cfg, msgs, maxTokens, cfg.TimeoutSec, ct);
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

        /// <summary>
        /// Platform-neutral direct chat completion entry point used by AutoReplyAgentService
        /// (supports both Personal WeChat and Enterprise WeChat groups with optional vision images).
        /// </summary>
        public async Task<ApiResult<AiChatResponse>> CompleteChatAsync(
            string systemPrompt,
            string userPrompt,
            int maxTokens = 2048,
            IEnumerable<string>? images = null,
            CancellationToken ct = default)
        {
            if (!TryValidateConfig(out var cfg, out var err)) return ApiResult<AiChatResponse>.Fail(err);

            var sw = Stopwatch.StartNew();
            var cleanImages = CleanDataImages(images);
            var msgs = new List<LlmMsg>
            {
                new("system", systemPrompt ?? string.Empty),
                new("user", userPrompt ?? string.Empty, Images: cleanImages)
            };

            var res = await CallChatCompletionWithRetryAsync(cfg, msgs, Math.Clamp(maxTokens, 256, 8192), cfg.TimeoutSec, ct);
            if (!res.Success && cleanImages.Count > 0 && LooksLikeVisionUnsupported(res.Error))
            {
                msgs[^1] = new LlmMsg("user", userPrompt ?? string.Empty);
                res = await CallChatCompletionWithRetryAsync(cfg, msgs, Math.Clamp(maxTokens, 256, 8192), cfg.TimeoutSec, ct);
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
        // Direct OpenAI HTTP Client with 3-Attempt Retry
        // =========================================================================

        private sealed record LlmMsg(string Role, string Content, List<string>? Images = null);

        private sealed record LlmRawResult(
            bool Success,
            string Content,
            string Error,
            HttpStatusCode StatusCode,
            bool IsRetryable);

        private async Task<LlmRawResult> CallChatCompletionWithRetryAsync(
            LocalAiSettingsData cfg,
            List<LlmMsg> messages,
            int maxTokens,
            int timeoutSec,
            CancellationToken ct)
        {
            string endpoint = BuildChatCompletionsEndpoint(cfg.BaseUrl);
            byte[] payload = SerializeChatRequest(cfg.Model, messages, maxTokens);
            int[] backoffsMs = [750, 1650];

            LlmRawResult last = new(false, "", "未发起请求", 0, false);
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
                    return new LlmRawResult(false, "", $"HTTP {code}: {preview}", resp.StatusCode, retryable);
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                {
                    return new LlmRawResult(false, "", "模型响应缺少 choices 字段", resp.StatusCode, IsRetryable: true);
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

                if (string.IsNullOrWhiteSpace(content))
                {
                    return new LlmRawResult(false, "", "模型返回空内容", resp.StatusCode, IsRetryable: true);
                }

                return new LlmRawResult(true, content, "", resp.StatusCode, false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new LlmRawResult(false, "", $"模型请求超时 ({timeoutSec}s)", HttpStatusCode.RequestTimeout, IsRetryable: true);
            }
            catch (HttpRequestException ex)
            {
                return new LlmRawResult(false, "", $"网络异常：{ex.Message}", 0, IsRetryable: true);
            }
            catch (Exception ex)
            {
                return new LlmRawResult(false, "", $"请求异常：{ex.Message}", 0, IsRetryable: false);
            }
        }

        private static byte[] SerializeChatRequest(string model, List<LlmMsg> messages, int maxTokens)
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
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return ms.ToArray();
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
