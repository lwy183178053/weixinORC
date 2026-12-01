package agent

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"regexp"
	"runtime"
	"strings"
	"time"
	"unicode/utf16"

	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

var urlStripRe = regexp.MustCompile(`https?://\S+`)

func resolveTtsCredentials(cfg model.AgentConfig) (string, string) {
	if cfg.TtsUseMainAPI {
		return strings.TrimSpace(cfg.LlmBaseURL), strings.TrimSpace(cfg.LlmAPIKey)
	}
	return strings.TrimSpace(cfg.TtsBaseURL), strings.TrimSpace(cfg.TtsAPIKey)
}

func isTtsReady(cfg model.AgentConfig) bool {
	if !cfg.TtsEnabled {
		return false
	}
	if strings.EqualFold(cfg.TtsProviderMode, "windows_local") {
		return runtime.GOOS == "windows"
	}
	u, k := resolveTtsCredentials(cfg)
	return u != "" && k != "" && strings.TrimSpace(cfg.TtsModel) != ""
}

// SynthesizeVoice turns text into an audio file saved in the server media store
// using either Windows built-in offline TTS or OpenAI-compatible /audio/speech API.
func (s *Service) SynthesizeVoice(ctx context.Context, cfg model.AgentConfig, text string) (*model.UploadedFileRecord, string, error) {
	if !cfg.TtsEnabled {
		return nil, "", fmt.Errorf("语音合成开关已关闭")
	}
	clean := strings.TrimSpace(text)
	if clean == "" {
		return nil, "", fmt.Errorf("待合成语音文本为空")
	}
	clean = urlStripRe.ReplaceAllString(clean, "")
	clean = strings.NewReplacer("*", "", "#", "", "`", "").Replace(clean)
	clean = strings.TrimSpace(clean)
	runes := []rune(clean)
	if len(runes) > 450 {
		clean = string(runes[:450])
	}

	if strings.EqualFold(cfg.TtsProviderMode, "windows_local") {
		return s.synthesizeWindowsOfflineTTS(ctx, cfg, clean)
	}
	return s.synthesizeOpenAITTS(ctx, cfg, clean)
}

func (s *Service) synthesizeOpenAITTS(ctx context.Context, cfg model.AgentConfig, text string) (*model.UploadedFileRecord, string, error) {
	baseURL, apiKey := resolveTtsCredentials(cfg)
	if baseURL == "" || apiKey == "" || strings.TrimSpace(cfg.TtsModel) == "" {
		return nil, "", fmt.Errorf("语音合成 API 配置不完整（请检查接口地址、API Key 与模型名）")
	}
	if err := validateHTTPURL(baseURL); err != nil {
		return nil, "", err
	}

	start := time.Now()
	endpoint := buildEndpoint(baseURL, "/audio/speech")
	speed := cfg.TtsSpeed
	if speed < 0.5 || speed > 2.0 {
		speed = 1.0
	}
	voice := strings.TrimSpace(cfg.TtsVoice)
	if voice == "" {
		voice = "alloy"
	}

	formats := []string{"wav", "mp3"}
	var lastErr error

	for _, fmtName := range formats {
		reqObj := map[string]any{
			"model":           cfg.TtsModel,
			"input":           text,
			"voice":           voice,
			"response_format": fmtName,
			"speed":           speed,
		}
		payloadBytes, err := json.Marshal(reqObj)
		if err != nil {
			return nil, "", err
		}

		reqCtx, cancel := context.WithTimeout(ctx, 90*time.Second)
		req, err := http.NewRequestWithContext(reqCtx, http.MethodPost, endpoint, bytes.NewReader(payloadBytes))
		if err != nil {
			cancel()
			return nil, "", err
		}
		req.Header.Set("Content-Type", "application/json")
		req.Header.Set("Authorization", "Bearer "+apiKey)

		resp, err := s.httpClient.Do(req)
		if err != nil {
			cancel()
			lastErr = err
			continue
		}
		body, readErr := io.ReadAll(io.LimitReader(resp.Body, 15*1024*1024))
		resp.Body.Close()
		cancel()

		if readErr != nil {
			lastErr = readErr
			continue
		}
		if resp.StatusCode < 200 || resp.StatusCode >= 300 {
			lastErr = fmt.Errorf("HTTP %d：%s", resp.StatusCode, extractAPIError(body))
			if fmtName == "wav" && (resp.StatusCode == http.StatusBadRequest || resp.StatusCode == http.StatusUnprocessableEntity) {
				continue
			}
			return nil, "", lastErr
		}
		if len(body) < 100 {
			return nil, "", fmt.Errorf("TTS 接口返回的音频流为空")
		}

		ext := ".mp3"
		if fmtName == "wav" && len(body) >= 4 && string(body[:4]) == "RIFF" {
			ext = ".wav"
		}
		rec, err := s.saveMedia("agent_tts_"+store.RandomHex(4)+ext, body)
		if err != nil {
			return nil, "", err
		}
		elapsed := time.Since(start).Milliseconds()
		detail := fmt.Sprintf("TTS API 语音合成成功（%s / %s，%d KB，耗时 %d ms）", cfg.TtsModel, voice, (len(body)+1023)/1024, elapsed)
		s.store.AddEvent("OK", "AGENT_TTS", "", detail, rec.FileURL)
		return rec, detail, nil
	}
	if lastErr == nil {
		lastErr = fmt.Errorf("语音合成失败")
	}
	return nil, "", lastErr
}

func (s *Service) synthesizeWindowsOfflineTTS(ctx context.Context, cfg model.AgentConfig, text string) (*model.UploadedFileRecord, string, error) {
	if runtime.GOOS != "windows" {
		return nil, "", fmt.Errorf("当前服务端非 Windows 系统，无法使用 Windows 离线语音合成，请改用 OpenAI TTS API")
	}

	start := time.Now()
	tmpTxtFile, err := os.CreateTemp("", "zhimei_tts_*.txt")
	if err != nil {
		return nil, "", err
	}
	tmpTxt := tmpTxtFile.Name()
	if _, wErr := tmpTxtFile.WriteString(text); wErr != nil {
		_ = tmpTxtFile.Close()
		_ = os.Remove(tmpTxt)
		return nil, "", wErr
	}
	_ = tmpTxtFile.Close()
	defer os.Remove(tmpTxt)

	tmpWavFile, err := os.CreateTemp("", "zhimei_tts_*.wav")
	if err != nil {
		return nil, "", err
	}
	tmpWav := tmpWavFile.Name()
	_ = tmpWavFile.Close()
	defer os.Remove(tmpWav)

	// Map speed 0.5..2.0 -> SAPI Rate -5..+5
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
$s = $null
try {
    Add-Type -AssemblyName System.Speech
    $s = New-Object System.Speech.Synthesis.SpeechSynthesizer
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
    $nameOut = if ($null -ne $chosen) { $chosen.VoiceInfo.Name } else { '系统默认语音' }
    Write-Output $nameOut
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
    if ($null -ne $s) {
        try { $s.SetOutputToNull() } catch {}
        $s.Dispose()
    }
}
`, voiceName, rate, wavEsc, txtEsc)

	runCtx, cancel := context.WithTimeout(ctx, 40*time.Second)
	defer cancel()
	cmd := exec.CommandContext(runCtx, "powershell.exe",
		"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
		"-OutputFormat", "Text", "-EncodedCommand", encodeUTF16LEBase64(ps))
	var stdout, stderr bytes.Buffer
	cmd.Stdout = &stdout
	cmd.Stderr = &stderr
	if err := cmd.Run(); err != nil {
		errMsg := sanitizePowerShellStderr(stderr.String())
		if errMsg == "" {
			errMsg = sanitizePowerShellStderr(stdout.String())
		}
		if errMsg == "" {
			errMsg = err.Error()
		}
		return nil, "", fmt.Errorf("Windows 本地语音合成失败：%s", errMsg)
	}

	wavBytes, err := os.ReadFile(tmpWav)
	if err != nil || len(wavBytes) < 44 {
		return nil, "", fmt.Errorf("Windows 本地语音合成未生成有效音频")
	}

	rec, err := s.saveMedia("agent_tts_"+store.RandomHex(4)+".wav", wavBytes)
	if err != nil {
		return nil, "", err
	}
	vLabel := strings.TrimSpace(stdout.String())
	if vLabel == "" {
		vLabel = "Windows 离线语音"
	}
	elapsed := time.Since(start).Milliseconds()
	detail := fmt.Sprintf("Windows 本地语音合成成功（%s，%d KB，耗时 %d ms）", vLabel, (len(wavBytes)+1023)/1024, elapsed)
	s.store.AddEvent("OK", "AGENT_TTS", "", detail, rec.FileURL)
	return rec, detail, nil
}

// ListWindowsVoices returns installed Windows SAPI voice names for the Web Console dropdown.
func ListWindowsVoices(ctx context.Context) []string {
	if runtime.GOOS != "windows" {
		return []string{}
	}
	ps := `
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$s = $null
try {
    Add-Type -AssemblyName System.Speech
    $s = New-Object System.Speech.Synthesis.SpeechSynthesizer
    $voices = $s.GetInstalledVoices() | Where-Object { $_.Enabled } | Sort-Object @{Expression={$_.VoiceInfo.Culture.Name -like 'zh*'}; Descending=$true}, @{Expression={$_.VoiceInfo.Name}} | ForEach-Object { $_.VoiceInfo.Name }
    $voices | ForEach-Object { Write-Output $_ }
} finally {
    if ($null -ne $s) { $s.Dispose() }
}
`
	runCtx, cancel := context.WithTimeout(ctx, 10*time.Second)
	defer cancel()
	cmd := exec.CommandContext(runCtx, "powershell.exe",
		"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
		"-OutputFormat", "Text", "-EncodedCommand", encodeUTF16LEBase64(ps))
	var stdout, stderr bytes.Buffer
	cmd.Stdout = &stdout
	cmd.Stderr = &stderr
	if err := cmd.Run(); err != nil {
		return []string{}
	}
	lines := strings.Split(strings.ReplaceAll(stdout.String(), "\r\n", "\n"), "\n")
	res := make([]string, 0, len(lines))
	for _, l := range lines {
		l = strings.TrimSpace(l)
		if l != "" {
			res = append(res, l)
		}
	}
	return res
}

func encodeUTF16LEBase64(s string) string {
	u16 := utf16.Encode([]rune(s))
	b := make([]byte, len(u16)*2)
	for i, v := range u16 {
		b[i*2] = byte(v)
		b[i*2+1] = byte(v >> 8)
	}
	return base64.StdEncoding.EncodeToString(b)
}
