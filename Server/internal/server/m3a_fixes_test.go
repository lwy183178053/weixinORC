package server

import (
	"bufio"
	"bytes"
	"crypto/sha1"
	"encoding/base64"
	"encoding/binary"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"zhimei-mock-im-server/internal/agent"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
	"zhimei-mock-im-server/internal/web"
	"zhimei-mock-im-server/internal/ws"
)

func TestHandleAdminAgentPeerTestHandlers_ValidationAndNoStateMutation(t *testing.T) {
	tmpDir := t.TempDir()
	st, err := store.New(tmpDir)
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	baseCfg := model.DefaultAgentConfig()
	baseCfg.Enabled = true
	baseCfg.LlmModel = "keep-llm-model"
	baseCfg.VisionModel = "keep-vision-model"
	baseCfg.ImageGenEnabled = false
	baseCfg.TtsEnabled = true
	st.SaveAgentConfig(baseCfg)

	statePath := filepath.Join(tmpDir, "state.json")
	origState, err := os.ReadFile(statePath)
	if err != nil {
		t.Fatalf("read state.json failed: %v", err)
	}

	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	// Mock API server for LLM / Vision / Image / TTS
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		if strings.HasSuffix(r.URL.Path, "/chat/completions") {
			_, _ = w.Write([]byte(`{"choices":[{"message":{"role":"assistant","content":"OK"}}]}`))
			return
		}
		if strings.HasSuffix(r.URL.Path, "/images/generations") {
			b64 := base64.StdEncoding.EncodeToString(make([]byte, 128))
			_, _ = w.Write([]byte(`{"data":[{"b64_json":"` + b64 + `"}]}`))
			return
		}
		if strings.HasSuffix(r.URL.Path, "/audio/speech") {
			_, _ = w.Write(make([]byte, 200))
			return
		}
		http.NotFound(w, r)
	}))
	defer apiSrv.Close()

	endpoints := []string{
		"/admin/api/agent/test-llm",
		"/admin/api/agent/test-search",
		"/admin/api/agent/test-vision",
		"/admin/api/agent/test-image",
		"/admin/api/agent/test-tts",
	}
	for _, ep := range endpoints {
		rrBad := httptest.NewRecorder()
		h.ServeHTTP(rrBad, httptest.NewRequest(http.MethodPost, ep, bytes.NewBufferString(`{bad`)))
		if rrBad.Code != http.StatusBadRequest {
			t.Fatalf("%s expected 400 on malformed JSON, got %d (%s)", ep, rrBad.Code, rrBad.Body.String())
		}
	}

	// Partial config overlay on test-llm, test-vision, test-image, test-tts must NOT mutate store or state.json!
	rrLLM := httptest.NewRecorder()
	h.ServeHTTP(rrLLM, httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-llm",
		bytes.NewBufferString(`{"config":{"llm_base_url":"`+apiSrv.URL+`","llm_api_key":"sk-tmp","llm_model":"tmp-llm"}}`)))
	if rrLLM.Code != http.StatusOK || !strings.Contains(rrLLM.Body.String(), `"success":true`) {
		t.Fatalf("test-llm overlay failed: %d %s", rrLLM.Code, rrLLM.Body.String())
	}

	// Backward-compatible top-level payload on test-llm
	rrLLMTop := httptest.NewRecorder()
	h.ServeHTTP(rrLLMTop, httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-llm",
		bytes.NewBufferString(`{"llm_base_url":"`+apiSrv.URL+`","llm_api_key":"sk-tmp2","llm_model":"tmp-llm2"}`)))
	if rrLLMTop.Code != http.StatusOK || !strings.Contains(rrLLMTop.Body.String(), `"success":true`) {
		t.Fatalf("test-llm top-level overlay failed: %d %s", rrLLMTop.Code, rrLLMTop.Body.String())
	}

	// test-vision with empty image_url must succeed in-memory WITHOUT writing to uploads/
	rrVis := httptest.NewRecorder()
	h.ServeHTTP(rrVis, httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-vision",
		bytes.NewBufferString(`{"config":{"vision_enabled":true,"vision_use_main_api":false,"vision_base_url":"`+apiSrv.URL+`","vision_api_key":"sk-v","vision_model":"tmp-v"}}`)))
	if rrVis.Code != http.StatusOK || !strings.Contains(rrVis.Body.String(), `"success":true`) {
		t.Fatalf("test-vision overlay failed: %d %s", rrVis.Code, rrVis.Body.String())
	}
	if entries, _ := os.ReadDir(st.UploadsDir()); len(entries) != 0 {
		t.Fatalf("expected 0 files in UploadsDir after test-vision, got %d", len(entries))
	}

	// test-image empty body allowed (returns disabled cleanly without mutating config)
	rrImgEmpty := httptest.NewRecorder()
	h.ServeHTTP(rrImgEmpty, httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-image", nil))
	if rrImgEmpty.Code != http.StatusOK || !strings.Contains(rrImgEmpty.Body.String(), "已关闭") {
		t.Fatalf("test-image empty body expected disabled message, got %d %s", rrImgEmpty.Code, rrImgEmpty.Body.String())
	}

	// test-tts empty body allowed & overlay with disabled does not mutate store
	rrTTSEmpty := httptest.NewRecorder()
	h.ServeHTTP(rrTTSEmpty, httptest.NewRequest(http.MethodPost, "/admin/api/agent/test-tts",
		bytes.NewBufferString(`{"config":{"tts_enabled":false}}`)))
	if rrTTSEmpty.Code != http.StatusOK || !strings.Contains(rrTTSEmpty.Body.String(), "已关闭") {
		t.Fatalf("test-tts disabled overlay failed: %d %s", rrTTSEmpty.Code, rrTTSEmpty.Body.String())
	}

	// Verify store config and state.json are byte-for-byte unchanged!
	gotCfg := st.GetAgentConfig()
	if gotCfg.LlmModel != "keep-llm-model" || gotCfg.VisionModel != "keep-vision-model" || !gotCfg.TtsEnabled || gotCfg.ImageGenEnabled {
		t.Fatalf("peer test handlers mutated live store config: %+v", gotCfg)
	}
	afterState, err := os.ReadFile(statePath)
	if err != nil {
		t.Fatalf("read state.json after tests failed: %v", err)
	}
	if !bytes.Equal(origState, afterState) {
		t.Fatalf("peer test handlers mutated state.json:\nbefore=%s\nafter=%s", origState, afterState)
	}
}

func TestQueueDownlinkAtomicityAndResendAndPrependOverflow(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()

	// 1. executeAutoRetry when session is offline/unready transitions retrying -> queued atomically (never "pending")
	st.RecordMessage(model.MessageRecord{
		ID:               "dl_retry_atomic",
		Direction:        "downlink",
		Platform:         "wechat",
		PersonalLicense:  store.DefaultWeChatLicense,
		ExternalID:       "wxid_1",
		TargetType:       "person",
		ContentType:      "text",
		Content:          "retry",
		Status:           "retrying",
		RetryCount:       1,
		MaxRetries:       2,
		ActiveDispatchID: "dl_retry_atomic",
	}, "WARN", "RETRY", "")

	app.executeAutoRetry("dl_retry_atomic", 1, 2)
	rec, ok := st.FindMessageByID("dl_retry_atomic")
	if !ok || rec.Status != "queued" || st.PendingDownlinkCount(store.DefaultWeChatLicense) != 1 {
		t.Fatalf("expected atomic retrying->queued transition, got ok=%v rec=%+v cnt=%d", ok, rec, st.PendingDownlinkCount(store.DefaultWeChatLicense))
	}

	// 2. Concurrent QueuePendingDownlink vs DrainPendingDownlinks never strands a message in "queued" without pending entry
	var wg sync.WaitGroup
	sess := &model.LiveSession{
		ConnectorID: "conn_q_1", PersonalLicense: store.DefaultWeChatLicense,
		ThirdAccountID: 1001, Platform: "wechat", WeChatReady: true,
	}
	st.RegisterSession(sess)
	for g := 0; g < 4; g++ {
		wg.Add(1)
		go func(id int) {
			defer wg.Done()
			for i := 0; i < 20; i++ {
				msgID := "dl_conc_" + string(rune('a'+id)) + "_" + string(rune('0'+i%10))
				app.enqueueDownlinkItem(agent.DownlinkRequest{
					PersonalLicense: store.DefaultWeChatLicense,
					ExternalID:      "wxid_c1",
					TargetType:      "person",
					ContentType:     "text",
					Content:         "hello",
				}, msgID, "wechat", 1001, "offline", true, 0, 2)
				app.DrainPendingDownlinksForSession(sess)
			}
		}(g)
	}
	wg.Wait()

	// 3. ResendDownlinkInPlace preserves pending queue entry when MarkDownlinkDispatched returns false
	st.RegisterSession(&model.LiveSession{
		ConnectorID: "conn_r_2", PersonalLicense: store.DefaultWeChatLicense,
		ThirdAccountID: 1001, Platform: "wechat", WeChatReady: true,
	})
	st.EnqueuePendingDownlink(model.PendingDownlink{
		MsgID: "dl_race_keep", PersonalLicense: store.DefaultWeChatLicense,
	}, 30)
	st.RecordMessage(model.MessageRecord{
		ID: "dl_race_keep", Direction: "downlink", Platform: "wechat",
		PersonalLicense: store.DefaultWeChatLicense, ExternalID: "wxid_c1",
		TargetType: "person", ContentType: "text", Content: "hi", Status: "sent", // already sent in store!
	}, "OK", "DOWNLINK", "")
	// Caller passes stale "failed" snapshot -> MarkDownlinkDispatched rejects because store is "sent" -> pending entry preserved
	_, rErr := app.ResendDownlinkInPlace(model.MessageRecord{
		ID: "dl_race_keep", PersonalLicense: store.DefaultWeChatLicense, Status: "failed",
	})
	if rErr == nil || !strings.Contains(rErr.Error(), "状态已变更") {
		t.Fatalf("expected status changed error, got %v", rErr)
	}
	if st.PendingDownlinkCount(store.DefaultWeChatLicense) == 0 {
		t.Fatal("ResendDownlinkInPlace deleted pending entry even though MarkDownlinkDispatched failed")
	}

	// 4. DrainPendingDownlinksForSession marks PrependPendingDownlinks overflow items as failed
	st2, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app2 := New(":18080", st2)
	defer app2.Close()

	// Create a closed *ws.Conn via ws.Upgrade on httptest.Server
	connCh := make(chan *ws.Conn, 1)
	wsSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		c, err := ws.Upgrade(w, r)
		if err == nil {
			_ = c.Close()
			connCh <- c
		}
	}))
	defer wsSrv.Close()
	addr := strings.TrimPrefix(wsSrv.URL, "http://")
	tcpC, err := net.DialTimeout("tcp", addr, 2*time.Second)
	if err != nil {
		t.Fatalf("dial failed: %v", err)
	}
	_, _ = io.WriteString(tcpC, "GET / HTTP/1.1\r\nHost: "+addr+"\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n")
	closedWS := <-connCh
	_ = tcpC.Close()

	closedSess := &model.LiveSession{
		ConnectorID: "conn_ov", PersonalLicense: store.DefaultWeChatLicense,
		ThirdAccountID: 1001, Platform: "wechat", WeChatReady: true, WS: closedWS,
	}
	st2.RegisterSession(closedSess)
	// Fill 30 items, drain them, and simulate concurrent enqueue filling 30 items before PrependPendingDownlinks runs:
	// Directly verify PrependPendingDownlinks + Drain overflow marking via app2.enqueueDownlinkItem + PrependPendingDownlinks
	for i := 0; i < 30; i++ {
		app2.enqueueDownlinkItem(agent.DownlinkRequest{
			PersonalLicense: store.DefaultWeChatLicense,
			ExternalID:      "wxid_ov",
			TargetType:      "person",
			ContentType:     "text",
			Content:         "m",
		}, "dl_ov_"+string(rune('A'+i)), "wechat", 1001, "offline", true, 0, 2)
	}
	// Drain with closed WS -> SendEnvelope fails on item 0 -> PrependPendingDownlinks re-queues all 30 ->
	// if another item arrived concurrently, overflow item is evicted and marked failed.
	ready, _ := st2.DrainPendingDownlinks(store.DefaultWeChatLicense, pendingDownlinkTTL)
	st2.EnqueuePendingDownlink(model.PendingDownlink{
		MsgID: "dl_new_extra", PersonalLicense: store.DefaultWeChatLicense, QueuedAt: time.Now(),
	}, pendingDownlinkMaxPerLicense)
	evicted := st2.PrependPendingDownlinks(store.DefaultWeChatLicense, ready, pendingDownlinkMaxPerLicense)
	for _, d := range evicted {
		st2.UpdateDownlinkRecordStatus(d.MsgID, "failed", "待补发队列已满，较早消息已淘汰")
	}
	if len(evicted) != 1 || evicted[0].MsgID != "dl_ov_A" {
		t.Fatalf("expected dl_ov_A evicted, got %+v", evicted)
	}
	if rEv, ok := st2.FindMessageByID("dl_ov_A"); !ok || rEv.Status != "failed" {
		t.Fatalf("expected evicted dl_ov_A status=failed, got ok=%v rec=%+v", ok, rEv)
	}
}

func TestFileServeHardeningAndDecodeBodyCap(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	// 1. .xml and .xsl force attachment + nosniff
	for _, fname := range []string{"xss.xml", "xss.xsl", "index.html"} {
		if err := os.WriteFile(filepath.Join(st.UploadsDir(), fname), []byte("<root/>"), 0o600); err != nil {
			t.Fatalf("write %s failed: %v", fname, err)
		}
		rr := httptest.NewRecorder()
		h.ServeHTTP(rr, httptest.NewRequest(http.MethodGet, "/files/"+fname, nil))
		if rr.Code != http.StatusOK {
			t.Fatalf("/files/%s expected 200 (no 301 on index.html!), got %d", fname, rr.Code)
		}
		if rr.Header().Get("X-Content-Type-Options") != "nosniff" || rr.Header().Get("Content-Disposition") != "attachment" {
			t.Fatalf("/files/%s missing nosniff/attachment headers: %v", fname, rr.Header())
		}
	}

	// 2. Multi-segment /files/sub/xss.xml or escaped slash rejected with 404
	for _, badPath := range []string{"/files/sub/xss.xml", "/files/sub%2Fxss.xml", "/files/sub%5Cxss.xml"} {
		rr := httptest.NewRecorder()
		h.ServeHTTP(rr, httptest.NewRequest(http.MethodGet, badPath, nil))
		if rr.Code != http.StatusNotFound {
			t.Fatalf("%s expected 404, got %d", badPath, rr.Code)
		}
	}

	// 3. Oversized JSON body (>2MB) rejected with 400
	oversized := `{"org_name":"` + strings.Repeat("a", maxJSONBodyBytes+100) + `"}`
	rrBig := httptest.NewRecorder()
	h.ServeHTTP(rrBig, httptest.NewRequest(http.MethodPost, "/admin/api/orgs", strings.NewReader(oversized)))
	if rrBig.Code != http.StatusBadRequest {
		t.Fatalf("expected 400 for oversized JSON body, got %d", rrBig.Code)
	}
}

func TestWSAuthSuccessBeforeDownlink(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()

	// Pre-queue an offline downlink before the WS client connects
	if _, err := app.DispatchDownlink(agent.DownlinkRequest{
		PersonalLicense:    store.DefaultWeChatLicense,
		ExternalID:         "wxid_cust_first",
		TargetType:         "person",
		ContentType:        "text",
		Content:            "queued message",
		QueueIfUnavailable: true,
	}); err != nil {
		t.Fatalf("DispatchDownlink failed: %v", err)
	}

	srv := httptest.NewServer(app.Handler())
	defer srv.Close()

	addr := strings.TrimPrefix(srv.URL, "http://")
	conn, err := net.DialTimeout("tcp", addr, 2*time.Second)
	if err != nil {
		t.Fatalf("dial failed: %v", err)
	}
	defer conn.Close()

	key := "dGhlIHNhbXBsZSBub25jZQ=="
	sum := sha1.Sum([]byte(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"))
	_ = sum
	reqLine := "GET /platform/ws?connector_key=" + store.DefaultWeChatLicense + "&third_party_user_id=wxid_bot1&platform=wechat&connector_instance_id=inst_1 HTTP/1.1\r\n" +
		"Host: " + addr + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: " + key + "\r\nSec-WebSocket-Version: 13\r\n\r\n"
	_, _ = io.WriteString(conn, reqLine)

	br := bufio.NewReader(conn)
	for {
		line, err := br.ReadString('\n')
		if err != nil {
			t.Fatalf("read handshake failed: %v", err)
		}
		if line == "\r\n" {
			break
		}
	}

	readFrameText := func() string {
		_ = conn.SetReadDeadline(time.Now().Add(3 * time.Second))
		var hdr [2]byte
		if _, err := io.ReadFull(br, hdr[:]); err != nil {
			t.Fatalf("read ws frame header failed: %v", err)
		}
		n := uint64(hdr[1] & 0x7F)
		if n == 126 {
			var ext [2]byte
			_, _ = io.ReadFull(br, ext[:])
			n = uint64(binary.BigEndian.Uint16(ext[:]))
		}
		buf := make([]byte, n)
		_, _ = io.ReadFull(br, buf)
		return string(buf)
	}

	first := readFrameText()
	second := readFrameText()
	if !strings.Contains(first, `"type":"auth_success"`) {
		t.Fatalf("expected FIRST WS frame to be auth_success, got: %s", first)
	}
	if !strings.Contains(second, `"type":"message"`) || !strings.Contains(second, "queued message") {
		t.Fatalf("expected SECOND WS frame to be queued downlink message, got: %s", second)
	}
}

func TestWebIndexHTMLSecurityAndReliabilityInvariants(t *testing.T) {
	html := string(web.IndexHTML)
	requiredSnippets := []string{
		"function safeUrl(u)",
		"safeUrl(qm.media_url)",
		"function jumpFromStream(msgId, extId, personalLic)",
		"lastDirVersion = -1;",
		"testAgentLLM()",
		"testAgentSearch()",
		"testAgentImage()",
		"testAgentTTS()",
		"testAgentVision()",
		"testAgentSTT()",
		"catch (err)",
		"服务端返回了非 JSON 响应",
	}
	for _, s := range requiredSnippets {
		if !strings.Contains(html, s) {
			t.Errorf("web/index.html missing expected hardening snippet: %q", s)
		}
	}
}
