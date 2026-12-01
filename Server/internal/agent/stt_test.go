package agent

import (
	"bytes"
	"context"
	"encoding/binary"
	"errors"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

func buildTestPCMWav(sampleRate uint32, channels, bitsPerSample uint16, pcmData []byte) []byte {
	blockAlign := channels * (bitsPerSample / 8)
	byteRate := sampleRate * uint32(blockAlign)
	dataSize := uint32(len(pcmData))
	var buf bytes.Buffer
	buf.WriteString("RIFF")
	_ = binary.Write(&buf, binary.LittleEndian, uint32(36+dataSize))
	buf.WriteString("WAVE")
	buf.WriteString("fmt ")
	_ = binary.Write(&buf, binary.LittleEndian, uint32(16))
	_ = binary.Write(&buf, binary.LittleEndian, uint16(1))
	_ = binary.Write(&buf, binary.LittleEndian, channels)
	_ = binary.Write(&buf, binary.LittleEndian, sampleRate)
	_ = binary.Write(&buf, binary.LittleEndian, byteRate)
	_ = binary.Write(&buf, binary.LittleEndian, blockAlign)
	_ = binary.Write(&buf, binary.LittleEndian, bitsPerSample)
	buf.WriteString("data")
	_ = binary.Write(&buf, binary.LittleEndian, dataSize)
	buf.Write(pcmData)
	return buf.Bytes()
}

func buildLegacy42ByteBrokenWav(sampleRate uint32, channels uint16, pcmData []byte) []byte {
	var buf bytes.Buffer
	buf.WriteString("RIFF")
	_ = binary.Write(&buf, binary.LittleEndian, uint32(34+len(pcmData)))
	buf.WriteString("WAVE")
	buf.WriteString("fmt\x00")
	_ = binary.Write(&buf, binary.LittleEndian, uint32(16))
	_ = binary.Write(&buf, binary.LittleEndian, uint16(1))
	_ = binary.Write(&buf, binary.LittleEndian, channels)
	_ = binary.Write(&buf, binary.LittleEndian, sampleRate)
	_ = binary.Write(&buf, binary.LittleEndian, sampleRate*uint32(channels)*2)
	_ = binary.Write(&buf, binary.LittleEndian, uint16(channels*2))
	buf.WriteString("data")
	_ = binary.Write(&buf, binary.LittleEndian, uint32(len(pcmData)))
	buf.Write(pcmData)
	return buf.Bytes()
}

func TestTranscribeAudio_Disabled(t *testing.T) {
	origOffline := windowsOfflineTranscribeFn
	defer func() { windowsOfflineTranscribeFn = origOffline }()

	var httpHits atomic.Int32
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		httpHits.Add(1)
		w.WriteHeader(http.StatusOK)
	}))
	defer apiSrv.Close()

	var offlineHits atomic.Int32
	windowsOfflineTranscribeFn = func(ctx context.Context, wavBytes []byte) (string, error) {
		offlineHits.Add(1)
		return "should-not-run", nil
	}

	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	svc := NewService(st, nil, nil)

	cfg := model.DefaultAgentConfig()
	cfg.SttEnabled = false
	cfg.SttProviderMode = "openai_api"
	cfg.SttBaseURL = apiSrv.URL
	cfg.SttAPIKey = "sk-test"

	if _, _, err := svc.TranscribeAudioBytes(context.Background(), cfg, media.BuildSampleWAV(1), "test.wav"); err == nil || !strings.Contains(err.Error(), "已关闭") {
		t.Fatalf("expected disabled error, got %v", err)
	}
	if httpHits.Load() != 0 || offlineHits.Load() != 0 {
		t.Fatalf("expected 0 HTTP and 0 offline calls when disabled, got http=%d offline=%d", httpHits.Load(), offlineHits.Load())
	}
}

func TestTranscribeAudio_AutoModeKeyFreeAndNonSTTEndpointsRouteOffline(t *testing.T) {
	if runtime.GOOS != "windows" {
		t.Skip("Windows offline routing test requires runtime.GOOS == windows")
	}
	origOffline := windowsOfflineTranscribeFn
	defer func() { windowsOfflineTranscribeFn = origOffline }()

	var offlineHits atomic.Int32
	windowsOfflineTranscribeFn = func(ctx context.Context, wavBytes []byte) (string, error) {
		offlineHits.Add(1)
		return "本地识别结果", nil
	}

	var httpHits atomic.Int32
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		httpHits.Add(1)
		w.WriteHeader(http.StatusUnauthorized)
	}))
	defer apiSrv.Close()

	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	svc := NewService(st, nil, nil)

	cases := []struct {
		name  string
		setup func(*model.AgentConfig)
	}{
		{
			name: "empty SttAPIKey with SttUseMainAPI=false",
			setup: func(c *model.AgentConfig) {
				c.SttProviderMode = "auto"
				c.SttUseMainAPI = false
				c.SttBaseURL = apiSrv.URL
				c.SttAPIKey = ""
				c.LlmAPIKey = "sk-should-not-be-used"
			},
		},
		{
			name: "empty LlmAPIKey with SttUseMainAPI=true",
			setup: func(c *model.AgentConfig) {
				c.SttProviderMode = "auto"
				c.SttUseMainAPI = true
				c.LlmBaseURL = apiSrv.URL
				c.LlmAPIKey = ""
				c.SttAPIKey = "sk-should-not-be-used"
			},
		},
		{
			name: "deepseek.com with SttUseMainAPI=true",
			setup: func(c *model.AgentConfig) {
				c.SttProviderMode = "auto"
				c.SttUseMainAPI = true
				c.LlmBaseURL = "https://api.deepseek.com/v1"
				c.LlmAPIKey = "sk-ds"
			},
		},
		{
			name: "deepseek.com with SttUseMainAPI=false",
			setup: func(c *model.AgentConfig) {
				c.SttProviderMode = "auto"
				c.SttUseMainAPI = false
				c.SttBaseURL = "https://api.deepseek.com"
				c.SttAPIKey = "sk-ds"
			},
		},
		{
			name: "images/generations suffix with SttUseMainAPI=false",
			setup: func(c *model.AgentConfig) {
				c.SttProviderMode = "auto"
				c.SttUseMainAPI = false
				c.SttBaseURL = apiSrv.URL + "/v1/images/generations"
				c.SttAPIKey = "sk-img"
			},
		},
		{
			name: "audio/speech suffix with SttUseMainAPI=true",
			setup: func(c *model.AgentConfig) {
				c.SttProviderMode = "auto"
				c.SttUseMainAPI = true
				c.LlmBaseURL = apiSrv.URL + "/v1/audio/speech"
				c.LlmAPIKey = "sk-tts"
			},
		},
		{
			name: "non-http scheme",
			setup: func(c *model.AgentConfig) {
				c.SttProviderMode = "auto"
				c.SttUseMainAPI = false
				c.SttBaseURL = "ftp://example.com/v1"
				c.SttAPIKey = "sk-ftp"
			},
		},
	}

	wav := media.BuildSampleWAV(1)
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			httpHits.Store(0)
			offlineHits.Store(0)
			cfg := model.DefaultAgentConfig()
			cfg.SttEnabled = true
			tc.setup(&cfg)

			txt, engine, err := svc.TranscribeAudioBytes(context.Background(), cfg, wav, "sample.wav")
			if err != nil {
				t.Fatalf("expected offline success, got err=%v", err)
			}
			if txt != "本地识别结果" || engine != "Windows 离线识别" {
				t.Fatalf("unexpected result: txt=%q engine=%q", txt, engine)
			}
			if httpHits.Load() != 0 {
				t.Fatalf("expected 0 HTTP calls, got %d", httpHits.Load())
			}
			if offlineHits.Load() != 1 {
				t.Fatalf("expected 1 offline call, got %d", offlineHits.Load())
			}
		})
	}
}

func TestTranscribeAudio_AutoModeAPISuccessFallbackAndCombinedError(t *testing.T) {
	origOffline := windowsOfflineTranscribeFn
	defer func() { windowsOfflineTranscribeFn = origOffline }()

	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	svc := NewService(st, nil, nil)
	wav := media.BuildSampleWAV(1)

	t.Run("API 200 skips offline", func(t *testing.T) {
		var offlineHits atomic.Int32
		windowsOfflineTranscribeFn = func(ctx context.Context, wavBytes []byte) (string, error) {
			offlineHits.Add(1)
			return "offline", nil
		}
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			if r.Header.Get("Authorization") != "Bearer sk-valid" {
				t.Errorf("unexpected auth header: %q", r.Header.Get("Authorization"))
			}
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"text":"云端识别结果"}`))
		}))
		defer srv.Close()

		cfg := model.DefaultAgentConfig()
		cfg.SttEnabled = true
		cfg.SttProviderMode = "auto"
		cfg.SttBaseURL = srv.URL
		cfg.SttAPIKey = "sk-valid"
		cfg.SttModel = "whisper-1"

		txt, engine, err := svc.TranscribeAudioBytes(context.Background(), cfg, wav, "voice.wav")
		if err != nil || txt != "云端识别结果" || engine != "API 识别(whisper-1)" {
			t.Fatalf("unexpected API result: txt=%q engine=%q err=%v", txt, engine, err)
		}
		if offlineHits.Load() != 0 {
			t.Fatalf("expected offline NOT to be called when API succeeds, got %d", offlineHits.Load())
		}
	})

	t.Run("API 401 falls back to offline", func(t *testing.T) {
		if runtime.GOOS != "windows" {
			t.Skip("Windows offline fallback requires runtime.GOOS == windows")
		}
		windowsOfflineTranscribeFn = func(ctx context.Context, wavBytes []byte) (string, error) {
			return "离线降级文本", nil
		}
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			w.WriteHeader(http.StatusUnauthorized)
			_, _ = w.Write([]byte(`{"error":{"message":"Incorrect API key provided"}}`))
		}))
		defer srv.Close()

		cfg := model.DefaultAgentConfig()
		cfg.SttEnabled = true
		cfg.SttProviderMode = "auto"
		cfg.SttBaseURL = srv.URL
		cfg.SttAPIKey = "sk-bad"

		txt, engine, err := svc.TranscribeAudioBytes(context.Background(), cfg, wav, "voice.wav")
		if err != nil || txt != "离线降级文本" || engine != "Windows 离线识别(降级)" {
			t.Fatalf("expected offline fallback result, got txt=%q engine=%q err=%v", txt, engine, err)
		}
	})

	t.Run("API 500 and offline failure returns combined error", func(t *testing.T) {
		if runtime.GOOS != "windows" {
			t.Skip("Windows offline fallback requires runtime.GOOS == windows")
		}
		windowsOfflineTranscribeFn = func(ctx context.Context, wavBytes []byte) (string, error) {
			return "", errors.New("本地离线引擎无清晰人声")
		}
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			w.WriteHeader(http.StatusInternalServerError)
			_, _ = w.Write([]byte(`{"error":{"message":"upstream 500 boom"}}`))
		}))
		defer srv.Close()

		cfg := model.DefaultAgentConfig()
		cfg.SttEnabled = true
		cfg.SttProviderMode = "auto"
		cfg.SttBaseURL = srv.URL
		cfg.SttAPIKey = "sk-bad"

		_, _, err := svc.TranscribeAudioBytes(context.Background(), cfg, wav, "voice.wav")
		if err == nil {
			t.Fatal("expected combined error when both API and offline fail")
		}
		msg := err.Error()
		if !strings.Contains(msg, "500") || !strings.Contains(msg, "本地离线引擎无清晰人声") {
			t.Fatalf("expected combined error to contain both apiErr and localErr, got: %q", msg)
		}
	})
}

func TestTranscribeAudio_OfflineModesAndNormalization(t *testing.T) {
	if runtime.GOOS != "windows" {
		t.Skip("Windows offline mode test requires runtime.GOOS == windows")
	}
	origOffline := windowsOfflineTranscribeFn
	defer func() { windowsOfflineTranscribeFn = origOffline }()

	var offlineHits atomic.Int32
	windowsOfflineTranscribeFn = func(ctx context.Context, wavBytes []byte) (string, error) {
		offlineHits.Add(1)
		return "离线模式成功", nil
	}

	var httpHits atomic.Int32
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		httpHits.Add(1)
		w.WriteHeader(http.StatusOK)
		_, _ = w.Write([]byte(`{"text":"should-not-hit-api"}`))
	}))
	defer apiSrv.Close()

	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	svc := NewService(st, nil, nil)
	wav := media.BuildSampleWAV(1)

	for _, rawMode := range []string{"windows_local", "offline", "windows_offline"} {
		t.Run("direct_"+rawMode, func(t *testing.T) {
			httpHits.Store(0)
			offlineHits.Store(0)

			cfg := model.DefaultAgentConfig()
			cfg.SttEnabled = true
			cfg.SttProviderMode = rawMode
			cfg.SttBaseURL = apiSrv.URL
			cfg.SttAPIKey = "sk-valid"

			txt, engine, err := svc.TranscribeAudioBytes(context.Background(), cfg, wav, "v.wav")
			if err != nil || txt != "离线模式成功" || engine != "Windows 离线识别" {
				t.Fatalf("unexpected result for mode %q: txt=%q engine=%q err=%v", rawMode, txt, engine, err)
			}
			if httpHits.Load() != 0 || offlineHits.Load() != 1 {
				t.Fatalf("mode %q expected 0 HTTP and 1 offline hit, got http=%d offline=%d", rawMode, httpHits.Load(), offlineHits.Load())
			}

			norm := store.NormalizeAgentConfig(cfg)
			if norm.SttProviderMode != "windows_local" {
				t.Fatalf("NormalizeAgentConfig(%q) = %q, want windows_local", rawMode, norm.SttProviderMode)
			}
			saved := st.SaveAgentConfig(cfg)
			if saved.SttProviderMode != "windows_local" {
				t.Fatalf("SaveAgentConfig(%q) = %q, want windows_local", rawMode, saved.SttProviderMode)
			}
		})
	}
}

func TestTranscribeAudio_OpenAIAPIModeGuards(t *testing.T) {
	origOffline := windowsOfflineTranscribeFn
	defer func() { windowsOfflineTranscribeFn = origOffline }()

	var offlineHits atomic.Int32
	windowsOfflineTranscribeFn = func(ctx context.Context, wavBytes []byte) (string, error) {
		offlineHits.Add(1)
		return "should-not-fallback", nil
	}

	var httpHits atomic.Int32
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		httpHits.Add(1)
		w.WriteHeader(http.StatusUnauthorized)
		_, _ = w.Write([]byte(`{"error":{"message":"Unauthorized"}}`))
	}))
	defer apiSrv.Close()

	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	svc := NewService(st, nil, nil)
	wav := media.BuildSampleWAV(1)

	for _, useMain := range []bool{false, true} {
		httpHits.Store(0)
		offlineHits.Store(0)
		cfg := model.DefaultAgentConfig()
		cfg.SttEnabled = true
		cfg.SttProviderMode = "openai_api"
		cfg.SttUseMainAPI = useMain
		cfg.SttBaseURL = apiSrv.URL
		cfg.LlmBaseURL = apiSrv.URL
		cfg.SttAPIKey = ""
		cfg.LlmAPIKey = ""
		if useMain {
			cfg.SttAPIKey = "sk-unused"
		} else {
			cfg.LlmAPIKey = "sk-unused"
		}

		_, _, err := svc.TranscribeAudioBytes(context.Background(), cfg, wav, "v.wav")
		if err == nil || !strings.Contains(err.Error(), "API Key") {
			t.Fatalf("useMain=%v expected missing API Key config error, got %v", useMain, err)
		}
		if httpHits.Load() != 0 || offlineHits.Load() != 0 {
			t.Fatalf("useMain=%v expected 0 HTTP and 0 offline calls, got http=%d offline=%d", useMain, httpHits.Load(), offlineHits.Load())
		}
	}

	// Non-empty key hitting 401 in openai_api mode must return API error without offline fallback
	httpHits.Store(0)
	offlineHits.Store(0)
	cfg := model.DefaultAgentConfig()
	cfg.SttEnabled = true
	cfg.SttProviderMode = "openai_api"
	cfg.SttBaseURL = apiSrv.URL
	cfg.SttAPIKey = "sk-bad"
	_, _, err = svc.TranscribeAudioBytes(context.Background(), cfg, wav, "v.wav")
	if err == nil || !strings.Contains(err.Error(), "401") {
		t.Fatalf("expected HTTP 401 error, got %v", err)
	}
	if httpHits.Load() != 1 || offlineHits.Load() != 0 {
		t.Fatalf("expected 1 HTTP and 0 offline hits, got http=%d offline=%d", httpHits.Load(), offlineHits.Load())
	}
}

func TestValidatePCMWavAndHeaderRepair(t *testing.T) {
	// 1. Valid 16-bit mono PCM WAV
	valid := buildTestPCMWav(16000, 1, 16, []byte{0x01, 0x02, 0x03, 0x04})
	dataLen, err := validatePCMWav(valid)
	if err != nil || dataLen != 4 {
		t.Fatalf("expected valid PCM WAV dataLen=4, got dataLen=%d err=%v", dataLen, err)
	}

	// 2. Non-PCM IEEE float (AudioFormat = 3)
	floatWav := append([]byte(nil), valid...)
	binary.LittleEndian.PutUint16(floatWav[20:22], 3)
	if _, err := validatePCMWav(floatWav); err == nil || !strings.Contains(err.Error(), "仅支持 PCM") {
		t.Fatalf("expected non-PCM error for IEEE float WAV, got %v", err)
	}

	// 3. Corrupt/truncated chunk (chunkSize exceeds buffer)
	trunc := append([]byte(nil), valid...)
	binary.LittleEndian.PutUint32(trunc[40:44], 999999)
	if _, err := validatePCMWav(trunc); err == nil {
		t.Fatal("expected error for truncated data chunk")
	}

	// 4. Integer overflow chunkSize (0xFFFFFFFF)
	overflow := append([]byte(nil), valid...)
	binary.LittleEndian.PutUint32(overflow[16:20], 0xFFFFFFFF)
	if _, err := validatePCMWav(overflow); err == nil {
		t.Fatal("expected error for overflow fmt chunk size")
	}

	// 5. Empty data chunk (dataSize == 0)
	emptyData := buildTestPCMWav(16000, 1, 16, nil)
	if _, err := validatePCMWav(emptyData); err == nil || !strings.Contains(err.Error(), "音频数据为空") {
		t.Fatalf("expected empty data error, got %v", err)
	}

	// 6. Legacy 42-byte broken header repaired by ensureValidWavHeader -> passes validatePCMWav
	legacy := buildLegacy42ByteBrokenWav(22050, 1, []byte{0x10, 0x20, 0x30, 0x40})
	repaired := ensureValidWavHeader(legacy)
	if len(repaired) != 48 {
		t.Fatalf("expected repaired 42-byte header (+2 header bytes = 48), got %d", len(repaired))
	}
	if _, err := validatePCMWav(repaired); err != nil {
		t.Fatalf("repaired legacy WAV failed validatePCMWav: %v", err)
	}
}

func buildCustomChunkWav(sampleRate uint32, channels, bitsPerSample uint16, pcmData []byte, leadingChunks, trailingChunks [][]byte, fmtExtra []byte) []byte {
	blockAlign := channels * (bitsPerSample / 8)
	byteRate := sampleRate * uint32(blockAlign)
	var body bytes.Buffer
	for _, c := range leadingChunks {
		body.Write(c)
	}
	body.WriteString("fmt ")
	_ = binary.Write(&body, binary.LittleEndian, uint32(16+len(fmtExtra)))
	_ = binary.Write(&body, binary.LittleEndian, uint16(1))
	_ = binary.Write(&body, binary.LittleEndian, channels)
	_ = binary.Write(&body, binary.LittleEndian, sampleRate)
	_ = binary.Write(&body, binary.LittleEndian, byteRate)
	_ = binary.Write(&body, binary.LittleEndian, blockAlign)
	_ = binary.Write(&body, binary.LittleEndian, bitsPerSample)
	body.Write(fmtExtra)
	if len(fmtExtra)%2 == 1 {
		body.WriteByte(0)
	}
	body.WriteString("data")
	_ = binary.Write(&body, binary.LittleEndian, uint32(len(pcmData)))
	body.Write(pcmData)
	if len(pcmData)%2 == 1 {
		body.WriteByte(0)
	}
	for _, c := range trailingChunks {
		body.Write(c)
	}

	var riff bytes.Buffer
	riff.WriteString("RIFF")
	_ = binary.Write(&riff, binary.LittleEndian, uint32(4+body.Len()))
	riff.WriteString("WAVE")
	riff.Write(body.Bytes())
	return riff.Bytes()
}

func makeSubChunk(id string, payload []byte) []byte {
	var buf bytes.Buffer
	buf.WriteString(id)
	_ = binary.Write(&buf, binary.LittleEndian, uint32(len(payload)))
	buf.Write(payload)
	if len(payload)%2 == 1 {
		buf.WriteByte(0)
	}
	return buf.Bytes()
}

func extractWAVFormatAndPCM(t *testing.T, wav []byte) (sampleRate uint32, channels, bitsPerSample uint16, pcm []byte) {
	t.Helper()
	canon, _, err := canonicalizePCMWav(wav)
	if err != nil {
		t.Fatalf("canonicalizePCMWav failed: %v", err)
	}
	channels = binary.LittleEndian.Uint16(canon[22:24])
	sampleRate = binary.LittleEndian.Uint32(canon[24:28])
	bitsPerSample = binary.LittleEndian.Uint16(canon[34:36])
	pcm = canon[44:]
	return sampleRate, channels, bitsPerSample, pcm
}

func TestCanonicalizePCMWav_StripsLeadingTrailingChunksAndNormalizesFmt(t *testing.T) {
	pcm := []byte{0x11, 0x22, 0x33, 0x44, 0x55, 0x66}
	expected := buildTestPCMWav(22050, 1, 16, pcm)

	cases := []struct {
		name     string
		leading  [][]byte
		trailing [][]byte
		fmtExtra []byte
	}{
		{
			name:    "leading even JUNK before fmt",
			leading: [][]byte{makeSubChunk("JUNK", []byte("ABCD"))},
		},
		{
			name:    "leading odd-padded JUNK before fmt",
			leading: [][]byte{makeSubChunk("JUNK", []byte("XYZ"))},
		},
		{
			name:     "trailing LIST INFO after data",
			trailing: [][]byte{makeSubChunk("LIST", []byte("INFOINAM\x04\x00\x00\x00test"))},
		},
		{
			name:     "leading odd JUNK + 18-byte fmt + trailing LIST",
			leading:  [][]byte{makeSubChunk("JUNK", []byte("123"))},
			trailing: [][]byte{makeSubChunk("LIST", []byte("INFOISFT\x04\x00\x00\x00lavf"))},
			fmtExtra: []byte{0x00, 0x00},
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			in := buildCustomChunkWav(22050, 1, 16, pcm, tc.leading, tc.trailing, tc.fmtExtra)
			got, dataLen, err := canonicalizePCMWav(in)
			if err != nil {
				t.Fatalf("canonicalizePCMWav failed: %v", err)
			}
			if int(dataLen) != len(pcm) {
				t.Fatalf("expected dataLen=%d, got %d", len(pcm), dataLen)
			}
			if !bytes.Equal(got, expected) {
				t.Fatalf("canonical WAV mismatch: got len=%d want len=%d", len(got), len(expected))
			}
		})
	}
}

func TestSanitizePowerShellStderr_NoCLIXMLOrScriptLeakage(t *testing.T) {
	rawCLIXML := "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">" +
		"<S S=\"Error\">Exception calling \"SetInputToWaveStream\" with \"1\" argument(s): \"bad wav\"_x000D__x000A_</S>" +
		"<S S=\"Error\">At line:23 char:13_x000D__x000A_</S>" +
		"<S S=\"Error\">+             $engine.SetInputToWaveStream($fs)_x000D__x000A_</S>" +
		"<S S=\"Error\">    + CategoryInfo          : NotSpecified: (:) [], MethodInvocationException_x000D__x000A_</S>" +
		"<S S=\"Error\">    + FullyQualifiedErrorId : FormatException_x000D__x000A_</S></Objs>"

	cleaned := sanitizePowerShellStderr(rawCLIXML)
	if strings.Contains(cleaned, "CLIXML") || strings.Contains(cleaned, "<Objs") || strings.Contains(cleaned, "At line:") || strings.Contains(cleaned, "$engine.") {
		t.Fatalf("sanitized stderr still leaked CLIXML or script source: %q", cleaned)
	}
	if !strings.Contains(cleaned, "SetInputToWaveStream") {
		t.Fatalf("expected clean exception text to be preserved, got %q", cleaned)
	}

	if runtime.GOOS == "windows" {
		ps := `
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
try {
    throw (New-Object System.InvalidOperationException 'simulated failure')
} catch {
    $msg = $_.Exception.Message
    if ($null -ne $_.Exception.InnerException -and -not [string]::IsNullOrWhiteSpace($_.Exception.InnerException.Message)) {
        $msg = $_.Exception.InnerException.Message
    }
    [Console]::Error.WriteLine($msg)
    exit 1
}
`
		ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
		defer cancel()
		cmd := exec.CommandContext(ctx, "powershell.exe",
			"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
			"-OutputFormat", "Text", "-EncodedCommand", encodeUTF16LEBase64(ps))
		var stderr bytes.Buffer
		cmd.Stderr = &stderr
		if err := cmd.Run(); err == nil {
			t.Fatal("expected non-zero exit from simulated PowerShell failure")
		}
		got := sanitizePowerShellStderr(stderr.String())
		if strings.Contains(got, "CLIXML") || strings.Contains(got, "<Objs") || strings.Contains(got, "InvalidOperationException") && strings.Contains(got, "try {") {
			t.Fatalf("live PowerShell stderr leaked CLIXML or script source: %q", got)
		}
		if got != "simulated failure" {
			t.Fatalf("expected concise error 'simulated failure', got %q", got)
		}
	}
}

func TestSynthesizeTestSpeechWAV_KeylessAndFallback(t *testing.T) {
	origTTS := windowsOfflineTTSBytesFn
	defer func() { windowsOfflineTTSBytesFn = origTTS }()

	var httpHits atomic.Int32
	apiSrv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		httpHits.Add(1)
		w.WriteHeader(http.StatusUnauthorized)
	}))
	defer apiSrv.Close()

	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	svc := NewService(st, nil, nil)

	// Stub offline TTS bytes to verify zero HTTP + zero UploadsDir writes + valid WAV
	stubWAV := buildTestPCMWav(22050, 1, 16, []byte{0x01, 0x02, 0x03, 0x04})
	windowsOfflineTTSBytesFn = func(ctx context.Context, cfg model.AgentConfig, text string) ([]byte, error) {
		return stubWAV, nil
	}

	cfg := model.DefaultAgentConfig()
	cfg.TtsEnabled = false
	cfg.TtsProviderMode = "openai_api"
	cfg.TtsBaseURL = apiSrv.URL
	cfg.TtsAPIKey = ""

	got := svc.SynthesizeTestSpeechWAV(context.Background(), cfg, "测试语音")
	if _, err := validatePCMWav(got); err != nil {
		t.Fatalf("expected valid WAV from SynthesizeTestSpeechWAV, got err=%v", err)
	}
	if httpHits.Load() != 0 {
		t.Fatalf("expected 0 HTTP calls when TTS disabled/empty key, got %d", httpHits.Load())
	}
	entries, _ := os.ReadDir(st.UploadsDir())
	if len(entries) != 0 {
		t.Fatalf("expected 0 files in UploadsDir, found %d", len(entries))
	}

	// Fallback to media.BuildSampleWAV(2) when offline TTS fails;
	// also verify windows_local TTS failure is NOT retried redundantly.
	var ttsCalls atomic.Int32
	windowsOfflineTTSBytesFn = func(ctx context.Context, cfg model.AgentConfig, text string) ([]byte, error) {
		ttsCalls.Add(1)
		return nil, errors.New("sapi unavailable")
	}
	fb := svc.SynthesizeTestSpeechWAV(context.Background(), cfg, "测试语音")
	if _, err := validatePCMWav(fb); err != nil {
		t.Fatalf("expected fallback BuildSampleWAV to be valid PCM WAV, got err=%v", err)
	}
	if runtime.GOOS == "windows" && ttsCalls.Load() != 1 {
		t.Fatalf("expected 1 windowsOfflineTTSBytesFn call when tts disabled, got %d", ttsCalls.Load())
	}

	ttsCalls.Store(0)
	winCfg := model.DefaultAgentConfig()
	winCfg.TtsEnabled = true
	winCfg.TtsProviderMode = "windows_local"
	fbWin := svc.SynthesizeTestSpeechWAV(context.Background(), winCfg, "测试语音")
	if _, err := validatePCMWav(fbWin); err != nil {
		t.Fatalf("expected fallback BuildSampleWAV for windows_local failure, got err=%v", err)
	}
	if runtime.GOOS == "windows" && ttsCalls.Load() != 1 {
		t.Fatalf("expected exactly 1 windowsOfflineTTSBytesFn call (no redundant second attempt), got %d", ttsCalls.Load())
	}
}

func TestTranscribeWindowsOfflineWAV_RealSpeechAndEdgeCases(t *testing.T) {
	if runtime.GOOS != "windows" {
		t.Skip("Windows SpeechRecognitionEngine test requires runtime.GOOS == windows")
	}

	cfg := model.DefaultAgentConfig()
	cfg.TtsEnabled = true
	cfg.TtsProviderMode = "windows_local"

	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()

	// 1. Single-utterance synthesized Chinese speech WAV (reaches EOF right after utterance)
	singleWAV, err := synthesizeWindowsOfflineWAVBytes(ctx, cfg, "你好，测试语音转文字功能是否正常。")
	if err != nil {
		t.Skipf("Windows SpeechSynthesizer unavailable in this environment: %v", err)
	}
	txt1, err := transcribeWindowsOfflineWAV(ctx, singleWAV)
	if err != nil || strings.TrimSpace(txt1) == "" {
		t.Fatalf("single-utterance Windows offline STT failed: txt=%q err=%v", txt1, err)
	}

	// 2. Multi-utterance synthesized Chinese speech WAV
	multiWAV, err := synthesizeWindowsOfflineWAVBytes(ctx, cfg, "你好，第一句话。测试预约明天上午十点。")
	if err != nil {
		t.Fatalf("multi-utterance SpeechSynthesizer failed: %v", err)
	}
	txt2, err := transcribeWindowsOfflineWAV(ctx, multiWAV)
	if err != nil || strings.TrimSpace(txt2) == "" {
		t.Fatalf("multi-utterance Windows offline STT failed: txt=%q err=%v", txt2, err)
	}

	// 3. Silence WAV fails cleanly without hanging or crashing
	silencePCM := make([]byte, 16000*2) // 1s silence
	silenceWAV := buildTestPCMWav(16000, 1, 16, silencePCM)
	if _, err := transcribeWindowsOfflineWAV(ctx, silenceWAV); err == nil {
		t.Fatal("expected error for pure silence WAV")
	}

	// 4. Non-PCM IEEE float WAV rejected immediately in Go before PowerShell
	floatWAV := append([]byte(nil), singleWAV...)
	binary.LittleEndian.PutUint16(floatWAV[20:22], 3)
	start := time.Now()
	if _, err := transcribeWindowsOfflineWAV(ctx, floatWAV); err == nil || !strings.Contains(err.Error(), "仅支持 PCM") {
		t.Fatalf("expected immediate PCM rejection, got %v", err)
	}
	if time.Since(start) > 2*time.Second {
		t.Fatalf("non-PCM rejection took too long (%v); should reject in Go before PowerShell", time.Since(start))
	}

	// 5. Leading JUNK chunk before fmt (both even and odd-padded sizes) -> canonicalized + recognized cleanly
	sr, ch, bps, speechPCM := extractWAVFormatAndPCM(t, singleWAV)
	for _, tc := range []struct {
		name string
		junk []byte
	}{
		{name: "even JUNK before fmt", junk: []byte("ABCD")},
		{name: "odd-padded JUNK before fmt", junk: []byte("XYZ")},
	} {
		wavWithJunk := buildCustomChunkWav(sr, ch, bps, speechPCM, [][]byte{makeSubChunk("JUNK", tc.junk)}, nil, nil)
		junkTxt, junkErr := transcribeWindowsOfflineWAV(ctx, wavWithJunk)
		if junkErr != nil || strings.TrimSpace(junkTxt) == "" {
			t.Fatalf("%s failed Windows offline STT: txt=%q err=%v", tc.name, junkTxt, junkErr)
		}
	}

	// 6. Trailing LIST (INFO) metadata chunk after data -> canonicalized + recognized cleanly without EOF InvalidOperationException
	listPayload := []byte("INFOINAM\x04\x00\x00\x00test")
	wavWithTrailingList := buildCustomChunkWav(sr, ch, bps, speechPCM, nil, [][]byte{makeSubChunk("LIST", listPayload)}, nil)
	listTxt, listErr := transcribeWindowsOfflineWAV(ctx, wavWithTrailingList)
	if listErr != nil || strings.TrimSpace(listTxt) == "" {
		t.Fatalf("trailing LIST after data failed Windows offline STT: txt=%q err=%v", listTxt, listErr)
	}

	// 7. Synthetic 2-second leading silence (zeros) + speech -> recognized cleanly
	leadingSilence := make([]byte, int(sr)*int(ch)*int(bps/8)*2)
	combinedPCM := append(leadingSilence, speechPCM...)
	leadingSilenceWAV := buildTestPCMWav(sr, ch, bps, combinedPCM)
	leadTxt, leadErr := transcribeWindowsOfflineWAV(ctx, leadingSilenceWAV)
	if leadErr != nil || strings.TrimSpace(leadTxt) == "" {
		t.Fatalf("2s leading-silence + speech failed Windows offline STT: txt=%q err=%v", leadTxt, leadErr)
	}

	// 8. Read-only verification against repo fixture Server/data/uploads/f_ECFE703783138D42.wav if present
	fixturePath := filepath.Join("..", "..", "data", "uploads", "f_ECFE703783138D42.wav")
	if fixtureBytes, readErr := os.ReadFile(fixturePath); readErr == nil && len(fixtureBytes) > 44 {
		fixTxt, fixErr := transcribeWindowsOfflineWAV(ctx, fixtureBytes)
		if fixErr != nil || strings.TrimSpace(fixTxt) == "" {
			t.Fatalf("fixture f_ECFE703783138D42.wav failed offline STT: txt=%q err=%v", fixTxt, fixErr)
		}
	}
}
