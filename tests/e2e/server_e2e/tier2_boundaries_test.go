package server_e2e

import (
	"bytes"
	"encoding/json"
	"fmt"
	"net/http"
	"strings"
	"sync"
	"testing"
	"time"
)

// ---- F4: R2 Server STT Boundary & Negative Cases (Tier 2) ----

func TestT2_F4_01_OpenAIAPIModeEmptyKeyNo401(t *testing.T) {
	srv := startIsolatedServer(t)

	// Guard: if server attempts an unauthenticated HTTP call to stt_base_url, mock records it and fails the test
	mockSrv, calls, mu := startMockOpenAISTT(t, http.StatusUnauthorized, `{"error":{"message":"You didn't provide an API key"}}`)
	spokenURL, _ := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "测试空密钥拦截")

	cases := []struct {
		name string
		cfg  map[string]any
	}{
		{
			name: "direct_empty_stt_api_key",
			cfg: map[string]any{
				"stt_enabled":       true,
				"stt_provider_mode": "openai_api",
				"stt_use_main_api":  false,
				"stt_base_url":      mockSrv.URL + "/v1",
				"stt_api_key":       "",
			},
		},
		{
			name: "reuse_main_api_empty_llm_key",
			cfg: map[string]any{
				"stt_enabled":       true,
				"stt_provider_mode": "openai_api",
				"stt_use_main_api":  true,
				"llm_base_url":      mockSrv.URL + "/v1",
				"llm_api_key":       "",
				"stt_api_key":       "sk-should-be-ignored",
			},
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
				"audio_url": spokenURL,
				"config":    tc.cfg,
			})
			if code != http.StatusOK {
				t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
			}
			if boolFrom(m, "success") {
				t.Fatalf("expected success=false when openai_api has empty key, got: %s", string(raw))
			}
			msg := strFrom(m, "message")
			if containsHTTP401Error(msg) {
				t.Fatalf("openai_api with empty key MUST fail cleanly with config error, NOT HTTP 401: %s", msg)
			}
		})
	}

	mu.Lock()
	callCount := len(*calls)
	mu.Unlock()
	if callCount != 0 {
		t.Fatalf("expected 0 remote HTTP calls when API key is empty, got %d", callCount)
	}
}

func TestT2_F4_02_SttEnabledFalseRejected(t *testing.T) {
	srv := startIsolatedServer(t)

	wav := buildValidPCMWAV(16000, 300, 440)
	_, upMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "disabled.wav", wav)

	code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": strFrom(upMap, "file_url"),
		"config": map[string]any{
			"stt_enabled":       false,
			"stt_provider_mode": "auto",
		},
	})
	if code != http.StatusOK {
		t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
	}
	if boolFrom(m, "success") {
		t.Fatalf("expected success=false when stt_enabled=false, got: %s", string(raw))
	}
	if !strings.Contains(strFrom(m, "message"), "语音识别开关已关闭") {
		t.Fatalf("expected disabled message containing '语音识别开关已关闭', got: %s", strFrom(m, "message"))
	}
}

func TestT2_F4_03_TestSttDoesNotMutatePersistedConfig(t *testing.T) {
	srv := startIsolatedServer(t)

	// Persist windows_local with empty key
	updateAgentConfig(t, srv.BaseURL, map[string]any{
		"stt_enabled":       true,
		"stt_provider_mode": "windows_local",
		"stt_api_key":       "",
		"tts_enabled":       true,
		"tts_provider_mode": "windows_local",
	})

	// Execute transient test-stt with different config
	mockSrv, _, _ := startMockOpenAISTT(t, http.StatusOK, `{"text":"临时测试"}`)
	wav := buildValidPCMWAV(16000, 300, 440)
	_, upMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "transient.wav", wav)

	tCode, tMap, tRaw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": strFrom(upMap, "file_url"),
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "auto",
			"stt_base_url":      mockSrv.URL + "/v1",
			"stt_api_key":       "temp-key",
		},
	})
	if tCode != http.StatusOK || !boolFrom(tMap, "success") {
		t.Fatalf("transient test-stt failed (%d): %s", tCode, string(tRaw))
	}

	// Persisted config MUST remain untouched
	gCode, gMap, gRaw := httpJSON(t, http.MethodGet, srv.BaseURL+"/admin/api/agent/config", nil)
	if gCode != http.StatusOK {
		t.Fatalf("GET config failed (%d): %s", gCode, string(gRaw))
	}
	cfg, _ := gMap["config"].(map[string]any)
	if strFrom(cfg, "stt_provider_mode") != "windows_local" || strFrom(cfg, "stt_api_key") != "" {
		t.Fatalf("test-stt MUST NOT mutate persisted config: got mode=%q api_key=%q",
			strFrom(cfg, "stt_provider_mode"), strFrom(cfg, "stt_api_key"))
	}
}

func TestT2_F4_04_TestSttMalformedJSONReturns400(t *testing.T) {
	srv := startIsolatedServer(t)

	code, _, raw := httpRaw(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", "application/json", []byte(`{bad-json`))
	if code != http.StatusBadRequest {
		t.Fatalf("malformed JSON on test-stt MUST return HTTP 400, got %d: %s", code, string(raw))
	}
	var m map[string]any
	_ = json.Unmarshal(raw, &m)
	if boolFrom(m, "success") {
		t.Fatalf("expected success=false on HTTP 400 response, got: %s", string(raw))
	}
}

func TestT2_F4_05_CorruptAndNonWavInWindowsLocal(t *testing.T) {
	srv := startIsolatedServer(t)

	cases := []struct {
		name string
		file string
		data []byte
	}{
		{"truncated_20_bytes", "tiny.wav", bytes.Repeat([]byte{0x52, 0x49, 0x46, 0x46, 0x00}, 4)},
		{"raw_mp3_header", "voice.mp3", append([]byte("ID3\x03\x00\x00\x00\x00\x00\x00"), bytes.Repeat([]byte{0xFF, 0xFB, 0x90, 0x00}, 40)...)},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			upCode, upMap, upRaw := uploadMultipartFile(t, srv.BaseURL, "file", tc.file, tc.data)
			if upCode != http.StatusOK {
				t.Fatalf("upload failed (%d): %s", upCode, string(upRaw))
			}

			start := time.Now()
			code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
				"audio_url": strFrom(upMap, "file_url"),
				"config": map[string]any{
					"stt_enabled":       true,
					"stt_provider_mode": "windows_local",
				},
			})
			elapsed := time.Since(start)
			if elapsed >= 5*time.Second {
				t.Fatalf("corrupt audio took %v (>=5s)", elapsed)
			}
			if code != http.StatusOK {
				t.Fatalf("expected HTTP 200 JSON error payload, got %d: %s", code, string(raw))
			}
			if boolFrom(m, "success") {
				t.Fatalf("expected success=false for %s, got: %s", tc.name, string(raw))
			}
			if strings.TrimSpace(strFrom(m, "message")) == "" {
				t.Fatalf("expected descriptive error message for %s", tc.name)
			}
		})
	}
}

func TestT2_F4_06_AutoReuseDeepSeekSkipsRemoteSTT(t *testing.T) {
	srv := startIsolatedServer(t)
	spokenURL, _ := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "你好，测试跳过深度求索接口。")

	start := time.Now()
	code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": spokenURL,
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "auto",
			"stt_use_main_api":  true,
			"llm_base_url":      "https://api.deepseek.com/v1",
			"llm_api_key":       "sk-ds-test",
		},
	})
	elapsed := time.Since(start)
	if code != http.StatusOK {
		t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
	}
	if !boolFrom(m, "success") {
		t.Fatalf("expected offline STT success=true when DeepSeek is skipped in auto mode, got: %s", string(raw))
	}
	msg := strFrom(m, "message")
	if !strings.Contains(msg, "Windows 离线识别") {
		t.Fatalf("expected direct Windows offline engine (not API fallback), got: %s", msg)
	}
	if elapsed > 15*time.Second {
		t.Fatalf("DeepSeek skip took unexpectedly long: %v", elapsed)
	}
}

func TestT2_F4_07_OpenAIAPIModeInvalidURLSchemeRejected(t *testing.T) {
	srv := startIsolatedServer(t)
	spokenURL, _ := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "测试非法协议拦截")

	cases := []struct {
		name      string
		url       string
		useMain   bool
		wantSubst string
	}{
		{"ftp_direct", "ftp://example.com/v1", false, "不支持的接口协议"},
		{"file_direct", "file:///etc/passwd", false, "不支持的接口协议"},
		{"javascript_direct", "javascript:alert(1)", false, "不支持的接口协议"},
		{"schemeless_direct", "example.com/v1", false, "不支持的接口协议"},
		{"ftp_reuse_main", "ftp://example.com/v1", true, "不支持的接口协议"},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			cfg := map[string]any{
				"stt_enabled":       true,
				"stt_provider_mode": "openai_api",
				"stt_use_main_api":  tc.useMain,
			}
			if tc.useMain {
				cfg["llm_base_url"] = tc.url
				cfg["llm_api_key"] = "sk-test"
			} else {
				cfg["stt_base_url"] = tc.url
				cfg["stt_api_key"] = "sk-test"
			}

			code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
				"audio_url": spokenURL,
				"config":    cfg,
			})
			if code != http.StatusOK {
				t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
			}
			if boolFrom(m, "success") {
				t.Fatalf("expected success=false for invalid scheme %q, got: %s", tc.url, string(raw))
			}
			msg := strFrom(m, "message")
			if !strings.Contains(msg, tc.wantSubst) {
				t.Fatalf("expected error containing %q for %q, got: %s", tc.wantSubst, tc.url, msg)
			}
			if strings.Contains(msg, "unsupported protocol scheme") {
				t.Fatalf("raw transport error leaked for %q: %s", tc.url, msg)
			}
		})
	}
}

// ---- F6: R3 Reliability, Concurrency & Security Boundary Cases (Tier 2) ----

func TestT2_F6_01_WSAuthRejectionMatrix(t *testing.T) {
	srv := startIsolatedServer(t)

	// Create dedicated licenses for disable and pre-bound tests
	_, licDisResp, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/licenses", map[string]any{
		"org_license":      defaultOrgLicense,
		"personal_license": "LIC_DISABLED_TEST",
	})
	_ = licDisResp
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/licenses/action", map[string]any{
		"personal_license": "LIC_DISABLED_TEST",
		"action":           "disable",
	})

	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/licenses", map[string]any{
		"org_license":      defaultOrgLicense,
		"personal_license": "LIC_BOUND_TEST",
	})
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/bind", map[string]any{
		"org_license":         defaultOrgLicense,
		"personal_license":    "LIC_BOUND_TEST",
		"platform":            "wechat",
		"third_party_user_id": "wxid_original_owner",
	})

	cases := []struct {
		name     string
		params   map[string]string
		wantCode int
	}{
		{
			name: "code_2001_bad_org",
			params: map[string]string{
				"org_license":         "ORG_DOES_NOT_EXIST",
				"connector_key":       defaultWeChatLicense,
				"third_party_user_id": "wxid_1",
				"platform":            "wechat",
			},
			wantCode: 2001,
		},
		{
			name: "code_2002_disabled_license",
			params: map[string]string{
				"org_license":         defaultOrgLicense,
				"connector_key":       "LIC_DISABLED_TEST",
				"third_party_user_id": "wxid_1",
				"platform":            "wechat",
			},
			wantCode: 2002,
		},
		{
			name: "code_2003_bad_connector_key",
			params: map[string]string{
				"org_license":         defaultOrgLicense,
				"connector_key":       "LIC_INVALID_9999",
				"third_party_user_id": "wxid_1",
				"platform":            "wechat",
			},
			wantCode: 2003,
		},
		{
			name: "code_2005_bad_platform",
			params: map[string]string{
				"org_license":         defaultOrgLicense,
				"connector_key":       defaultWeChatLicense,
				"third_party_user_id": "wxid_1",
				"platform":            "telegram",
			},
			wantCode: 2005,
		},
		{
			name: "code_2006_bound_to_different_wxid",
			params: map[string]string{
				"org_license":         defaultOrgLicense,
				"connector_key":       "LIC_BOUND_TEST",
				"third_party_user_id": "wxid_other_intruder",
				"platform":            "wechat",
			},
			wantCode: 2006,
		},
		{
			name: "code_2007_empty_third_party_user_id",
			params: map[string]string{
				"org_license":         defaultOrgLicense,
				"connector_key":       defaultWeChatLicense,
				"third_party_user_id": "",
				"platform":            "wechat",
			},
			wantCode: 2007,
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			u := buildWSURL(srv.WSBase, tc.params)
			c := dialWS(t, u)
			gotCode, _, raw := c.expectAuthFailed(t, 5*time.Second)
			if gotCode != tc.wantCode {
				t.Fatalf("expected error_code=%d, got %d (raw=%s)", tc.wantCode, gotCode, string(raw))
			}
			c.expectClose(t, 5*time.Second)
		})
	}
}

func TestT2_F6_02_StaleReceiptAndSentImmutability(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-stale", "wxid_u1")

	code, m := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wxid_cust_stale",
		"target_type":      "person",
		"content_type":     "text",
		"content":          "乱序回执测试",
	})
	if code != http.StatusOK {
		t.Fatalf("send failed: %d %v", code, m)
	}
	msgID := strFrom(m, "message_id")
	env1, _ := ws.expectType(t, "message", 5*time.Second)
	dispatch1 := env1.MessageID

	// Trigger retryable failure so ActiveDispatchID rotates to a new _r1_... ID
	ws.sendDownlinkReceipt(t, dispatch1, "failed", "临时超时")
	env2, _ := ws.expectType(t, "message", 6*time.Second)
	dispatch2 := env2.MessageID
	if dispatch2 == dispatch1 {
		t.Fatalf("expected retry to allocate a fresh ActiveDispatchID, got same %q", dispatch2)
	}

	// Send stale failure for dispatch1 — MUST be ignored
	ws.sendDownlinkReceipt(t, dispatch1, "failed", "迟到的旧次失败")
	time.Sleep(100 * time.Millisecond)
	recMid, _ := findMessageInMapList(t, getSummary(t, srv.BaseURL), msgID)
	if strFrom(recMid, "status") != "pending" {
		t.Fatalf("stale receipt for dispatch1 altered status from pending to %q", strFrom(recMid, "status"))
	}

	// Send valid sent receipt for dispatch2 -> status="sent"
	ws.sendDownlinkReceipt(t, dispatch2, "sent", "")
	waitForMessageStatus(t, srv.BaseURL, msgID, "sent", 5*time.Second)

	// Send late failed receipt for dispatch2 -> MUST NOT roll sent back to failed
	ws.sendDownlinkReceipt(t, dispatch2, "failed", "延迟失败回执")
	time.Sleep(150 * time.Millisecond)
	recAfter, _ := findMessageInMapList(t, getSummary(t, srv.BaseURL), msgID)
	if strFrom(recAfter, "status") != "sent" {
		t.Fatalf("sent status MUST be immutable, got %q", strFrom(recAfter, "status"))
	}

	// Resend on sent message MUST be rejected with HTTP 400
	rCode, rMap, rRaw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/resend", map[string]any{
		"message_id": msgID,
	})
	if rCode != http.StatusBadRequest || boolFrom(rMap, "success") {
		t.Fatalf("expected HTTP 400 rejecting resend on sent message, got %d: %s", rCode, string(rRaw))
	}
}

func TestT2_F6_03_FilesTraversalAndDirectoryListingBlocked(t *testing.T) {
	srv := startIsolatedServer(t)

	// Encoded traversal & directory listing hit /files/ directly and must return 404
	directPaths := []string{
		"/files/",
		"/files/..%2fstate.json",
		"/files/%2e%2e%2fstate.json",
		"/files/..%5cstate.json",
	}
	for _, p := range directPaths {
		code, _, body := getStatusNoRedirect(t, srv.BaseURL+p)
		if code != http.StatusNotFound {
			t.Fatalf("GET %s expected 404, got %d (body=%q)", p, code, string(body))
		}
	}

	// Unencoded traversal /files/../../etc/passwd must never return 200 or leak files (301/404 depending on mux, following ends at 404)
	code, _, body := httpRaw(t, http.MethodGet, srv.BaseURL+"/files/../../etc/passwd", "", nil)
	if code != http.StatusNotFound {
		t.Fatalf("GET /files/../../etc/passwd expected final 404, got %d (body=%q)", code, string(body))
	}
}

func TestT2_F6_04_FilesUploadBoundaryResponses(t *testing.T) {
	srv := startIsolatedServer(t)

	// 1. GET /files/upload -> 405
	cGet, _, rawGet := httpRaw(t, http.MethodGet, srv.BaseURL+"/files/upload", "", nil)
	if cGet != http.StatusMethodNotAllowed {
		t.Fatalf("GET /files/upload expected 405, got %d: %s", cGet, string(rawGet))
	}

	// 2. Missing "file" field -> 400
	cMissing, mMissing, rawMissing := uploadMultipartFile(t, srv.BaseURL, "", "", nil)
	if cMissing != http.StatusBadRequest || boolFrom(mMissing, "success") {
		t.Fatalf("missing file field expected 400, got %d: %s", cMissing, string(rawMissing))
	}

	// 3. 0-byte file -> 400
	cEmpty, mEmpty, rawEmpty := uploadMultipartFile(t, srv.BaseURL, "file", "empty.bin", []byte{})
	if cEmpty != http.StatusBadRequest || boolFrom(mEmpty, "success") {
		t.Fatalf("0-byte file expected 400, got %d: %s", cEmpty, string(rawEmpty))
	}

	// 4. 10 MB + 1 byte -> 413
	oversized := bytes.Repeat([]byte{'A'}, 10*1024*1024+1)
	cOver, mOver, rawOver := uploadMultipartFile(t, srv.BaseURL, "file", "oversized.bin", oversized)
	if cOver != http.StatusRequestEntityTooLarge || boolFrom(mOver, "success") {
		t.Fatalf("10MB+1 file expected 413, got %d: %s", cOver, string(rawOver))
	}
}

func TestT2_F6_05_ConcurrentWSAndHTTPStress(t *testing.T) {
	srv := startIsolatedServer(t)
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/config", map[string]any{"enabled": false})

	const totalSessions = 20
	type stressSess struct {
		lic    string
		acctID int
		ws     *wsClient
	}
	sessions := make([]stressSess, 0, totalSessions)

	for i := 0; i < totalSessions; i++ {
		licKey := fmt.Sprintf("LIC_STRESS_%02d", i)
		_, lMap, lRaw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/licenses", map[string]any{
			"org_license":      defaultOrgLicense,
			"personal_license": licKey,
			"label":            fmt.Sprintf("Stress-%02d", i),
		})
		licObj, _ := lMap["license"].(map[string]any)
		acctID := intFrom(licObj, "third_account_id")
		if acctID <= 0 {
			t.Fatalf("failed to create stress license %s: %s", licKey, string(lRaw))
		}
		u := buildWSURL(srv.WSBase, map[string]string{
			"org_license":           defaultOrgLicense,
			"connector_key":         licKey,
			"third_account_id":      fmt.Sprintf("%d", acctID),
			"third_party_user_id":   fmt.Sprintf("wxid_stress_%02d", i),
			"platform":              "wechat",
			"connector_instance_id": fmt.Sprintf("inst_stress_%02d", i),
		})
		var client *wsClient
		if i == totalSessions-1 {
			// Stalled socket: never reads after upgrade
			client = dialStalledWS(t, u)
		} else {
			client = dialWS(t, u)
			client.expectAuthSuccess(t, 5*time.Second)
		}
		sessions = append(sessions, stressSess{lic: licKey, acctID: acctID, ws: client})
	}

	// Send downlinks to stalled socket and also trigger eviction of stalled socket by reconnecting
	for k := 0; k < 5; k++ {
		_, _ = postSend(t, srv.BaseURL, map[string]any{
			"personal_license": sessions[totalSessions-1].lic,
			"external_id":      "wxid_stalled_target",
			"target_type":      "person",
			"content_type":     "text",
			"content":          fmt.Sprintf("stalled_%d", k),
		})
	}
	var wg sync.WaitGroup
	errCh := make(chan error, totalSessions)

	// Evict stalled session via cross-instance replacement while healthy traffic runs
	evictURL := buildWSURL(srv.WSBase, map[string]string{
		"org_license":           defaultOrgLicense,
		"connector_key":         sessions[totalSessions-1].lic,
		"third_account_id":      fmt.Sprintf("%d", sessions[totalSessions-1].acctID),
		"third_party_user_id":   fmt.Sprintf("wxid_stress_%02d", totalSessions-1),
		"platform":              "wechat",
		"connector_instance_id": "inst_stress_preempt",
	})
	wg.Add(1)
	go func(u string) {
		defer wg.Done()
		rep, err := dialWSRaw(u, false)
		if err != nil {
			errCh <- fmt.Errorf("evict dial WS: %w", err)
			return
		}
		defer rep.close()
		env, raw, err := rep.readEnvelope(5 * time.Second)
		if err != nil {
			errCh <- fmt.Errorf("evict read auth_success: %w", err)
			return
		}
		if env.Type != "auth_success" {
			errCh <- fmt.Errorf("evict expected auth_success, got %q (raw=%s)", env.Type, string(raw))
			return
		}
	}(evictURL)

	// 19 healthy sessions concurrently send/receive 11 uplinks each (209 total > 200) + HTTP status checks
	for i := 0; i < totalSessions-1; i++ {
		wg.Add(1)
		go func(idx int, s stressSess) {
			defer wg.Done()
			for m := 0; m < 11; m++ {
				msgID := fmt.Sprintf("st_%02d_%02d", idx, m)
				if err := s.ws.sendJSON(map[string]any{
					"type":         "message",
					"message_id":   msgID,
					"timestamp":    time.Now().Format("2006-01-02T15:04:05"),
					"requires_ack": true,
					"data": map[string]any{
						"external_id":  fmt.Sprintf("cust_%02d", idx),
						"target_type":  "person",
						"content":      fmt.Sprintf("msg_%d_%d", idx, m),
						"content_type": "text",
						"message_id":   msgID,
						"sender_type":  "customer",
						"at_list":      []string{},
					},
				}); err != nil {
					errCh <- fmt.Errorf("sess %d send: %w", idx, err)
					return
				}
				env, _, err := s.ws.readEnvelope(10 * time.Second)
				if err != nil {
					errCh <- fmt.Errorf("sess %d read ack: %w", idx, err)
					return
				}
				if env.Type != "message_sent" {
					errCh <- fmt.Errorf("sess %d expected message_sent, got %q", idx, env.Type)
					return
				}
			}
			// Concurrent HTTP license status check
			stCode, stMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/status", map[string]any{
				"org_license":      defaultOrgLicense,
				"personal_license": s.lic,
			})
			if stCode != http.StatusOK || !boolFrom(stMap, "success") {
				errCh <- fmt.Errorf("sess %d license status failed: %d", idx, stCode)
			}
		}(i, sessions[i])
	}

	wg.Wait()
	close(errCh)
	for err := range errCh {
		t.Fatal(err)
	}
}

func TestT2_F6_06_PendingQueueCap30(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-cap30", "wxid_u1")

	ws.sendWeChatReady(t, false, "锁屏上限测试")
	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		snap := getSummary(t, srv.BaseURL)
		sessions, _ := snap["sessions"].([]any)
		if len(sessions) == 1 {
			sm, _ := sessions[0].(map[string]any)
			if !boolFrom(sm, "wechat_ready") {
				break
			}
		}
		time.Sleep(25 * time.Millisecond)
	}

	var ids []string
	for i := 0; i < 32; i++ {
		code, m := postSend(t, srv.BaseURL, map[string]any{
			"personal_license": defaultWeChatLicense,
			"external_id":      "wxid_cap_target",
			"target_type":      "person",
			"content_type":     "text",
			"content":          fmt.Sprintf("cap_msg_%02d", i),
		})
		if code != http.StatusOK {
			t.Fatalf("send %d failed: %d %v", i, code, m)
		}
		ids = append(ids, strFrom(m, "message_id"))
	}

	snap := getSummary(t, srv.BaseURL)
	queuedCnt := 0
	for idx, id := range ids {
		rec, ok := findMessageInMapList(t, snap, id)
		if !ok {
			t.Fatalf("missing message %d (%s) in summary", idx, id)
		}
		st := strFrom(rec, "status")
		if idx < 2 {
			if st != "failed" {
				t.Fatalf("expected evicted oldest message #%d to be failed, got %q", idx, st)
			}
		} else {
			if st != "queued" {
				t.Fatalf("expected message #%d to be queued, got %q", idx, st)
			}
			queuedCnt++
		}
	}
	if queuedCnt != 30 {
		t.Fatalf("expected queued count == 30, got %d", queuedCnt)
	}
}

// ---- F7: R4 Protocol Alignment Boundary & Negative Cases (Tier 2) ----

func TestT2_F7_01_UpstreamMissingRequiredFieldsReturnsMessageFailed(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-reqfields", "wxid_u1")

	// Missing external_id
	if err := ws.sendJSON(map[string]any{
		"type":       "message",
		"message_id": "m_no_ext",
		"timestamp":  "2026-01-01T12:00:00",
		"data": map[string]any{
			"external_id": "",
			"content":     "hi",
		},
	}); err != nil {
		t.Fatalf("send m_no_ext: %v", err)
	}
	env1, raw1 := ws.expectType(t, "message_failed", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, raw1, "message_failed", "m_no_ext")
	if strings.TrimSpace(strFrom(env1.Data, "error_message")) == "" {
		t.Fatalf("expected non-empty error_message for missing external_id")
	}

	// Missing content
	if err := ws.sendJSON(map[string]any{
		"type":       "message",
		"message_id": "m_no_content",
		"timestamp":  "2026-01-01T12:00:00",
		"data": map[string]any{
			"external_id": "wx1",
			"content":     "",
		},
	}); err != nil {
		t.Fatalf("send m_no_content: %v", err)
	}
	env2, raw2 := ws.expectType(t, "message_failed", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, raw2, "message_failed", "m_no_content")
	if strings.TrimSpace(strFrom(env2.Data, "error_message")) == "" {
		t.Fatalf("expected non-empty error_message for missing content")
	}
}

func TestT2_F7_02_MalformedWSJSONResilience(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-malformed", "wxid_u1")

	if err := ws.sendText("not-json"); err != nil {
		t.Fatalf("send not-json: %v", err)
	}
	if err := ws.sendText(`{"type":"message","message_id":"m2","data":null}`); err != nil {
		t.Fatalf("send null data: %v", err)
	}
	// Server sends message_failed for m2 because data becomes {} (missing external_id/content), and connection stays alive for ping/pong
	if err := ws.sendJSON(map[string]any{
		"type":       "ping",
		"message_id": "p_resilient",
		"timestamp":  time.Now().Format("2006-01-02T15:04:05"),
		"data":       map[string]any{},
	}); err != nil {
		t.Fatalf("send ping after malformed frames: %v", err)
	}
	ws.expectType(t, "pong", 5*time.Second)
}

func TestT2_F7_03_AdminSendInvalidInputs400(t *testing.T) {
	srv := startIsolatedServer(t)
	_ = connectDefaultWeChatWS(t, srv, "inst-send400", "wxid_u1")

	cases := []struct {
		name string
		body map[string]any
	}{
		{
			name: "empty_external_id",
			body: map[string]any{
				"personal_license": defaultWeChatLicense,
				"external_id":      "",
				"content":          "hello",
			},
		},
		{
			name: "empty_content",
			body: map[string]any{
				"personal_license": defaultWeChatLicense,
				"external_id":      "wxid_target",
				"content":          "",
			},
		},
		{
			name: "offline_license",
			body: map[string]any{
				"personal_license": defaultWeComLicense,
				"external_id":      "wc_target",
				"content":          "hello",
			},
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			code, m := postSend(t, srv.BaseURL, tc.body)
			if code != http.StatusBadRequest || boolFrom(m, "success") || strings.TrimSpace(strFrom(m, "message")) == "" {
				t.Fatalf("expected HTTP 400 with success=false and message, got code=%d body=%v", code, m)
			}
		})
	}
}

func TestT2_F7_04_ZeroUnapprovedWireFields(t *testing.T) {
	srv := startIsolatedServer(t)
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/config", map[string]any{"enabled": false})

	// 1. auth_failed
	badWS := dialWS(t, buildWSURL(srv.WSBase, map[string]string{
		"org_license":         defaultOrgLicense,
		"connector_key":       "BAD_KEY",
		"third_party_user_id": "wx1",
		"platform":            "wechat",
	}))
	_, _, authFailRaw := badWS.expectAuthFailed(t, 5*time.Second)
	validateEnvelopeCommonRaw(t, authFailRaw)
	badWS.expectClose(t, 5*time.Second)

	// 2. auth_success
	ws := dialWS(t, buildWSURL(srv.WSBase, map[string]string{
		"org_license":           defaultOrgLicense,
		"connector_key":         defaultWeChatLicense,
		"third_account_id":      "1001",
		"third_party_user_id":   "wx1",
		"platform":              "wechat",
		"connector_instance_id": "inst-wire-check",
	}))
	_, authOkRaw := ws.expectAuthSuccess(t, 5*time.Second)
	validateEnvelopeCommonRaw(t, authOkRaw)

	// 3. pong
	_ = ws.sendJSON(map[string]any{
		"type":       "ping",
		"message_id": "p_wire",
		"timestamp":  "2026-01-01T12:00:00",
		"data":       map[string]any{},
	})
	_, pongRaw := ws.expectType(t, "pong", 5*time.Second)
	validateEnvelopeCommonRaw(t, pongRaw)

	// 4. message_sent & message_failed
	ws.sendUplinkMessage(t, "u_ok", "wx_c", "person", "text", "hi", "customer", "wx_c", nil)
	_, sentAckRaw := ws.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, sentAckRaw, "message_sent", "u_ok")

	ws.sendUplinkMessage(t, "u_bad", "", "person", "text", "hi", "customer", "", nil)
	_, failAckRaw := ws.expectType(t, "message_failed", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, failAckRaw, "message_failed", "u_bad")

	// 5. downlink message
	code, _ := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wx_c",
		"target_type":      "person",
		"content_type":     "text",
		"content":          "wire check",
	})
	if code != http.StatusOK {
		t.Fatalf("send downlink failed: %d", code)
	}
	dlEnv, dlRaw := ws.expectType(t, "message", 5*time.Second)
	validateDownlinkEnvelopeRaw(t, dlRaw, []string{})
	ws.sendDownlinkReceipt(t, dlEnv.MessageID, "sent", "")
}
