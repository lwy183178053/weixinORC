package server

import (
	"fmt"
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

// POST /admin/api/agent/test-llm
func (app *App) handleAdminAgentTestLLM(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var wrapper struct {
		Config *model.AgentConfig `json:"config,omitempty"`
		model.AgentConfig
	}
	cfg := app.store.GetAgentConfig()
	if err := decodeJSONBody(r, &wrapper); err == nil {
		if wrapper.Config != nil && strings.TrimSpace(wrapper.Config.LlmBaseURL) != "" {
			cfg = app.store.SaveAgentConfig(*wrapper.Config)
		} else if strings.TrimSpace(wrapper.LlmBaseURL) != "" {
			cfg = app.store.SaveAgentConfig(wrapper.AgentConfig)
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
	_ = decodeJSONBody(r, &req)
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
		ImageURL string             `json:"image_url"`
		Config   *model.AgentConfig `json:"config,omitempty"`
	}
	_ = decodeJSONBody(r, &req)
	cfg := app.store.GetAgentConfig()
	if req.Config != nil {
		cfg = app.store.SaveAgentConfig(*req.Config)
	}
	imgURL := strings.TrimSpace(req.ImageURL)
	if imgURL == "" {
		// Use a fresh sample PNG so users can 1-click verify their vision model without manually uploading a file
		sampleRec, err := app.SaveMediaBytes(app.requestBaseURL(r), "vision_test_"+store.RandomHex(3)+".png", media.BuildSamplePNG())
		if err != nil {
			writeJSON(w, http.StatusOK, map[string]any{"success": false, "message": "生成测试图失败：" + err.Error()})
			return
		}
		imgURL = sampleRec.FileURL
	}
	start := time.Now()
	desc, mdl, err := app.agent.DescribeImage(r.Context(), cfg, imgURL, "请简述这张测试图片里的视觉元素和文字")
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
		AudioURL string             `json:"audio_url"`
		Config   *model.AgentConfig `json:"config,omitempty"`
	}
	_ = decodeJSONBody(r, &req)
	cfg := app.store.GetAgentConfig()
	if req.Config != nil {
		cfg = app.store.SaveAgentConfig(*req.Config)
	}
	audioURL := strings.TrimSpace(req.AudioURL)
	if audioURL == "" {
		// Synthesize a quick Chinese test voice WAV via TTS and immediately run STT round-trip verification!
		ttsRec, _, err := app.agent.SynthesizeVoice(r.Context(), cfg, "你好，测试语音转文字功能是否正常。")
		if err != nil || ttsRec == nil {
			writeJSON(w, http.StatusOK, map[string]any{"success": false, "message": "生成测试语音失败：" + fmt.Sprint(err)})
			return
		}
		audioURL = ttsRec.FileURL
	}
	start := time.Now()
	text, engine, err := app.agent.TranscribeAudio(r.Context(), cfg, audioURL)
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
		Prompt string             `json:"prompt"`
		Config *model.AgentConfig `json:"config,omitempty"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	cfg := app.store.GetAgentConfig()
	if req.Config != nil {
		cfg = app.store.SaveAgentConfig(*req.Config)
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
		Text   string             `json:"text"`
		Config *model.AgentConfig `json:"config,omitempty"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	cfg := app.store.GetAgentConfig()
	if req.Config != nil {
		cfg = app.store.SaveAgentConfig(*req.Config)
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

// POST /admin/api/agent/clear-logs
func (app *App) handleAdminAgentClearLogs(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	app.store.ClearAgentLogs()
	writeJSON(w, http.StatusOK, map[string]any{"success": true})
}
