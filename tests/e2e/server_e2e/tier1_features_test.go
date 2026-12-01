package server_e2e

import (
	"bytes"
	"net/http"
	"os/exec"
	"strings"
	"testing"
	"time"
)

// ---- F4: R2 Server STT Key-Free Offline Fallback (Tier 1) ----

func TestT1_F4_01_AutoEmptyKeyNo401(t *testing.T) {
	srv := startIsolatedServer(t)

	code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": "",
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "auto",
			"stt_use_main_api":  false,
			"stt_base_url":      "https://api.openai.com/v1",
			"stt_api_key":       "",
			"tts_enabled":       true,
			"tts_provider_mode": "windows_local",
		},
	})
	if code != http.StatusOK {
		t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
	}
	msg := strFrom(m, "message")
	if containsHTTP401Error(msg) {
		t.Fatalf("auto mode with empty key MUST NOT fail with HTTP 401, got: %s", msg)
	}
	if !boolFrom(m, "success") {
		t.Fatalf("expected offline STT success=true on Windows with Chinese TTS sample, got: %s", string(raw))
	}
	if !strings.Contains(msg, "离线") {
		t.Fatalf("expected offline engine indicator in message, got: %s", msg)
	}
	if strings.TrimSpace(strFrom(m, "transcript")) == "" {
		t.Fatalf("expected non-empty transcript, got: %s", string(raw))
	}
}

func TestT1_F4_02_AutoReuseMainKeyEmptyNo401(t *testing.T) {
	srv := startIsolatedServer(t)

	code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": "",
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "auto",
			"stt_use_main_api":  true,
			"llm_base_url":      "https://api.openai.com/v1",
			"llm_api_key":       "",
			"stt_api_key":       "sk-ignored",
			"tts_enabled":       true,
			"tts_provider_mode": "windows_local",
		},
	})
	if code != http.StatusOK {
		t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
	}
	msg := strFrom(m, "message")
	if containsHTTP401Error(msg) {
		t.Fatalf("auto+ReuseMainKey with empty llm_api_key MUST NOT return HTTP 401, got: %s", msg)
	}
	if !boolFrom(m, "success") {
		t.Fatalf("expected offline fallback success=true, got: %s", string(raw))
	}
	if !strings.Contains(msg, "离线") {
		t.Fatalf("expected offline engine in message, got: %s", msg)
	}
}

func TestT1_F4_03_WindowsLocalUploadedWAV(t *testing.T) {
	srv := startIsolatedServer(t)

	// Guard: ensure no remote STT API is contacted even if stt_base_url points to a local mock
	mockSrv, calls, mu := startMockOpenAISTT(t, http.StatusInternalServerError, `{"error":"should not be called"}`)

	_, wavBytes := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "你好，测试上传语音识别。")
	upCode, upMap, upRaw := uploadMultipartFile(t, srv.BaseURL, "file", "spoken_test.wav", wavBytes)
	if upCode != http.StatusOK {
		t.Fatalf("upload WAV failed (%d): %s", upCode, string(upRaw))
	}
	uploadedURL := strFrom(upMap, "file_url")

	code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": uploadedURL,
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "windows_local",
			"stt_base_url":      mockSrv.URL + "/v1",
			"stt_api_key":       "sk-unused",
		},
	})
	if code != http.StatusOK {
		t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
	}
	mu.Lock()
	callCount := len(*calls)
	mu.Unlock()
	if callCount != 0 {
		t.Fatalf("windows_local mode MUST make 0 remote HTTP calls, got %d", callCount)
	}
	if !boolFrom(m, "success") {
		t.Fatalf("expected windows_local STT success=true on uploaded spoken WAV, got: %s", string(raw))
	}
	if !strings.Contains(strFrom(m, "message"), "离线") {
		t.Fatalf("expected Windows offline label in message, got: %s", string(raw))
	}
}

func TestT1_F4_04_AutoMockOpenAISuccess(t *testing.T) {
	srv := startIsolatedServer(t)

	mockSrv, calls, mu := startMockOpenAISTT(t, http.StatusOK, `{"text":"预约明天下午两点"}`)
	wav := buildValidPCMWAV(16000, 1000, 440)
	upCode, upMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "mock_api.wav", wav)
	if upCode != http.StatusOK {
		t.Fatalf("upload WAV failed: %d", upCode)
	}

	code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": strFrom(upMap, "file_url"),
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "auto",
			"stt_use_main_api":  false,
			"stt_base_url":      mockSrv.URL + "/v1",
			"stt_api_key":       "sk-valid",
			"stt_model":         "whisper-1",
		},
	})
	if code != http.StatusOK {
		t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
	}
	if !boolFrom(m, "success") {
		t.Fatalf("expected success=true, got: %s", string(raw))
	}
	if got := strFrom(m, "transcript"); got != "预约明天下午两点" {
		t.Fatalf("expected transcript %q, got %q", "预约明天下午两点", got)
	}
	if !strings.Contains(strFrom(m, "message"), "API 识别") {
		t.Fatalf("expected API engine indicator, got: %s", strFrom(m, "message"))
	}

	mu.Lock()
	defer mu.Unlock()
	if len(*calls) != 1 || (*calls)[0].AuthHeader != "Bearer sk-valid" {
		t.Fatalf("expected 1 mock API call with Bearer sk-valid, got %+v", *calls)
	}
}

func TestT1_F4_05_AutoMockAPIFailureFallbackToOffline(t *testing.T) {
	srv := startIsolatedServer(t)

	mockSrv, calls, mu := startMockOpenAISTT(t, http.StatusInternalServerError, `{"error":{"message":"upstream error"}}`)
	spokenURL, _ := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "你好，测试自动降级到本地识别。")

	code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": spokenURL,
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "auto",
			"stt_use_main_api":  false,
			"stt_base_url":      mockSrv.URL + "/v1",
			"stt_api_key":       "sk-test",
			"stt_model":         "whisper-1",
		},
	})
	if code != http.StatusOK {
		t.Fatalf("expected HTTP 200, got %d: %s", code, string(raw))
	}
	mu.Lock()
	callCount := len(*calls)
	mu.Unlock()
	if callCount != 1 {
		t.Fatalf("expected 1 remote API attempt before fallback, got %d", callCount)
	}
	if !boolFrom(m, "success") {
		t.Fatalf("expected offline fallback to succeed on spoken WAV after HTTP 500, got: %s", string(raw))
	}
	msg := strFrom(m, "message")
	if !strings.Contains(msg, "降级") && !strings.Contains(msg, "离线") {
		t.Fatalf("expected fallback/offline engine indicator, got: %s", msg)
	}
}

func TestT1_F4_06_UplinkAudioKeylessAutoAgentContext(t *testing.T) {
	srv := startIsolatedServer(t)

	// Configure keyless auto STT + mock reply (preserving default examples/settings)
	updateAgentConfig(t, srv.BaseURL, map[string]any{
		"enabled":                    true,
		"reply_wechat":               true,
		"reply_direct_chat":          true,
		"burst_merge_ms":             50,
		"cooldown_seconds":           0,
		"mock_reply_when_no_api_key": true,
		"reply_mode":                 "text_only",
		"stt_enabled":                true,
		"stt_provider_mode":          "auto",
		"stt_use_main_api":           false,
		"stt_base_url":               "https://api.openai.com/v1",
		"stt_api_key":                "",
		"tts_enabled":                true,
		"tts_provider_mode":          "windows_local",
	})

	_, wavBytes := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "请问你们几点下班")
	upCode, upMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "customer_voice.wav", wavBytes)
	if upCode != http.StatusOK {
		t.Fatalf("upload WAV failed: %d", upCode)
	}
	audioURL := strFrom(upMap, "file_url")

	ws := connectDefaultWeChatWS(t, srv, "inst-stt-uplink", "wxid_bot_01")
	ws.sendUplinkMessage(t, "uplink_aud_1", "wxid_cust_voice", "person", "audio", audioURL, "customer", "wxid_cust_voice", nil)

	ackEnv, ackRaw := ws.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, ackRaw, "message_sent", "uplink_aud_1")
	_ = ackEnv

	// Expect Agent downlink reply after STT + burst merge
	dlEnv, dlRaw := ws.expectType(t, "message", 20*time.Second)
	validateDownlinkEnvelopeRaw(t, dlRaw, nil)
	ws.sendDownlinkReceipt(t, dlEnv.MessageID, "sent", "")

	// Verify transcript populated on uplink message and zero HTTP 401 errors in events
	deadline := time.Now().Add(10 * time.Second)
	for time.Now().Before(deadline) {
		ov := getOverview(t, srv.BaseURL)
		events, _ := ov["events"].([]any)
		for _, ev := range events {
			em, _ := ev.(map[string]any)
			if containsHTTP401Error(strFrom(em, "summary")) || containsHTTP401Error(strFrom(em, "detail")) {
				t.Fatalf("unexpected HTTP 401 STT event in overview: %v", em)
			}
		}
		if rec, ok := findMessageInMapList(t, ov, "uplink_aud_1"); ok && strings.TrimSpace(strFrom(rec, "transcript")) != "" {
			return
		}
		time.Sleep(100 * time.Millisecond)
	}
	t.Fatalf("uplink audio message did not receive non-empty transcript within 10s")
}

// ---- F6: R3 Reliability, Concurrency & Security Invariants (Tier 1) ----

func TestT1_F6_01_SameInstanceReconnectNo2008(t *testing.T) {
	srv := startIsolatedServer(t)

	ws1 := connectDefaultWeChatWS(t, srv, "inst-same-1", "wxid_u1")
	ws2 := connectDefaultWeChatWS(t, srv, "inst-same-1", "wxid_u1")

	// ws1 must close with code 1000 and MUST NOT receive auth_failed(2008)
	code, _, clean := ws1.expectClose(t, 5*time.Second)
	if !clean || code != 1000 {
		t.Fatalf("expected ws1 clean close code 1000 on same-instance reconnect, got clean=%v code=%d", clean, code)
	}
	select {
	case ev := <-ws1.frames:
		if strings.Contains(string(ev.text), "auth_failed") || strings.Contains(string(ev.text), "2008") {
			t.Fatalf("same-instance reconnect MUST NOT emit auth_failed(2008), got: %s", string(ev.text))
		}
	default:
	}

	// ws2 remains active and answers ping
	if err := ws2.sendJSON(map[string]any{
		"type":       "ping",
		"message_id": "p_same",
		"timestamp":  time.Now().Format("2006-01-02T15:04:05"),
		"data":       map[string]any{},
	}); err != nil {
		t.Fatalf("ping on ws2 failed: %v", err)
	}
	ws2.expectType(t, "pong", 5*time.Second)
}

func TestT1_F6_02_CrossInstancePreemption2008(t *testing.T) {
	srv := startIsolatedServer(t)

	ws1 := connectDefaultWeChatWS(t, srv, "inst-A", "wxid_u1")
	ws2 := connectDefaultWeChatWS(t, srv, "inst-B", "wxid_u1")

	errCode, _, raw := ws1.expectAuthFailed(t, 5*time.Second)
	if errCode != 2008 {
		t.Fatalf("expected error_code=2008 on displaced session, got %d (raw=%s)", errCode, string(raw))
	}
	ws1.expectClose(t, 5*time.Second)

	// ws2 remains active
	if err := ws2.sendJSON(map[string]any{
		"type":       "ping",
		"message_id": "p_cross",
		"timestamp":  time.Now().Format("2006-01-02T15:04:05"),
		"data":       map[string]any{},
	}); err != nil {
		t.Fatalf("ping on ws2 failed: %v", err)
	}
	ws2.expectType(t, "pong", 5*time.Second)
}

func TestT1_F6_03_DownlinkStateMachinePendingToSent(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-dl", "wxid_u1")

	code, m := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wxid_cust_dl",
		"target_type":      "person",
		"content_type":     "text",
		"content":          "测试下行状态机",
	})
	if code != http.StatusOK || !boolFrom(m, "success") {
		t.Fatalf("POST /admin/api/send failed (%d): %v", code, m)
	}
	msgID := strFrom(m, "message_id")

	env, raw := ws.expectType(t, "message", 5*time.Second)
	validateDownlinkEnvelopeRaw(t, raw, []string{})
	if env.MessageID != msgID {
		t.Fatalf("expected wire message_id %q == API message_id %q", env.MessageID, msgID)
	}

	ws.sendDownlinkReceipt(t, env.MessageID, "sent", "")
	waitForMessageStatus(t, srv.BaseURL, msgID, "sent", 5*time.Second)

	ov := getOverview(t, srv.BaseURL)
	events, _ := ov["events"].([]any)
	for _, ev := range events {
		em, _ := ev.(map[string]any)
		if strings.Contains(strFrom(em, "summary"), "not found") {
			t.Fatalf("unexpected not-found receipt race event: %v", em)
		}
	}
}

func TestT1_F6_04_OfflineUnreadyQueueAndFIFODrain(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-q", "wxid_u1")

	ws.sendWeChatReady(t, false, "桌面锁屏")
	// Wait briefly until server reflects WeChatReady=false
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

	contents := []string{"排队消息1", "排队消息2", "排队消息3"}
	var msgIDs []string
	for _, txt := range contents {
		code, m := postSend(t, srv.BaseURL, map[string]any{
			"personal_license": defaultWeChatLicense,
			"external_id":      "wxid_cust_q",
			"target_type":      "person",
			"content_type":     "text",
			"content":          txt,
		})
		if code != http.StatusOK || !boolFrom(m, "success") {
			t.Fatalf("queued send failed (%d): %v", code, m)
		}
		id := strFrom(m, "message_id")
		msgIDs = append(msgIDs, id)
		waitForMessageStatus(t, srv.BaseURL, id, "queued", 3*time.Second)
	}

	ws.sendWeChatReady(t, true, "")

	for i, wantTxt := range contents {
		env, raw := ws.expectType(t, "message", 5*time.Second)
		validateDownlinkEnvelopeRaw(t, raw, []string{})
		if gotTxt := strFrom(env.Data, "content"); gotTxt != wantTxt {
			t.Fatalf("FIFO order violated at index %d: got %q, want %q", i, gotTxt, wantTxt)
		}
		ws.sendDownlinkReceipt(t, env.MessageID, "sent", "")
	}

	for _, id := range msgIDs {
		waitForMessageStatus(t, srv.BaseURL, id, "sent", 5*time.Second)
	}
}

func TestT1_F6_05_FilesSecurityHeaders(t *testing.T) {
	srv := startIsolatedServer(t)

	cases := []struct {
		filename string
		payload  []byte
	}{
		{"poc.svg", []byte(`<svg xmlns="http://www.w3.org/2000/svg" onload="alert(1)"></svg>`)},
		{"poc.html", []byte(`<html><script>alert(1)</script></html>`)},
		{"poc.js", []byte(`alert(document.domain);`)},
	}

	for _, tc := range cases {
		upCode, upMap, upRaw := uploadMultipartFile(t, srv.BaseURL, "file", tc.filename, tc.payload)
		if upCode != http.StatusOK {
			t.Fatalf("upload %s failed (%d): %s", tc.filename, upCode, string(upRaw))
		}
		fileURL := strFrom(upMap, "file_url")
		getCode, hdr, body := httpRaw(t, http.MethodGet, fileURL, "", nil)
		if getCode != http.StatusOK {
			t.Fatalf("GET %s failed: %d", fileURL, getCode)
		}
		if !bytes.Equal(body, tc.payload) {
			t.Fatalf("downloaded bytes mismatch for %s", tc.filename)
		}
		if got := hdr.Get("X-Content-Type-Options"); got != "nosniff" {
			t.Errorf("%s: expected X-Content-Type-Options=nosniff, got %q", tc.filename, got)
		}
		if got := hdr.Get("Content-Type"); got != "application/octet-stream" {
			t.Errorf("%s: expected Content-Type=application/octet-stream, got %q", tc.filename, got)
		}
		if got := hdr.Get("Content-Disposition"); !strings.Contains(strings.ToLower(got), "attachment") {
			t.Errorf("%s: expected Content-Disposition=attachment, got %q", tc.filename, got)
		}
	}
}

func TestT1_F6_06_TwoLevelLicenseLifecycle(t *testing.T) {
	srv := startIsolatedServer(t)

	// Create fresh personal license LIC_TEST_01 under default org
	cCode, cMap, cRaw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/licenses", map[string]any{
		"org_license":      defaultOrgLicense,
		"personal_license": "LIC_TEST_01",
		"label":            "测试坐席01",
	})
	if cCode != http.StatusOK || !boolFrom(cMap, "success") {
		t.Fatalf("create license failed (%d): %s", cCode, string(cRaw))
	}

	// 1. /org/verify
	vCode, vMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/org/verify", map[string]any{
		"org_license":       defaultOrgLicense,
		"connector_version": "1.3.0",
	})
	if vCode != http.StatusOK || intFrom(vMap, "error_code") != 0 || !boolFrom(vMap, "success") {
		t.Fatalf("/org/verify unexpected: code=%d body=%v", vCode, vMap)
	}

	// 2. /status (unbound)
	s1Code, s1Map, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/status", map[string]any{
		"org_license":      defaultOrgLicense,
		"personal_license": "LIC_TEST_01",
	})
	if s1Code != http.StatusOK || intFrom(s1Map, "error_code") != 0 || boolFrom(s1Map, "bound") {
		t.Fatalf("expected unbound license status, got code=%d body=%v", s1Code, s1Map)
	}

	// 3. /bind
	bCode, bMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/bind", map[string]any{
		"org_license":         defaultOrgLicense,
		"personal_license":    "LIC_TEST_01",
		"platform":            "wechat",
		"third_party_user_id": "wxid_u1",
		"display_name":        "测试员工",
	})
	if bCode != http.StatusOK || intFrom(bMap, "error_code") != 0 || !boolFrom(bMap, "bound") ||
		strFrom(bMap, "platform") != "wechat" || strFrom(bMap, "bound_user_id") != "wxid_u1" {
		t.Fatalf("unexpected /bind result: code=%d body=%v", bCode, bMap)
	}

	// 4. /status (bound)
	s2Code, s2Map, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/status", map[string]any{
		"org_license":      defaultOrgLicense,
		"personal_license": "LIC_TEST_01",
	})
	if s2Code != http.StatusOK || !boolFrom(s2Map, "bound") || strFrom(s2Map, "bound_user_id") != "wxid_u1" {
		t.Fatalf("expected bound status, got code=%d body=%v", s2Code, s2Map)
	}

	// 5. admin reset_binding -> /status (unbound)
	rCode, rMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/licenses/action", map[string]any{
		"personal_license": "LIC_TEST_01",
		"action":           "reset_binding",
	})
	if rCode != http.StatusOK || !boolFrom(rMap, "success") {
		t.Fatalf("reset_binding failed: code=%d body=%v", rCode, rMap)
	}
	s3Code, s3Map, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/status", map[string]any{
		"org_license":      defaultOrgLicense,
		"personal_license": "LIC_TEST_01",
	})
	if s3Code != http.StatusOK || intFrom(s3Map, "error_code") != 0 || boolFrom(s3Map, "bound") {
		t.Fatalf("expected bound=false after reset_binding, got code=%d body=%v", s3Code, s3Map)
	}
}

// ---- F7: R4 Protocol Alignment & Repository Integrity (Tier 1) ----

func TestT1_F7_01_DownlinkEnvelopeAndAtListNeverNull(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-proto", "wxid_u1")

	// Case 1: person message with omitted/nil at_list
	code1, _ := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wxid_cust_p",
		"target_type":      "person",
		"content_type":     "text",
		"content":          "协议测试1",
	})
	if code1 != http.StatusOK {
		t.Fatalf("send person failed: %d", code1)
	}
	env1, raw1 := ws.expectType(t, "message", 5*time.Second)
	validateDownlinkEnvelopeRaw(t, raw1, []string{})
	if bytes.Contains(raw1, []byte(`"at_list":null`)) {
		t.Fatalf("protocol violation: at_list serialized as null: %s", string(raw1))
	}
	ws.sendDownlinkReceipt(t, env1.MessageID, "sent", "")

	// Case 2: group message with non-empty at_list
	code2, _ := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "12345@chatroom",
		"target_type":      "group",
		"content_type":     "text",
		"content":          "@张三 协议测试2",
		"at_list":          []string{"wxid_a"},
	})
	if code2 != http.StatusOK {
		t.Fatalf("send group failed: %d", code2)
	}
	env2, raw2 := ws.expectType(t, "message", 5*time.Second)
	validateDownlinkEnvelopeRaw(t, raw2, []string{"wxid_a"})
	ws.sendDownlinkReceipt(t, env2.MessageID, "sent", "")
}

func TestT1_F7_03_FilesUploadSchema(t *testing.T) {
	srv := startIsolatedServer(t)

	samples := []struct {
		name string
		data []byte
	}{
		{"sample.png", buildMinimalPNG()},
		{"sample.wav", buildValidPCMWAV(16000, 300, 440)},
	}

	for _, s := range samples {
		code, m, raw := uploadMultipartFile(t, srv.BaseURL, "file", s.name, s.data)
		if code != http.StatusOK {
			t.Fatalf("upload %s returned %d: %s", s.name, code, string(raw))
		}
		validateUploadResponse(t, m)
		if intFrom(m, "file_size") != len(s.data) {
			t.Errorf("%s: file_size=%d want %d", s.name, intFrom(m, "file_size"), len(s.data))
		}
		dlCode, _, dlBytes := httpRaw(t, http.MethodGet, strFrom(m, "file_url"), "", nil)
		if dlCode != http.StatusOK || !bytes.Equal(dlBytes, s.data) {
			t.Fatalf("GET uploaded %s failed: code=%d len=%d", s.name, dlCode, len(dlBytes))
		}
	}
}

func TestT1_F7_04_PrivateVendorDocsUntouched(t *testing.T) {
	privateDocs := []string{
		"doc/接口文档.md",
		"doc/智美AI微信连接器_开发现状与任务说明.md",
		"doc/需求介绍.png",
	}

	args := append([]string{"status", "--porcelain", "--"}, privateDocs...)
	cmd := exec.Command("git", args...)
	cmd.Dir = repoRootDir
	out, err := cmd.CombinedOutput()
	if err != nil {
		t.Fatalf("git status failed: %v\n%s", err, string(out))
	}
	for _, line := range strings.Split(strings.ReplaceAll(string(out), "\r\n", "\n"), "\n") {
		if strings.TrimSpace(line) == "" {
			continue
		}
		// Private docs are intentionally untracked ('?? '); any modification/staging ('M', 'A', 'D', 'R') is a violation
		if !strings.HasPrefix(line, "?? ") {
			t.Fatalf("private vendor doc modified or staged in git status: %q", line)
		}
	}

	diffArgs := append([]string{"diff", "--cached", "--name-only", "--"}, privateDocs...)
	diffCmd := exec.Command("git", diffArgs...)
	diffCmd.Dir = repoRootDir
	diffOut, diffErr := diffCmd.CombinedOutput()
	if diffErr != nil {
		t.Fatalf("git diff --cached failed: %v\n%s", diffErr, string(diffOut))
	}
	if strings.TrimSpace(string(diffOut)) != "" {
		t.Fatalf("private vendor doc is staged in git index: %s", string(diffOut))
	}
}

// ---- F1/F2/F3 Server-Side Upstream & Downlink Verification ----

func TestT1_F1F2F3_ServerUpstreamSenderTypeAndReceipts(t *testing.T) {
	srv := startIsolatedServer(t)

	// Disable Agent auto-reply so only explicit test frames flow
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/config", map[string]any{
		"enabled": false,
	})

	wxWS := connectDefaultWeChatWS(t, srv, "inst-wx", "wxid_self_01")
	wcWS := connectDefaultWeComWS(t, srv, "inst-wc", "wecom_self_01")

	// 1. Customer uplink (sender_type="customer")
	wxWS.sendUplinkMessage(t, "up_cust_1", "wxid_c1", "person", "text", "在吗", "customer", "wxid_c1", nil)
	_, ack1 := wxWS.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, ack1, "message_sent", "up_cust_1")

	// 2. Genuine phone self-sent uplink with identical text (sender_type="user")
	wxWS.sendUplinkMessage(t, "up_self_1", "wxid_c1", "person", "text", "在吗", "user", "wxid_self_01", nil)
	_, ack2 := wxWS.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, ack2, "message_sent", "up_self_1")

	// 3. WeCom self-sent uplink
	wcWS.sendUplinkMessage(t, "up_wc_1", "wc_c1", "person", "text", "企微手机同步", "user", "wecom_self_01", nil)
	_, ack3 := wcWS.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, ack3, "message_sent", "up_wc_1")

	snap := getSummary(t, srv.BaseURL)
	r1, ok1 := findMessageInMapList(t, snap, "up_cust_1")
	r2, ok2 := findMessageInMapList(t, snap, "up_self_1")
	r3, ok3 := findMessageInMapList(t, snap, "up_wc_1")
	if !ok1 || !ok2 || !ok3 {
		t.Fatalf("missing recorded uplinks in summary: ok1=%v ok2=%v ok3=%v", ok1, ok2, ok3)
	}
	if strFrom(r1, "sender_type") != "customer" || strFrom(r2, "sender_type") != "user" || strFrom(r3, "sender_type") != "user" {
		t.Fatalf("sender_type mismatch: r1=%v r2=%v r3=%v", r1["sender_type"], r2["sender_type"], r3["sender_type"])
	}

	// 4. Downlink receipts: sent + non-retryable failed across wechat & wechat_work
	for _, tc := range []struct {
		lic    string
		ws     *wsClient
		ctype  string
		fail   bool
		errMsg string
	}{
		{defaultWeChatLicense, wxWS, "image", false, ""},
		{defaultWeChatLicense, wxWS, "file", true, "找不到联系人"},
		{defaultWeComLicense, wcWS, "text", false, ""},
	} {
		code, m := postSend(t, srv.BaseURL, map[string]any{
			"personal_license": tc.lic,
			"external_id":      "target_1",
			"target_type":      "person",
			"content_type":     tc.ctype,
			"content":          "payload_" + tc.ctype,
		})
		if code != http.StatusOK {
			t.Fatalf("send %s failed: %d %v", tc.ctype, code, m)
		}
		id := strFrom(m, "message_id")
		env, raw := tc.ws.expectType(t, "message", 5*time.Second)
		validateDownlinkEnvelopeRaw(t, raw, []string{})
		if tc.fail {
			tc.ws.sendDownlinkReceipt(t, env.MessageID, "failed", tc.errMsg)
			waitForMessageStatus(t, srv.BaseURL, id, "failed", 5*time.Second)
		} else {
			tc.ws.sendDownlinkReceipt(t, env.MessageID, "sent", "")
			waitForMessageStatus(t, srv.BaseURL, id, "sent", 5*time.Second)
		}
	}
}
