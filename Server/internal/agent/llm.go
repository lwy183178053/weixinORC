package agent

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"regexp"
	"strings"
	"time"

	"zhimei-mock-im-server/internal/model"
)

var thinkTagRe = regexp.MustCompile(`(?is)<think>[\s\S]*?</think>`)

type chatMessage struct {
	Role    string `json:"role"`
	Content string `json:"content"`
}

type chatCompletionResult struct {
	Reply     string
	Model     string
	LatencyMs int64
	IsMock    bool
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
		Error any `json:"error"`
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

func (s *Service) callChatCompletion(ctx context.Context, cfg model.AgentConfig, systemPrompt, userPrompt string, maxTokens int) (chatCompletionResult, error) {
	if !cfg.LlmEnabled {
		return chatCompletionResult{}, fmt.Errorf("对话大模型开关已关闭")
	}
	if strings.TrimSpace(cfg.LlmBaseURL) == "" || strings.TrimSpace(cfg.LlmAPIKey) == "" || strings.TrimSpace(cfg.LlmModel) == "" {
		return chatCompletionResult{}, fmt.Errorf("尚未配置主对话大模型（请填写 Base URL、API Key 与模型名称）")
	}
	if maxTokens < 256 {
		maxTokens = 1024
	}
	if maxTokens > 8192 {
		maxTokens = 8192
	}

	endpoint := buildEndpoint(cfg.LlmBaseURL, "/chat/completions")
	payloadObj := map[string]any{
		"model":      cfg.LlmModel,
		"max_tokens": maxTokens,
		"messages": []chatMessage{
			{Role: "system", Content: systemPrompt},
			{Role: "user", Content: userPrompt},
		},
	}
	payloadBytes, err := json.Marshal(payloadObj)
	if err != nil {
		return chatCompletionResult{}, err
	}

	timeout := time.Duration(cfg.LlmTimeoutSec) * time.Second
	if timeout < 15*time.Second || timeout > 180*time.Second {
		timeout = 90 * time.Second
	}

	backoffs := []time.Duration{750 * time.Millisecond, 1650 * time.Millisecond}
	var lastErr error
	start := time.Now()

	for attempt := 1; attempt <= 3; attempt++ {
		reply, retryable, callErr := s.callChatOnce(ctx, endpoint, cfg.LlmAPIKey, payloadBytes, timeout)
		if callErr == nil {
			return chatCompletionResult{
				Reply:     cleanModelText(reply),
				Model:     cfg.LlmModel,
				LatencyMs: time.Since(start).Milliseconds(),
			}, nil
		}
		lastErr = callErr
		if !retryable || attempt == 3 || ctx.Err() != nil {
			break
		}
		select {
		case <-time.After(backoffs[attempt-1]):
		case <-ctx.Done():
			return chatCompletionResult{}, ctx.Err()
		}
	}
	return chatCompletionResult{}, lastErr
}

func (s *Service) callChatOnce(ctx context.Context, endpoint, apiKey string, payload []byte, timeout time.Duration) (string, bool, error) {
	reqCtx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()

	req, err := http.NewRequestWithContext(reqCtx, http.MethodPost, endpoint, bytes.NewReader(payload))
	if err != nil {
		return "", false, err
	}
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Authorization", "Bearer "+apiKey)

	resp, err := s.httpClient.Do(req)
	if err != nil {
		return "", true, fmt.Errorf("网络请求异常：%w", err)
	}
	defer resp.Body.Close()

	body, err := io.ReadAll(io.LimitReader(resp.Body, 4*1024*1024))
	if err != nil {
		return "", true, fmt.Errorf("读取响应失败：%w", err)
	}

	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		code := resp.StatusCode
		retryable := code == 408 || code == 429 || code == 500 || code == 502 || code == 503 || code == 504 || code == 520 || code == 522 || code == 524
		return "", retryable, fmt.Errorf("HTTP %d：%s", code, extractAPIError(body))
	}

	var parsed struct {
		Choices []struct {
			Message struct {
				Content any `json:"content"`
			} `json:"message"`
		} `json:"choices"`
	}
	if err := json.Unmarshal(body, &parsed); err != nil {
		return "", false, fmt.Errorf("解析模型 JSON 失败：%w", err)
	}
	if len(parsed.Choices) == 0 {
		return "", true, fmt.Errorf("模型响应缺少 choices 字段")
	}

	var text string
	switch c := parsed.Choices[0].Message.Content.(type) {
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

	if strings.TrimSpace(text) == "" {
		return "", true, fmt.Errorf("模型返回空内容")
	}
	return text, false, nil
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
