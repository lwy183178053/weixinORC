package agent

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"regexp"
	"strings"
	"time"

	"zhimei-mock-im-server/internal/model"
)

func validateHTTPURL(raw string) error {
	u := strings.TrimSpace(raw)
	if u == "" {
		return fmt.Errorf("接口地址不能为空")
	}
	parsed, err := url.Parse(u)
	if err != nil {
		return fmt.Errorf("接口地址格式无效：%s", u)
	}
	scheme := strings.ToLower(parsed.Scheme)
	if scheme != "http" && scheme != "https" {
		return fmt.Errorf("不支持的接口协议（仅允许 http:// 或 https://）：%s", u)
	}
	if strings.TrimSpace(parsed.Host) == "" {
		return fmt.Errorf("接口地址格式无效：%s", u)
	}
	return nil
}

var thinkTagRe = regexp.MustCompile(`(?is)<think>[\s\S]*?</think>`)

type openAIToolFunction struct {
	Name        string         `json:"name"`
	Description string         `json:"description"`
	Parameters  map[string]any `json:"parameters"`
}

type openAITool struct {
	Type     string             `json:"type"`
	Function openAIToolFunction `json:"function"`
}

type openAIToolCall struct {
	ID       string `json:"id"`
	Type     string `json:"type"`
	Function struct {
		Name      string `json:"name"`
		Arguments string `json:"arguments"`
	} `json:"function"`
}

type chatMessage struct {
	Role             string           `json:"role"`
	Content          any              `json:"content"`
	ReasoningContent string           `json:"reasoning_content,omitempty"`
	ToolCalls        []openAIToolCall `json:"tool_calls,omitempty"`
	ToolCallID       string           `json:"tool_call_id,omitempty"`
}

type singleTurnResponse struct {
	Content          string
	ReasoningContent string
	ToolCalls        []openAIToolCall
}

type chatCompletionResult struct {
	Reply         string
	Model         string
	LatencyMs     int64
	ToolsUsed     []string
	UsedWebSearch bool
	IsMock        bool
}

func buildEndpoint(baseURL, suffix string) string {
	u := strings.TrimRight(strings.TrimSpace(baseURL), "/")
	if u == "" {
		u = "https://api.openai.com/v1"
	}
	if strings.HasSuffix(strings.ToLower(u), strings.ToLower(suffix)) {
		return u
	}
	if strings.HasSuffix(strings.ToLower(u), "/chat/completions") {
		u = u[:len(u)-len("/chat/completions")]
	}
	if strings.HasSuffix(strings.ToLower(u), "/v1") {
		return u + suffix
	}
	return u + "/v1" + suffix
}

func extractAPIError(body []byte) string {
	var parsed struct {
		Error any    `json:"error"`
		Msg   string `json:"message"`
	}
	if err := json.Unmarshal(body, &parsed); err == nil {
		if m, ok := parsed.Error.(map[string]any); ok {
			if msg, ok := m["message"].(string); ok && strings.TrimSpace(msg) != "" {
				return strings.TrimSpace(msg)
			}
		}
		if s, ok := parsed.Error.(string); ok && strings.TrimSpace(s) != "" {
			return strings.TrimSpace(s)
		}
		if strings.TrimSpace(parsed.Msg) != "" {
			return strings.TrimSpace(parsed.Msg)
		}
	}
	s := strings.TrimSpace(string(body))
	if len(s) > 220 {
		s = s[:220] + "..."
	}
	if s == "" {
		return "空响应"
	}
	return s
}

func cleanModelText(raw string) string {
	if strings.TrimSpace(raw) == "" {
		return ""
	}
	return strings.TrimSpace(thinkTagRe.ReplaceAllString(raw, ""))
}

func isToolsUnsupportedError(err error) bool {
	if err == nil {
		return false
	}
	lower := strings.ToLower(err.Error())
	return (strings.Contains(lower, "http 400") || strings.Contains(lower, "http 422") || strings.Contains(lower, "http 501")) &&
		(strings.Contains(lower, "tool") || strings.Contains(lower, "function"))
}

func isVisionUnsupportedError(err error) bool {
	if err == nil {
		return false
	}
	lower := strings.ToLower(err.Error())
	return (strings.Contains(lower, "http 400") || strings.Contains(lower, "http 422") || strings.Contains(lower, "http 501")) &&
		(strings.Contains(lower, "image_url") || strings.Contains(lower, "vision") || strings.Contains(lower, "multimodal") ||
			strings.Contains(lower, "unknown variant") || strings.Contains(lower, "content") && strings.Contains(lower, "string"))
}

// callChatCompletion runs a single-turn chat completion without tools (used for health checks).
func (s *Service) callChatCompletion(ctx context.Context, cfg model.AgentConfig, systemPrompt, userPrompt string, maxTokens int) (chatCompletionResult, error) {
	return s.callChatCompletionWithTools(ctx, cfg, systemPrompt, userPrompt, maxTokens, false, nil)
}

// callChatCompletionWithTools runs OpenAI-compatible chat completion with an optional multi-round
// Function Calling loop (web_search + get_current_time), optional multimodal image_url attachments,
// automatic fallback when an upstream model does not support tools or vision, and a strict time budget.
func (s *Service) callChatCompletionWithTools(
	ctx context.Context,
	cfg model.AgentConfig,
	systemPrompt, userPrompt string,
	maxTokens int,
	enableTools bool,
	imageDataURIs []string,
) (chatCompletionResult, error) {
	if !cfg.LlmEnabled {
		return chatCompletionResult{}, fmt.Errorf("对话大模型开关已关闭")
	}
	if strings.TrimSpace(cfg.LlmBaseURL) == "" || strings.TrimSpace(cfg.LlmAPIKey) == "" || strings.TrimSpace(cfg.LlmModel) == "" {
		return chatCompletionResult{}, fmt.Errorf("尚未配置主对话大模型（请填写 Base URL、API Key 与模型名称）")
	}
	if err := validateHTTPURL(cfg.LlmBaseURL); err != nil {
		return chatCompletionResult{}, err
	}
	if maxTokens < 256 {
		maxTokens = 1024
	}
	if maxTokens > 8192 {
		maxTokens = 8192
	}

	endpoint := buildEndpoint(cfg.LlmBaseURL, "/chat/completions")
	perCallTimeout := time.Duration(cfg.LlmTimeoutSec) * time.Second
	if perCallTimeout < 15*time.Second || perCallTimeout > 180*time.Second {
		perCallTimeout = 90 * time.Second
	}

	totalBudget := perCallTimeout
	if enableTools && totalBudget < 95*time.Second {
		totalBudget = 95 * time.Second
	}
	loopCtx, cancelLoop := context.WithTimeout(ctx, totalBudget)
	defer cancelLoop()

	var userContent any = userPrompt
	hasInlineImages := len(imageDataURIs) > 0
	if hasInlineImages {
		parts := make([]map[string]any, 0, len(imageDataURIs)+1)
		parts = append(parts, map[string]any{"type": "text", "text": userPrompt})
		for _, uri := range imageDataURIs {
			parts = append(parts, map[string]any{
				"type":      "image_url",
				"image_url": map[string]any{"url": uri},
			})
		}
		userContent = parts
	}

	messages := []chatMessage{
		{Role: "system", Content: systemPrompt},
		{Role: "user", Content: userContent},
	}

	var tools []openAITool
	if enableTools {
		tools = buildAgentOpenAITools(cfg.WebSearchEnabled)
	}

	start := time.Now()
	var toolsUsed []string
	usedWebSearch := false
	webSearchCount := 0
	totalToolCalls := 0
	const maxToolRounds = 3
	const maxTotalToolCalls = 4

	for round := 0; round <= maxToolRounds; round++ {
		offerTools := len(tools) > 0 && round < maxToolRounds && totalToolCalls < maxTotalToolCalls
		// Reserve at least 18s for final synthesis if overall deadline is getting close
		if offerTools {
			if dl, ok := loopCtx.Deadline(); ok && time.Until(dl) < 18*time.Second {
				offerTools = false
			}
		}

		var roundTools []openAITool
		if offerTools {
			roundTools = tools
		}

		turnRes, err := s.callChatTurnWithRetry(loopCtx, endpoint, cfg.LlmAPIKey, cfg.LlmModel, maxTokens, messages, roundTools, perCallTimeout)
		if err != nil {
			// Auto-degrade gracefully if an upstream text-only model (e.g. DeepSeek) rejects multimodal image_url
			if round == 0 && hasInlineImages && isVisionUnsupportedError(err) {
				hasInlineImages = false
				messages[1].Content = userPrompt + "\n（系统提示：当前主对话模型不支持直接查看图片，请礼貌告知对方如需看图可在服务端控制台「图像理解」中配置独立视觉模型，或请对方文字描述图片内容。）"
				toolsUsed = append(toolsUsed, "看图降级(主模型不支持视觉)")
				turnRes, err = s.callChatTurnWithRetry(loopCtx, endpoint, cfg.LlmAPIKey, cfg.LlmModel, maxTokens, messages, roundTools, perCallTimeout)
			}
			// Auto-degrade gracefully if an upstream model/proxy doesn't support OpenAI function calling
			if err != nil && offerTools && round == 0 && isToolsUnsupportedError(err) {
				tools = nil
				turnRes, err = s.callChatTurnWithRetry(loopCtx, endpoint, cfg.LlmAPIKey, cfg.LlmModel, maxTokens, messages, nil, perCallTimeout)
			}
			if err != nil {
				return chatCompletionResult{}, err
			}
		}

		if len(turnRes.ToolCalls) == 0 || !offerTools {
			reply := cleanModelText(turnRes.Content)
			if reply == "" {
				return chatCompletionResult{}, fmt.Errorf("模型返回空内容")
			}
			return chatCompletionResult{
				Reply:         reply,
				Model:         cfg.LlmModel,
				LatencyMs:     time.Since(start).Milliseconds(),
				ToolsUsed:     toolsUsed,
				UsedWebSearch: usedWebSearch,
			}, nil
		}

		// Append assistant tool-call turn (preserving reasoning_content for DeepSeek thinking models)
		messages = append(messages, chatMessage{
			Role:             "assistant",
			Content:          turnRes.Content,
			ReasoningContent: turnRes.ReasoningContent,
			ToolCalls:        turnRes.ToolCalls,
		})

		for _, tc := range turnRes.ToolCalls {
			totalToolCalls++
			tcID := strings.TrimSpace(tc.ID)
			if tcID == "" {
				tcID = fmt.Sprintf("call_%d_%d", round, totalToolCalls)
			}
			resultJSON, trace, wasWeb := s.executeAgentTool(loopCtx, tc.Function.Name, tc.Function.Arguments, cfg.WebSearchEnabled, &webSearchCount)
			if trace != "" {
				toolsUsed = append(toolsUsed, trace)
			}
			if wasWeb {
				usedWebSearch = true
			}
			messages = append(messages, chatMessage{
				Role:       "tool",
				ToolCallID: tcID,
				Content:    resultJSON,
			})
		}
	}

	// Safety final synthesis pass without tools
	finalRes, err := s.callChatTurnWithRetry(loopCtx, endpoint, cfg.LlmAPIKey, cfg.LlmModel, maxTokens, messages, nil, perCallTimeout)
	if err != nil {
		return chatCompletionResult{}, err
	}
	reply := cleanModelText(finalRes.Content)
	if reply == "" {
		return chatCompletionResult{}, fmt.Errorf("模型返回空内容")
	}
	return chatCompletionResult{
		Reply:         reply,
		Model:         cfg.LlmModel,
		LatencyMs:     time.Since(start).Milliseconds(),
		ToolsUsed:     toolsUsed,
		UsedWebSearch: usedWebSearch,
	}, nil
}

func (s *Service) callChatTurnWithRetry(
	ctx context.Context,
	endpoint, apiKey, modelName string,
	maxTokens int,
	messages []chatMessage,
	tools []openAITool,
	timeout time.Duration,
) (singleTurnResponse, error) {
	payloadObj := map[string]any{
		"model":      modelName,
		"max_tokens": maxTokens,
		"messages":   messages,
	}
	if len(tools) > 0 {
		payloadObj["tools"] = tools
		payloadObj["tool_choice"] = "auto"
	}

	payloadBytes, err := json.Marshal(payloadObj)
	if err != nil {
		return singleTurnResponse{}, err
	}

	backoffs := []time.Duration{750 * time.Millisecond, 1650 * time.Millisecond}
	var lastErr error

	for attempt := 1; attempt <= 3; attempt++ {
		res, retryable, callErr := s.callChatOnce(ctx, endpoint, apiKey, payloadBytes, timeout)
		if callErr == nil {
			return res, nil
		}
		lastErr = callErr
		if !retryable || attempt == 3 || ctx.Err() != nil {
			break
		}
		select {
		case <-time.After(backoffs[attempt-1]):
		case <-ctx.Done():
			return singleTurnResponse{}, ctx.Err()
		}
	}
	return singleTurnResponse{}, lastErr
}

func (s *Service) callChatOnce(ctx context.Context, endpoint, apiKey string, payload []byte, timeout time.Duration) (singleTurnResponse, bool, error) {
	reqCtx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()

	req, err := http.NewRequestWithContext(reqCtx, http.MethodPost, endpoint, bytes.NewReader(payload))
	if err != nil {
		return singleTurnResponse{}, false, err
	}
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Authorization", "Bearer "+apiKey)

	resp, err := s.httpClient.Do(req)
	if err != nil {
		return singleTurnResponse{}, true, fmt.Errorf("网络请求异常：%w", err)
	}
	defer resp.Body.Close()

	body, err := io.ReadAll(io.LimitReader(resp.Body, 4*1024*1024))
	if err != nil {
		return singleTurnResponse{}, true, fmt.Errorf("读取响应失败：%w", err)
	}

	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		code := resp.StatusCode
		retryable := code == 408 || code == 429 || code == 500 || code == 502 || code == 503 || code == 504 || code == 520 || code == 522 || code == 524
		return singleTurnResponse{}, retryable, fmt.Errorf("HTTP %d：%s", code, extractAPIError(body))
	}

	var parsed struct {
		Choices []struct {
			Message struct {
				Content          any              `json:"content"`
				ReasoningContent string           `json:"reasoning_content"`
				ToolCalls        []openAIToolCall `json:"tool_calls"`
			} `json:"message"`
		} `json:"choices"`
	}
	if err := json.Unmarshal(body, &parsed); err != nil {
		return singleTurnResponse{}, false, fmt.Errorf("解析模型 JSON 失败：%w", err)
	}
	if len(parsed.Choices) == 0 {
		return singleTurnResponse{}, true, fmt.Errorf("模型响应缺少 choices 字段")
	}

	msg := parsed.Choices[0].Message
	var text string
	switch c := msg.Content.(type) {
	case string:
		text = c
	case []any:
		var sb strings.Builder
		for _, part := range c {
			if pm, ok := part.(map[string]any); ok {
				if t, ok := pm["text"].(string); ok {
					sb.WriteString(t)
				}
			}
		}
		text = sb.String()
	}

	if strings.TrimSpace(text) == "" && len(msg.ToolCalls) == 0 {
		return singleTurnResponse{}, true, fmt.Errorf("模型返回空内容")
	}
	return singleTurnResponse{
		Content:          text,
		ReasoningContent: msg.ReasoningContent,
		ToolCalls:        msg.ToolCalls,
	}, false, nil
}

// TestLLMConnection tests connectivity to the configured main chat LLM.
func (s *Service) TestLLMConnection(ctx context.Context, cfg model.AgentConfig) (bool, int64, string) {
	start := time.Now()
	cfg.LlmTimeoutSec = 30
	res, err := s.callChatCompletion(ctx, cfg, "You are a health check assistant.", "请仅回复 OK 两个字母。", 32)
	elapsed := time.Since(start).Milliseconds()
	if err != nil {
		return false, elapsed, "连接失败：" + err.Error()
	}
	s.store.AddEvent("OK", "AGENT", "", fmt.Sprintf("主对话大模型连通测试通过（%s / %dms）", cfg.LlmModel, elapsed), res.Reply)
	return true, elapsed, fmt.Sprintf("连接成功（模型：%s，响应：%s，耗时 %d ms）", cfg.LlmModel, strings.TrimSpace(res.Reply), elapsed)
}
