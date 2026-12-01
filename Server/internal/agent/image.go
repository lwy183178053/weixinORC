package agent

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"strings"
	"time"

	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

func resolveImageCredentials(cfg model.AgentConfig) (string, string) {
	if cfg.ImageGenUseMainAPI {
		return strings.TrimSpace(cfg.LlmBaseURL), strings.TrimSpace(cfg.LlmAPIKey)
	}
	return strings.TrimSpace(cfg.ImageGenBaseURL), strings.TrimSpace(cfg.ImageGenAPIKey)
}

func isImageGenReady(cfg model.AgentConfig) bool {
	if !cfg.ImageGenEnabled {
		return false
	}
	u, k := resolveImageCredentials(cfg)
	return u != "" && k != "" && strings.TrimSpace(cfg.ImageGenModel) != ""
}

// GenerateImage calls the configured OpenAI-compatible /images/generations endpoint,
// saves the resulting image into the server media store, and returns its accessible HTTP URL.
func (s *Service) GenerateImage(ctx context.Context, cfg model.AgentConfig, prompt string) (*model.UploadedFileRecord, string, error) {
	if !cfg.ImageGenEnabled {
		return nil, "", fmt.Errorf("AI 生图开关已关闭")
	}
	prompt = strings.TrimSpace(prompt)
	if prompt == "" {
		return nil, "", fmt.Errorf("生图提示词不能为空")
	}
	baseURL, apiKey := resolveImageCredentials(cfg)
	if baseURL == "" || apiKey == "" || strings.TrimSpace(cfg.ImageGenModel) == "" {
		return nil, "", fmt.Errorf("生图 API 配置不完整（请检查接口地址、API Key 与模型名称）")
	}
	if err := validateHTTPURL(baseURL); err != nil {
		return nil, "", err
	}

	start := time.Now()
	endpoint := buildEndpoint(baseURL, "/images/generations")
	size := strings.TrimSpace(cfg.ImageGenSize)
	if size == "" {
		size = "1024x1024"
	}

	reqBody := map[string]any{
		"model":  cfg.ImageGenModel,
		"prompt": prompt,
		"n":      1,
		"size":   size,
	}
	payloadBytes, err := json.Marshal(reqBody)
	if err != nil {
		return nil, "", err
	}

	reqCtx, cancel := context.WithTimeout(ctx, 120*time.Second)
	defer cancel()

	req, err := http.NewRequestWithContext(reqCtx, http.MethodPost, endpoint, bytes.NewReader(payloadBytes))
	if err != nil {
		return nil, "", err
	}
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Authorization", "Bearer "+apiKey)

	resp, err := s.httpClient.Do(req)
	if err != nil {
		return nil, "", fmt.Errorf("生图请求失败：%w", err)
	}
	defer resp.Body.Close()

	body, err := io.ReadAll(io.LimitReader(resp.Body, 24*1024*1024))
	if err != nil {
		return nil, "", fmt.Errorf("读取生图响应失败：%w", err)
	}
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return nil, "", fmt.Errorf("HTTP %d：%s", resp.StatusCode, extractAPIError(body))
	}

	var parsed struct {
		Data []struct {
			B64JSON string `json:"b64_json"`
			URL     string `json:"url"`
		} `json:"data"`
		Images []struct {
			B64JSON string `json:"b64_json"`
			URL     string `json:"url"`
		} `json:"images"`
	}
	if err := json.Unmarshal(body, &parsed); err != nil {
		return nil, "", fmt.Errorf("解析生图响应失败：%w", err)
	}

	var b64Str, imgURL string
	if len(parsed.Data) > 0 {
		b64Str = strings.TrimSpace(parsed.Data[0].B64JSON)
		imgURL = strings.TrimSpace(parsed.Data[0].URL)
	} else if len(parsed.Images) > 0 {
		b64Str = strings.TrimSpace(parsed.Images[0].B64JSON)
		imgURL = strings.TrimSpace(parsed.Images[0].URL)
	}

	var imgBytes []byte
	ext := ".png"

	if b64Str != "" {
		decoded, decErr := base64.StdEncoding.DecodeString(b64Str)
		if decErr != nil {
			return nil, "", fmt.Errorf("解码 b64_json 图片失败：%w", decErr)
		}
		imgBytes = decoded
		if g := media.GuessExtFromBytes(imgBytes); g != ".bin" {
			ext = g
		}
	} else if imgURL != "" {
		if err := validateHTTPURL(imgURL); err != nil {
			return nil, "", fmt.Errorf("生成图片地址无效：%w", err)
		}
		dlReq, err := http.NewRequestWithContext(reqCtx, http.MethodGet, imgURL, nil)
		if err != nil {
			return nil, "", err
		}
		dlResp, err := s.httpClient.Do(dlReq)
		if err != nil {
			return nil, "", fmt.Errorf("下载生成图片失败：%w", err)
		}
		defer dlResp.Body.Close()
		if dlResp.StatusCode < 200 || dlResp.StatusCode >= 300 {
			return nil, "", fmt.Errorf("下载生成图片返回 HTTP %d", dlResp.StatusCode)
		}
		imgBytes, err = io.ReadAll(io.LimitReader(dlResp.Body, 15*1024*1024))
		if err != nil {
			return nil, "", fmt.Errorf("读取图片数据失败：%w", err)
		}
		ct := strings.ToLower(dlResp.Header.Get("Content-Type"))
		if strings.Contains(ct, "jpeg") || strings.Contains(strings.ToLower(imgURL), ".jpg") {
			ext = ".jpg"
		} else if strings.Contains(ct, "webp") {
			ext = ".webp"
		} else if g := media.GuessExtFromBytes(imgBytes); g != ".bin" {
			ext = g
		}
	}

	if len(imgBytes) < 64 {
		return nil, "", fmt.Errorf("生图接口返回中未找到 b64_json 或 url 图片数据")
	}

	name := "agent_img_" + store.RandomHex(4) + ext
	rec, err := s.saveMedia(name, imgBytes)
	if err != nil {
		return nil, "", err
	}
	elapsed := time.Since(start).Milliseconds()
	detail := fmt.Sprintf("生图成功（%s，%d KB，耗时 %d ms）", cfg.ImageGenModel, (len(imgBytes)+1023)/1024, elapsed)
	s.store.AddEvent("OK", "AGENT_IMG", "", detail, rec.FileURL)
	return rec, detail, nil
}
