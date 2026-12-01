package server_e2e

import (
	"bytes"
	"fmt"
	"net/http"
	"os/exec"
	"strings"
	"sync"
	"testing"
	"time"
)

// ---- Tier 3: Cross-Feature Pairwise Combinations (Server Side) ----

func TestT3_03_DownlinkAtListArrayWithReceipt(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-t303", "wxid_u1")

	code, m := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "998877@chatroom",
		"target_type":      "group",
		"content_type":     "text",
		"content":          "群通知内容",
		"at_list":          nil,
	})
	if code != http.StatusOK {
		t.Fatalf("send group downlink failed: %d %v", code, m)
	}
	msgID := strFrom(m, "message_id")

	env, raw := ws.expectType(t, "message", 5*time.Second)
	validateDownlinkEnvelopeRaw(t, raw, []string{})
	if env.MessageID != msgID {
		t.Fatalf("wire message_id %q != %q", env.MessageID, msgID)
	}
	ws.sendDownlinkReceipt(t, env.MessageID, "sent", "")
	waitForMessageStatus(t, srv.BaseURL, msgID, "sent", 5*time.Second)
}

func TestT3_04_ConcurrentTestSttAndWSDownlinks(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-t304", "wxid_u1")

	// Persist baseline keyless auto config (keep TTS enabled for sample synthesis)
	updateAgentConfig(t, srv.BaseURL, map[string]any{
		"enabled":           false,
		"stt_enabled":       true,
		"stt_provider_mode": "auto",
		"stt_use_main_api":  false,
		"stt_base_url":      "https://api.openai.com/v1",
		"stt_api_key":       "",
	})
	spokenURL, _ := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "并发语音识别测试")

	// Start WS consumer handling 10 downlinks concurrently
	downlinkDone := make(chan error, 1)
	go func() {
		for i := 0; i < 10; i++ {
			env, raw, err := ws.readEnvelope(15 * time.Second)
			if err != nil {
				downlinkDone <- fmt.Errorf("read downlink %d: %w", i, err)
				return
			}
			if env.Type != "message" {
				i--
				continue
			}
			validateDownlinkEnvelopeRaw(t, raw, []string{})
			ws.sendDownlinkReceipt(t, env.MessageID, "sent", "")
		}
		downlinkDone <- nil
	}()

	var wg sync.WaitGroup
	errCh := make(chan error, 20)

	// 5 concurrent test-stt calls
	for i := 0; i < 5; i++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
				"audio_url": spokenURL,
				"config": map[string]any{
					"stt_enabled":       true,
					"stt_provider_mode": "auto",
					"stt_api_key":       "",
				},
			})
			if code != http.StatusOK {
				errCh <- fmt.Errorf("stt %d HTTP %d: %s", idx, code, string(raw))
				return
			}
			if containsHTTP401Error(strFrom(m, "message")) {
				errCh <- fmt.Errorf("stt %d hit HTTP 401: %s", idx, strFrom(m, "message"))
				return
			}
			if !boolFrom(m, "success") {
				errCh <- fmt.Errorf("stt %d failed: %s", idx, string(raw))
			}
		}(i)
	}

	// 10 concurrent downlink dispatches
	msgIDs := make([]string, 10)
	var idMu sync.Mutex
	for i := 0; i < 10; i++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			code, m := postSend(t, srv.BaseURL, map[string]any{
				"personal_license": defaultWeChatLicense,
				"external_id":      fmt.Sprintf("wxid_t304_%d", idx),
				"target_type":      "person",
				"content_type":     "text",
				"content":          fmt.Sprintf("并发下行_%d", idx),
			})
			if code != http.StatusOK {
				errCh <- fmt.Errorf("send %d failed: %d %v", idx, code, m)
				return
			}
			idMu.Lock()
			msgIDs[idx] = strFrom(m, "message_id")
			idMu.Unlock()
		}(i)
	}

	// 5 concurrent config reads
	for i := 0; i < 5; i++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			code, m, raw := httpJSON(t, http.MethodGet, srv.BaseURL+"/admin/api/agent/config", nil)
			if code != http.StatusOK || !boolFrom(m, "success") {
				errCh <- fmt.Errorf("get config %d failed (%d): %s", idx, code, string(raw))
			}
		}(i)
	}

	wg.Wait()
	close(errCh)
	for err := range errCh {
		t.Fatal(err)
	}
	if err := <-downlinkDone; err != nil {
		t.Fatal(err)
	}
	for _, id := range msgIDs {
		waitForMessageStatus(t, srv.BaseURL, id, "sent", 5*time.Second)
	}
}

func TestT3_06_SameInstanceReconnectAndQueuedDrain(t *testing.T) {
	srv := startIsolatedServer(t)
	_, _, _ = httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/config", map[string]any{"enabled": false})

	ws1 := connectDefaultWeChatWS(t, srv, "inst-t306", "wxid_u1")
	ws1.sendWeChatReady(t, false, "切后台")
	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		snap := getSummary(t, srv.BaseURL)
		sessions, _ := snap["sessions"].([]any)
		if len(sessions) == 1 && !boolFrom(sessions[0].(map[string]any), "wechat_ready") {
			break
		}
		time.Sleep(25 * time.Millisecond)
	}

	_, m1 := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wxid_q_1",
		"target_type":      "person",
		"content_type":     "text",
		"content":          "队列消息A",
	})
	_, m2 := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wxid_q_1",
		"target_type":      "person",
		"content_type":     "text",
		"content":          "队列消息B",
	})
	id1, id2 := strFrom(m1, "message_id"), strFrom(m2, "message_id")
	waitForMessageStatus(t, srv.BaseURL, id1, "queued", 3*time.Second)
	waitForMessageStatus(t, srv.BaseURL, id2, "queued", 3*time.Second)

	// Reconnect with same connector_instance_id (no 2008 on ws1)
	ws2 := connectDefaultWeChatWS(t, srv, "inst-t306", "wxid_u1")
	code, _, clean := ws1.expectClose(t, 5*time.Second)
	if !clean || code != 1000 {
		t.Fatalf("expected ws1 clean close 1000, got clean=%v code=%d", clean, code)
	}

	// Queued downlinks drain FIFO immediately upon reconnect (new session starts WeChatReady=true)
	for i, want := range []string{"队列消息A", "队列消息B"} {
		env, raw := ws2.expectType(t, "message", 5*time.Second)
		validateDownlinkEnvelopeRaw(t, raw, []string{})
		if strFrom(env.Data, "content") != want {
			t.Fatalf("drain #%d mismatch: got %q want %q", i, strFrom(env.Data, "content"), want)
		}
		ws2.sendDownlinkReceipt(t, env.MessageID, "sent", "")
	}
	waitForMessageStatus(t, srv.BaseURL, id1, "sent", 5*time.Second)
	waitForMessageStatus(t, srv.BaseURL, id2, "sent", 5*time.Second)

	// Genuine phone self-sent sync after reconnect
	ws2.sendUplinkMessage(t, "up_offline_phone", "wxid_q_1", "person", "text", "离线期间手机发的消息", "user", "wxid_u1", nil)
	_, ackRaw := ws2.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, ackRaw, "message_sent", "up_offline_phone")

	rec, ok := findMessageInMapList(t, getSummary(t, srv.BaseURL), "up_offline_phone")
	if !ok || strFrom(rec, "sender_type") != "user" {
		t.Fatalf("expected genuine self-sent uplink recorded with sender_type=user, got ok=%v rec=%v", ok, rec)
	}
}

func TestT3_07_MediaUploadXSSTraversalAndDownlinkReceipt(t *testing.T) {
	srv := startIsolatedServer(t)
	ws := connectDefaultWeChatWS(t, srv, "inst-t307", "wxid_u1")

	svgBytes := []byte(`<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>`)
	pngBytes := buildMinimalPNG()

	svgCode, svgMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "xss.svg", svgBytes)
	pngCode, pngMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "photo.png", pngBytes)
	if svgCode != http.StatusOK || pngCode != http.StatusOK {
		t.Fatalf("upload failed: svg=%d png=%d", svgCode, pngCode)
	}
	validateUploadResponse(t, svgMap)
	validateUploadResponse(t, pngMap)

	// Security client fetches .svg
	gSvgCode, gSvgHdr, gSvgBody := httpRaw(t, http.MethodGet, strFrom(svgMap, "file_url"), "", nil)
	if gSvgCode != http.StatusOK || !bytes.Equal(gSvgBody, svgBytes) {
		t.Fatalf("GET .svg failed: %d", gSvgCode)
	}
	if gSvgHdr.Get("X-Content-Type-Options") != "nosniff" ||
		gSvgHdr.Get("Content-Type") != "application/octet-stream" ||
		!strings.Contains(strings.ToLower(gSvgHdr.Get("Content-Disposition")), "attachment") {
		t.Fatalf("XSS guard headers missing on .svg: %v", gSvgHdr)
	}

	// Dispatch .png via /admin/api/send
	sCode, sMap := postSend(t, srv.BaseURL, map[string]any{
		"personal_license": defaultWeChatLicense,
		"external_id":      "wxid_media_cust",
		"target_type":      "person",
		"content_type":     "image",
		"content":          strFrom(pngMap, "file_url"),
	})
	if sCode != http.StatusOK {
		t.Fatalf("send image downlink failed: %d %v", sCode, sMap)
	}
	msgID := strFrom(sMap, "message_id")
	env, raw := ws.expectType(t, "message", 5*time.Second)
	validateDownlinkEnvelopeRaw(t, raw, []string{})

	dlCode, _, dlBody := httpRaw(t, http.MethodGet, strFrom(env.Data, "content"), "", nil)
	if dlCode != http.StatusOK || !bytes.Equal(dlBody, pngBytes) {
		t.Fatalf("client failed to download .png downlink: code=%d", dlCode)
	}
	ws.sendDownlinkReceipt(t, env.MessageID, "sent", "")
	waitForMessageStatus(t, srv.BaseURL, msgID, "sent", 5*time.Second)
}

func TestT3_08_UplinkAudioKeylessAutoSttAgentReplyAndReceipt(t *testing.T) {
	srv := startIsolatedServer(t)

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
		"stt_api_key":                "",
		"tts_enabled":                true,
		"tts_provider_mode":          "windows_local",
	})

	_, wavBytes := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "请问多少钱怎么预约")
	upCode, upMap, _ := uploadMultipartFile(t, srv.BaseURL, "file", "cust_q.wav", wavBytes)
	if upCode != http.StatusOK {
		t.Fatalf("upload WAV failed: %d", upCode)
	}

	ws := connectDefaultWeChatWS(t, srv, "inst-t308", "wxid_u1")
	ws.sendUplinkMessage(t, "up_t308", "wxid_c308", "person", "audio", strFrom(upMap, "file_url"), "customer", "wxid_c308", nil)
	_, ackRaw := ws.expectType(t, "message_sent", 5*time.Second)
	validateUplinkAckEnvelopeRaw(t, ackRaw, "message_sent", "up_t308")

	dlEnv, dlRaw := ws.expectType(t, "message", 20*time.Second)
	validateDownlinkEnvelopeRaw(t, dlRaw, []string{})
	if strings.TrimSpace(strFrom(dlEnv.Data, "content")) == "" {
		t.Fatalf("expected non-empty Agent reply content")
	}
	ws.sendDownlinkReceipt(t, dlEnv.MessageID, "sent", "")
	waitForMessageStatus(t, srv.BaseURL, dlEnv.MessageID, "sent", 5*time.Second)

	ov := getOverview(t, srv.BaseURL)
	events, _ := ov["events"].([]any)
	for _, ev := range events {
		em, _ := ev.(map[string]any)
		if containsHTTP401Error(strFrom(em, "summary")) || containsHTTP401Error(strFrom(em, "detail")) {
			t.Fatalf("unexpected HTTP 401 STT error in overview: %v", em)
		}
	}
}

func TestT3_10_TestSttTransientVsPersistedAndOverviewConcurrency(t *testing.T) {
	srv := startIsolatedServer(t)

	// Persist windows_local (preserving all other defaults)
	updateAgentConfig(t, srv.BaseURL, map[string]any{
		"stt_enabled":       true,
		"stt_provider_mode": "windows_local",
		"stt_api_key":       "",
	})
	spokenURL, _ := synthesizeSpokenWAVViaServer(t, srv.BaseURL, "持久化隔离测试")

	var wg sync.WaitGroup
	errCh := make(chan error, 10)

	// Run transient test-stt with openai_api empty key
	wg.Add(1)
	go func() {
		defer wg.Done()
		code, m, raw := httpJSON(t, http.MethodPost, srv.BaseURL+"/admin/api/agent/test-stt", map[string]any{
			"audio_url": spokenURL,
			"config": map[string]any{
				"stt_enabled":       true,
				"stt_provider_mode": "openai_api",
				"stt_api_key":       "",
			},
		})
		if code != http.StatusOK {
			errCh <- fmt.Errorf("expected HTTP 200, got %d: %s", code, string(raw))
			return
		}
		if boolFrom(m, "success") {
			errCh <- fmt.Errorf("expected openai_api empty key to fail, got %s", string(raw))
			return
		}
		if containsHTTP401Error(strFrom(m, "message")) {
			errCh <- fmt.Errorf("openai_api empty key MUST NOT return HTTP 401: %s", strFrom(m, "message"))
		}
	}()

	// Concurrently hit /admin/api/overview
	for i := 0; i < 5; i++ {
		wg.Add(1)
		go func(idx int) {
			defer wg.Done()
			_ = getOverview(t, srv.BaseURL)
		}(i)
	}
	wg.Wait()
	close(errCh)
	for err := range errCh {
		t.Fatal(err)
	}

	// Verify persisted config stayed windows_local
	_, gMap, _ := httpJSON(t, http.MethodGet, srv.BaseURL+"/admin/api/agent/config", nil)
	cfg, _ := gMap["config"].(map[string]any)
	if strFrom(cfg, "stt_provider_mode") != "windows_local" {
		t.Fatalf("persisted stt_provider_mode mutated to %q", strFrom(cfg, "stt_provider_mode"))
	}

	// Check git status on private docs
	cmd := exec.Command("git", "status", "--porcelain", "--", "doc/接口文档.md", "doc/智美AI微信连接器_开发现状与任务说明.md", "doc/需求介绍.png")
	cmd.Dir = repoRootDir
	out, err := cmd.CombinedOutput()
	if err != nil {
		t.Fatalf("git status failed: %v", err)
	}
	for _, line := range strings.Split(strings.ReplaceAll(string(out), "\r\n", "\n"), "\n") {
		if strings.TrimSpace(line) != "" && !strings.HasPrefix(line, "?? ") {
			t.Fatalf("private doc modified/staged: %q", line)
		}
	}
}
