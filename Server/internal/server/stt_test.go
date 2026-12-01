package server

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync/atomic"
	"testing"

	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

func TestHandleAdminAgentTestSTT_ValidationAndNoStateMutation(t *testing.T) {
	tmpDir := t.TempDir()
	st, err := store.New(tmpDir)
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	baseCfg := model.DefaultAgentConfig()
	baseCfg.SttEnabled = true
	baseCfg.SttProviderMode = "auto"
	baseCfg.LlmModel = "keep-model"
	st.SaveAgentConfig(baseCfg)

	statePath := filepath.Join(tmpDir, "state.json")
	origStateBytes, err := os.ReadFile(statePath)
	if err != nil {
		t.Fatalf("read initial state.json failed: %v", err)
	}

	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	// 1. GET -> 405
	reqGet := httptest.NewRequest(http.MethodGet, "/admin/api/agent/test-stt", nil)
	rrGet := httptest.NewRecorder()
	h.ServeHTTP(rrGet, reqGet)
	if rrGet.Code != http.StatusMethodNotAllowed {
		t.Fatalf("expected 405 on GET, got %d", rrGet.Code)
	}

	// 2. Malformed JSON -> 400
	reqBad := httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-stt", bytes.NewBufferString(`{bad`))
	rrBad := httptest.NewRecorder()
	h.ServeHTTP(rrBad, reqBad)
	if rrBad.Code != http.StatusBadRequest {
		t.Fatalf("expected 400 on malformed JSON, got %d (%s)", rrBad.Code, rrBad.Body.String())
	}

	// 3. Invalid config JSON shape -> 400
	reqBadCfg := httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-stt", bytes.NewBufferString(`{"config": 123}`))
	rrBadCfg := httptest.NewRecorder()
	h.ServeHTTP(rrBadCfg, reqBadCfg)
	if rrBadCfg.Code != http.StatusBadRequest {
		t.Fatalf("expected 400 on invalid config field, got %d (%s)", rrBadCfg.Code, rrBadCfg.Body.String())
	}

	// 4. Test-only config overlay does NOT mutate store or state.json
	reqOverlay := httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-stt",
		bytes.NewBufferString(`{"config":{"stt_enabled":false,"stt_provider_mode":"openai_api","llm_model":"mutated-model"}}`))
	rrOverlay := httptest.NewRecorder()
	h.ServeHTTP(rrOverlay, reqOverlay)
	if rrOverlay.Code != http.StatusOK {
		t.Fatalf("expected 200, got %d (%s)", rrOverlay.Code, rrOverlay.Body.String())
	}
	var respOverlay map[string]any
	if err := json.Unmarshal(rrOverlay.Body.Bytes(), &respOverlay); err != nil {
		t.Fatalf("decode response failed: %v", err)
	}
	if respOverlay["success"] != false || !strings.Contains(respOverlay["message"].(string), "已关闭") {
		t.Fatalf("expected disabled STT error, got %+v", respOverlay)
	}

	gotCfg := st.GetAgentConfig()
	if !gotCfg.SttEnabled || gotCfg.SttProviderMode != "auto" || gotCfg.LlmModel != "keep-model" {
		t.Fatalf("test-stt mutated store config: %+v", gotCfg)
	}
	afterStateBytes, err := os.ReadFile(statePath)
	if err != nil {
		t.Fatalf("read state.json failed: %v", err)
	}
	if !bytes.Equal(origStateBytes, afterStateBytes) {
		t.Fatalf("test-stt mutated persisted state.json:\nbefore=%s\nafter=%s", origStateBytes, afterStateBytes)
	}
}

func TestHandleAdminAgentTestSTT_OpenAIAPIEmptyKeyGuard(t *testing.T) {
	var apiHits atomic.Int32
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		apiHits.Add(1)
		w.WriteHeader(http.StatusUnauthorized)
	}))
	defer apiSrv.Close()

	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	rec, err := app.SaveMediaBytes("http://127.0.0.1:18080", "sample.wav", media.BuildSampleWAV(1))
	if err != nil {
		t.Fatalf("SaveMediaBytes failed: %v", err)
	}

	payload, _ := json.Marshal(map[string]any{
		"audio_url": rec.FileURL,
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "openai_api",
			"stt_use_main_api":  false,
			"stt_base_url":      apiSrv.URL,
			"stt_api_key":       "",
		},
	})
	req := httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-stt", bytes.NewReader(payload))
	rr := httptest.NewRecorder()
	h.ServeHTTP(rr, req)

	if rr.Code != http.StatusOK {
		t.Fatalf("expected 200, got %d (%s)", rr.Code, rr.Body.String())
	}
	var resp map[string]any
	_ = json.Unmarshal(rr.Body.Bytes(), &resp)
	if resp["success"] != false || !strings.Contains(resp["message"].(string), "API Key") {
		t.Fatalf("expected missing API Key config error, got %+v", resp)
	}
	if apiHits.Load() != 0 {
		t.Fatalf("expected 0 HTTP requests on empty openai_api key, got %d", apiHits.Load())
	}
}

func TestHandleAdminAgentTestSTT_AutoKeylessOfflineWithTtsDisabledOrEmptyTtsKey(t *testing.T) {
	if runtime.GOOS != "windows" {
		t.Skip("Windows offline SpeechSynthesizer/SpeechRecognitionEngine test requires runtime.GOOS == windows")
	}

	var apiHits atomic.Int32
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		apiHits.Add(1)
		w.WriteHeader(http.StatusUnauthorized)
	}))
	defer apiSrv.Close()

	tmpDir := t.TempDir()
	st, err := store.New(tmpDir)
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	cases := []struct {
		name string
		cfg  map[string]any
	}{
		{
			name: "auto empty key with tts_enabled=false",
			cfg: map[string]any{
				"stt_enabled":       true,
				"stt_provider_mode": "auto",
				"stt_base_url":      apiSrv.URL,
				"stt_api_key":       "",
				"tts_enabled":       false,
			},
		},
		{
			name: "auto empty key with tts_provider_mode=openai_api empty tts key",
			cfg: map[string]any{
				"stt_enabled":       true,
				"stt_provider_mode": "auto",
				"stt_base_url":      apiSrv.URL,
				"stt_api_key":       "",
				"tts_enabled":       true,
				"tts_provider_mode": "openai_api",
				"tts_base_url":      apiSrv.URL,
				"tts_api_key":       "",
			},
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			apiHits.Store(0)
			payload, _ := json.Marshal(map[string]any{"config": tc.cfg})
			req := httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-stt", bytes.NewReader(payload))
			rr := httptest.NewRecorder()
			h.ServeHTTP(rr, req)

			if rr.Code != http.StatusOK {
				t.Fatalf("expected 200, got %d (%s)", rr.Code, rr.Body.String())
			}
			var resp map[string]any
			_ = json.Unmarshal(rr.Body.Bytes(), &resp)
			if resp["success"] != true {
				t.Fatalf("expected keyless auto offline STT success, got %+v", resp)
			}
			if tr, _ := resp["transcript"].(string); strings.TrimSpace(tr) == "" {
				t.Fatalf("expected non-empty transcript, got %+v", resp)
			}
			if apiHits.Load() != 0 {
				t.Fatalf("expected 0 HTTP requests, got %d", apiHits.Load())
			}
			entries, _ := os.ReadDir(st.UploadsDir())
			if len(entries) != 0 {
				t.Fatalf("expected 0 persistent upload files created by test-stt, got %d", len(entries))
			}
		})
	}
}

func TestHandleAdminAgentTestSTT_MockAPISuccessAndFallbackAndEmptyBody(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	// 1. Mock OpenAI /audio/transcriptions returning 200 with tts_enabled=false and empty audio_url
	okSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/audio/transcriptions") {
			t.Errorf("unexpected endpoint hit: %s", r.URL.Path)
			http.NotFound(w, r)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"text":"模拟识别结果"}`))
	}))
	defer okSrv.Close()

	payloadOK, _ := json.Marshal(map[string]any{
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "auto",
			"stt_base_url":      okSrv.URL,
			"stt_api_key":       "sk-ok",
			"stt_model":         "whisper-1",
			"tts_enabled":       false,
		},
	})
	reqOK := httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-stt", bytes.NewReader(payloadOK))
	rrOK := httptest.NewRecorder()
	h.ServeHTTP(rrOK, reqOK)
	var respOK map[string]any
	_ = json.Unmarshal(rrOK.Body.Bytes(), &respOK)
	if respOK["success"] != true || respOK["transcript"] != "模拟识别结果" {
		t.Fatalf("expected mock API STT success, got %+v", respOK)
	}

	// 2. Empty body uses stored config (on Windows, auto empty-key runs offline)
	if runtime.GOOS == "windows" {
		reqEmpty := httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-stt", nil)
		rrEmpty := httptest.NewRecorder()
		h.ServeHTTP(rrEmpty, reqEmpty)
		var respEmpty map[string]any
		_ = json.Unmarshal(rrEmpty.Body.Bytes(), &respEmpty)
		if respEmpty["success"] != true {
			t.Fatalf("expected empty-body default auto test-stt to succeed on Windows, got %+v", respEmpty)
		}

		// 3. Mock 401 in auto mode falls back to Windows offline cleanly
		failSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			w.WriteHeader(http.StatusUnauthorized)
			_, _ = w.Write([]byte(`{"error":{"message":"Invalid key"}}`))
		}))
		defer failSrv.Close()

		payloadFB, _ := json.Marshal(map[string]any{
			"config": map[string]any{
				"stt_enabled":       true,
				"stt_provider_mode": "auto",
				"stt_base_url":      failSrv.URL,
				"stt_api_key":       "sk-bad",
				"tts_enabled":       false,
			},
		})
		reqFB := httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-stt", bytes.NewReader(payloadFB))
		rrFB := httptest.NewRecorder()
		h.ServeHTTP(rrFB, reqFB)
		var respFB map[string]any
		_ = json.Unmarshal(rrFB.Body.Bytes(), &respFB)
		if respFB["success"] != true || !strings.Contains(respFB["engine"].(string), "降级") {
			t.Fatalf("expected auto 401 fallback to offline, got %+v", respFB)
		}
	}
}
