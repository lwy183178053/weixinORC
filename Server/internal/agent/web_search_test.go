package agent

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"

	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

func TestPerformWebSearchBingRSSAndFallbacks(t *testing.T) {
	origBing := bingSearchBaseURL
	origBaike := baikeSearchBaseURL
	defer func() {
		bingSearchBaseURL = origBing
		baikeSearchBaseURL = origBaike
	}()

	// 1. Bing RSS primary path
	rssSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Query().Get("format") == "rss" {
			w.Header().Set("Content-Type", "application/rss+xml; charset=utf-8")
			_, _ = w.Write([]byte(`<?xml version="1.0" encoding="utf-8"?>
<rss version="2.0"><channel>
  <item><title>北京今日天气预报</title><link>https://example.com/1</link><description>晴转多云，最高气温 18℃，微风。</description></item>
  <item><title>北京天气详情</title><link>https://example.com/2</link><description>空气质量良，适合出行。</description></item>
</channel></rss>`))
			return
		}
		http.NotFound(w, r)
	}))
	defer rssSrv.Close()

	bingSearchBaseURL = rssSrv.URL
	results, src, err := PerformWebSearch(context.Background(), "北京今天天气", 5)
	if err != nil || src != "bing_rss" || len(results) != 2 {
		t.Fatalf("expected 2 bing_rss results, got src=%q len=%d err=%v", src, len(results), err)
	}
	if !strings.Contains(results[0].Snippet, "18℃") {
		t.Fatalf("unexpected snippet: %+v", results[0])
	}

	// 2. Bing HTML fallback when RSS returns empty channel
	htmlSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Query().Get("format") == "rss" {
			_, _ = w.Write([]byte(`<rss version="2.0"><channel></channel></rss>`))
			return
		}
		_, _ = w.Write([]byte(`<html><body><ul><li class="b_algo"><h2><a href="https://example.com/h1">实时金价行情</a></h2><div class="b_caption"><p>今日国内黄金基础金价约 620 元/克。</p></div></li></ul></body></html>`))
	}))
	defer htmlSrv.Close()

	bingSearchBaseURL = htmlSrv.URL
	results, src, err = PerformWebSearch(context.Background(), "今日金价", 5)
	if err != nil || src != "bing_html" || len(results) != 1 {
		t.Fatalf("expected 1 bing_html result, got src=%q len=%d err=%v", src, len(results), err)
	}

	// 3. Baidu Baike fallback when Bing fails
	failBing := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		http.Error(w, "upstream error", http.StatusServiceUnavailable)
	}))
	defer failBing.Close()
	baikeSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, _ = w.Write([]byte(`{"title":"量子计算","desc":"物理学概念","abstract":"量子计算是一种遵循量子力学规律调控量子信息单元进行计算的新型计算模式。","url":"https://baike.baidu.com/item/量子计算"}`))
	}))
	defer baikeSrv.Close()

	bingSearchBaseURL = failBing.URL
	baikeSearchBaseURL = baikeSrv.URL
	results, src, err = PerformWebSearch(context.Background(), "量子计算", 5)
	if err != nil || src != "baidu_baike" || len(results) != 1 {
		t.Fatalf("expected 1 baidu_baike result, got src=%q len=%d err=%v", src, len(results), err)
	}
}

func TestCallChatCompletionWithToolsLoopAndFallback(t *testing.T) {
	origBing := bingSearchBaseURL
	defer func() { bingSearchBaseURL = origBing }()

	rssSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, _ = w.Write([]byte(`<?xml version="1.0" encoding="utf-8"?><rss version="2.0"><channel>
<item><title>上海天气</title><link>https://example.com/sh</link><description>多云 21℃ 东南风3级</description></item>
</channel></rss>`))
	}))
	defer rssSrv.Close()
	bingSearchBaseURL = rssSrv.URL

	var callCount atomic.Int32
	llmSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		n := callCount.Add(1)
		var body map[string]any
		_ = json.NewDecoder(r.Body).Decode(&body)
		w.Header().Set("Content-Type", "application/json")
		if n == 1 {
			if _, hasTools := body["tools"]; !hasTools {
				t.Errorf("expected tools in round 1 request")
			}
			_, _ = w.Write([]byte(`{
				"choices": [{
					"message": {
						"role": "assistant",
						"content": "",
						"tool_calls": [{
							"id": "call_web_1",
							"type": "function",
							"function": {
								"name": "web_search",
								"arguments": "{\"query\":\"上海今天天气\",\"limit\":3}"
							}
						}]
					}
				}]
			}`))
			return
		}
		msgs, _ := body["messages"].([]any)
		rawMsgs, _ := json.Marshal(msgs)
		if !strings.Contains(string(rawMsgs), "21℃") {
			t.Errorf("expected tool output containing 21℃ in round 2 messages, got: %s", string(rawMsgs))
		}
		_, _ = w.Write([]byte(`{
			"choices": [{
				"message": {
					"role": "assistant",
					"content": "上海今天多云，气温约 21℃，东南风 3 级。"
				}
			}]
		}`))
	}))
	defer llmSrv.Close()

	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	svc := NewService(st, nil, nil)
	cfg := model.DefaultAgentConfig()
	cfg.LlmEnabled = true
	cfg.WebSearchEnabled = true
	cfg.LlmBaseURL = llmSrv.URL
	cfg.LlmAPIKey = "test-key"
	cfg.LlmModel = "deepseek-chat"

	res, err := svc.callChatCompletionWithTools(context.Background(), cfg, "sys", "上海今天天气怎么样？", 512, true, nil)
	if err != nil {
		t.Fatalf("tool loop failed: %v", err)
	}
	if !res.UsedWebSearch || len(res.ToolsUsed) != 1 {
		t.Fatalf("expected UsedWebSearch=true and 1 tool trace, got used=%v traces=%v", res.UsedWebSearch, res.ToolsUsed)
	}
	if !strings.Contains(res.Reply, "21℃") {
		t.Fatalf("unexpected reply: %q", res.Reply)
	}

	// Verify automatic fallback when upstream model rejects tools with HTTP 400
	var fbCalls atomic.Int32
	noToolSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		fbCalls.Add(1)
		var body map[string]any
		_ = json.NewDecoder(r.Body).Decode(&body)
		if _, hasTools := body["tools"]; hasTools {
			w.WriteHeader(http.StatusBadRequest)
			_, _ = w.Write([]byte(`{"error":{"message":"This model does not support tools / function calling"}}`))
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"choices":[{"message":{"role":"assistant","content":"已降级正常回复"}}]}`))
	}))
	defer noToolSrv.Close()

	cfg.LlmBaseURL = noToolSrv.URL
	fbRes, fbErr := svc.callChatCompletionWithTools(context.Background(), cfg, "sys", "你好", 512, true, nil)
	if fbErr != nil || fbRes.Reply != "已降级正常回复" || fbCalls.Load() != 2 {
		t.Fatalf("expected clean fallback on tools-unsupported 400, got reply=%q calls=%d err=%v", fbRes.Reply, fbCalls.Load(), fbErr)
	}
}

func TestVisionSTTContextAndGroupVoiceSplitDelivery(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}

	// Write a sample uploaded image and audio directly into UploadsDir
	imgName := "f_test_img.png"
	if err := os.WriteFile(filepath.Join(st.UploadsDir(), imgName), media.BuildSamplePNG(), 0o644); err != nil {
		t.Fatalf("write sample png failed: %v", err)
	}
	wavName := "f_test_voice.wav"
	if err := os.WriteFile(filepath.Join(st.UploadsDir(), wavName), media.BuildSampleWAV(1), 0o644); err != nil {
		t.Fatalf("write sample wav failed: %v", err)
	}

	// Mock STT + Vision + LLM server
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		if strings.HasSuffix(r.URL.Path, "/audio/transcriptions") {
			_, _ = w.Write([]byte(`{"text":"请问明天的活动几点开始"}`))
			return
		}
		var body map[string]any
		_ = json.NewDecoder(r.Body).Decode(&body)
		rawBody, _ := json.Marshal(body)
		// Dedicated vision request
		if strings.Contains(string(rawBody), "image_url") {
			_, _ = w.Write([]byte(`{"choices":[{"message":{"role":"assistant","content":"一张活动海报，写着周六上午十点签到。"}}]}`))
			return
		}
		// Main chat LLM must receive full context (either bare-@ voice+image+sender OR quoted-image+sender!)
		s := string(rawBody)
		if strings.Contains(s, "直接引用了「张经理」") {
			if !strings.Contains(s, "周六上午十点签到") {
				t.Errorf("expected quoted historical image vision summary in LLM prompt, got: %s", s)
			}
		} else if !strings.Contains(s, "请问明天的活动几点开始") || !strings.Contains(s, "周六上午十点签到") || !strings.Contains(s, "当前提问者") {
			t.Errorf("expected full voice+image+sender context in LLM prompt, got: %s", s)
		}
		_, _ = w.Write([]byte(`{"choices":[{"message":{"role":"assistant","content":"活动是周六上午十点开始签到哦～"}}]}`))
	}))
	defer apiSrv.Close()

	var sentOrder []DownlinkRequest
	svc := NewService(st, nil, func(req DownlinkRequest) (string, error) {
		sentOrder = append(sentOrder, req)
		return "ok", nil
	})

	cfg := model.DefaultAgentConfig()
	cfg.LlmEnabled = true
	cfg.LlmBaseURL = apiSrv.URL
	cfg.LlmAPIKey = "test-key"
	cfg.LlmModel = "deepseek-chat"
	cfg.VisionEnabled = true
	cfg.VisionUseMainAPI = false
	cfg.VisionBaseURL = apiSrv.URL
	cfg.VisionAPIKey = "v-key"
	cfg.VisionModel = "qwen-vl"
	cfg.SttEnabled = true
	cfg.SttProviderMode = "openai_api"
	cfg.SttBaseURL = apiSrv.URL
	cfg.SttAPIKey = "s-key"
	cfg.SttModel = "whisper-1"
	st.SaveAgentConfig(cfg)

	// 1. Verify STT transcription via OpenAI-compatible API
	txt, _, err := svc.TranscribeAudio(context.Background(), cfg, "http://127.0.0.1:18080/files/"+wavName)
	if err != nil || txt != "请问明天的活动几点开始" {
		t.Fatalf("TranscribeAudio failed: txt=%q err=%v", txt, err)
	}

	// 2. Verify bare "@机器人" in group chat seamlessly pulls prior voice transcript + prior image from the same sender!
	hist := []model.MessageRecord{
		{
			ID: "m1", Direction: "uplink", ContentType: "audio", SenderType: "customer",
			SenderExternalID: "wxid_apple", ContactName: "Apple",
			Content: "http://127.0.0.1:18080/files/" + wavName, Transcript: txt,
			Timestamp: "2026-12-01T00:10:00+08:00",
		},
		{
			ID: "m2", Direction: "uplink", ContentType: "image", SenderType: "customer",
			SenderExternalID: "wxid_apple", ContactName: "Apple",
			Content:   "http://127.0.0.1:18080/files/" + imgName,
			Timestamp: "2026-12-01T00:10:05+08:00",
		},
		{
			ID: "m3", Direction: "uplink", ContentType: "text", SenderType: "customer",
			SenderExternalID: "wxid_apple", ContactName: "Apple",
			Content:   "@世味煮成茶",
			Timestamp: "2026-12-01T00:10:08+08:00",
		},
	}

	plan := svc.RunPlan(context.Background(), PlanRequest{
		Platform:         "wechat",
		TargetType:       "group",
		ExternalID:       "123@chatroom",
		GroupName:        "测试群",
		SenderName:       "Apple",
		SenderExternalID: "wxid_apple",
		TriggerMessageID: "m3",
		TriggerType:      "text",
		TriggerMessage:   stripLeadingMention("@世味煮成茶"), // empty string -> bare @ trigger!
		History:          hist,
	})
	if !plan.Success || !strings.Contains(plan.ReplyText, "十点") {
		t.Fatalf("bare @ RunPlan with voice+image history failed: %+v", plan)
	}

	// 3. Verify split group voice-then-@ delivery order (AUDIO FIRST, then TEXT with @AtList!)
	err = svc.DispatchPlan("LIC_1", "123@chatroom", "group", []string{"wxid_apple"}, PlanResult{
		Success:   true,
		ReplyText: "", // voice-only mode
		AudioURL:  "http://127.0.0.1:18080/files/" + wavName,
	})
	if err != nil {
		t.Fatalf("DispatchPlan failed: %v", err)
	}
	if len(sentOrder) != 2 || sentOrder[0].ContentType != "audio" || sentOrder[1].ContentType != "text" || len(sentOrder[1].AtList) != 1 || sentOrder[1].AtList[0] != "wxid_apple" {
		t.Fatalf("expected [audio, text+@wxid_apple], got: %+v", sentOrder)
	}

	// 4. Verify quoted historical image (<refermsg> media_url) is automatically routed to Vision even with empty History!
	quotedPlan := svc.RunPlan(context.Background(), PlanRequest{
		Platform:         "wechat",
		TargetType:       "group",
		ExternalID:       "123@chatroom",
		GroupName:        "测试群",
		SenderName:       "Apple",
		SenderExternalID: "wxid_apple",
		TriggerMessageID: "m_quote_1",
		TriggerType:      "text",
		TriggerMessage:   "这张图里写的几点开始？",
		TriggerQuoted: &QuotedMessageInfo{
			ServerID:    "svr_old_img_1",
			SenderName:  "张经理",
			ContentType: "image",
			Content:     "[图片]",
			MediaURL:    "http://127.0.0.1:18080/files/" + imgName,
		},
		History: nil,
	})
	if !quotedPlan.Success || !strings.Contains(quotedPlan.ReplyText, "十点") {
		t.Fatalf("quoted historical image RunPlan failed: %+v", quotedPlan)
	}
}
