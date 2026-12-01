package model

import (
	"time"

	"zhimei-mock-im-server/internal/ws"
)

// DefaultSystemPrompt is the default persona for the backend IM Agent.
const DefaultSystemPrompt = "你是智美 IM 服务端内置的智能客服与业务顾问 Agent。请基于当前对话上下文与参考话术，给出专业、清晰、自然、可直接发送给客户的中文纯文本回复。严禁输出 Markdown 标题/加粗/代码块，不要编造未提及的价格或承诺。"

type OrgRecord struct {
	OrgLicense string `json:"org_license"`
	OrgName    string `json:"org_name"`
	Note       string `json:"note"`
	Disabled   bool   `json:"disabled"`
	CreatedAt  string `json:"created_at"`
}

type PersonalLicenseRecord struct {
	PersonalLicense  string `json:"personal_license"`
	OrgLicense       string `json:"org_license"`
	ThirdAccountID   int    `json:"third_account_id"`
	Label            string `json:"label"`
	Disabled         bool   `json:"disabled"`
	Bound            bool   `json:"bound"`
	Platform         string `json:"platform"` // "" | "wechat" | "wechat_work"
	BoundUserID      string `json:"bound_user_id"`
	BoundDisplayName string `json:"bound_display_name"`
	BoundAvatarURL   string `json:"bound_avatar_url"`
	BoundAt          string `json:"bound_at"`
	CreatedAt        string `json:"created_at"`
}

type UploadedFileRecord struct {
	FileID           string `json:"file_id"`
	OriginalFilename string `json:"original_filename"`
	StoredPath       string `json:"stored_path"`
	FileURL          string `json:"file_url"`
	FileSize         int64  `json:"file_size"`
	FileCategory     string `json:"file_category"`
	MimeType         string `json:"mime_type"`
	UploadTime       string `json:"upload_time"`
}

type LiveSession struct {
	ConnectorID     string
	OrgLicense      string
	PersonalLicense string
	ThirdAccountID  int
	Platform        string
	UserID          string
	DisplayName     string
	AvatarURL       string
	Version         string
	ConnectorType   string
	InstanceID      string
	ConnectedAt     string
	LastHeartbeatAt string
	WeChatReady     bool
	ReadyReason     string
	WS              *ws.Conn
}

type LiveSessionDTO struct {
	ConnectorID     string `json:"connector_id"`
	OrgLicense      string `json:"org_license"`
	OrgName         string `json:"org_name"`
	PersonalLicense string `json:"personal_license"`
	LicenseLabel    string `json:"license_label"`
	ThirdAccountID  int    `json:"third_account_id"`
	Platform        string `json:"platform"`
	UserID          string `json:"user_id"`
	DisplayName     string `json:"display_name"`
	AvatarURL       string `json:"avatar_url"`
	Version         string `json:"version"`
	ConnectorType   string `json:"connector_type,omitempty"`
	InstanceID      string `json:"instance_id"`
	ConnectedAt     string `json:"connected_at"`
	LastHeartbeatAt string `json:"last_heartbeat_at"`
	WeChatReady     bool   `json:"wechat_ready"`
	ReadyReason     string `json:"ready_reason"`
}

type MessageRecord struct {
	ID                string         `json:"id"`
	Direction         string         `json:"direction"` // "uplink" | "downlink"
	Platform          string         `json:"platform"`
	PersonalLicense   string         `json:"personal_license"`
	ThirdAccountID    int            `json:"third_account_id"`
	ExternalID        string         `json:"external_id"`
	TargetType        string         `json:"target_type"`
	ContentType       string         `json:"content_type"`
	Content           string         `json:"content"`
	ContentAttributes map[string]any `json:"content_attributes,omitempty"`
	SenderType        string         `json:"sender_type,omitempty"`
	SenderExternalID  string         `json:"sender_external_id,omitempty"`
	ContactName       string         `json:"contact_name,omitempty"`
	AtList            []string       `json:"at_list,omitempty"`
	Status            string         `json:"status"` // "received" | "queued" | "pending" | "retrying" | "sent" | "failed"
	ErrorMessage      string         `json:"error_message,omitempty"`
	RetryCount        int            `json:"retry_count,omitempty"`
	MaxRetries        int            `json:"max_retries,omitempty"`
	NextRetryAt       int64          `json:"next_retry_at,omitempty"`
	UpdatedAt         string         `json:"updated_at,omitempty"`
	Transcript        string         `json:"transcript,omitempty"` // Voice-to-text transcript or Vision image summary
	Recalled          bool           `json:"recalled,omitempty"`
	Timestamp         string         `json:"timestamp"`
	ActiveDispatchID  string         `json:"-"` // Latest wire message_id sent to client (allows fresh ID on retry while updating same bubble)
	DispatchedAt      int64          `json:"-"` // UnixMilli when pending delivery started (for receipt timeout watchdog)
}

// PendingDownlink holds an automated downlink message queued while the target connector
// is transiently offline or reporting WeChatReady=false (e.g. screen lock / reconnect).
type PendingDownlink struct {
	MsgID             string
	Platform          string
	PersonalLicense   string
	ThirdAccountID    int
	ExternalID        string
	TargetType        string
	ContentType       string
	Content           string
	ContentAttributes map[string]any
	AtList            []string
	RetryCount        int
	MaxRetries        int
	QueuedAt          time.Time
}

type ContactRecord struct {
	Key                string         `json:"key"`
	Platform           string         `json:"platform"`
	ThirdAccountID     int            `json:"third_account_id"`
	ExternalID         string         `json:"external_id"`
	Name               string         `json:"name"`
	RemarkName         string         `json:"remark_name"`
	Notes              string         `json:"notes"`
	AvatarURL          string         `json:"avatar_url"`
	Phone              string         `json:"phone"`
	WeChat             string         `json:"wechat"`
	Gender             int            `json:"gender"`
	LastActiveTs       int64          `json:"last_active_ts"`
	LastMessageSummary string         `json:"last_message_summary,omitempty"`
	AdditionalInfo     map[string]any `json:"additional_info,omitempty"`
	UpdatedAt          string         `json:"updated_at"`
}

type GroupRecord struct {
	Key                string           `json:"key"`
	Platform           string           `json:"platform"`
	ThirdAccountID     int              `json:"third_account_id"`
	ExternalID         string           `json:"external_id"`
	Name               string           `json:"name"`
	AvatarURL          string           `json:"avatar_url"`
	MemberCount        int              `json:"member_count"`
	MyNickname         string           `json:"my_nickname,omitempty"`
	Announcement       string           `json:"announcement,omitempty"`
	GroupCategory      string           `json:"group_category,omitempty"`
	LastActiveTs       int64            `json:"last_active_ts"`
	LastMessageSummary string           `json:"last_message_summary,omitempty"`
	Members            []map[string]any `json:"members,omitempty"`
	UpdatedAt          string           `json:"updated_at"`
}

type AvatarUpdateItem struct {
	TargetType string `json:"target_type"` // "person" | "group"
	ExternalID string `json:"external_id"`
	AvatarURL  string `json:"avatar_url"`
}

type DirectoryItem struct {
	ExternalID    string `json:"external_id"`
	TargetType    string `json:"target_type"` // "person" | "group"
	Platform      string `json:"platform"`
	Name          string `json:"name"`
	RemarkName    string `json:"remark_name,omitempty"`
	DisplayName   string `json:"display_name"`
	AvatarURL     string `json:"avatar_url"`
	MemberCount   int    `json:"member_count,omitempty"`
	MembersLoaded int    `json:"members_loaded,omitempty"`
	WeChat        string `json:"wechat,omitempty"`
	Phone         string `json:"phone,omitempty"`
	LastPreview   string `json:"last_preview,omitempty"`
	LastActiveTs  int64  `json:"last_active_ts"`
	HasLiveMsg    bool   `json:"has_live_msg,omitempty"`
}

type EventLogRecord struct {
	Time     string `json:"time"`
	Level    string `json:"level"` // "INFO" | "OK" | "WARN" | "ERR"
	Category string `json:"category"`
	Platform string `json:"platform,omitempty"`
	Summary  string `json:"summary"`
	Detail   string `json:"detail,omitempty"`
}

// WSEnvelope is the standard JSON frame exchanged over /platform/ws.
type WSEnvelope struct {
	Type           string         `json:"type"`
	MessageID      string         `json:"message_id"`
	Timestamp      string         `json:"timestamp"`
	ConnectorID    any            `json:"connector_id,omitempty"`
	ThirdAccountID any            `json:"third_account_id,omitempty"`
	Data           map[string]any `json:"data"`
	RequiresAck    bool           `json:"requires_ack,omitempty"`
}

// AgentExample represents one Q&A example or direct-match rule for the backend Agent.
type AgentExample struct {
	ID              string `json:"id"`
	Category        string `json:"category"`
	QuestionPattern string `json:"question_pattern"`
	AnswerExample   string `json:"answer_example"`
	DirectMatch     bool   `json:"direct_match"`
	Enabled         bool   `json:"enabled"`
}

// AgentConfig holds the entire backend AI / Multimodal Agent configuration
// (Chat LLM, Image Generation API, TTS Voice Synthesis, triggers, safety rules, and examples).
type AgentConfig struct {
	// Master switches & trigger policies
	Enabled               bool   `json:"enabled"`
	ReplyWeChat           bool   `json:"reply_wechat"`
	ReplyWeCom            bool   `json:"reply_wecom"`
	ReplyDirectChat       bool   `json:"reply_direct_chat"`
	ReplyGroupChat        bool   `json:"reply_group_chat"`
	GroupRequireMention   bool   `json:"group_require_mention"`
	ExtraTriggerNames     string `json:"extra_trigger_names"`
	CooldownSeconds       int    `json:"cooldown_seconds"`
	BurstMergeMs          int    `json:"burst_merge_ms"` // Debounce window (ms) to merge rapid consecutive customer messages; 0 disables
	MaxReplyChars         int    `json:"max_reply_chars"`
	BlockedKeywords       string `json:"blocked_keywords"`
	FallbackReply         string `json:"fallback_reply"`
	MockReplyWhenNoAPIKey bool   `json:"mock_reply_when_no_api_key"`

	// Multimodal orchestration
	ReplyMode              string `json:"reply_mode"` // "auto" | "text_only" | "always_voice"
	VoiceReplyAlsoSendText bool   `json:"voice_reply_also_send_text"`
	SystemPrompt           string `json:"system_prompt"`

	// Main Chat LLM (OpenAI-compatible /chat/completions)
	LlmEnabled       bool   `json:"llm_enabled"`
	LlmBaseURL       string `json:"llm_base_url"`
	LlmAPIKey        string `json:"llm_api_key"`
	LlmModel         string `json:"llm_model"`
	LlmTimeoutSec    int    `json:"llm_timeout_sec"`
	WebSearchEnabled bool   `json:"web_search_enabled"`

	// Independent Image Generation API (/images/generations)
	ImageGenEnabled    bool   `json:"image_gen_enabled"`
	ImageGenUseMainAPI bool   `json:"image_gen_use_main_api"`
	ImageGenBaseURL    string `json:"image_gen_base_url"`
	ImageGenAPIKey     string `json:"image_gen_api_key"`
	ImageGenModel      string `json:"image_gen_model"`
	ImageGenSize       string `json:"image_gen_size"`

	// Independent Voice Synthesis (TTS: Windows local offline OR OpenAI /audio/speech)
	TtsEnabled          bool    `json:"tts_enabled"`
	TtsProviderMode     string  `json:"tts_provider_mode"` // "windows_local" | "openai_api"
	TtsUseMainAPI       bool    `json:"tts_use_main_api"`
	TtsBaseURL          string  `json:"tts_base_url"`
	TtsAPIKey           string  `json:"tts_api_key"`
	TtsModel            string  `json:"tts_model"`
	TtsVoice            string  `json:"tts_voice"`
	WindowsTtsVoiceName string  `json:"windows_tts_voice_name"`
	TtsSpeed            float64 `json:"tts_speed"`

	// Image Understanding (Vision / VLM: reuse multimodal main LLM OR dedicated Vision API)
	VisionEnabled    bool   `json:"vision_enabled"`
	VisionUseMainAPI bool   `json:"vision_use_main_api"`
	VisionBaseURL    string `json:"vision_base_url"`
	VisionAPIKey     string `json:"vision_api_key"`
	VisionModel      string `json:"vision_model"`

	// Voice-to-Text Understanding (STT / ASR: auto -> OpenAI /audio/transcriptions or Windows offline zh-CN)
	SttEnabled      bool   `json:"stt_enabled"`
	SttProviderMode string `json:"stt_provider_mode"` // "auto" | "windows_local" | "openai_api"
	SttUseMainAPI   bool   `json:"stt_use_main_api"`
	SttBaseURL      string `json:"stt_base_url"`
	SttAPIKey       string `json:"stt_api_key"`
	SttModel        string `json:"stt_model"`

	// Q&A reference examples
	Examples []AgentExample `json:"examples"`
}

// DefaultAgentConfig returns ready-to-test defaults (works zero-config out of the box,
// and seamlessly upgrades to real OpenAI/DeepSeek/SiliconFlow LLM+ImageGen+TTS once API keys are entered).
func DefaultAgentConfig() AgentConfig {
	return AgentConfig{
		Enabled:                true,
		ReplyWeChat:            true,
		ReplyWeCom:             true,
		ReplyDirectChat:        true,
		ReplyGroupChat:         true,
		GroupRequireMention:    true,
		ExtraTriggerNames:      "智美,小美,助手",
		CooldownSeconds:        6,
		BurstMergeMs:           1800,
		MaxReplyChars:          400,
		BlockedKeywords:        "",
		FallbackReply:          "",
		MockReplyWhenNoAPIKey:  true,
		ReplyMode:              "auto",
		VoiceReplyAlsoSendText: false,
		SystemPrompt:           DefaultSystemPrompt,
		LlmEnabled:             true,
		LlmBaseURL:             "https://api.openai.com/v1",
		LlmAPIKey:              "",
		LlmModel:               "gpt-4o-mini",
		LlmTimeoutSec:          90,
		WebSearchEnabled:       true,
		ImageGenEnabled:        false,
		ImageGenUseMainAPI:     true,
		ImageGenBaseURL:        "https://api.openai.com/v1",
		ImageGenAPIKey:         "",
		ImageGenModel:          "gpt-image-1",
		ImageGenSize:           "1024x1024",
		TtsEnabled:             true,
		TtsProviderMode:        "windows_local",
		TtsUseMainAPI:          true,
		TtsBaseURL:             "https://api.openai.com/v1",
		TtsAPIKey:              "",
		TtsModel:               "tts-1",
		TtsVoice:               "alloy",
		WindowsTtsVoiceName:    "",
		TtsSpeed:               1.0,
		VisionEnabled:          true,
		VisionUseMainAPI:       true,
		VisionBaseURL:          "https://api.openai.com/v1",
		VisionAPIKey:           "",
		VisionModel:            "gpt-4o-mini",
		SttEnabled:             true,
		SttProviderMode:        "auto",
		SttUseMainAPI:          false,
		SttBaseURL:             "https://api.openai.com/v1",
		SttAPIKey:              "",
		SttModel:               "whisper-1",
		Examples: []AgentExample{
			{
				ID:              "ex_hours",
				Category:        "服务咨询",
				QuestionPattern: "工作时间 / 几点上班 / 周末在吗",
				AnswerExample:   "您好，我们的在线服务时间是每天 9:00-21:00，期间随时为您解答，非工作时间留言看到后也会第一时间回复您～",
				DirectMatch:     false,
				Enabled:         true,
			},
			{
				ID:              "ex_price",
				Category:        "报价预约",
				QuestionPattern: "多少钱 / 报价 / 怎么预约",
				AnswerExample:   "您好，具体方案和活动价会根据您的需求略有不同，您可以告诉我您的具体需求与方便时间，我为您整理最新方案并优先安排预约～",
				DirectMatch:     false,
				Enabled:         true,
			},
			{
				ID:              "ex_ping",
				Category:        "快速测试",
				QuestionPattern: "测试 / 在吗 / 你好",
				AnswerExample:   "收到啦！智美 IM 服务端 Agent 已在线，随时为您服务～",
				DirectMatch:     false,
				Enabled:         true,
			},
		},
	}
}

type AgentExecutionRecord struct {
	ID              string   `json:"id"`
	Time            string   `json:"time"`
	Platform        string   `json:"platform"`
	PersonalLicense string   `json:"personal_license"`
	TargetType      string   `json:"target_type"`
	ExternalID      string   `json:"external_id"`
	ContactName     string   `json:"contact_name"`
	TriggerMessage  string   `json:"trigger_message"`
	ReplyText       string   `json:"reply_text"`
	ImageURL        string   `json:"image_url,omitempty"`
	AudioURL        string   `json:"audio_url,omitempty"`
	SourceMode      string   `json:"source_mode"`
	MediaSummary    string   `json:"media_summary"`
	Model           string   `json:"model,omitempty"`
	LatencyMs       int64    `json:"latency_ms"`
	Status          string   `json:"status"` // "sent" | "preview" | "skipped" | "failed"
	Detail          string   `json:"detail,omitempty"`
	ToolsUsed       []string `json:"tools_used,omitempty"`
	Warnings        []string `json:"warnings,omitempty"`
}
