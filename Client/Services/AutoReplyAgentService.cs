using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Client.Models;
using Windows.Media.SpeechSynthesis;

namespace Client.Services
{
    public sealed class AgentProviderConfigData
    {
        // ---- Agent Orchestration Mode ----
        // "auto" = 智能多模态按需发文字/图片/语音, "text_only" = 仅文本, "always_voice" = 优先语音回复
        public string ReplyMode { get; set; } = "auto";
        public bool VoiceReplyAlsoSendText { get; set; } = false;

        // ---- Independent Image Generation Provider (OpenAI-compatible /images/generations) ----
        public bool ImageGenEnabled { get; set; } = false;
        public bool ImageGenUseMainApi { get; set; } = true;
        public string ImageGenBaseUrl { get; set; } = "https://api.openai.com/v1";
        public string ImageGenApiKey { get; set; } = string.Empty;
        public string ImageGenModel { get; set; } = "gpt-image-1";
        public string ImageGenSize { get; set; } = "1024x1024";

        // ---- Independent Voice Synthesis (TTS) Provider ----
        // "windows_local" = Windows 内置离线语音合成, "openai_api" = OpenAI 兼容 /audio/speech 接口
        public bool TtsEnabled { get; set; } = false;
        public string TtsProviderMode { get; set; } = "windows_local";
        public bool TtsUseMainApi { get; set; } = true;
        public string TtsBaseUrl { get; set; } = "https://api.openai.com/v1";
        public string TtsApiKey { get; set; } = string.Empty;
        public string TtsModel { get; set; } = "tts-1";
        public string TtsVoice { get; set; } = "alloy";
        public string WindowsTtsVoiceName { get; set; } = string.Empty;
        public double TtsSpeed { get; set; } = 1.0;

        // ---- Virtual Audio Cable Native Voice Bubble Settings (WeChat 4.x) ----
        public bool PreferNativeWeChatVoiceBubble { get; set; } = true;
        public bool AutoSwitchDefaultMicOnVoiceSend { get; set; } = true;
        public string VirtualAudioDeviceName { get; set; } = string.Empty;
    }

    public sealed class AutoReplyAgentContextMessage
    {
        public string SenderName { get; init; } = string.Empty;
        public bool IsOutgoing { get; init; }
        public string Content { get; init; } = string.Empty;
    }

    public sealed class AutoReplyAgentRequest
    {
        public string Platform { get; init; } = "wechat"; // "wechat" | "wecom"
        public string CorpName { get; init; } = string.Empty;
        public string GroupName { get; init; } = string.Empty;
        public string GroupAnnouncement { get; init; } = string.Empty;
        public string GroupNote { get; init; } = string.Empty;
        public string SenderName { get; init; } = string.Empty;
        public string TriggerQuestion { get; init; } = string.Empty;
        public string CustomSystemPrompt { get; init; } = string.Empty;
        public int MaxReplyChars { get; init; } = 1000;
        public IReadOnlyList<AutoReplyExampleItem> Examples { get; init; } = [];
        public IReadOnlyList<AutoReplyAgentContextMessage> RecentMessages { get; init; } = [];
        public IReadOnlyList<string> AttachedVisionImages { get; init; } = [];
    }

    public sealed class AutoReplyAgentPlan
    {
        public bool Success { get; init; }
        public string ReplyText { get; init; } = string.Empty;
        public string? ImageFilePath { get; init; }
        public string? AudioFilePath { get; init; }
        public string SourceMode { get; init; } = "Agent 回复";
        public string MediaSummary { get; init; } = "文本";
        public string Model { get; init; } = string.Empty;
        public long LatencyMs { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public List<string> Warnings { get; } = [];

        public bool HasImage => !string.IsNullOrWhiteSpace(ImageFilePath) && File.Exists(ImageFilePath);
        public bool HasAudio => !string.IsNullOrWhiteSpace(AudioFilePath) && File.Exists(AudioFilePath);
        public bool HasText => !string.IsNullOrWhiteSpace(ReplyText);
    }

    /// <summary>
    /// Dedicated local multimodal Auto-Reply Agent orchestrator (Client-only, zero external server):
    /// - Coordinates Chat LLM + Vision + independent Image Generation API + independent TTS API / Windows Offline TTS
    /// - Encrypts independent API keys at rest via Windows DPAPI
    /// - Platform-neutral: serves both Personal WeChat (4.x) and Enterprise WeChat (4.x/5.x) group auto-replies
    /// - 100% Utf8JsonWriter + JsonDocument (PublishTrimmed-safe)
    /// </summary>
    public sealed partial class AutoReplyAgentService
    {
        private static readonly HttpClient MediaHttp = new() { Timeout = TimeSpan.FromSeconds(120) };
        private static readonly char[] KeywordSeparators = [',', '，', ';', '；', '/', '|', '\n', '\r'];
        private static readonly string[] ExplicitVoiceHints =
        [
            "语音回复", "发语音", "发条语音", "发个语音", "用语音说", "用语音回", "语音告诉我", "读给我听", "念给我听", "语音播报"
        ];

        private readonly object _cfgLock = new();
        private readonly string _configPath;
        private readonly string _tempMediaDir;

        public AgentProviderConfigData Config { get; private set; } = new();
        public event Action? ConfigChanged;

        public bool IsImageGenReady
        {
            get
            {
                var c = Config;
                if (!c.ImageGenEnabled) return false;
                var (url, key) = ResolveImageCredentials(c);
                return !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(c.ImageGenModel);
            }
        }

        public bool IsTtsReady
        {
            get
            {
                var c = Config;
                if (!c.TtsEnabled) return false;
                if (string.Equals(c.TtsProviderMode, "windows_local", StringComparison.OrdinalIgnoreCase)) return true;
                var (url, key) = ResolveTtsCredentials(c);
                return !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(c.TtsModel);
            }
        }

        public AutoReplyAgentService()
        {
            string dataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "weixinORC");
            _configPath = Path.Combine(dataRoot, "agent_providers.json");
            _tempMediaDir = Path.Combine(Path.GetTempPath(), "weixinORC_agent");
            LoadConfig();
        }

        public void LoadConfig()
        {
            lock (_cfgLock)
            {
                var cfg = new AgentProviderConfigData();
                if (File.Exists(_configPath))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllBytes(_configPath));
                        var r = doc.RootElement;
                        string mode = ReadStr(r, "reply_mode");
                        if (mode is "auto" or "text_only" or "always_voice") cfg.ReplyMode = mode;
                        cfg.VoiceReplyAlsoSendText = ReadBool(r, "voice_reply_also_send_text", false);

                        cfg.ImageGenEnabled = ReadBool(r, "image_gen_enabled", false);
                        cfg.ImageGenUseMainApi = ReadBool(r, "image_gen_use_main_api", true);
                        string imgUrl = ReadStr(r, "image_gen_base_url");
                        if (!string.IsNullOrWhiteSpace(imgUrl)) cfg.ImageGenBaseUrl = imgUrl;
                        cfg.ImageGenApiKey = ReadSecret(r, "image_gen_api_key_dpapi", "image_gen_api_key");
                        string imgModel = ReadStr(r, "image_gen_model");
                        if (!string.IsNullOrWhiteSpace(imgModel)) cfg.ImageGenModel = imgModel;
                        string imgSize = ReadStr(r, "image_gen_size");
                        if (!string.IsNullOrWhiteSpace(imgSize)) cfg.ImageGenSize = imgSize;

                        cfg.TtsEnabled = ReadBool(r, "tts_enabled", false);
                        string ttsMode = ReadStr(r, "tts_provider_mode");
                        if (ttsMode is "windows_local" or "openai_api") cfg.TtsProviderMode = ttsMode;
                        cfg.TtsUseMainApi = ReadBool(r, "tts_use_main_api", true);
                        string ttsUrl = ReadStr(r, "tts_base_url");
                        if (!string.IsNullOrWhiteSpace(ttsUrl)) cfg.TtsBaseUrl = ttsUrl;
                        cfg.TtsApiKey = ReadSecret(r, "tts_api_key_dpapi", "tts_api_key");
                        string ttsModel = ReadStr(r, "tts_model");
                        if (!string.IsNullOrWhiteSpace(ttsModel)) cfg.TtsModel = ttsModel;
                        string ttsVoice = ReadStr(r, "tts_voice");
                        if (!string.IsNullOrWhiteSpace(ttsVoice)) cfg.TtsVoice = ttsVoice;
                        cfg.WindowsTtsVoiceName = ReadStr(r, "windows_tts_voice_name");
                        double speed = ReadDouble(r, "tts_speed", 1.0);
                        cfg.TtsSpeed = Math.Clamp(speed, 0.5, 2.0);

                        cfg.PreferNativeWeChatVoiceBubble = ReadBool(r, "prefer_native_wechat_voice", true);
                        cfg.AutoSwitchDefaultMicOnVoiceSend = ReadBool(r, "auto_switch_default_mic_on_voice_send", true);
                        cfg.VirtualAudioDeviceName = ReadStr(r, "virtual_audio_device_name");
                    }
                    catch (Exception ex)
                    {
                        AppServices.Logs.Warn("AGENT", $"读取自动回复 Agent 多模态配置失败：{ex.Message}");
                    }
                }
                Config = cfg;
            }
        }

        public void SaveConfig(AgentProviderConfigData updated)
        {
            lock (_cfgLock)
            {
                updated.ReplyMode = updated.ReplyMode is "text_only" or "always_voice" ? updated.ReplyMode : "auto";
                updated.ImageGenBaseUrl = (updated.ImageGenBaseUrl ?? string.Empty).Trim().TrimEnd('/');
                updated.ImageGenApiKey = (updated.ImageGenApiKey ?? string.Empty).Trim();
                updated.ImageGenModel = string.IsNullOrWhiteSpace(updated.ImageGenModel) ? "gpt-image-1" : updated.ImageGenModel.Trim();
                updated.ImageGenSize = string.IsNullOrWhiteSpace(updated.ImageGenSize) ? "1024x1024" : updated.ImageGenSize.Trim();

                updated.TtsProviderMode = string.Equals(updated.TtsProviderMode, "openai_api", StringComparison.OrdinalIgnoreCase)
                    ? "openai_api" : "windows_local";
                updated.TtsBaseUrl = (updated.TtsBaseUrl ?? string.Empty).Trim().TrimEnd('/');
                updated.TtsApiKey = (updated.TtsApiKey ?? string.Empty).Trim();
                updated.TtsModel = string.IsNullOrWhiteSpace(updated.TtsModel) ? "tts-1" : updated.TtsModel.Trim();
                updated.TtsVoice = string.IsNullOrWhiteSpace(updated.TtsVoice) ? "alloy" : updated.TtsVoice.Trim();
                updated.WindowsTtsVoiceName = (updated.WindowsTtsVoiceName ?? string.Empty).Trim();
                updated.TtsSpeed = Math.Clamp(updated.TtsSpeed <= 0 ? 1.0 : updated.TtsSpeed, 0.5, 2.0);
                updated.VirtualAudioDeviceName = (updated.VirtualAudioDeviceName ?? string.Empty).Trim();

                Config = updated;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
                    using var ms = new MemoryStream();
                    using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
                    {
                        Indented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    }))
                    {
                        w.WriteStartObject();
                        w.WriteString("reply_mode", updated.ReplyMode);
                        w.WriteBoolean("voice_reply_also_send_text", updated.VoiceReplyAlsoSendText);

                        w.WriteBoolean("image_gen_enabled", updated.ImageGenEnabled);
                        w.WriteBoolean("image_gen_use_main_api", updated.ImageGenUseMainApi);
                        w.WriteString("image_gen_base_url", updated.ImageGenBaseUrl);
                        w.WriteString("image_gen_api_key_dpapi", LocalDirectAiService.ProtectString(updated.ImageGenApiKey));
                        w.WriteString("image_gen_model", updated.ImageGenModel);
                        w.WriteString("image_gen_size", updated.ImageGenSize);

                        w.WriteBoolean("tts_enabled", updated.TtsEnabled);
                        w.WriteString("tts_provider_mode", updated.TtsProviderMode);
                        w.WriteBoolean("tts_use_main_api", updated.TtsUseMainApi);
                        w.WriteString("tts_base_url", updated.TtsBaseUrl);
                        w.WriteString("tts_api_key_dpapi", LocalDirectAiService.ProtectString(updated.TtsApiKey));
                        w.WriteString("tts_model", updated.TtsModel);
                        w.WriteString("tts_voice", updated.TtsVoice);
                        w.WriteString("windows_tts_voice_name", updated.WindowsTtsVoiceName);
                        w.WriteNumber("tts_speed", updated.TtsSpeed);

                        w.WriteBoolean("prefer_native_wechat_voice", updated.PreferNativeWeChatVoiceBubble);
                        w.WriteBoolean("auto_switch_default_mic_on_voice_send", updated.AutoSwitchDefaultMicOnVoiceSend);
                        w.WriteString("virtual_audio_device_name", updated.VirtualAudioDeviceName);
                        w.WriteEndObject();
                    }
                    string tmp = _configPath + ".tmp";
                    File.WriteAllBytes(tmp, ms.ToArray());
                    File.Move(tmp, _configPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    AppServices.Logs.Warn("AGENT", $"保存 Agent 多模态配置失败：{ex.Message}");
                }
            }
            ConfigChanged?.Invoke();
        }

        public static IReadOnlyList<string> ListWindowsTtsVoiceNames()
        {
            try
            {
                return SpeechSynthesizer.AllVoices
                    .OrderByDescending(v => v.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .Select(v => v.DisplayName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                return [];
            }
        }

        // =========================================================================
        // Core Local Agent Orchestration (Text + Vision + ImageGen + TTS)
        // =========================================================================

        public async Task<AutoReplyAgentPlan> RunAutoReplyAgentAsync(AutoReplyAgentRequest req, CancellationToken ct = default)
        {
            var totalSw = Stopwatch.StartNew();
            var enabledExamples = req.Examples
                .Where(e => e.Enabled && !string.IsNullOrWhiteSpace(e.QuestionPattern) && !string.IsNullOrWhiteSpace(e.AnswerExample))
                .ToList();

            var agentCfg = Config;
            bool allowImage = agentCfg.ReplyMode != "text_only" && IsImageGenReady;
            bool allowVoice = agentCfg.ReplyMode != "text_only" && IsTtsReady;
            bool forceVoice = agentCfg.ReplyMode == "always_voice" && IsTtsReady;

            // Step 1: Direct-match keyword fast path (when no vision images & not explicitly requesting drawing)
            if (req.AttachedVisionImages.Count == 0 && !forceVoice)
            {
                foreach (var ex in enabledExamples.Where(e => e.DirectMatch))
                {
                    var keywords = ex.QuestionPattern
                        .Split(KeywordSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(k => k.Length >= 2);
                    if (keywords.Any(k => req.TriggerQuestion.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        string directText = ex.AnswerExample.Trim();
                        string? directAudio = null;
                        if (allowVoice && LooksLikeExplicitVoiceRequest(req.TriggerQuestion))
                        {
                            var ttsRes = await SynthesizeVoiceAsync(directText, ct);
                            if (ttsRes.Ok) directAudio = ttsRes.FilePath;
                        }
                        totalSw.Stop();
                        return new AutoReplyAgentPlan
                        {
                            Success = true,
                            ReplyText = directAudio is not null && !agentCfg.VoiceReplyAlsoSendText ? string.Empty : directText,
                            AudioFilePath = directAudio,
                            SourceMode = "关键词直出",
                            MediaSummary = directAudio is not null ? "语音" : "文本",
                            LatencyMs = totalSw.ElapsedMilliseconds
                        };
                    }
                }
            }

            // Step 2: Build Agent system prompt (platform-aware + few-shot + recent history + optional tool directives)
            int charLimit = Math.Clamp(req.MaxReplyChars <= 0 ? 400 : req.MaxReplyChars, 40, 2000);
            int maxTokens = Math.Max(2048, charLimit * 4);
            string platformLabel = req.Platform == "wecom"
                ? (string.IsNullOrWhiteSpace(req.CorpName) ? "企业微信群" : $"企业微信群（{req.CorpName}）")
                : "微信群";

            var sys = new StringBuilder();
            string basePrompt = !string.IsNullOrWhiteSpace(req.CustomSystemPrompt)
                ? req.CustomSystemPrompt.Trim()
                : AppServices.Backend.DirectAi.Current.SystemPrompt;
            sys.AppendLine(basePrompt);
            sys.AppendLine();
            sys.AppendLine($"【当前时间】{DateTimeOffset.Now:yyyy年MM月dd日 HH:mm:ss dddd}");
            sys.AppendLine();
            sys.AppendLine($"【{platformLabel}自动回复规范】");
            sys.AppendLine("1. 直接输出要发到群里的中文纯文本回复，严禁 Markdown 标题/加粗/代码块，严禁自称 AI 或输出思考过程。");
            sys.AppendLine($"2. 控制在 {charLimit} 字以内；简单寒暄自然简短，业务/咨询问题有条理讲清楚。");
            sys.AppendLine("3. 仅结合下方群公告、近期对话与参考话术自然回应，禁止编造未提及的价格、承诺或事实。");

            if (forceVoice)
            {
                sys.AppendLine("4. 本次回复将直接转为语音播报：请使用自然口语化的中文表达，避免符号列表、URL 链接或生僻英文缩写，控制在 180 字以内。");
            }
            else if (allowImage || allowVoice)
            {
                sys.AppendLine();
                sys.AppendLine("【多模态 Agent 工具指令（按需调用，不要滥用）】");
                if (allowImage)
                {
                    sys.AppendLine("- 若对方明确要求画图、生成海报/示意图/配图，或配一张图能明显提升沟通效果，请在回复末尾另起一行输出：[AGENT_IMAGE: 详细清晰的画面生成描述]");
                }
                if (allowVoice)
                {
                    sys.AppendLine("- 若对方明确要求发语音、用语音回答或朗读内容，请在回复末尾另起一行输出：[AGENT_VOICE: 适合口语朗读的中文语音内容]");
                }
                sys.AppendLine("- 普通文字咨询无需附加任何指令标签，直接回复文字即可。");
            }

            if (!string.IsNullOrWhiteSpace(req.GroupName))
            {
                sys.AppendLine($"\n【当前群组】{req.GroupName}");
                if (!string.IsNullOrWhiteSpace(req.GroupAnnouncement))
                    sys.AppendLine($"【群公告】{Truncate(req.GroupAnnouncement, 500)}");
                if (!string.IsNullOrWhiteSpace(req.GroupNote))
                    sys.AppendLine($"【群备注】{Truncate(req.GroupNote, 300)}");
            }

            if (enabledExamples.Count > 0)
            {
                sys.AppendLine("\n【参考问答话术（优先对齐口吻与口径）】");
                foreach (var ex in enabledExamples.Take(12))
                {
                    sys.AppendLine($"- 问：{Truncate(ex.QuestionPattern, 160)}\n  答：{Truncate(ex.AnswerExample, 260)}");
                }
            }

            if (req.RecentMessages.Count > 0)
            {
                sys.AppendLine("\n【本群最近聊天记录】");
                foreach (var m in req.RecentMessages.TakeLast(28))
                {
                    string who = m.IsOutgoing ? "我" : (string.IsNullOrWhiteSpace(m.SenderName) ? "群成员" : m.SenderName);
                    sys.AppendLine($"[{who}] {Truncate(m.Content, 240)}");
                }
            }

            string whoAsked = string.IsNullOrWhiteSpace(req.SenderName) ? "群友" : req.SenderName;
            string userPrompt = $"群成员「{whoAsked}」刚刚发来消息：\n{req.TriggerQuestion}\n\n请直接写出回复内容：";

            // Step 3: Call main Chat LLM (with 1 extra transient retry)
            ApiResult<AiChatResponse> aiRes = ApiResult<AiChatResponse>.Fail("未发起 AI 请求");
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                aiRes = await AppServices.Backend.DirectAi.CompleteChatAsync(
                    sys.ToString(),
                    userPrompt,
                    maxTokens,
                    req.AttachedVisionImages,
                    ct);
                if (aiRes.IsSuccess && !string.IsNullOrWhiteSpace(aiRes.Data?.Reply)) break;
                bool transient = aiRes.StatusCode == 0 || (int)aiRes.StatusCode >= 500 || (int)aiRes.StatusCode == 429;
                if (!transient || attempt == 2 || ct.IsCancellationRequested) break;
                await Task.Delay(1200, ct);
            }

            if (!aiRes.IsSuccess || string.IsNullOrWhiteSpace(aiRes.Data?.Reply))
            {
                totalSw.Stop();
                return new AutoReplyAgentPlan
                {
                    Success = false,
                    SourceMode = "Agent 规划",
                    ErrorMessage = string.IsNullOrWhiteSpace(aiRes.ErrorMessage) ? "对话大模型未返回内容" : aiRes.ErrorMessage,
                    LatencyMs = totalSw.ElapsedMilliseconds
                };
            }

            // Step 4: Parse optional [AGENT_IMAGE: ...] / [AGENT_VOICE: ...] directives
            string rawReply = aiRes.Data.Reply.Trim();
            string? imagePrompt = null;
            string? voiceScript = null;

            if (allowImage)
            {
                var imgMatch = AgentImageTagRegex().Match(rawReply);
                if (imgMatch.Success)
                {
                    imagePrompt = imgMatch.Groups[1].Value.Trim();
                    rawReply = AgentImageTagRegex().Replace(rawReply, string.Empty).Trim();
                }
            }

            if (allowVoice)
            {
                var voiceMatch = AgentVoiceTagRegex().Match(rawReply);
                if (voiceMatch.Success)
                {
                    voiceScript = voiceMatch.Groups[1].Value.Trim();
                    rawReply = AgentVoiceTagRegex().Replace(rawReply, string.Empty).Trim();
                }
            }

            // Strip any leftover raw directives even if disabled
            rawReply = AgentImageTagRegex().Replace(rawReply, string.Empty);
            rawReply = AgentVoiceTagRegex().Replace(rawReply, string.Empty).Trim();

            // Auto-trigger TTS if forceVoice mode OR user explicitly asked for voice
            if (allowVoice && string.IsNullOrWhiteSpace(voiceScript) &&
                (forceVoice || LooksLikeExplicitVoiceRequest(req.TriggerQuestion)))
            {
                voiceScript = rawReply;
            }

            // Step 5: Execute multimodal tools in parallel if requested
            var warnings = new List<string>();
            Task<(bool Ok, string FilePath, string Detail)>? imgTask = null;
            Task<(bool Ok, string FilePath, string Detail)>? ttsTask = null;

            if (!string.IsNullOrWhiteSpace(imagePrompt))
            {
                AppServices.Logs.Info("IMG", $"Agent 触发图片生成：prompt=「{Truncate(imagePrompt, 80)}」");
                imgTask = GenerateImageAsync(imagePrompt, ct);
            }
            if (!string.IsNullOrWhiteSpace(voiceScript))
            {
                AppServices.Logs.Info("VOICE", $"Agent 触发语音合成：{voiceScript.Length} 字（引擎={agentCfg.TtsProviderMode}）");
                ttsTask = SynthesizeVoiceAsync(voiceScript, ct);
            }

            string? generatedImgPath = null;
            string? generatedAudioPath = null;

            if (imgTask is not null && ttsTask is not null)
            {
                await Task.WhenAll(imgTask, ttsTask);
            }

            if (imgTask is not null)
            {
                var ir = await imgTask;
                if (ir.Ok) generatedImgPath = ir.FilePath;
                else
                {
                    warnings.Add($"生图失败：{ir.Detail}");
                    AppServices.Logs.Warn("IMG", $"Agent 生图失败，降级为纯文本回复：{ir.Detail}");
                }
            }

            if (ttsTask is not null)
            {
                var tr = await ttsTask;
                if (tr.Ok) generatedAudioPath = tr.FilePath;
                else
                {
                    warnings.Add($"语音合成失败：{tr.Detail}");
                    AppServices.Logs.Warn("VOICE", $"Agent 语音合成失败，降级为文本回复：{tr.Detail}");
                }
            }

            // In pure-voice delivery when VoiceReplyAlsoSendText == false and no image, avoid duplicating text if audio succeeded
            string finalText = rawReply;
            if (!string.IsNullOrWhiteSpace(generatedAudioPath) &&
                !agentCfg.VoiceReplyAlsoSendText &&
                (forceVoice || LooksLikeExplicitVoiceRequest(req.TriggerQuestion)) &&
                string.IsNullOrWhiteSpace(generatedImgPath))
            {
                finalText = string.Empty;
            }

            // Ensure at least one payload exists
            if (string.IsNullOrWhiteSpace(finalText) && string.IsNullOrWhiteSpace(generatedImgPath) && string.IsNullOrWhiteSpace(generatedAudioPath))
            {
                finalText = !string.IsNullOrWhiteSpace(voiceScript) ? voiceScript : "收到，请稍等片刻～";
            }

            var mediaParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(finalText)) mediaParts.Add("文本");
            if (!string.IsNullOrWhiteSpace(generatedImgPath)) mediaParts.Add("AI图片");
            if (!string.IsNullOrWhiteSpace(generatedAudioPath)) mediaParts.Add(req.Platform == "wechat" ? "语音" : "语音文件");

            string modeLabel = (generatedImgPath is not null || generatedAudioPath is not null)
                ? "多模态 Agent"
                : (req.AttachedVisionImages.Count > 0 ? "多模态看图" : (enabledExamples.Count > 0 ? "Agent 示例生成" : "Agent 生成"));

            totalSw.Stop();
            var plan = new AutoReplyAgentPlan
            {
                Success = true,
                ReplyText = finalText,
                ImageFilePath = generatedImgPath,
                AudioFilePath = generatedAudioPath,
                SourceMode = modeLabel,
                MediaSummary = string.Join(" + ", mediaParts),
                Model = aiRes.Data.Model,
                LatencyMs = totalSw.ElapsedMilliseconds
            };
            plan.Warnings.AddRange(warnings);
            return plan;
        }

        // =========================================================================
        // Independent Image Generation Provider (/images/generations)
        // =========================================================================

        public async Task<(bool Ok, string FilePath, string Detail)> GenerateImageAsync(string prompt, CancellationToken ct = default)
        {
            var cfg = Config;
            var (baseUrl, apiKey) = ResolveImageCredentials(cfg);
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(cfg.ImageGenModel))
            {
                return (false, string.Empty, "生图 API 配置不完整（请检查接口地址、API Key 和模型名）。");
            }

            var sw = Stopwatch.StartNew();
            string endpoint = BuildEndpoint(baseUrl, "/images/generations");

            try
            {
                byte[] payload = SerializeImageRequest(cfg.ImageGenModel, prompt, cfg.ImageGenSize);
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new ByteArrayContent(payload)
                };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                using var resp = await MediaHttp.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, string.Empty, $"HTTP {(int)resp.StatusCode}：{ExtractApiError(body)}");
                }

                byte[]? imgBytes = null;
                string ext = ".png";

                using (var doc = JsonDocument.Parse(body))
                {
                    var root = doc.RootElement;
                    JsonElement firstItem = default;
                    if (root.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array && dataArr.GetArrayLength() > 0)
                    {
                        firstItem = dataArr[0];
                    }
                    else if (root.TryGetProperty("images", out var imgsArr) && imgsArr.ValueKind == JsonValueKind.Array && imgsArr.GetArrayLength() > 0)
                    {
                        firstItem = imgsArr[0];
                    }

                    if (firstItem.ValueKind == JsonValueKind.Object)
                    {
                        string b64 = ReadStr(firstItem, "b64_json");
                        if (!string.IsNullOrWhiteSpace(b64))
                        {
                            imgBytes = Convert.FromBase64String(b64);
                        }
                        else
                        {
                            string url = ReadStr(firstItem, "url");
                            if (!string.IsNullOrWhiteSpace(url))
                            {
                                using var dlResp = await MediaHttp.GetAsync(url, ct);
                                if (!dlResp.IsSuccessStatusCode)
                                {
                                    return (false, string.Empty, $"下载生成图片失败（HTTP {(int)dlResp.StatusCode}）");
                                }
                                imgBytes = await dlResp.Content.ReadAsByteArrayAsync(ct);
                                string? ctType = dlResp.Content.Headers.ContentType?.MediaType;
                                if (ctType?.Contains("jpeg", StringComparison.OrdinalIgnoreCase) == true ||
                                    url.Contains(".jpg", StringComparison.OrdinalIgnoreCase))
                                {
                                    ext = ".jpg";
                                }
                                else if (ctType?.Contains("webp", StringComparison.OrdinalIgnoreCase) == true)
                                {
                                    ext = ".webp";
                                }
                            }
                        }
                    }
                }

                if (imgBytes is null || imgBytes.Length < 64)
                {
                    return (false, string.Empty, "生图接口返回中未找到 b64_json 或 url 图片数据。");
                }

                Directory.CreateDirectory(_tempMediaDir);
                CleanupOldTempFiles(_tempMediaDir);
                string filePath = Path.Combine(_tempMediaDir, $"agent_img_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
                await File.WriteAllBytesAsync(filePath, imgBytes, ct);
                sw.Stop();
                AppServices.Logs.Success("IMG", $"AI 图片生成完成（{cfg.ImageGenModel}, {imgBytes.Length / 1024} KB, {sw.ElapsedMilliseconds} ms）");
                return (true, filePath, $"生图成功（{imgBytes.Length / 1024} KB，耗时 {sw.ElapsedMilliseconds} ms）");
            }
            catch (OperationCanceledException)
            {
                return (false, string.Empty, "图片生成已取消。");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, ex.Message);
            }
        }

        // =========================================================================
        // Independent Voice Synthesis (Windows Local Offline TTS OR OpenAI /audio/speech)
        // =========================================================================

        public async Task<(bool Ok, string FilePath, string Detail)> SynthesizeVoiceAsync(string text, CancellationToken ct = default)
        {
            string clean = (text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(clean))
            {
                return (false, string.Empty, "待合成语音文本为空。");
            }
            // Strip markdown symbols & URLs so TTS reads cleanly
            clean = UrlRegex().Replace(clean, string.Empty).Replace("*", "").Replace("#", "").Replace("`", "").Trim();
            if (clean.Length > 450) clean = clean[..450];

            var cfg = Config;
            if (string.Equals(cfg.TtsProviderMode, "windows_local", StringComparison.OrdinalIgnoreCase))
            {
                return await SynthesizeWindowsOfflineTtsAsync(clean, cfg, ct);
            }
            return await SynthesizeOpenAiApiTtsAsync(clean, cfg, ct);
        }

        private async Task<(bool Ok, string FilePath, string Detail)> SynthesizeWindowsOfflineTtsAsync(
            string text,
            AgentProviderConfigData cfg,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var synth = new SpeechSynthesizer();
                VoiceInformation? chosen = null;
                if (!string.IsNullOrWhiteSpace(cfg.WindowsTtsVoiceName))
                {
                    chosen = SpeechSynthesizer.AllVoices.FirstOrDefault(v =>
                        string.Equals(v.DisplayName, cfg.WindowsTtsVoiceName, StringComparison.OrdinalIgnoreCase));
                }
                chosen ??= SpeechSynthesizer.AllVoices.FirstOrDefault(v =>
                    v.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
                if (chosen is not null)
                {
                    synth.Voice = chosen;
                }
                synth.Options.SpeakingRate = Math.Clamp(cfg.TtsSpeed, 0.5, 2.0);

                using var stream = await synth.SynthesizeTextToStreamAsync(text).AsTask(ct);
                using var netStream = stream.AsStreamForRead();
                using var ms = new MemoryStream();
                await netStream.CopyToAsync(ms, ct);
                byte[] wavBytes = ms.ToArray();

                if (wavBytes.Length < 44)
                {
                    return (false, string.Empty, "Windows 本地语音合成返回空音频。");
                }

                Directory.CreateDirectory(_tempMediaDir);
                CleanupOldTempFiles(_tempMediaDir);
                string filePath = Path.Combine(_tempMediaDir, $"agent_tts_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.wav");
                await File.WriteAllBytesAsync(filePath, wavBytes, ct);
                sw.Stop();
                string vName = chosen?.DisplayName ?? "系统默认中文语音";
                AppServices.Logs.Success("VOICE", $"Windows 本地语音合成完成（{vName}, {wavBytes.Length / 1024} KB, {sw.ElapsedMilliseconds} ms）");
                return (true, filePath, $"本地语音合成成功（{vName}，{wavBytes.Length / 1024} KB，{sw.ElapsedMilliseconds} ms）");
            }
            catch (OperationCanceledException)
            {
                return (false, string.Empty, "语音合成已取消。");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, $"Windows 本地语音合成失败：{ex.Message}");
            }
        }

        private async Task<(bool Ok, string FilePath, string Detail)> SynthesizeOpenAiApiTtsAsync(
            string text,
            AgentProviderConfigData cfg,
            CancellationToken ct)
        {
            var (baseUrl, apiKey) = ResolveTtsCredentials(cfg);
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(cfg.TtsModel))
            {
                return (false, string.Empty, "语音合成 API 配置不完整（请检查接口地址、API Key 和模型名）。");
            }

            var sw = Stopwatch.StartNew();
            string endpoint = BuildEndpoint(baseUrl, "/audio/speech");

            // Prefer WAV first (zero transcode into VB-CABLE); fall back to MP3 if provider rejects wav
            string[] formats = ["wav", "mp3"];
            string lastErr = string.Empty;

            foreach (string fmt in formats)
            {
                try
                {
                    byte[] payload = SerializeTtsRequest(cfg.TtsModel, text, cfg.TtsVoice, cfg.TtsSpeed, fmt);
                    using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = new ByteArrayContent(payload)
                    };
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                    using var resp = await MediaHttp.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        string errBody = await resp.Content.ReadAsStringAsync(ct);
                        lastErr = $"HTTP {(int)resp.StatusCode}：{ExtractApiError(errBody)}";
                        if (fmt == "wav" && resp.StatusCode == HttpStatusCode.BadRequest)
                        {
                            continue; // retry with mp3
                        }
                        return (false, string.Empty, lastErr);
                    }

                    byte[] audioBytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (audioBytes.Length < 100)
                    {
                        return (false, string.Empty, "TTS 接口返回的音频流为空。");
                    }

                    string ext = fmt == "wav" && audioBytes.Length >= 4 && Encoding.ASCII.GetString(audioBytes, 0, 4) == "RIFF"
                        ? ".wav" : ".mp3";
                    Directory.CreateDirectory(_tempMediaDir);
                    CleanupOldTempFiles(_tempMediaDir);
                    string filePath = Path.Combine(_tempMediaDir, $"agent_tts_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
                    await File.WriteAllBytesAsync(filePath, audioBytes, ct);
                    sw.Stop();
                    AppServices.Logs.Success("VOICE", $"TTS API 语音合成完成（{cfg.TtsModel}/{cfg.TtsVoice}, {audioBytes.Length / 1024} KB, {sw.ElapsedMilliseconds} ms）");
                    return (true, filePath, $"TTS API 合成成功（{cfg.TtsModel} / {cfg.TtsVoice}，{audioBytes.Length / 1024} KB，{sw.ElapsedMilliseconds} ms）");
                }
                catch (OperationCanceledException)
                {
                    return (false, string.Empty, "语音合成已取消。");
                }
                catch (Exception ex)
                {
                    lastErr = ex.Message;
                    if (fmt == "mp3") return (false, string.Empty, lastErr);
                }
            }

            return (false, string.Empty, string.IsNullOrWhiteSpace(lastErr) ? "语音合成失败" : lastErr);
        }

        // ---- Helpers ----

        private static (string BaseUrl, string ApiKey) ResolveImageCredentials(AgentProviderConfigData cfg)
        {
            if (cfg.ImageGenUseMainApi)
            {
                var main = AppServices.Backend.DirectAi.Current;
                return (main.BaseUrl, main.ApiKey);
            }
            return (cfg.ImageGenBaseUrl, cfg.ImageGenApiKey);
        }

        private static (string BaseUrl, string ApiKey) ResolveTtsCredentials(AgentProviderConfigData cfg)
        {
            if (cfg.TtsUseMainApi)
            {
                var main = AppServices.Backend.DirectAi.Current;
                return (main.BaseUrl, main.ApiKey);
            }
            return (cfg.TtsBaseUrl, cfg.TtsApiKey);
        }

        private static bool LooksLikeExplicitVoiceRequest(string question) =>
            !string.IsNullOrWhiteSpace(question) &&
            ExplicitVoiceHints.Any(h => question.Contains(h, StringComparison.OrdinalIgnoreCase));

        private static string BuildEndpoint(string baseUrl, string suffix)
        {
            string b = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (b.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return b;
            return b + suffix;
        }

        private static byte[] SerializeImageRequest(string model, string prompt, string size)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("model", model);
                w.WriteString("prompt", prompt);
                w.WriteNumber("n", 1);
                if (!string.IsNullOrWhiteSpace(size)) w.WriteString("size", size);
                w.WriteEndObject();
            }
            return ms.ToArray();
        }

        private static byte[] SerializeTtsRequest(string model, string input, string voice, double speed, string format)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("model", model);
                w.WriteString("input", input);
                w.WriteString("voice", voice);
                w.WriteString("response_format", format);
                w.WriteNumber("speed", Math.Round(Math.Clamp(speed, 0.5, 2.0), 2));
                w.WriteEndObject();
            }
            return ms.ToArray();
        }

        private static string ExtractApiError(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "空响应";
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    if (err.ValueKind == JsonValueKind.Object)
                    {
                        string msg = ReadStr(err, "message");
                        if (!string.IsNullOrWhiteSpace(msg)) return Truncate(msg, 180);
                    }
                    else if (err.ValueKind == JsonValueKind.String)
                    {
                        return Truncate(err.GetString(), 180);
                    }
                }
                string m = ReadStr(doc.RootElement, "message");
                if (!string.IsNullOrWhiteSpace(m)) return Truncate(m, 180);
            }
            catch { }
            return Truncate(body, 180);
        }

        private static void CleanupOldTempFiles(string dir)
        {
            try
            {
                DateTime cutoff = DateTime.Now.AddHours(-6);
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
                {
                    if (f.LastWriteTime < cutoff)
                    {
                        try { f.Delete(); } catch { }
                    }
                }
            }
            catch { }
        }

        private static string ReadStr(JsonElement el, string key) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String
                ? (p.GetString() ?? string.Empty).Trim()
                : string.Empty;

        private static bool ReadBool(JsonElement el, string key, bool fallback) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) &&
            p.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? p.GetBoolean()
                : fallback;

        private static double ReadDouble(JsonElement el, string key, double fallback) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) &&
            p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double v)
                ? v
                : fallback;

        private static string ReadSecret(JsonElement r, string dpapiKey, string plainKey)
        {
            string enc = ReadStr(r, dpapiKey);
            if (!string.IsNullOrWhiteSpace(enc)) return LocalDirectAiService.UnprotectString(enc);
            return ReadStr(r, plainKey);
        }

        private static string Truncate(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            string t = s.Replace("\r\n", " ").Replace('\n', ' ').Trim();
            return t.Length <= max ? t : t[..max] + "…";
        }

        [GeneratedRegex(@"\[AGENT_IMAGE:\s*(.+?)\]", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex AgentImageTagRegex();

        [GeneratedRegex(@"\[AGENT_VOICE:\s*(.+?)\]", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex AgentVoiceTagRegex();

        [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
        private static partial Regex UrlRegex();
    }
}
