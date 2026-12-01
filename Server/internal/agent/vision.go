package agent

import (
	"context"
	"encoding/base64"
	"fmt"
	"strings"
	"time"

	"zhimei-mock-im-server/internal/model"
)

func hasDedicatedVisionAPI(cfg model.AgentConfig) bool {
	return cfg.VisionEnabled &&
		!cfg.VisionUseMainAPI &&
		strings.TrimSpace(cfg.VisionBaseURL) != "" &&
		strings.TrimSpace(cfg.VisionAPIKey) != "" &&
		strings.TrimSpace(cfg.VisionModel) != ""
}

// LoadImageAsDataURI reads a local uploaded (or remote) image and encodes it as a base64 data URI
// ready for OpenAI-compatible multimodal image_url payloads.
func (s *Service) LoadImageAsDataURI(ctx context.Context, imageURL string) (string, error) {
	raw, _, mimeType, err := s.resolveMediaBytes(ctx, imageURL, 8*1024*1024)
	if err != nil {
		return "", err
	}
	if !strings.HasPrefix(mimeType, "image/") {
		mimeType = "image/jpeg"
	}
	return "data:" + mimeType + ";base64," + base64.StdEncoding.EncodeToString(raw), nil
}

func resolveVisionCredentials(cfg model.AgentConfig) (baseURL, apiKey, visionModel string) {
	baseURL, apiKey, visionModel = strings.TrimSpace(cfg.LlmBaseURL), strings.TrimSpace(cfg.LlmAPIKey), strings.TrimSpace(cfg.LlmModel)
	if !cfg.VisionUseMainAPI {
		baseURL = strings.TrimSpace(cfg.VisionBaseURL)
		apiKey = strings.TrimSpace(cfg.VisionAPIKey)
		visionModel = strings.TrimSpace(cfg.VisionModel)
	}
	return baseURL, apiKey, visionModel
}

// DescribeImageBytes calls the configured Vision model on raw in-memory image bytes
// without writing anything to uploads/ or state.json.
func (s *Service) DescribeImageBytes(ctx context.Context, cfg model.AgentConfig, raw []byte, mimeType, questionHint string) (description string, modelUsed string, err error) {
	if !cfg.VisionEnabled {
		return "", "", fmt.Errorf("图像理解开关已关闭")
	}
	baseURL, apiKey, visionModel := resolveVisionCredentials(cfg)
	if baseURL == "" || apiKey == "" || visionModel == "" {
		return "", "", fmt.Errorf("尚未配置视觉模型（请填写主模型或独立图像理解模型的 Base URL / API Key / Model）")
	}
	if err := validateHTTPURL(baseURL); err != nil {
		return "", visionModel, err
	}
	if len(raw) == 0 {
		return "", visionModel, fmt.Errorf("图片内容为空")
	}
	mt := strings.TrimSpace(mimeType)
	if !strings.HasPrefix(strings.ToLower(mt), "image/") {
		mt = "image/png"
	}
	dataURI := "data:" + mt + ";base64," + base64.StdEncoding.EncodeToString(raw)
	return s.describeImageDataURI(ctx, baseURL, apiKey, visionModel, dataURI, questionHint)
}

// DescribeImage calls the configured Vision model (dedicated VLM or multimodal main LLM) to produce
// a concise, factual Chinese summary + OCR transcription of an image so even text-only main models
// (like DeepSeek) can understand customer screenshots/photos seamlessly.
func (s *Service) DescribeImage(ctx context.Context, cfg model.AgentConfig, imageURL, questionHint string) (description string, modelUsed string, err error) {
	if !cfg.VisionEnabled {
		return "", "", fmt.Errorf("图像理解开关已关闭")
	}

	baseURL, apiKey, visionModel := resolveVisionCredentials(cfg)
	if baseURL == "" || apiKey == "" || visionModel == "" {
		return "", "", fmt.Errorf("尚未配置视觉模型（请填写主模型或独立图像理解模型的 Base URL / API Key / Model）")
	}
	if err := validateHTTPURL(baseURL); err != nil {
		return "", visionModel, err
	}

	dataURI, err := s.LoadImageAsDataURI(ctx, imageURL)
	if err != nil {
		return "", visionModel, err
	}
	return s.describeImageDataURI(ctx, baseURL, apiKey, visionModel, dataURI, questionHint)
}

func (s *Service) describeImageDataURI(ctx context.Context, baseURL, apiKey, visionModel, dataURI, questionHint string) (string, string, error) {
	prompt := "请用简洁客观的中文详细描述这张图片的核心内容；如果图片中包含文字、截图、商品信息、报错、价格或聊天记录，请准确提取其中的关键文字信息（控制在 260 字以内，不要使用 Markdown 语法）。"
	if strings.TrimSpace(questionHint) != "" {
		prompt += "\n对方同时提问：" + truncateRunes(questionHint, 120)
	}

	endpoint := buildEndpoint(baseURL, "/chat/completions")
	messages := []chatMessage{
		{
			Role: "user",
			Content: []map[string]any{
				{"type": "text", "text": prompt},
				{"type": "image_url", "image_url": map[string]any{"url": dataURI}},
			},
		},
	}

	res, err := s.callChatTurnWithRetry(ctx, endpoint, apiKey, visionModel, 512, messages, nil, 45*time.Second)
	if err != nil {
		return "", visionModel, err
	}
	desc := cleanModelText(res.Content)
	if desc == "" {
		return "", visionModel, fmt.Errorf("视觉模型返回空描述")
	}
	return desc, visionModel, nil
}
