package server

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"strings"
	"time"

	"zhimei-mock-im-server/internal/agent"
	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

// GET / POST /admin/api/agent/config
func (app *App) handleAdminAgentConfig(w http.ResponseWriter, r *http.Request) {
	switch r.Method {
	case http.MethodGet:
		writeJSON(w, http.StatusOK, map[string]any{
			"success": true,
			"config":  app.store.GetAgentConfig(),
		})
	case http.MethodPost:
		var cfg model.AgentConfig
		if err := decodeJSONBody(r, &cfg); err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的配置 JSON：" + err.Error()})
			return
		}
		saved := app.store.SaveAgentConfig(cfg)
		writeJSON(w, http.StatusOK, map[string]any{
			"success": true,
			"config":  saved,
		})
	default:
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
	}
}

// GET /admin/api/agent/voices
func (app *App) handleAdminAgentVoices(w http.ResponseWriter, r *http.Request) {
	voices := agent.ListWindowsVoices(r.Context())
	writeJSON(w, http.StatusOK, map[string]any{
		"success": true,
		"voices":  voices,
	})
}

func overlayAgentConfig(base model.AgentConfig, rawCfg json.RawMessage) (model.AgentConfig, error) {
	trimmed := bytes.TrimSpace(rawCfg)
	if len(trimmed) == 0 || string(trimmed) == "null" {
		return base, nil
	}
	if err := json.Unmarshal(trimmed, &base); err != nil {
		return base, err
	}
	return store.NormalizeAgentConfig(base), nil
}

func readJSONBodyBytes(r *http.Request) ([]byte, error) {
	defer r.Body.Close()
	raw, err := io.ReadAll(io.LimitReader(r.Body, maxJSONBodyBytes+1))
	if err != nil {
		return nil, err
	}
	if len(raw) > maxJSONBodyBytes {
		return nil, fmt.Errorf("请求体超过 %d MB 限制", maxJSONBodyBytes/(1024*1024))
	}
	trimmed := bytes.TrimSpace(raw)
	if len(trimmed) == 0 {
		return nil, io.EOF
	}
	return trimmed, nil
}

// POST /admin/api/agent/test-llm
func (app *App) handleAdminAgentTestLLM(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	cfg := app.store.GetAgentConfig()
	raw, err := readJSONBodyBytes(r)
	if err != nil && !errors.Is(err, io.EOF) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的请求 JSON：" + err.Error()})
		return
	}
	if len(raw) > 0 {
		var wrapper struct {
			Config json.RawMessage `json:"config,omitempty"`
		}
		if err := json.Unmarshal(raw, &wrapper); err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的请求 JSON：" + err.Error()})
			return
		}
		if rawCfg := bytes.TrimSpace(wrapper.Config); len(rawCfg) > 0 && string(rawCfg) != "null" {
			cfg, err = overlayAgentConfig(cfg, rawCfg)
			if err != nil {
				writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的配置 JSON：" + err.Error()})
				return
			}
		} else {
			if err := json.Unmarshal(raw, &cfg); err != nil {
				writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的配置 JSON：" + err.Error()})
				return
			}
			cfg = store.NormalizeAgentConfig(cfg)
		}
	}
	ok, elapsed, msg := app.agent.TestLLMConnection(r.Context(), cfg)
	writeJSON(w, http.StatusOK, map[string]any{
		"success":    ok,
		"latency_ms": elapsed,
		"message":    msg,
	})
}

// POST /admin/api/agent/test-search
func (app *App) handleAdminAgentTestSearch(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		Query string `json:"query"`
		Limit int    `json:"limit"`
	}
	if err := decodeJSONBody(r, &req); err != nil && !errors.Is(err, io.EOF) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的请求 JSON：" + err.Error()})
		return
	}
	query := store.FirstNonEmpty(req.Query, "北京今天天气")
	limit := req.Limit
	if limit <= 0 {
		limit = 3
	}
	start := time.Now()
	results, source, err := agent.PerformWebSearch(r.Context(), query, limit)
	elapsed := time.Since(start).Milliseconds()
	if err != nil {
		writeJSON(w, http.StatusOK, map[string]any{
			"success":    false,
			"source":     source,
			"latency_ms": elapsed,
			"message":    "联网搜索失败：" + err.Error(),
		})
		return
	}
	if len(results) == 0 {
		writeJSON(w, http.StatusOK, map[string]any{
			"success":    false,
			"source":     source,
			"latency_ms": elapsed,
			"message":    fmt.Sprintf("未检索到有效网页结果（通道：%s，耗时 %d ms）", source, elapsed),
		})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success":    true,
		"source":     source,
		"latency_ms": elapsed,
		"results":    results,
		"message":    fmt.Sprintf("联网搜索正常（通道：%s，命中 %d 条，耗时 %d ms）", source, len(results), elapsed),
	})
}

// POST /admin/api/agent/test-vision
func (app *App) handleAdminAgentTestVision(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		ImageURL string          `json:"image_url"`
		Config   json.RawMessage `json:"config,omitempty"`
	}
	if err := decodeJSONBody(r, &req); err != nil && !errors.Is(err, io.EOF) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的请求 JSON：" + err.Error()})
		return
	}
	cfg, err := overlayAgentConfig(app.store.GetAgentConfig(), req.Config)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的配置 JSON：" + err.Error()})
		return
	}
	if !cfg.VisionEnabled {
		writeJSON(w, http.StatusOK, map[string]any{
			"success":    false,
			"latency_ms": int64(0),
			"message":    "图像理解测试失败：图像理解开关已关闭",
		})
		return
	}
	imgURL := strings.TrimSpace(req.ImageURL)
	start := time.Now()
	var desc, mdl string
	if imgURL == "" {
		// In-memory sample PNG so 1-click Vision tests never pollute uploads/ or state.json
		desc, mdl, err = app.agent.DescribeImageBytes(r.Context(), cfg, media.BuildSamplePNG(), "image/png", "请简述这张测试图片里的视觉元素和文字")
	} else {
		desc, mdl, err = app.agent.DescribeImage(r.Context(), cfg, imgURL, "请简述这张测试图片里的视觉元素和文字")
	}
	elapsed := time.Since(start).Milliseconds()
	if err != nil {
		writeJSON(w, http.StatusOK, map[string]any{
			"success":    false,
			"latency_ms": elapsed,
			"message":    "图像理解测试失败：" + err.Error(),
		})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success":     true,
		"latency_ms":  elapsed,
		"description": desc,
		"message":     fmt.Sprintf("图像理解正常（模型：%s，耗时 %d ms）：%s", mdl, elapsed, desc),
	})
}

// POST /admin/api/agent/test-stt
func (app *App) handleAdminAgentTestSTT(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		AudioURL string          `json:"audio_url"`
		Config   json.RawMessage `json:"config,omitempty"`
	}
	if err := decodeJSONBody(r, &req); err != nil && !errors.Is(err, io.EOF) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的请求 JSON：" + err.Error()})
		return
	}
	cfg := app.store.GetAgentConfig()
	if rawCfg := bytes.TrimSpace(req.Config); len(rawCfg) > 0 && string(rawCfg) != "null" {
		if err := json.Unmarshal(rawCfg, &cfg); err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的配置 JSON：" + err.Error()})
			return
		}
		cfg = store.NormalizeAgentConfig(cfg)
	}
	if !cfg.SttEnabled {
		writeJSON(w, http.StatusOK, map[string]any{
			"success":    false,
			"latency_ms": int64(0),
			"message":    "语音转文字失败：语音识别开关已关闭",
		})
		return
	}
	audioURL := strings.TrimSpace(req.AudioURL)
	var (
		start  time.Time
		text   string
		engine string
		err    error
	)
	if audioURL != "" {
		start = time.Now()
		text, engine, err = app.agent.TranscribeAudio(r.Context(), cfg, audioURL)
	} else {
		testWAV := app.agent.SynthesizeTestSpeechWAV(r.Context(), cfg, "你好，测试语音转文字功能是否正常。")
		start = time.Now()
		text, engine, err = app.agent.TranscribeAudioBytes(r.Context(), cfg, testWAV, "stt_test.wav")
	}
	elapsed := time.Since(start).Milliseconds()
	if err != nil {
		writeJSON(w, http.StatusOK, map[string]any{
			"success":    false,
			"latency_ms": elapsed,
			"message":    "语音转文字失败：" + err.Error(),
		})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success":    true,
		"latency_ms": elapsed,
		"transcript": text,
		"engine":     engine,
		"message":    fmt.Sprintf("语音识别正常（%s，耗时 %d ms）：「%s」", engine, elapsed, text),
	})
}

// POST /admin/api/agent/test-image
func (app *App) handleAdminAgentTestImage(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		Prompt string          `json:"prompt"`
		Config json.RawMessage `json:"config,omitempty"`
	}
	if err := decodeJSONBody(r, &req); err != nil && !errors.Is(err, io.EOF) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的请求 JSON：" + err.Error()})
		return
	}
	cfg, err := overlayAgentConfig(app.store.GetAgentConfig(), req.Config)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的配置 JSON：" + err.Error()})
		return
	}
	prompt := store.FirstNonEmpty(req.Prompt, "一张清新现代风格的春天春日花艺海报，明亮柔和光线")
	rec, detail, err := app.agent.GenerateImage(r.Context(), cfg, prompt)
	if err != nil {
		writeJSON(w, http.StatusOK, map[string]any{"success": false, "message": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success": true,
		"message": detail,
		"file":    rec,
	})
}

// POST /admin/api/agent/test-tts
func (app *App) handleAdminAgentTestTTS(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		Text   string          `json:"text"`
		Config json.RawMessage `json:"config,omitempty"`
	}
	if err := decodeJSONBody(r, &req); err != nil && !errors.Is(err, io.EOF) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的请求 JSON：" + err.Error()})
		return
	}
	cfg, err := overlayAgentConfig(app.store.GetAgentConfig(), req.Config)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "无效的配置 JSON：" + err.Error()})
		return
	}
	text := store.FirstNonEmpty(req.Text, "您好，这里是智美 IM 服务端语音合成测试，当前语音通道运行正常。")
	rec, detail, err := app.agent.SynthesizeVoice(r.Context(), cfg, text)
	if err != nil {
		writeJSON(w, http.StatusOK, map[string]any{"success": false, "message": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success": true,
		"message": detail,
		"file":    rec,
	})
}

// POST /admin/api/agent/test-chat
func (app *App) handleAdminAgentTestChat(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		Question        string `json:"question"`
		SendToConnector bool   `json:"send_to_connector"`
		PersonalLicense string `json:"personal_license"`
		TargetType      string `json:"target_type"`
		ExternalID      string `json:"external_id"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	question := strings.TrimSpace(req.Question)
	if question == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "请输入测试消息内容"})
		return
	}

	platform := "wechat"
	if sess, ok := app.store.GetSession(req.PersonalLicense); ok && sess != nil {
		platform = sess.Platform
	}
	targetType := store.FirstNonEmpty(req.TargetType, "person")

	plan := app.agent.RunPlan(r.Context(), agent.PlanRequest{
		Platform:        platform,
		PersonalLicense: req.PersonalLicense,
		TargetType:      targetType,
		ExternalID:      strings.TrimSpace(req.ExternalID),
		ContactName:     "控制台测试",
		SenderName:      "联调测试员",
		TriggerMessage:  question,
	})

	status := "preview"
	detail := fmt.Sprintf("控制台模拟测试完成（%s）", plan.MediaSummary)
	if !plan.Success {
		status = "failed"
		detail = plan.ErrorMessage
	} else if req.SendToConnector {
		if err := app.agent.DispatchPlan(req.PersonalLicense, req.ExternalID, targetType, nil, plan); err != nil {
			status = "failed"
			detail = "已生成但下行发送失败：" + err.Error()
		} else {
			status = "sent"
			detail = fmt.Sprintf("已生成并下发至客户端（%s）", plan.MediaSummary)
		}
	}

	logRec := model.AgentExecutionRecord{
		ID:              "ag_" + store.RandomHex(4),
		Time:            time.Now().Format("15:04:05"),
		Platform:        platform,
		PersonalLicense: req.PersonalLicense,
		TargetType:      targetType,
		ExternalID:      strings.TrimSpace(req.ExternalID),
		ContactName:     "联调测试",
		TriggerMessage:  question,
		ReplyText:       plan.ReplyText,
		ImageURL:        plan.ImageURL,
		AudioURL:        plan.AudioURL,
		SourceMode:      plan.SourceMode,
		MediaSummary:    plan.MediaSummary,
		Model:           plan.Model,
		LatencyMs:       plan.LatencyMs,
		Status:          status,
		Detail:          detail,
		ToolsUsed:       plan.ToolsUsed,
		Warnings:        plan.Warnings,
	}
	app.store.AddAgentLog(logRec)

	writeJSON(w, http.StatusOK, map[string]any{
		"success": plan.Success && status != "failed",
		"plan":    plan,
		"record":  logRec,
		"message": detail,
	})
}
