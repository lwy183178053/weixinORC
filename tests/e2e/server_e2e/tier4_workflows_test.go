package server_e2e

import (
	"bytes"
	"net/http"
	"strings"
	"testing"
	"time"
)

// ---- Tier 4: Real-World Multi-Step Workflows (Server Side) ----

func TestT4_01_FullWSLifecycleRetryAndSelfSentSync(t *testing.T) {
	srv := startIsolatedServer(t)
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/config", map[string]any{"enabled": false})

	// 1. Verify org -> bind LIC_WX_DEMO_0001 -> connect WS
	vCode, vMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/org/verify", map[string]any{
		"org_license":       defaultOrgLicense,
		"connector_version": "1.3.0",
	})
	if vCode != http.StatusOK || intFrom(vMap, "error_code") != 0 {
		t.Fatalf("org verify failed: %d %v", vCode, vMap)
	}
	bCode, bMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/bind", map[string]any{
		"org_license":         defaultOrgLicense,
		"personal_license":    defaultWeChatLicense,
		"platform":            "wechat",
		"third_party_user_id": "wxid_vip_agent",
	})
	if bCode != http.StatusOK || intFrom(bMap, "error_code") != 0 {
		t.Fatalf("bind failed: %d %v", bCode, bMap)
	}
	ws := connectDefaultWeChatWS(t, srv, "inst-t401", "wxid_vip_agent")

	// 2. Customer sends "请问今天营业吗" upstream -> Server ACKs message_sent
	ws.sendUplinkMessage(t, "up_t401_cust", "wxid_vip01", "person", "text", "请问今天营业吗", "customer", "wxid_vip01", nil)
	_, ack1 := ws.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, ack1, "message_sent", "up_t401_cust")

	// 3. Server sends downlink #1 "今天营业到21点[微笑]" -> Client sends message_connector_sent
	s1Code, s1Map := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wxid_vip01",
		"target_type":      "person",
		"content_type":     "text",
		"content":          "今天营业到21点[微笑]",
	})
	if s1Code != http.StatusOK {
		t.Fatalf("send #1 failed: %d %v", s1Code, s1Map)
	}
	id1 := strFrom(s1Map, "message_id")
	dl1, raw1 := ws.expectType(t, "message", 5*time.Second)
	validateDownlinkEnvelopeRaw(t, raw1, []string{})
	ws.sendDownlinkReceipt(t, dl1.MessageID, "sent", "")
	waitForMessageStatus(t, srv.BaseURL, id1, "sent", 5*time.Second)

	// 4. Server sends downlink #2 "需要预约吗" -> Attempt #1 fails (retryable) -> Auto-retry -> Attempt #2 succeeds
	s2Code, s2Map := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wxid_vip01",
		"target_type":      "person",
		"content_type":     "text",
		"content":          "需要预约吗",
	})
	if s2Code != http.StatusOK {
		t.Fatalf("send #2 failed: %d %v", s2Code, s2Map)
	}
	id2 := strFrom(s2Map, "message_id")
	dl2a, raw2a := ws.expectType(t, "message", 5*time.Second)
	validateDownlinkEnvelopeRaw(t, raw2a, []string{})
	ws.sendDownlinkReceipt(t, dl2a.MessageID, "failed", "发送未落库超时")

	// Wait for auto-retry (~2s backoff)
	dl2b, raw2b := ws.expectType(t, "message", 6*time.Second)
	validateDownlinkEnvelopeRaw(t, raw2b, []string{})
	if dl2b.MessageID == dl2a.MessageID {
		t.Fatalf("expected new ActiveDispatchID on auto-retry, got same %q", dl2b.MessageID)
	}
	ws.sendDownlinkReceipt(t, dl2b.MessageID, "sent", "")
	rec2 := waitForMessageStatus(t, srv.BaseURL, id2, "sent", 5*time.Second)
	if intFrom(rec2, "retry_count") != 1 {
		t.Fatalf("expected retry_count==1 on retried message, got %v", rec2["retry_count"])
	}

	// 5. Genuine phone self-sent with identical text "需要预约吗" -> message_sent ACK & recorded as sender_type="user"
	ws.sendUplinkMessage(t, "up_t401_phone", "wxid_vip01", "person", "text", "需要预约吗", "user", "wxid_vip_agent", nil)
	_, ackPhone := ws.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, ackPhone, "message_sent", "up_t401_phone")

	snap := getSummary(t, srv.BaseURL)
	phoneRec, ok := findMessageInMapList(t, snap, "up_t401_phone")
	if !ok || strFrom(phoneRec, "sender_type") != "user" || strFrom(phoneRec, "content") != "需要预约吗" {
		t.Fatalf("phone self-sent message not persisted properly: ok=%v rec=%v", ok, phoneRec)
	}
}

func TestT4_02_KeylessAutoSttConsoleAndRuntimeRoundTrip(t *testing.T) {
	srv := startIsolatedServer(t)

	// 1 & 2. Default AgentConfig has keyless auto STT
	g1Code, g1Map, g1Raw := httpJSON(t, http.MethodGet, srv.BaseURL+"/admin/api/agent/config", nil)
	if g1Code != http.StatusOK {
		t.Fatalf("GET config failed: %d %s", g1Code, string(g1Raw))
	}
	cfg1, _ := g1Map["config"].(map[string]any)
	if !boolFrom(cfg1, "stt_enabled") || strFrom(cfg1, "stt_provider_mode") != "auto" ||
		strFrom(cfg1, "stt_api_key") != "" || boolFrom(cfg1, "stt_use_main_api") {
		t.Fatalf("unexpected default STT config: %v", cfg1)
	}

	// 3. Console 1-click "测试识别" with empty body/default config
	t1Code, t1Map, t1Raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{})
	if t1Code != http.StatusOK {
		t.Fatalf("default test-stt failed (%d): %s", t1Code, string(t1Raw))
	}
	if containsHTTP401Error(strFrom(t1Map, "message")) || !boolFrom(t1Map, "success") {
		t.Fatalf("step 3 default keyless test-stt failed: %s", string(t1Raw))
	}

	// 4. Toggle stt_use_main_api=true (with empty llm_api_key), save, re-run test-stt
	cfg1["stt_use_main_api"] = true
	cfg1["llm_api_key"] = ""
	sCode, _, sRaw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/config", cfg1)
	if sCode != http.StatusOK {
		t.Fatalf("save config failed (%d): %s", sCode, string(sRaw))
	}
	t2Code, t2Map, t2Raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{})
	if t2Code != http.StatusOK || containsHTTP401Error(strFrom(t2Map, "message")) || !boolFrom(t2Map, "success") {
		t.Fatalf("step 4 ReuseMainKey keyless test-stt failed (%d): %s", t2Code, string(t2Raw))
	}

	// 5a. Transient openai_api with empty key -> config error, no HTTP 401, does NOT mutate persisted config
	spokenURL, spokenBytes := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "全流程语音识别测试")
	t3Code, t3Map, t3Raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": spokenURL,
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "openai_api",
			"stt_api_key":       "",
		},
	})
	if t3Code != http.StatusOK || boolFrom(t3Map, "success") || containsHTTP401Error(strFrom(t3Map, "message")) {
		t.Fatalf("step 5a openai_api empty key failed expectations (%d): %s", t3Code, string(t3Raw))
	}
	// Verify persisted config still has stt_provider_mode="auto" and stt_use_main_api=true
	_, g2Map, _ := httpJSON(t, http.MethodGet, srv.BaseURL+"/admin/api/agent/config", nil)
	cfg2, _ := g2Map["config"].(map[string]any)
	if strFrom(cfg2, "stt_provider_mode") != "auto" || !boolFrom(cfg2, "stt_use_main_api") {
		t.Fatalf("step 5a test-stt mutated persisted config: %v", cfg2)
	}

	// 5b. Auto mode with mock failing remote STT -> fallback to offline
	mockFail, _, _ := startMockOpenAISTT(t, http.StatusInternalServerError, `{"error":"boom"}`)
	t4Code, t4Map, t4Raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
		"audio_url": spokenURL,
		"config": map[string]any{
			"stt_enabled":       true,
			"stt_provider_mode": "auto",
			"stt_use_main_api":  false,
			"stt_base_url":      mockFail.URL + "/v1",
			"stt_api_key":       "sk-mock",
		},
	})
	if t4Code != http.StatusOK || !boolFrom(t4Map, "success") || containsHTTP401Error(strFrom(t4Map, "message")) {
		t.Fatalf("step 5b auto fallback failed (%d): %s", t4Code, string(t4Raw))
	}

	// 6. Runtime uplink WS audio message triggers Agent STT without HTTP 401
	cfg2["burst_merge_ms"] = 50
	cfg2["cooldown_seconds"] = 0
	cfg2["reply_mode"] = "text_only"
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/config", cfg2)

	upCode, upMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "runtime_voice.wav", spokenBytes)
	if upCode != http.StatusOK {
		t.Fatalf("upload runtime voice failed: %d", upCode)
	}
	ws := connectDefaultWeChatWS(t, srv, "inst-t402", "wxid_u1")
	ws.sendUplinkMessage(t, "up_t402_aud", "wxid_c402", "person", "audio", strFrom(upMap, "file_url"), "customer", "wxid_c402", nil)
	ws.expectType(t, "message_sent", 5*time.Second)

	dlEnv, _ := ws.expectType(t, "message", 20*time.Second)
	ws.sendDownlinkReceipt(t, dlEnv.MessageID, "sent", "")

	ov := getOverview(t, srv.BaseURL)
	events, _ := ov["events"].([]any)
	for _, ev := range events {
		em, _ := ev.(map[string]any)
		if containsHTTP401Error(strFrom(em, "summary")) || containsHTTP401Error(strFrom(em, "detail")) {
			t.Fatalf("unexpected HTTP 401 STT event in overview: %v", em)
		}
	}
}

func TestT4_04_MediaUploadXSSTraversalAndDualPlatformReceipts(t *testing.T) {
	srv := startIsolatedServer(t)
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/config", map[string]any{"enabled": false})

	// 1. Upload valid PNG & WAV + reject >10MB (413)
	pngBytes := buildMinimalPNG()
	wavBytes := buildValidPCMWAV(16000, 400, 440)
	pngCode, pngMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "cust.png", pngBytes)
	wavCode, wavMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "cust.wav", wavBytes)
	if pngCode != http.StatusOK || wavCode != http.StatusOK {
		t.Fatalf("valid uploads failed: png=%d wav=%d", pngCode, wavCode)
	}
	validateUploadResponse(t, pngMap)
	validateUploadResponse(t, wavMap)

	tooBig := bytes.Repeat([]byte{'X'}, 10*1024*1024+1)
	bigCode, _, _ := uploadMultipartFile(t, srv.BaseURL, "file", "huge.bin", tooBig)
	if bigCode != http.StatusRequestEntityTooLarge {
		t.Fatalf("expected 413 for >10MB upload, got %d", bigCode)
	}

	// 2. XSS & traversal guards
	for _, xssName := range []string{"xss.svg", "evil.html"} {
		xc, xm, _ := uploadMultipartFile(t, srv.BaseURL, "file", xssName, []byte(`<svg onload="alert(1)"/>`))
		if xc != http.StatusOK {
			t.Fatalf("upload %s failed: %d", xssName, xc)
		}
		gc, gh, _ := httpRaw(t, http.MethodGet, strFrom(xm, "file_url"), "", nil)
		if gc != http.StatusOK || gh.Get("X-Content-Type-Options") != "nosniff" ||
			gh.Get("Content-Type") != "application/octet-stream" ||
			!strings.Contains(strings.ToLower(gh.Get("Content-Disposition")), "attachment") {
			t.Fatalf("security headers failed on %s: status=%d hdr=%v", xssName, gc, gh)
		}
	}
	travCode, _, _ := getStatusNoRedirect(t, srv.BaseURL+"/files/..%2fstate.json")
	if travCode != http.StatusNotFound {
		t.Fatalf("expected 404 on traversal, got %d", travCode)
	}

	// 3. Dual-platform downlinks: image/file/audio on wechat + text/image on wechat_work
	wxWS := connectDefaultWeChatWS(t, srv, "inst-t404-wx", "wxid_u1")
	wcWS := connectDefaultWeComWS(t, srv, "inst-t404-wc", "wc_u1")

	dispatchAndAck := func(lic string, ws *wsClient, ctype, content string) {
		c, m := postSend(t, srv.BaseURL, map[string]any{
			"personal_license": lic,
			"external_id":      "target_t404",
			"target_type":      "person",
			"content_type":     ctype,
			"content":          content,
		})
		if c != http.StatusOK {
			t.Fatalf("dispatch %s/%s failed: %d %v", lic, ctype, c, m)
		}
		id := strFrom(m, "message_id")
		env, raw := ws.expectType(t, "message", 5*time.Second)
		validateDownlinkEnvelopeRaw(t, raw, []string{})
		ws.sendDownlinkReceipt(t, env.MessageID, "sent", "")
		waitForMessageStatus(t, srv.BaseURL, id, "sent", 5*time.Second)
	}

	dispatchAndAck(defaultWeChatLicense, wxWS, "image", strFrom(pngMap, "file_url"))
	dispatchAndAck(defaultWeChatLicense, wxWS, "file", strFrom(wavMap, "file_url"))
	dispatchAndAck(defaultWeChatLicense, wxWS, "audio", strFrom(wavMap, "file_url"))
	dispatchAndAck(defaultWeComLicense, wcWS, "text", "企微文本测试")
	dispatchAndAck(defaultWeComLicense, wcWS, "image", strFrom(pngMap, "file_url"))
}

func TestT4_05_TwoLevelLicensePreemptionLockScreenQueueDrainDisable(t *testing.T) {
	srv := startIsolatedServer(t)

	// 1. Admin creates org & personal license -> verify -> status -> bind
	_, orgMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/orgs", map[string]any{
		"org_name":    "E2E测试机构",
		"org_license": "ORG_T405",
	})
	if !boolFrom(orgMap, "success") {
		t.Fatalf("create org failed: %v", orgMap)
	}
	_, licMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/licenses", map[string]any{
		"org_license":      "ORG_T405",
		"personal_license": "LIC_T405",
		"label":            "T405坐席",
	})
	licObj, _ := licMap["license"].(map[string]any)
	acctID := intFrom(licObj, "third_account_id")

	_, vMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/org/verify", map[string]any{
		"org_license": "ORG_T405",
	})
	if intFrom(vMap, "error_code") != 0 {
		t.Fatalf("org verify failed: %v", vMap)
	}
	_, s1Map, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/status", map[string]any{
		"org_license":      "ORG_T405",
		"personal_license": "LIC_T405",
	})
	if boolFrom(s1Map, "bound") {
		t.Fatalf("expected unbound initially: %v", s1Map)
	}
	_, bMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/api/v1/license/bind", map[string]any{
		"org_license":         "ORG_T405",
		"personal_license":    "LIC_T405",
		"platform":            "wechat",
		"third_party_user_id": "wxid_agent1",
	})
	if intFrom(bMap, "error_code") != 0 || !boolFrom(bMap, "bound") {
		t.Fatalf("bind failed: %v", bMap)
	}

	// 2. inst-A connects -> reconnects with same inst-A (no 2008)
	dialT405 := func(inst string) *wsClient {
		u := buildWSURL(srv.WSBase, map[string]string{
			"org_license":           "ORG_T405",
			"connector_key":         "LIC_T405",
			"third_account_id":      strFrom(licObj, "third_account_id"),
			"third_party_user_id":   "wxid_agent1",
			"platform":              "wechat",
			"connector_instance_id": inst,
		})
		_ = acctID
		c := dialWS(t, u)
		c.expectAuthSuccess(t, 5*time.Second)
		return c
	}

	wsA1 := dialT405("inst-A")
	wsA2 := dialT405("inst-A")
	c1, _, clean1 := wsA1.expectClose(t, 5*time.Second)
	if !clean1 || c1 != 1000 {
		t.Fatalf("expected silent replacement code 1000, got clean=%v code=%d", clean1, c1)
	}

	// 3. Lock screen -> 3 queued downlinks
	wsA2.sendWeChatReady(t, false, "锁屏")
	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		snap := getSummary(t, srv.BaseURL)
		sessions, _ := snap["sessions"].([]any)
		if len(sessions) == 1 && !boolFrom(sessions[0].(map[string]any), "wechat_ready") {
			break
		}
		time.Sleep(25 * time.Millisecond)
	}

	msgs := []string{"锁屏队列1", "锁屏队列2", "锁屏队列3"}
	var qIDs []string
	for _, txt := range msgs {
		code, m := postSend(t, srv.BaseURL, map[string]any{
			"personal_license": "LIC_T405",
			"external_id":      "wxid_cust_t405",
			"target_type":      "person",
			"content_type":     "text",
			"content":          txt,
		})
		if code != http.StatusOK {
			t.Fatalf("queued send failed: %d %v", code, m)
		}
		id := strFrom(m, "message_id")
		qIDs = append(qIDs, id)
		waitForMessageStatus(t, srv.BaseURL, id, "queued", 3*time.Second)
	}

	// 4. Unlock screen -> FIFO drain -> receipts + stale/late receipt immutability check
	wsA2.sendWeChatReady(t, true, "")
	for i, wantTxt := range msgs {
		env, raw := wsA2.expectType(t, "message", 5*time.Second)
		validateDownlinkEnvelopeRaw(t, raw, []string{})
		if strFrom(env.Data, "content") != wantTxt {
			t.Fatalf("FIFO mismatch #%d: got %q want %q", i, strFrom(env.Data, "content"), wantTxt)
		}
		wsA2.sendDownlinkReceipt(t, env.MessageID, "sent", "")
		waitForMessageStatus(t, srv.BaseURL, qIDs[i], "sent", 5*time.Second)
		// Late failed receipt for already-sent dispatchID must NOT revert sent
		wsA2.sendDownlinkReceipt(t, env.MessageID, "failed", "late failure")
	}
	time.Sleep(100 * time.Millisecond)
	for _, id := range qIDs {
		rec, _ := findMessageInMapList(t, getSummary(t, srv.BaseURL), id)
		if strFrom(rec, "status") != "sent" {
			t.Fatalf("expected sent immutability for %s, got %q", id, strFrom(rec, "status"))
		}
	}

	// 5. inst-B preempts inst-A -> inst-A receives auth_failed(2008)
	wsB := dialT405("inst-B")
	codeA, _, rawA := wsA2.expectAuthFailed(t, 5*time.Second)
	if codeA != 2008 {
		t.Fatalf("expected 2008 on inst-A preemption, got %d (%s)", codeA, string(rawA))
	}
	wsA2.expectClose(t, 5*time.Second)

	// 6. Admin disables license -> inst-B receives auth_failed(2002) and closes
	_, disMap, _ := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/licenses/action", map[string]any{
		"personal_license": "LIC_T405",
		"action":           "disable",
	})
	if !boolFrom(disMap, "success") {
		t.Fatalf("disable license failed: %v", disMap)
	}
	codeB, _, rawB := wsB.expectAuthFailed(t, 5*time.Second)
	if codeB != 2002 {
		t.Fatalf("expected 2002 when license disabled, got %d (%s)", codeB, string(rawB))
	}
	wsB.expectClose(t, 5*time.Second)
}
