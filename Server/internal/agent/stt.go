package agent

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"io"
	"mime/multipart"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"time"
	"unicode/utf16"

	"zhimei-mock-im-server/internal/model"
)

// resolveMediaBytes reads an uploaded media file directly from the local uploads directory
// when possible (zero loopback HTTP cost), falling back to HTTP GET for external URLs.
func (s *Service) resolveMediaBytes(ctx context.Context, rawURL string, maxBytes int64) (data []byte, fileName string, mimeType string, err error) {
	u := strings.TrimSpace(rawURL)
	if u == "" {
		return nil, "", "", fmt.Errorf("媒体地址为空")
	}

	// Fast local disk read for /files/<id>
	if idx := strings.Index(u, "/files/"); idx >= 0 {
		rest := u[idx+len("/files/"):]
		if qIdx := strings.IndexAny(rest, "?#"); qIdx >= 0 {
			rest = rest[:qIdx]
		}
		if dec, decErr := url.PathUnescape(rest); decErr == nil {
			rest = dec
		}
		base := filepath.Base(strings.TrimSpace(rest))
		if base != "" && base != "." && !strings.Contains(base, "..") {
			fullPath := filepath.Join(s.store.UploadsDir(), base)
			if raw, readErr := os.ReadFile(fullPath); readErr == nil && len(raw) > 0 {
				if int64(len(raw)) > maxBytes {
					return nil, base, "", fmt.Errorf("媒体文件超过上限 (%d MB)", maxBytes/(1024*1024))
				}
				return raw, base, detectMediaMime(base, raw), nil
			}
		}
	}

	if !strings.HasPrefix(strings.ToLower(u), "http://") && !strings.HasPrefix(strings.ToLower(u), "https://") {
		return nil, "", "", fmt.Errorf("未找到本地媒体文件：%s", u)
	}

	reqCtx, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	req, reqErr := http.NewRequestWithContext(reqCtx, http.MethodGet, u, nil)
	if reqErr != nil {
		return nil, "", "", reqErr
	}
	resp, doErr := s.httpClient.Do(req)
	if doErr != nil {
		return nil, "", "", doErr
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return nil, "", "", fmt.Errorf("下载媒体失败 HTTP %d", resp.StatusCode)
	}
	raw, readErr := io.ReadAll(io.LimitReader(resp.Body, maxBytes+1))
	if readErr != nil || len(raw) == 0 {
		return nil, "", "", fmt.Errorf("读取媒体内容失败")
	}
	if int64(len(raw)) > maxBytes {
		return nil, "", "", fmt.Errorf("媒体文件超过上限")
	}
	fname := filepath.Base(req.URL.Path)
	if fname == "" || fname == "." || fname == "/" {
		fname = "media.bin"
	}
	ct := strings.TrimSpace(strings.Split(resp.Header.Get("Content-Type"), ";")[0])
	if ct == "" || ct == "application/octet-stream" {
		ct = detectMediaMime(fname, raw)
	}
	return raw, fname, ct, nil
}

func detectMediaMime(fileName string, data []byte) string {
	if len(data) >= 12 {
		if data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
			data[8] == 'W' && data[9] == 'A' && data[10] == 'V' && data[11] == 'E' {
			return "audio/wav"
		}
		if data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G' {
			return "image/png"
		}
		if data[0] == 0xFF && data[1] == 0xD8 {
			return "image/jpeg"
		}
		if data[0] == 'G' && data[1] == 'I' && data[2] == 'F' {
			return "image/gif"
		}
		if data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
			data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P' {
			return "image/webp"
		}
	}
	switch strings.ToLower(filepath.Ext(fileName)) {
	case ".wav":
		return "audio/wav"
	case ".mp3":
		return "audio/mpeg"
	case ".ogg":
		return "audio/ogg"
	case ".m4a":
		return "audio/mp4"
	case ".webm":
		return "audio/webm"
	case ".png":
		return "image/png"
	case ".jpg", ".jpeg":
		return "image/jpeg"
	case ".gif":
		return "image/gif"
	case ".webp":
		return "image/webp"
	default:
		return "application/octet-stream"
	}
}

func resolveSttCredentials(cfg model.AgentConfig) (baseURL, apiKey, modelName string) {
	modelName = strings.TrimSpace(cfg.SttModel)
	if modelName == "" {
		modelName = "whisper-1"
	}
	if cfg.SttUseMainAPI {
		return strings.TrimSpace(cfg.LlmBaseURL), strings.TrimSpace(cfg.LlmAPIKey), modelName
	}
	return strings.TrimSpace(cfg.SttBaseURL), strings.TrimSpace(cfg.SttAPIKey), modelName
}

// TranscribeAudio converts an uploaded voice message into Chinese text using:
// - "openai_api": OpenAI-compatible /audio/transcriptions (Whisper / SiliconFlow SenseVoiceSmall / Groq)
// - "windows_local": Windows built-in offline zh-CN SpeechRecognitionEngine (zero API key)
// - "auto" (default): uses OpenAI-compatible STT when configured, with automatic Windows offline fallback!
func (s *Service) TranscribeAudio(ctx context.Context, cfg model.AgentConfig, audioURL string) (transcript string, engine string, err error) {
	if !cfg.SttEnabled {
		return "", "", fmt.Errorf("语音识别开关已关闭")
	}
	raw, fileName, _, readErr := s.resolveMediaBytes(ctx, audioURL, 15*1024*1024)
	if readErr != nil {
		return "", "", readErr
	}
	raw = ensureValidWavHeader(raw)

	mode := strings.ToLower(strings.TrimSpace(cfg.SttProviderMode))
	if mode == "" {
		mode = "auto"
	}

	baseURL, apiKey, sttModel := resolveSttCredentials(cfg)
	hasApiCreds := baseURL != "" && apiKey != "" &&
		// DeepSeek's main API does not expose /audio/transcriptions; skip wasted 404 when reusing DeepSeek in auto mode
		!(mode == "auto" && cfg.SttUseMainAPI && strings.Contains(strings.ToLower(baseURL), "deepseek.com"))

	if mode == "openai_api" || (mode == "auto" && hasApiCreds) {
		txt, apiErr := s.transcribeOpenAI(ctx, baseURL, apiKey, sttModel, raw, fileName)
		if apiErr == nil && strings.TrimSpace(txt) != "" {
			return strings.TrimSpace(txt), "API 识别(" + sttModel + ")", nil
		}
		if mode == "openai_api" {
			return "", "API 识别", apiErr
		}
		// Auto mode: fall back to Windows offline recognizer seamlessly
		if runtime.GOOS == "windows" {
			if localTxt, localErr := transcribeWindowsOfflineWAV(ctx, raw); localErr == nil && strings.TrimSpace(localTxt) != "" {
				return strings.TrimSpace(localTxt), "Windows 离线识别(降级)", nil
			}
		}
		return "", "API 识别", apiErr
	}

	if runtime.GOOS != "windows" {
		return "", "Windows 离线识别", fmt.Errorf("非 Windows 环境请配置语音识别 API（如 OpenAI Whisper / 硅基流动 SenseVoiceSmall）")
	}
	txt, localErr := transcribeWindowsOfflineWAV(ctx, raw)
	if localErr != nil {
		return "", "Windows 离线识别", localErr
	}
	return strings.TrimSpace(txt), "Windows 离线识别", nil
}

func (s *Service) transcribeOpenAI(ctx context.Context, baseURL, apiKey, sttModel string, audioBytes []byte, fileName string) (string, error) {
	if strings.TrimSpace(fileName) == "" || !strings.Contains(fileName, ".") {
		fileName = "voice.wav"
	}
	endpoint := buildEndpoint(baseURL, "/audio/transcriptions")

	var body bytes.Buffer
	writer := multipart.NewWriter(&body)
	part, err := writer.CreateFormFile("file", fileName)
	if err != nil {
		return "", err
	}
	if _, err := part.Write(audioBytes); err != nil {
		return "", err
	}
	_ = writer.WriteField("model", sttModel)
	_ = writer.WriteField("language", "zh")
	_ = writer.WriteField("response_format", "json")
	if err := writer.Close(); err != nil {
		return "", err
	}

	reqCtx, cancel := context.WithTimeout(ctx, 45*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(reqCtx, http.MethodPost, endpoint, &body)
	if err != nil {
		return "", err
	}
	req.Header.Set("Content-Type", writer.FormDataContentType())
	req.Header.Set("Authorization", "Bearer "+apiKey)

	resp, err := s.httpClient.Do(req)
	if err != nil {
		return "", fmt.Errorf("语音识别请求失败：%w", err)
	}
	defer resp.Body.Close()

	respBytes, err := io.ReadAll(io.LimitReader(resp.Body, 2*1024*1024))
	if err != nil {
		return "", fmt.Errorf("读取语音识别响应失败：%w", err)
	}
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return "", fmt.Errorf("HTTP %d：%s", resp.StatusCode, extractAPIError(respBytes))
	}

	var parsed struct {
		Text string `json:"text"`
	}
	if err := json.Unmarshal(respBytes, &parsed); err == nil && strings.TrimSpace(parsed.Text) != "" {
		return strings.TrimSpace(parsed.Text), nil
	}
	plain := strings.TrimSpace(string(respBytes))
	if plain != "" && !strings.HasPrefix(plain, "{") {
		return plain, nil
	}
	return "", fmt.Errorf("语音识别返回空文本")
}

func transcribeWindowsOfflineWAV(ctx context.Context, wavBytes []byte) (string, error) {
	if len(wavBytes) < 44 {
		return "", fmt.Errorf("语音文件无效或过短")
	}
	if !(wavBytes[0] == 'R' && wavBytes[1] == 'I' && wavBytes[2] == 'F' && wavBytes[3] == 'F' &&
		wavBytes[8] == 'W' && wavBytes[9] == 'A' && wavBytes[10] == 'V' && wavBytes[11] == 'E') {
		return "", fmt.Errorf("Windows 离线识别仅支持 WAV 音频，其它格式请配置 Whisper / SenseVoiceSmall API")
	}

	tmpFile, err := os.CreateTemp("", "zhimei_stt_*.wav")
	if err != nil {
		return "", err
	}
	tmpPath := tmpFile.Name()
	defer os.Remove(tmpPath)
	if _, err := tmpFile.Write(wavBytes); err != nil {
		_ = tmpFile.Close()
		return "", err
	}
	_ = tmpFile.Close()

	escapedPath := strings.ReplaceAll(tmpPath, "'", "''")
	psScript := fmt.Sprintf(`
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
try {
    Add-Type -AssemblyName System.Speech
    $recognizers = [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers()
    $target = $recognizers | Where-Object { $_.Culture.Name -like 'zh*' } | Select-Object -First 1
    if ($null -eq $target) { $target = $recognizers | Select-Object -First 1 }
    if ($null -eq $target) {
        Write-Error '本机未安装 Windows 离线语音识别包'
        exit 2
    }
    $engine = New-Object System.Speech.Recognition.SpeechRecognitionEngine($target.Culture)
    $engine.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar))
    $engine.SetInputToWaveFile('%s')
    $parts = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt 40; $i++) {
        $r = $engine.Recognize()
        if ($null -eq $r) { break }
        if (-not [string]::IsNullOrWhiteSpace($r.Text)) {
            $parts.Add($r.Text.Trim())
        }
    }
    $engine.Dispose()
    [Console]::Write(($parts -join ''))
} catch {
    Write-Error $_.Exception.Message
    exit 1
}
`, escapedPath)

	encoded := encodePowerShellUTF16LE(psScript)
	runCtx, cancel := context.WithTimeout(ctx, 25*time.Second)
	defer cancel()

	cmd := exec.CommandContext(runCtx, "powershell.exe",
		"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
		"-EncodedCommand", encoded)
	var stdout, stderr bytes.Buffer
	cmd.Stdout = &stdout
	cmd.Stderr = &stderr
	runErr := cmd.Run()
	text := strings.TrimSpace(stdout.String())
	if runErr == nil && text != "" {
		return text, nil
	}
	if runErr == nil {
		return "", fmt.Errorf("未识别出清晰人声（若准确率不佳可在「Agent 配置 → 语音识别」填写 Whisper / 硅基流动 SenseVoiceSmall API）")
	}
	errMsg := strings.TrimSpace(stderr.String())
	if errMsg == "" {
		errMsg = runErr.Error()
	}
	return "", fmt.Errorf("Windows 离线识别失败：%s", errMsg)
}

func encodePowerShellUTF16LE(script string) string {
	u16 := utf16.Encode([]rune(script))
	b := make([]byte, len(u16)*2)
	for i, v := range u16 {
		binary.LittleEndian.PutUint16(b[i*2:], v)
	}
	return base64.StdEncoding.EncodeToString(b)
}

// ensureValidWavHeader repairs legacy 42-byte broken WAV headers ("RIFF...WAVEfmt\0") into standard 44-byte PCM WAV.
func ensureValidWavHeader(raw []byte) []byte {
	if len(raw) > 42 &&
		raw[0] == 'R' && raw[1] == 'I' && raw[2] == 'F' && raw[3] == 'F' &&
		raw[8] == 'W' && raw[9] == 'A' && raw[10] == 'V' && raw[11] == 'E' &&
		raw[12] == 'f' && raw[13] == 'm' && raw[14] == 't' && raw[15] == 0x00 &&
		raw[34] == 'd' && raw[35] == 'a' && raw[36] == 't' && raw[37] == 'a' {
		pcmLen := len(raw) - 42
		sampleRate := int(binary.LittleEndian.Uint32(raw[24:28]))
		if sampleRate < 8000 || sampleRate > 48000 {
			sampleRate = 24000
		}
		channels := int(binary.LittleEndian.Uint16(raw[22:24]))
		if channels < 1 || channels > 2 {
			channels = 1
		}
		blockAlign := channels * 2
		byteRate := sampleRate * blockAlign

		fixed := make([]byte, 44+pcmLen)
		copy(fixed[0:4], "RIFF")
		binary.LittleEndian.PutUint32(fixed[4:8], uint32(36+pcmLen))
		copy(fixed[8:12], "WAVE")
		copy(fixed[12:16], "fmt ")
		binary.LittleEndian.PutUint32(fixed[16:20], 16)
		binary.LittleEndian.PutUint16(fixed[20:22], 1)
		binary.LittleEndian.PutUint16(fixed[22:24], uint16(channels))
		binary.LittleEndian.PutUint32(fixed[24:28], uint32(sampleRate))
		binary.LittleEndian.PutUint32(fixed[28:32], uint32(byteRate))
		binary.LittleEndian.PutUint16(fixed[32:34], uint16(blockAlign))
		binary.LittleEndian.PutUint16(fixed[34:36], 16)
		copy(fixed[36:40], "data")
		binary.LittleEndian.PutUint32(fixed[40:44], uint32(pcmLen))
		copy(fixed[44:], raw[42:])
		return fixed
	}
	return raw
}
