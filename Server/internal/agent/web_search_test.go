package agent

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"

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

	// Mock OpenAI/DeepSeek endpoint: Round 1 triggers web_search tool_call, Round 2 synthesizes answer from tool output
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

	res, err := svc.callChatCompletionWithTools(context.Background(), cfg, "sys", "上海今天天气怎么样？", 512, true)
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
	fbRes, fbErr := svc.callChatCompletionWithTools(context.Background(), cfg, "sys", "你好", 512, true)
	if fbErr != nil || fbRes.Reply != "已降级正常回复" || fbCalls.Load() != 2 {
		t.Fatalf("expected clean fallback on tools-unsupported 400, got reply=%q calls=%d err=%v", fbRes.Reply, fbCalls.Load(), fbErr)
	}
}
