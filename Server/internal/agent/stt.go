package agent

import (
	"bytes"
	"context"
	"encoding/binary"
	"encoding/json"
	"encoding/xml"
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

	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
)

var (
	windowsOfflineTranscribeFn = transcribeWindowsOfflineWAV
	windowsOfflineTTSBytesFn   = synthesizeWindowsOfflineWAVBytes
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

func normalizeSTTMode(mode string) string {
	switch strings.ToLower(strings.TrimSpace(mode)) {
	case "windows_local", "offline", "windows_offline":
		return "windows_local"
	case "openai_api":
		return "openai_api"
	default:
		return "auto"
	}
}

func isNonSTTEndpoint(baseURL string) bool {
	u := strings.ToLower(strings.TrimSpace(baseURL))
	if u == "" {
		return true
	}
	if !strings.HasPrefix(u, "http://") && !strings.HasPrefix(u, "https://") {
		return true
	}
	parsed, err := url.Parse(u)
	if err != nil || strings.TrimSpace(parsed.Host) == "" {
		return true
	}
	host := strings.ToLower(parsed.Hostname())
	if strings.Contains(host, "deepseek.com") ||
		host == "api.anthropic.com" ||
		host == "generativelanguage.googleapis.com" {
		return true
	}
	p := strings.TrimRight(strings.ToLower(parsed.Path), "/")
	for _, badSuffix := range []string{"/images/generations", "/audio/speech", "/embeddings"} {
		if strings.HasSuffix(p, badSuffix) {
			return true
		}
	}
	return false
}

// TranscribeAudio converts an uploaded voice message into Chinese text using:
// - "openai_api": OpenAI-compatible /audio/transcriptions (Whisper / SiliconFlow SenseVoiceSmall / Groq)
// - "windows_local" (or "offline"/"windows_offline"): Windows built-in offline zh-CN SpeechRecognitionEngine (zero API key)
// - "auto" (default): uses OpenAI-compatible STT when configured, with automatic Windows offline fallback!
func (s *Service) TranscribeAudio(ctx context.Context, cfg model.AgentConfig, audioURL string) (transcript string, engine string, err error) {
	if !cfg.SttEnabled {
		return "", "", fmt.Errorf("语音识别开关已关闭")
	}
	raw, fileName, _, readErr := s.resolveMediaBytes(ctx, audioURL, 15*1024*1024)
	if readErr != nil {
		return "", "", readErr
	}
	return s.TranscribeAudioBytes(ctx, cfg, raw, fileName)
}

// TranscribeAudioBytes transcribes raw audio bytes using the configured STT provider mode.
func (s *Service) TranscribeAudioBytes(ctx context.Context, cfg model.AgentConfig, raw []byte, fileName string) (transcript string, engine string, err error) {
	if !cfg.SttEnabled {
		return "", "", fmt.Errorf("语音识别开关已关闭")
	}
	if len(raw) == 0 {
		return "", "", fmt.Errorf("语音文件为空")
	}
	raw = ensureValidWavHeader(raw)

	mode := normalizeSTTMode(cfg.SttProviderMode)
	baseURL, apiKey, sttModel := resolveSttCredentials(cfg)

	if mode == "openai_api" {
		if baseURL == "" || apiKey == "" {
			return "", "API 识别", fmt.Errorf("语音识别 API 配置不完整：未填写 API Key（请填写 STT API Key、勾选「复用主模型 Key」并配置主模型 Key，或切换为自动/离线模式）")
		}
		if err := validateHTTPURL(baseURL); err != nil {
			return "", "API 识别", err
		}
		txt, apiErr := s.transcribeOpenAI(ctx, baseURL, apiKey, sttModel, raw, fileName)
		if apiErr != nil {
			return "", "API 识别", apiErr
		}
		return strings.TrimSpace(txt), "API 识别(" + sttModel + ")", nil
	}

	if mode == "windows_local" {
		if runtime.GOOS != "windows" {
			return "", "Windows 离线识别", fmt.Errorf("非 Windows 环境请配置语音识别 API（如 OpenAI Whisper / 硅基流动 SenseVoiceSmall）")
		}
		txt, localErr := windowsOfflineTranscribeFn(ctx, raw)
		if localErr != nil {
			return "", "Windows 离线识别", localErr
		}
		if strings.TrimSpace(txt) == "" {
			return "", "Windows 离线识别", fmt.Errorf("未识别出清晰人声（若准确率不佳可在「Agent 配置 → 语音识别」填写 Whisper / 硅基流动 SenseVoiceSmall API）")
		}
		return strings.TrimSpace(txt), "Windows 离线识别", nil
	}

	// Auto mode: use OpenAI-compatible API only when valid STT credentials and compatible endpoint are present;
	// otherwise skip remote HTTP completely and route directly to the key-free local offline recognizer.
	hasAPICreds := baseURL != "" && apiKey != "" && !isNonSTTEndpoint(baseURL)
	if hasAPICreds {
		txt, apiErr := s.transcribeOpenAI(ctx, baseURL, apiKey, sttModel, raw, fileName)
		if apiErr == nil && strings.TrimSpace(txt) != "" {
			return strings.TrimSpace(txt), "API 识别(" + sttModel + ")", nil
		}
		if apiErr == nil {
			apiErr = fmt.Errorf("语音识别返回空文本")
		}
		if runtime.GOOS == "windows" {
			localTxt, localErr := windowsOfflineTranscribeFn(ctx, raw)
			if localErr == nil && strings.TrimSpace(localTxt) != "" {
				return strings.TrimSpace(localTxt), "Windows 离线识别(降级)", nil
			}
			if localErr == nil {
				localErr = fmt.Errorf("未识别出清晰人声")
			}
			return "", "API 识别", fmt.Errorf("API 识别失败（%v），且 Windows 离线降级失败（%v）", apiErr, localErr)
		}
		return "", "API 识别", fmt.Errorf("API 识别失败（%v），且当前非 Windows 环境不支持离线降级", apiErr)
	}

	if runtime.GOOS != "windows" {
		return "", "Windows 离线识别", fmt.Errorf("非 Windows 环境请配置语音识别 API（如 OpenAI Whisper / 硅基流动 SenseVoiceSmall）")
	}
	txt, localErr := windowsOfflineTranscribeFn(ctx, raw)
	if localErr != nil {
		return "", "Windows 离线识别", localErr
	}
	if strings.TrimSpace(txt) == "" {
		return "", "Windows 离线识别", fmt.Errorf("未识别出清晰人声（若准确率不佳可在「Agent 配置 → 语音识别」填写 Whisper / 硅基流动 SenseVoiceSmall API）")
	}
	return strings.TrimSpace(txt), "Windows 离线识别", nil
}

func (s *Service) transcribeOpenAI(ctx context.Context, baseURL, apiKey, sttModel string, audioBytes []byte, fileName string) (string, error) {
	if strings.TrimSpace(baseURL) == "" || strings.TrimSpace(apiKey) == "" {
		return "", fmt.Errorf("语音识别 API 配置不完整：缺少接口地址或 API Key")
	}
	if err := validateHTTPURL(baseURL); err != nil {
		return "", err
	}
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

// canonicalizePCMWav safely parses RIFF/WAVE subchunks, validates 8/16-bit PCM audio with
// non-empty data, and reconstructs a canonical 44-byte-header PCM WAV (stripping pre-fmt
// metadata/JUNK chunks, post-data LIST/INFO/id3 chunks, and extended fmt padding) so Windows
// SpeechRecognitionEngine.SetInputToWaveStream reads cleanly to exact EOF ($fs.Position == $fs.Length).
func canonicalizePCMWav(wavBytes []byte) ([]byte, uint32, error) {
	if len(wavBytes) < 44 {
		return nil, 0, fmt.Errorf("语音文件无效或过短")
	}
	if !(wavBytes[0] == 'R' && wavBytes[1] == 'I' && wavBytes[2] == 'F' && wavBytes[3] == 'F' &&
		wavBytes[8] == 'W' && wavBytes[9] == 'A' && wavBytes[10] == 'V' && wavBytes[11] == 'E') {
		return nil, 0, fmt.Errorf("Windows 离线识别仅支持 WAV 音频，其它格式请配置 Whisper / SenseVoiceSmall API")
	}

	var (
		hasFmt        bool
		hasData       bool
		audioFormat   uint16
		channels      uint16
		sampleRate    uint32
		bitsPerSample uint16
		dataStart     int
		dataSize      uint32
	)
	totalLen := len(wavBytes)
	offset := 12
	for offset+8 <= totalLen {
		chunkID := string(wavBytes[offset : offset+4])
		chunkSize := binary.LittleEndian.Uint32(wavBytes[offset+4 : offset+8])
		payloadStart := offset + 8
		if uint64(payloadStart)+uint64(chunkSize) > uint64(totalLen) {
			if chunkID == "fmt " {
				return nil, 0, fmt.Errorf("WAV 音频格式头（fmt）损坏或截断")
			}
			if chunkID == "data" {
				return nil, 0, fmt.Errorf("WAV 音频数据块损坏或截断")
			}
			return nil, 0, fmt.Errorf("WAV 子块（%s）损坏或超出文件边界", chunkID)
		}
		switch chunkID {
		case "fmt ":
			if chunkSize < 16 {
				return nil, 0, fmt.Errorf("WAV 音频格式头（fmt）长度无效（%d < 16）", chunkSize)
			}
			if !hasFmt {
				audioFormat = binary.LittleEndian.Uint16(wavBytes[payloadStart : payloadStart+2])
				channels = binary.LittleEndian.Uint16(wavBytes[payloadStart+2 : payloadStart+4])
				sampleRate = binary.LittleEndian.Uint32(wavBytes[payloadStart+4 : payloadStart+8])
				bitsPerSample = binary.LittleEndian.Uint16(wavBytes[payloadStart+14 : payloadStart+16])
				hasFmt = true
			}
		case "data":
			if !hasData {
				dataStart = payloadStart
				dataSize = chunkSize
				hasData = true
			}
		}
		aligned := (uint64(chunkSize) + 1) &^ uint64(1)
		nextOffset := uint64(payloadStart) + aligned
		if nextOffset > uint64(totalLen) {
			break
		}
		offset = int(nextOffset)
	}

	if !hasFmt {
		return nil, 0, fmt.Errorf("WAV 文件缺少有效的 fmt 格式头")
	}
	if audioFormat != 1 {
		return nil, 0, fmt.Errorf("Windows 离线识别仅支持 PCM 格式 WAV（当前音频格式码 %d），请转换格式或配置 Whisper / SenseVoiceSmall API", audioFormat)
	}
	if channels < 1 || channels > 2 {
		return nil, 0, fmt.Errorf("WAV 声道数不支持（%d），仅支持单声道或双声道", channels)
	}
	if sampleRate == 0 {
		return nil, 0, fmt.Errorf("WAV 采样率无效（0 Hz）")
	}
	if bitsPerSample != 8 && bitsPerSample != 16 {
		return nil, 0, fmt.Errorf("Windows 离线识别仅支持 8/16-bit PCM WAV（当前 %d-bit）", bitsPerSample)
	}
	if !hasData || dataSize == 0 {
		return nil, 0, fmt.Errorf("音频数据为空，未包含可识别人声")
	}

	blockAlign := channels * (bitsPerSample / 8)
	byteRate64 := uint64(sampleRate) * uint64(blockAlign)
	if byteRate64 > 0xFFFFFFFF || uint64(36)+uint64(dataSize) > 0xFFFFFFFF {
		return nil, 0, fmt.Errorf("WAV 参数超出有效范围")
	}
	byteRate := uint32(byteRate64)

	canonical := make([]byte, 44+int(dataSize))
	copy(canonical[0:4], "RIFF")
	binary.LittleEndian.PutUint32(canonical[4:8], 36+dataSize)
	copy(canonical[8:12], "WAVE")
	copy(canonical[12:16], "fmt ")
	binary.LittleEndian.PutUint32(canonical[16:20], 16)
	binary.LittleEndian.PutUint16(canonical[20:22], 1)
	binary.LittleEndian.PutUint16(canonical[22:24], channels)
	binary.LittleEndian.PutUint32(canonical[24:28], sampleRate)
	binary.LittleEndian.PutUint32(canonical[28:32], byteRate)
	binary.LittleEndian.PutUint16(canonical[32:34], blockAlign)
	binary.LittleEndian.PutUint16(canonical[34:36], bitsPerSample)
	copy(canonical[36:40], "data")
	binary.LittleEndian.PutUint32(canonical[40:44], dataSize)
	copy(canonical[44:], wavBytes[dataStart:dataStart+int(dataSize)])
	return canonical, dataSize, nil
}

// validatePCMWav safely parses RIFF/WAVE subchunks and ensures the audio is a valid 8/16-bit PCM WAV
// with non-empty data before passing it to Windows SpeechRecognitionEngine (which hangs on non-PCM/corrupt headers).
func validatePCMWav(wavBytes []byte) (uint32, error) {
	_, dataSize, err := canonicalizePCMWav(wavBytes)
	return dataSize, err
}

func sanitizePowerShellStderr(raw string) string {
	s := strings.TrimSpace(raw)
	if s == "" {
		return ""
	}
	hasCLIXML := strings.HasPrefix(s, "#< CLIXML") || strings.Contains(s, "<Objs ")
	if !hasCLIXML {
		return s
	}

	var xmlErrLines []string
	var plainBuf strings.Builder
	rest := s
	for {
		start := strings.Index(rest, "<Objs")
		if start < 0 {
			plainBuf.WriteString(rest)
			break
		}
		plainBuf.WriteString(rest[:start])
		end := strings.Index(rest[start:], "</Objs>")
		var xmlChunk string
		if end >= 0 {
			xmlChunk = rest[start : start+end+len("</Objs>")]
			rest = rest[start+end+len("</Objs>"):]
		} else {
			xmlChunk = rest[start:]
			rest = ""
		}
		var objs struct {
			Strings []struct {
				Stream string `xml:"S,attr"`
				Value  string `xml:",chardata"`
			} `xml:"S"`
		}
		if err := xml.Unmarshal([]byte(xmlChunk), &objs); err == nil {
			for _, item := range objs.Strings {
				if item.Stream != "" && item.Stream != "Error" {
					continue
				}
				text := strings.ReplaceAll(item.Value, "_x000D__x000A_", "\n")
				text = strings.ReplaceAll(text, "_x000A_", "\n")
				text = strings.ReplaceAll(text, "_x000D_", "\n")
				for _, line := range strings.Split(text, "\n") {
					line = strings.TrimSpace(line)
					if line == "" ||
						strings.HasPrefix(line, "At line:") ||
						strings.HasPrefix(line, "+ ") ||
						strings.HasPrefix(line, "+ CategoryInfo") ||
						strings.HasPrefix(line, "+ FullyQualifiedErrorId") ||
						strings.HasPrefix(line, "所在位置 行:") {
						continue
					}
					xmlErrLines = append(xmlErrLines, line)
				}
			}
		}
	}

	var plainLines []string
	for _, line := range strings.Split(plainBuf.String(), "\n") {
		line = strings.TrimSpace(line)
		if line == "" || strings.HasPrefix(line, "#< CLIXML") {
			continue
		}
		plainLines = append(plainLines, line)
	}
	if len(plainLines) > 0 {
		return strings.Join(plainLines, " ")
	}
	if len(xmlErrLines) > 0 {
		return strings.Join(xmlErrLines, " ")
	}
	return "PowerShell 执行失败"
}

func transcribeWindowsOfflineWAV(ctx context.Context, wavBytes []byte) (string, error) {
	wavBytes = ensureValidWavHeader(wavBytes)
	canonicalWAV, _, err := canonicalizePCMWav(wavBytes)
	if err != nil {
		return "", err
	}

	tmpFile, err := os.CreateTemp("", "zhimei_stt_*.wav")
	if err != nil {
		return "", err
	}
	tmpPath := tmpFile.Name()
	defer os.Remove(tmpPath)
	if _, err := tmpFile.Write(canonicalWAV); err != nil {
		_ = tmpFile.Close()
		return "", err
	}
	_ = tmpFile.Close()

	escapedPath := strings.ReplaceAll(tmpPath, "'", "''")
	psScript := fmt.Sprintf(`
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$engine = $null
$fs = $null
try {
    Add-Type -AssemblyName System.Speech
    $recognizers = [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers()
    $target = $recognizers | Where-Object { $_.Culture.Name -like 'zh*' } | Select-Object -First 1
    if ($null -eq $target) { $target = $recognizers | Select-Object -First 1 }
    if ($null -eq $target) {
        [Console]::Error.WriteLine('本机未安装 Windows 离线语音识别包')
        exit 2
    }
    $engine = New-Object System.Speech.Recognition.SpeechRecognitionEngine($target)
    $engine.LoadGrammar((New-Object System.Speech.Recognition.DictationGrammar))
    $fs = [System.IO.File]::OpenRead('%s')
    $engine.SetInputToWaveStream($fs)
    $parts = New-Object System.Collections.Generic.List[string]
    $maxTurns = 200
    for ($i = 0; $i -lt $maxTurns -and $fs.Position -lt $fs.Length; $i++) {
        $r = $null
        try {
            $r = $engine.Recognize()
        } catch [System.Management.Automation.MethodInvocationException] {
            if (($_.Exception.InnerException -is [System.InvalidOperationException]) -and ($fs.Position -ge $fs.Length)) {
                break
            }
            throw
        }
        if ($null -eq $r) {
            if ($fs.Position -ge $fs.Length) { break }
            continue
        }
        if (-not [string]::IsNullOrWhiteSpace($r.Text)) {
            $parts.Add($r.Text.Trim())
        }
    }
    [Console]::Write(($parts -join ''))
} catch {
    $msg = $_.Exception.Message
    if ($null -ne $_.Exception.InnerException -and -not [string]::IsNullOrWhiteSpace($_.Exception.InnerException.Message)) {
        $msg = $_.Exception.InnerException.Message
    }
    if ([string]::IsNullOrWhiteSpace($msg)) {
        $msg = $_.ToString()
    }
    [Console]::Error.WriteLine($msg)
    exit 1
} finally {
    if ($null -ne $engine) {
        try { $engine.SetInputToNull() } catch {}
        $engine.Dispose()
    }
    if ($null -ne $fs) { $fs.Dispose() }
}
`, escapedPath)

	encoded := encodeUTF16LEBase64(psScript)
	runCtx, cancel := context.WithTimeout(ctx, 25*time.Second)
	defer cancel()

	cmd := exec.CommandContext(runCtx, "powershell.exe",
		"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
		"-OutputFormat", "Text", "-EncodedCommand", encoded)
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
	errMsg := sanitizePowerShellStderr(stderr.String())
	if errMsg == "" {
		errMsg = runErr.Error()
	}
	return "", fmt.Errorf("Windows 离线识别失败：%s", errMsg)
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

// SynthesizeTestSpeechWAV returns in-memory WAV bytes for Web Console STT self-testing without mutating state.json or uploads/.
// If cfg's TTS is ready and WAV-compatible it uses it in memory; otherwise on Windows it falls back to key-free
// SpeechSynthesizer, and finally to media.BuildSampleWAV(2).
func (s *Service) SynthesizeTestSpeechWAV(ctx context.Context, cfg model.AgentConfig, text string) []byte {
	clean := strings.TrimSpace(text)
	if clean == "" {
		clean = "你好，测试语音转文字功能是否正常。"
	}
	triedWindowsTTS := false
	if isTtsReady(cfg) {
		if strings.EqualFold(cfg.TtsProviderMode, "openai_api") {
			if wav, err := s.synthesizeOpenAITTSWavBytes(ctx, cfg, clean); err == nil && len(wav) >= 44 {
				return wav
			}
		} else if strings.EqualFold(cfg.TtsProviderMode, "windows_local") && runtime.GOOS == "windows" {
			triedWindowsTTS = true
			if wav, err := windowsOfflineTTSBytesFn(ctx, cfg, clean); err == nil && len(wav) >= 44 {
				return wav
			}
		}
	}
	if !triedWindowsTTS && runtime.GOOS == "windows" {
		if wav, err := windowsOfflineTTSBytesFn(ctx, cfg, clean); err == nil && len(wav) >= 44 {
			return wav
		}
	}
	return media.BuildSampleWAV(2)
}

func (s *Service) synthesizeOpenAITTSWavBytes(ctx context.Context, cfg model.AgentConfig, text string) ([]byte, error) {
	baseURL, apiKey := resolveTtsCredentials(cfg)
	if baseURL == "" || apiKey == "" || strings.TrimSpace(cfg.TtsModel) == "" {
		return nil, fmt.Errorf("tts not configured")
	}
	endpoint := buildEndpoint(baseURL, "/audio/speech")
	speed := cfg.TtsSpeed
	if speed < 0.5 || speed > 2.0 {
		speed = 1.0
	}
	voice := strings.TrimSpace(cfg.TtsVoice)
	if voice == "" {
		voice = "alloy"
	}
	payloadBytes, _ := json.Marshal(map[string]any{
		"model":           cfg.TtsModel,
		"input":           text,
		"voice":           voice,
		"response_format": "wav",
		"speed":           speed,
	})
	reqCtx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(reqCtx, http.MethodPost, endpoint, bytes.NewReader(payloadBytes))
	if err != nil {
		return nil, err
	}
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Authorization", "Bearer "+apiKey)
	resp, err := s.httpClient.Do(req)
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return nil, fmt.Errorf("HTTP %d", resp.StatusCode)
	}
	body, err := io.ReadAll(io.LimitReader(resp.Body, 15*1024*1024))
	if err != nil || len(body) < 44 || string(body[:4]) != "RIFF" {
		return nil, fmt.Errorf("non-wav response")
	}
	return body, nil
}

func synthesizeWindowsOfflineWAVBytes(ctx context.Context, cfg model.AgentConfig, text string) ([]byte, error) {
	if runtime.GOOS != "windows" {
		return nil, fmt.Errorf("非 Windows 环境")
	}
	tmpTxtFile, err := os.CreateTemp("", "zhimei_stt_tts_*.txt")
	if err != nil {
		return nil, err
	}
	tmpTxt := tmpTxtFile.Name()
	if _, wErr := tmpTxtFile.WriteString(text); wErr != nil {
		_ = tmpTxtFile.Close()
		_ = os.Remove(tmpTxt)
		return nil, wErr
	}
	_ = tmpTxtFile.Close()
	defer os.Remove(tmpTxt)

	tmpWavFile, err := os.CreateTemp("", "zhimei_stt_tts_*.wav")
	if err != nil {
		return nil, err
	}
	tmpWav := tmpWavFile.Name()
	_ = tmpWavFile.Close()
	defer os.Remove(tmpWav)

	rate := int((cfg.TtsSpeed - 1.0) * 6.0)
	if rate < -6 {
		rate = -6
	}
	if rate > 6 {
		rate = 6
	}
	voiceName := strings.ReplaceAll(strings.TrimSpace(cfg.WindowsTtsVoiceName), "'", "''")
	txtEsc := strings.ReplaceAll(tmpTxt, "'", "''")
	wavEsc := strings.ReplaceAll(tmpWav, "'", "''")

	ps := fmt.Sprintf(`
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
Add-Type -AssemblyName System.Speech
$s = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {
    $voiceName = '%s'
    $chosen = $null
    if (-not [string]::IsNullOrWhiteSpace($voiceName)) {
        $chosen = $s.GetInstalledVoices() | Where-Object { $_.Enabled -and $_.VoiceInfo.Name -eq $voiceName } | Select-Object -First 1
    }
    if ($null -eq $chosen) {
        $chosen = $s.GetInstalledVoices() | Where-Object { $_.Enabled -and $_.VoiceInfo.Culture.Name -like 'zh*' } | Select-Object -First 1
    }
    if ($null -ne $chosen) {
        $s.SelectVoice($chosen.VoiceInfo.Name)
    }
    $s.Rate = %d
    $s.SetOutputToWaveFile('%s')
    $txt = [IO.File]::ReadAllText('%s', [Text.Encoding]::UTF8)
    $s.Speak($txt)
    $s.SetOutputToNull()
} finally {
    $s.Dispose()
}
`, voiceName, rate, wavEsc, txtEsc)

	runCtx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	cmd := exec.CommandContext(runCtx, "powershell.exe", "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", encodeUTF16LEBase64(ps))
	outBytes, runErr := cmd.CombinedOutput()
	if runErr != nil {
		errMsg := sanitizePowerShellStderr(string(outBytes))
		if errMsg == "" {
			errMsg = runErr.Error()
		}
		return nil, fmt.Errorf("Windows 本地语音合成失败：%s", errMsg)
	}
	wavBytes, readErr := os.ReadFile(tmpWav)
	if readErr != nil || len(wavBytes) < 44 {
		return nil, fmt.Errorf("Windows 本地语音合成未生成有效音频")
	}
	return wavBytes, nil
}
