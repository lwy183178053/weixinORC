package agent

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

func TestAgentHandleUplinkSessionSnapshotAndBurstConcurrency(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}

	var downs atomic.Int32
	svc := NewService(st, nil, func(req DownlinkRequest) (string, error) {
		downs.Add(1)
		return "dl_ok", nil
	})
	defer svc.Close()

	cfg := model.DefaultAgentConfig()
	cfg.Enabled = true
	cfg.GroupRequireMention = true
	cfg.BurstMergeMs = 20
	cfg.CooldownSeconds = 0
	cfg.MockReplyWhenNoAPIKey = true
	st.SaveAgentConfig(cfg)

	sess := &model.LiveSession{
		ConnectorID:     "conn_race_1",
		OrgLicense:      store.DefaultOrgLicense,
		PersonalLicense: store.DefaultWeChatLicense,
		ThirdAccountID:  1001,
		Platform:        "wechat",
		UserID:          "wxid_bot",
		DisplayName:     "小助手",
		WeChatReady:     true,
	}
	st.RegisterSession(sess)

	var wg sync.WaitGroup
	wg.Add(1)
	go func() {
		defer wg.Done()
		for i := 0; i < 60; i++ {
			st.TouchHeartbeat(sess)
			st.UpdateSessionReady(sess, i%2 == 0, "reason")
			st.UpdateSessionProfile(sess, "小助手", "https://example.com/a.jpg")
		}
	}()

	for g := 0; g < 3; g++ {
		wg.Add(1)
		go func(id int) {
			defer wg.Done()
			for i := 0; i < 20; i++ {
				msg := model.MessageRecord{
					ID:               "up_" + string(rune('a'+id)) + "_" + string(rune('0'+i%10)),
					Direction:        "uplink",
					Platform:         "wechat",
					PersonalLicense:  store.DefaultWeChatLicense,
					ThirdAccountID:   1001,
					ExternalID:       "room_race@chatroom",
					TargetType:       "group",
					ContentType:      "text",
					Content:          "@小助手 测试并发",
					SenderType:       "customer",
					SenderExternalID: "wxid_u_" + string(rune('a'+id)),
					Status:           "received",
					Timestamp:        store.NowISO(),
				}
				st.RecordMessage(msg, "OK", "UPLINK", "")
				svc.HandleUplinkMessage(sess, msg)
			}
		}(g)
	}
	wg.Wait()
	time.Sleep(80 * time.Millisecond)
	if downs.Load() == 0 {
		t.Fatal("expected at least 1 downlink reply from concurrent bursts")
	}
}

func TestBurstMergeTextThenImageRetainsImageForVision(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	imgName := "f_burst_img.png"
	if err := os.WriteFile(filepath.Join(st.UploadsDir(), imgName), media.BuildSamplePNG(), 0o644); err != nil {
		t.Fatalf("write sample png failed: %v", err)
	}

	var sawVisionCall atomic.Bool
	var sawImageDescInLLM atomic.Bool
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var body map[string]any
		_ = json.NewDecoder(r.Body).Decode(&body)
		raw, _ := json.Marshal(body)
		s := string(raw)
		w.Header().Set("Content-Type", "application/json")
		if strings.Contains(s, "image_url") {
			sawVisionCall.Store(true)
			_, _ = w.Write([]byte(`{"choices":[{"message":{"role":"assistant","content":"绿底白环测试图案"}}]}`))
			return
		}
		if strings.Contains(s, "绿底白环测试图案") {
			sawImageDescInLLM.Store(true)
		}
		_, _ = w.Write([]byte(`{"choices":[{"message":{"role":"assistant","content":"已看到您发的图片"}}]}`))
	}))
	defer apiSrv.Close()

	doneCh := make(chan DownlinkRequest, 2)
	svc := NewService(st, nil, func(req DownlinkRequest) (string, error) {
		doneCh <- req
		return "dl_1", nil
	})
	defer svc.Close()

	cfg := model.DefaultAgentConfig()
	cfg.Enabled = true
	cfg.LlmEnabled = true
	cfg.LlmBaseURL = apiSrv.URL
	cfg.LlmAPIKey = "sk-llm"
	cfg.LlmModel = "deepseek-chat"
	cfg.VisionEnabled = true
	cfg.VisionUseMainAPI = false
	cfg.VisionBaseURL = apiSrv.URL
	cfg.VisionAPIKey = "sk-vis"
	cfg.VisionModel = "qwen-vl"
	cfg.BurstMergeMs = 120
	cfg.CooldownSeconds = 0
	st.SaveAgentConfig(cfg)

	sess := &model.LiveSession{
		ConnectorID:     "conn_bi_1",
		PersonalLicense: store.DefaultWeChatLicense,
		ThirdAccountID:  1001,
		Platform:        "wechat",
		UserID:          "wxid_bot",
	}
	st.RegisterSession(sess)

	// Send text FIRST, then image 20ms later (the exact [text, image] burst case!)
	mText := model.MessageRecord{
		ID: "up_bi_1", Direction: "uplink", Platform: "wechat", PersonalLicense: store.DefaultWeChatLicense,
		ExternalID: "wxid_c1", TargetType: "person", ContentType: "text", Content: "请帮我看下这张图",
		SenderType: "customer", Status: "received", Timestamp: store.NowISO(),
	}
	mImg := model.MessageRecord{
		ID: "up_bi_2", Direction: "uplink", Platform: "wechat", PersonalLicense: store.DefaultWeChatLicense,
		ExternalID: "wxid_c1", TargetType: "person", ContentType: "image",
		Content: "http://127.0.0.1:18080/files/" + imgName, SenderType: "customer", Status: "received", Timestamp: store.NowISO(),
	}
	st.RecordMessage(mText, "OK", "UPLINK", "")
	svc.HandleUplinkMessage(sess, mText)
	time.Sleep(20 * time.Millisecond)
	st.RecordMessage(mImg, "OK", "UPLINK", "")
	svc.HandleUplinkMessage(sess, mImg)

	select {
	case <-doneCh:
	case <-time.After(4 * time.Second):
		t.Fatal("timed out waiting for [text, image] burst reply")
	}
	if !sawVisionCall.Load() || !sawImageDescInLLM.Load() {
		t.Fatalf("expected Vision & LLM to receive burst image, sawVision=%v sawDesc=%v", sawVisionCall.Load(), sawImageDescInLLM.Load())
	}
}

func TestAgentBurstTimerRescheduleNoPrematureFlush(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	var downs atomic.Int32
	svc := NewService(st, nil, func(req DownlinkRequest) (string, error) {
		downs.Add(1)
		return "dl", nil
	})
	defer svc.Close()

	cfg := model.DefaultAgentConfig()
	cfg.Enabled = true
	cfg.BurstMergeMs = 150
	st.SaveAgentConfig(cfg)

	sess := model.LiveSession{PersonalLicense: store.DefaultWeChatLicense, Platform: "wechat"}
	batch := &burstBatch{
		key:       "k",
		sess:      sess,
		msgs:      []model.MessageRecord{{ID: "m1", ContentType: "text", Content: "hi", SenderType: "customer"}},
		startedAt: time.Now(),
		updatedAt: time.Now(),
		timerGen:  2, // simulated rescheduled generation
	}
	svc.mu.Lock()
	svc.burstPending["k"] = batch
	svc.mu.Unlock()

	// Stale generation 1 callback arrives while timerGen is 2 -> MUST NOT flush!
	svc.flushBurstBatch("k", batch, 1)
	if downs.Load() != 0 {
		t.Fatalf("stale timer generation flushed batch prematurely: downs=%d", downs.Load())
	}
	svc.mu.Lock()
	_, stillPending := svc.burstPending["k"]
	svc.mu.Unlock()
	if !stillPending {
		t.Fatal("expected batch to remain pending after stale timer generation")
	}

	// Matching generation 2 callback flushes cleanly
	svc.flushBurstBatch("k", batch, 2)
	if downs.Load() != 1 {
		t.Fatalf("expected matching timer generation to flush once, got %d", downs.Load())
	}
}

func TestAgentServiceCloseAndScopedEmptyRidRecall(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	var downs atomic.Int32
	svc := NewService(st, nil, func(req DownlinkRequest) (string, error) {
		downs.Add(1)
		return "dl", nil
	})

	cfg := model.DefaultAgentConfig()
	cfg.Enabled = true
	cfg.BurstMergeMs = 120
	cfg.GroupRequireMention = false
	st.SaveAgentConfig(cfg)

	sess := &model.LiveSession{
		ConnectorID: "conn_rc", PersonalLicense: store.DefaultWeChatLicense,
		Platform: "wechat", UserID: "wxid_bot",
	}
	st.RegisterSession(sess)

	// Two distinct senders in same group chat: sender A first, sender B second
	mA := model.MessageRecord{
		ID: "up_A", Direction: "uplink", Platform: "wechat", PersonalLicense: store.DefaultWeChatLicense,
		ExternalID: "room_g@chatroom", TargetType: "group", ContentType: "text", Content: "A的消息",
		SenderType: "customer", SenderExternalID: "wxid_A", Status: "received",
	}
	mB := model.MessageRecord{
		ID: "up_B", Direction: "uplink", Platform: "wechat", PersonalLicense: store.DefaultWeChatLicense,
		ExternalID: "room_g@chatroom", TargetType: "group", ContentType: "text", Content: "B的消息",
		SenderType: "customer", SenderExternalID: "wxid_B", Status: "received",
	}
	st.RecordMessage(mA, "OK", "UPLINK", "")
	svc.HandleUplinkMessage(sess, mA)
	time.Sleep(15 * time.Millisecond)
	st.RecordMessage(mB, "OK", "UPLINK", "")
	svc.HandleUplinkMessage(sess, mB)

	// Empty-rid recall must only strip the latest sender's batch (B), NOT A's batch!
	svc.NotifyMessageRecalled("wechat", store.DefaultWeChatLicense, "room_g@chatroom", "")
	time.Sleep(200 * time.Millisecond)
	if downs.Load() != 1 {
		t.Fatalf("expected exactly 1 reply (sender A preserved when empty-rid recall stripped sender B), got %d", downs.Load())
	}

	// Service.Close stops pending bursts before they fire
	svc2 := NewService(st, nil, func(req DownlinkRequest) (string, error) {
		downs.Add(1)
		return "dl2", nil
	})
	mC := model.MessageRecord{
		ID: "up_C", Direction: "uplink", Platform: "wechat", PersonalLicense: store.DefaultWeChatLicense,
		ExternalID: "wxid_c", TargetType: "person", ContentType: "text", Content: "关闭前取消",
		SenderType: "customer", Status: "received",
	}
	svc2.HandleUplinkMessage(sess, mC)
	svc2.Close()
	time.Sleep(180 * time.Millisecond)
	if downs.Load() != 1 {
		t.Fatalf("expected Service.Close to prevent pending burst from firing, got %d", downs.Load())
	}
}

func TestAgentVisionBytesTTSHardeningAndURLSchemeGuards(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	var savedFiles atomic.Int32
	svc := NewService(st, func(origName string, data []byte) (*model.UploadedFileRecord, error) {
		savedFiles.Add(1)
		return &model.UploadedFileRecord{FileID: "f_tts.mp3", FileURL: "http://127.0.0.1:18080/files/f_tts.mp3"}, nil
	}, nil)
	defer svc.Close()

	// 1. DescribeImageBytes works in-memory with zero uploads/ files
	visSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"choices":[{"message":{"role":"assistant","content":"内存图片测试成功"}}]}`))
	}))
	defer visSrv.Close()

	cfg := model.DefaultAgentConfig()
	cfg.VisionEnabled = true
	cfg.VisionUseMainAPI = false
	cfg.VisionBaseURL = visSrv.URL
	cfg.VisionAPIKey = "sk-vis"
	cfg.VisionModel = "gpt-4o-mini"

	desc, mdl, err := svc.DescribeImageBytes(context.Background(), cfg, media.BuildSamplePNG(), "image/png", "test")
	if err != nil || desc != "内存图片测试成功" || mdl != "gpt-4o-mini" {
		t.Fatalf("DescribeImageBytes failed: desc=%q mdl=%q err=%v", desc, mdl, err)
	}
	if entries, _ := os.ReadDir(st.UploadsDir()); len(entries) != 0 {
		t.Fatalf("expected 0 files in UploadsDir after DescribeImageBytes, got %d", len(entries))
	}

	// 2. Disabled guards on SynthesizeVoice and GenerateImage
	cfgOff := model.DefaultAgentConfig()
	cfgOff.TtsEnabled = false
	cfgOff.ImageGenEnabled = false
	if _, _, err := svc.SynthesizeVoice(context.Background(), cfgOff, "hello"); err == nil || !strings.Contains(err.Error(), "已关闭") {
		t.Fatalf("expected TTS disabled error, got %v", err)
	}
	if _, _, err := svc.GenerateImage(context.Background(), cfgOff, "cat"); err == nil || !strings.Contains(err.Error(), "已关闭") {
		t.Fatalf("expected ImageGen disabled error, got %v", err)
	}

	// 3. OpenAI TTS HTTP 422 wav -> mp3 fallback
	var ttsFormats []string
	ttsSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var body map[string]any
		_ = json.NewDecoder(r.Body).Decode(&body)
		f, _ := body["response_format"].(string)
		ttsFormats = append(ttsFormats, f)
		if f == "wav" {
			w.WriteHeader(http.StatusUnprocessableEntity)
			_, _ = w.Write([]byte(`{"error":{"message":"wav unsupported"}}`))
			return
		}
		_, _ = w.Write(make([]byte, 200))
	}))
	defer ttsSrv.Close()

	ttsCfg := model.DefaultAgentConfig()
	ttsCfg.TtsEnabled = true
	ttsCfg.TtsProviderMode = "openai_api"
	ttsCfg.TtsUseMainAPI = false
	ttsCfg.TtsBaseURL = ttsSrv.URL
	ttsCfg.TtsAPIKey = "sk-tts"
	ttsCfg.TtsModel = "tts-1"
	if rec, _, err := svc.SynthesizeVoice(context.Background(), ttsCfg, "你好"); err != nil || rec == nil {
		t.Fatalf("expected 422 wav->mp3 fallback to succeed, got rec=%v err=%v", rec, err)
	}
	if len(ttsFormats) != 2 || ttsFormats[0] != "wav" || ttsFormats[1] != "mp3" {
		t.Fatalf("expected [wav, mp3] attempts, got %v", ttsFormats)
	}

	// 4. URL scheme validation rejects file:// / ftp:// in LLM, Vision, Image, TTS
	badSchemeCfg := model.DefaultAgentConfig()
	badSchemeCfg.LlmEnabled = true
	badSchemeCfg.LlmBaseURL = "ftp://example.com/v1"
	badSchemeCfg.LlmAPIKey = "sk-x"
	badSchemeCfg.VisionEnabled = true
	badSchemeCfg.VisionUseMainAPI = false
	badSchemeCfg.VisionBaseURL = "file:///etc/passwd"
	badSchemeCfg.VisionAPIKey = "sk-x"
	badSchemeCfg.ImageGenEnabled = true
	badSchemeCfg.ImageGenUseMainAPI = false
	badSchemeCfg.ImageGenBaseURL = "javascript:alert(1)"
	badSchemeCfg.ImageGenAPIKey = "sk-x"
	badSchemeCfg.TtsEnabled = true
	badSchemeCfg.TtsProviderMode = "openai_api"
	badSchemeCfg.TtsUseMainAPI = false
	badSchemeCfg.TtsBaseURL = "ftp://example.com"
	badSchemeCfg.TtsAPIKey = "sk-x"

	if _, err := svc.callChatCompletion(context.Background(), badSchemeCfg, "s", "u", 64); err == nil || !strings.Contains(err.Error(), "协议") {
		t.Fatalf("expected LLM scheme validation error, got %v", err)
	}
	if _, _, err := svc.DescribeImageBytes(context.Background(), badSchemeCfg, media.BuildSamplePNG(), "image/png", "q"); err == nil || !strings.Contains(err.Error(), "协议") {
		t.Fatalf("expected Vision scheme validation error, got %v", err)
	}
	if _, _, err := svc.GenerateImage(context.Background(), badSchemeCfg, "cat"); err == nil || !strings.Contains(err.Error(), "协议") {
		t.Fatalf("expected Image scheme validation error, got %v", err)
	}
	if _, _, err := svc.SynthesizeVoice(context.Background(), badSchemeCfg, "hi"); err == nil || !strings.Contains(err.Error(), "协议") {
		t.Fatalf("expected TTS scheme validation error, got %v", err)
	}
}

func TestAgentSTTURLSchemeGuards(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	svc := NewService(st, nil, nil)
	defer svc.Close()

	wav := media.BuildSampleWAV(1)
	badURLs := []struct {
		name      string
		url       string
		useMain   bool
		wantSubst string
	}{
		{"ftp_direct", "ftp://example.com/v1", false, "不支持的接口协议"},
		{"file_direct", "file:///etc/passwd", false, "不支持的接口协议"},
		{"javascript_direct", "javascript:alert(1)", false, "不支持的接口协议"},
		{"schemeless_direct", "example.com/v1", false, "不支持的接口协议"},
		{"missing_host_direct", "http://", false, "接口地址格式无效"},
		{"ftp_reuse_main", "ftp://example.com/v1", true, "不支持的接口协议"},
	}

	for _, tc := range badURLs {
		t.Run(tc.name, func(t *testing.T) {
			cfg := model.DefaultAgentConfig()
			cfg.SttEnabled = true
			cfg.SttProviderMode = "openai_api"
			cfg.SttUseMainAPI = tc.useMain
			if tc.useMain {
				cfg.LlmBaseURL = tc.url
				cfg.LlmAPIKey = "sk-test"
			} else {
				cfg.SttBaseURL = tc.url
				cfg.SttAPIKey = "sk-test"
			}

			_, _, gotErr := svc.TranscribeAudioBytes(context.Background(), cfg, wav, "probe.wav")
			if gotErr == nil {
				t.Fatalf("expected URL validation error for %q, got nil", tc.url)
			}
			if !strings.Contains(gotErr.Error(), tc.wantSubst) {
				t.Fatalf("expected error containing %q for %q, got %v", tc.wantSubst, tc.url, gotErr)
			}
			if strings.Contains(gotErr.Error(), "unsupported protocol scheme") {
				t.Fatalf("must reject before http.Client.Do, got raw transport error: %v", gotErr)
			}

			if _, directErr := svc.transcribeOpenAI(context.Background(), tc.url, "sk-test", "whisper-1", wav, "probe.wav"); directErr == nil || !strings.Contains(directErr.Error(), tc.wantSubst) {
				t.Fatalf("transcribeOpenAI direct defense-in-depth failed for %q: got %v", tc.url, directErr)
			}
		})
	}
}
