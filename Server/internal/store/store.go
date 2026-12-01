package store

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/ws"
)

const (
	DefaultOrgLicense    = "ORG_ZHIMEI_TEST_2026"
	DefaultOrgName       = "智美测试机构"
	DefaultWeChatLicense = "LIC_WX_DEMO_0001"
	DefaultWeComLicense  = "LIC_WC_DEMO_0002"
)

type persistedState struct {
	NextThirdAccountID int                                     `json:"next_third_account_id"`
	Orgs               map[string]*model.OrgRecord             `json:"orgs"`
	Licenses           map[string]*model.PersonalLicenseRecord `json:"licenses"`
	Files              map[string]*model.UploadedFileRecord    `json:"files"`
	AgentConfig        *model.AgentConfig                      `json:"agent_config,omitempty"`
}

// Store is the thread-safe central repository for organizations, personal licenses,
// live WebSocket sessions, messages, contacts, groups, uploaded media, events, and Agent settings.
type Store struct {
	mu               sync.RWMutex
	uploadsDir       string
	statePath        string
	nextAcctID       int
	orgs             map[string]*model.OrgRecord
	licenses         map[string]*model.PersonalLicenseRecord
	files            map[string]*model.UploadedFileRecord
	sessions         map[string]*model.LiveSession // keyed by personal_license
	pendingDownlinks map[string][]model.PendingDownlink
	messages         []model.MessageRecord
	contacts         map[string]*model.ContactRecord
	groups           map[string]*model.GroupRecord
	events           []model.EventLogRecord
	agentConfig      model.AgentConfig
	agentLogs        []model.AgentExecutionRecord
	downlinkSeq      int64
	dirVersion       int64
}

type GroupBatchInput struct {
	ExternalID         string
	Name               string
	AvatarURL          string
	MemberCount        int
	MyNickname         string
	Announcement       string
	GroupCategory      string
	LastActiveTs       int64
	LastMessageSummary string
}

func New(dataDir string) (*Store, error) {
	uploadsDir := filepath.Join(dataDir, "uploads")
	if err := os.MkdirAll(uploadsDir, 0o755); err != nil {
		return nil, err
	}

	s := &Store{
		uploadsDir:       uploadsDir,
		statePath:        filepath.Join(dataDir, "state.json"),
		nextAcctID:       1001,
		orgs:             make(map[string]*model.OrgRecord),
		licenses:         make(map[string]*model.PersonalLicenseRecord),
		files:            make(map[string]*model.UploadedFileRecord),
		sessions:         make(map[string]*model.LiveSession),
		pendingDownlinks: make(map[string][]model.PendingDownlink),
		contacts:         make(map[string]*model.ContactRecord),
		groups:           make(map[string]*model.GroupRecord),
		agentConfig:      model.DefaultAgentConfig(),
	}

	hadStateFile := s.load()

	// Seed default test organization & dual-platform licenses ONLY on very first boot
	// (never re-seed after admin intentionally deletes all orgs; admin can restore anytime with 1 click).
	if !hadStateFile && len(s.orgs) == 0 {
		s.seedDefaultsLocked()
		s.saveLocked()
	}

	s.AddEvent("OK", "SYSTEM", "", "智美模拟 IM & Agent 服务端初始化完成",
		fmt.Sprintf("已加载 %d 个机构、%d 张个人 License，后端 Agent=%s",
			len(s.orgs), len(s.licenses), boolLabel(s.agentConfig.Enabled, "开启", "暂停")))
	return s, nil
}

func (s *Store) seedDefaultsLocked() {
	org := &model.OrgRecord{
		OrgLicense: DefaultOrgLicense,
		OrgName:    DefaultOrgName,
		Note:       "默认内置测试机构（已与根目录 build_config.ini 保持一致，开箱即可验证通过）",
		CreatedAt:  NowISO(),
	}
	s.orgs[org.OrgLicense] = org

	if _, exists := s.licenses[DefaultWeChatLicense]; !exists {
		s.licenses[DefaultWeChatLicense] = &model.PersonalLicenseRecord{
			PersonalLicense: DefaultWeChatLicense,
			OrgLicense:      org.OrgLicense,
			ThirdAccountID:  s.nextAcctID,
			Label:           "默认测试-个人微信",
			CreatedAt:       NowISO(),
		}
		s.nextAcctID++
	}
	if _, exists := s.licenses[DefaultWeComLicense]; !exists {
		s.licenses[DefaultWeComLicense] = &model.PersonalLicenseRecord{
			PersonalLicense: DefaultWeComLicense,
			OrgLicense:      org.OrgLicense,
			ThirdAccountID:  s.nextAcctID,
			Label:           "默认测试-企业微信",
			CreatedAt:       NowISO(),
		}
		s.nextAcctID++
	}
}

// RestoreDefaults ensures the default test org and dual test personal licenses exist for instant testing.
func (s *Store) RestoreDefaults() (*model.OrgRecord, []*model.PersonalLicenseRecord) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if existing, ok := s.orgs[DefaultOrgLicense]; ok && existing != nil {
		existing.Disabled = false
	}
	s.seedDefaultsLocked()
	s.saveLocked()
	s.addEventLocked("OK", "ORG", "", "已一键恢复默认测试机构与双端个人 License", DefaultOrgLicense)
	var orgCopy *model.OrgRecord
	if org, ok := s.orgs[DefaultOrgLicense]; ok && org != nil {
		cp := *org
		orgCopy = &cp
	}
	lics := make([]*model.PersonalLicenseRecord, 0, 2)
	for _, key := range []string{DefaultWeChatLicense, DefaultWeComLicense} {
		if lic, ok := s.licenses[key]; ok && lic != nil {
			cp := *lic
			lics = append(lics, &cp)
		}
	}
	return orgCopy, lics
}

func (s *Store) UploadsDir() string { return s.uploadsDir }
func (s *Store) NextDownlinkSeq() int64 {
	return atomic.AddInt64(&s.downlinkSeq, 1)
}

func NowISO() string {
	return time.Now().Format("2006-01-02T15:04:05")
}

func RandomHex(nBytes int) string {
	b := make([]byte, nBytes)
	_, _ = rand.Read(b)
	return strings.ToUpper(hex.EncodeToString(b))
}

func PlatformLabel(p string) string {
	if strings.EqualFold(p, "wechat_work") {
		return "企业微信"
	}
	if strings.EqualFold(p, "wechat") {
		return "个人微信"
	}
	return p
}

func FirstNonEmpty(vals ...string) string {
	for _, v := range vals {
		if strings.TrimSpace(v) != "" {
			return strings.TrimSpace(v)
		}
	}
	return ""
}

func MaskKey(k string) string {
	k = strings.TrimSpace(k)
	if len(k) <= 8 {
		return k
	}
	return k[:4] + "****" + k[len(k)-4:]
}

func boolLabel(b bool, t, f string) string {
	if b {
		return t
	}
	return f
}

func (s *Store) load() bool {
	raw, err := os.ReadFile(s.statePath)
	if err != nil {
		if !os.IsNotExist(err) {
			log.Printf("store: read state %s failed: %v", s.statePath, err)
			s.addEventLocked("ERR", "SYSTEM", "", "读取 state.json 失败", err.Error())
		}
		return false
	}
	var ps persistedState
	if err := json.Unmarshal(raw, &ps); err != nil {
		log.Printf("store: parse state %s failed: %v", s.statePath, err)
		backupPath := fmt.Sprintf("%s.corrupt.%s", s.statePath, time.Now().Format("20060102150405"))
		_ = os.Rename(s.statePath, backupPath)
		s.addEventLocked("ERR", "SYSTEM", "", "state.json 解析失败，已备份损坏文件", err.Error())
		return false
	}
	if ps.NextThirdAccountID > s.nextAcctID {
		s.nextAcctID = ps.NextThirdAccountID
	}
	if ps.Orgs != nil {
		for k, v := range ps.Orgs {
			if v == nil || strings.TrimSpace(k) == "" {
				continue
			}
			s.orgs[k] = v
		}
	}
	if ps.Licenses != nil {
		for k, v := range ps.Licenses {
			if v == nil || strings.TrimSpace(k) == "" {
				continue
			}
			s.licenses[k] = v
		}
	}
	if ps.Files != nil {
		for k, v := range ps.Files {
			if v == nil || strings.TrimSpace(k) == "" {
				continue
			}
			s.files[k] = v
		}
	}
	if ps.AgentConfig != nil {
		rawText := string(raw)
		// Backward-compatible migration: enable web search, vision, and STT by default for older state.json files.
		if !strings.Contains(rawText, `"web_search_enabled"`) {
			ps.AgentConfig.WebSearchEnabled = true
		}
		if !strings.Contains(rawText, `"vision_enabled"`) {
			ps.AgentConfig.VisionEnabled = true
			ps.AgentConfig.VisionUseMainAPI = true
		}
		if !strings.Contains(rawText, `"stt_enabled"`) {
			ps.AgentConfig.SttEnabled = true
			ps.AgentConfig.SttProviderMode = "auto"
		}
		if !strings.Contains(rawText, `"burst_merge_ms"`) {
			ps.AgentConfig.BurstMergeMs = 1800
		}
		s.agentConfig = NormalizeAgentConfig(*ps.AgentConfig)
	}
	return true
}

func (s *Store) saveLocked() {
	cfgCopy := cloneAgentConfig(s.agentConfig)
	ps := persistedState{
		NextThirdAccountID: s.nextAcctID,
		Orgs:               s.orgs,
		Licenses:           s.licenses,
		Files:              s.files,
		AgentConfig:        &cfgCopy,
	}
	raw, err := json.MarshalIndent(ps, "", "  ")
	if err != nil {
		log.Printf("store: marshal state failed: %v", err)
		s.addEventLocked("ERR", "PERSIST", "", "序列化 state.json 失败", err.Error())
		return
	}
	tmp := s.statePath + ".tmp"
	if err := os.WriteFile(tmp, raw, 0o600); err != nil {
		_ = os.Remove(tmp)
		log.Printf("store: write temp state %s failed: %v", tmp, err)
		s.addEventLocked("ERR", "PERSIST", "", "写入 state.json.tmp 失败", err.Error())
		return
	}
	if err := os.Rename(tmp, s.statePath); err != nil {
		_ = os.Remove(tmp)
		log.Printf("store: rename %s -> %s failed: %v", tmp, s.statePath, err)
		s.addEventLocked("ERR", "PERSIST", "", "替换 state.json 失败", err.Error())
	}
}

func NormalizeAgentConfig(c model.AgentConfig) model.AgentConfig {
	if c.ReplyMode != "text_only" && c.ReplyMode != "always_voice" {
		c.ReplyMode = "auto"
	}
	c.SystemPrompt = strings.TrimSpace(c.SystemPrompt)
	if c.SystemPrompt == "" {
		c.SystemPrompt = model.DefaultSystemPrompt
	}
	if c.MaxReplyChars < 40 {
		c.MaxReplyChars = 400
	}
	if c.MaxReplyChars > 2000 {
		c.MaxReplyChars = 2000
	}
	if c.CooldownSeconds < 0 {
		c.CooldownSeconds = 0
	}
	if c.CooldownSeconds > 600 {
		c.CooldownSeconds = 600
	}
	if c.BurstMergeMs < 0 {
		c.BurstMergeMs = 0
	}
	if c.BurstMergeMs > 8000 {
		c.BurstMergeMs = 8000
	}
	c.LlmBaseURL = strings.TrimRight(strings.TrimSpace(c.LlmBaseURL), "/")
	if c.LlmBaseURL == "" {
		c.LlmBaseURL = "https://api.openai.com/v1"
	}
	c.LlmAPIKey = strings.TrimSpace(c.LlmAPIKey)
	c.LlmModel = strings.TrimSpace(c.LlmModel)
	if c.LlmModel == "" {
		c.LlmModel = "gpt-4o-mini"
	}
	if c.LlmTimeoutSec < 15 || c.LlmTimeoutSec > 180 {
		c.LlmTimeoutSec = 90
	}

	c.ImageGenBaseURL = strings.TrimRight(strings.TrimSpace(c.ImageGenBaseURL), "/")
	if c.ImageGenBaseURL == "" {
		c.ImageGenBaseURL = "https://api.openai.com/v1"
	}
	c.ImageGenAPIKey = strings.TrimSpace(c.ImageGenAPIKey)
	c.ImageGenModel = strings.TrimSpace(c.ImageGenModel)
	if c.ImageGenModel == "" {
		c.ImageGenModel = "gpt-image-1"
	}
	c.ImageGenSize = strings.TrimSpace(c.ImageGenSize)
	if c.ImageGenSize == "" {
		c.ImageGenSize = "1024x1024"
	}

	if !strings.EqualFold(c.TtsProviderMode, "openai_api") {
		c.TtsProviderMode = "windows_local"
	} else {
		c.TtsProviderMode = "openai_api"
	}
	c.TtsBaseURL = strings.TrimRight(strings.TrimSpace(c.TtsBaseURL), "/")
	if c.TtsBaseURL == "" {
		c.TtsBaseURL = "https://api.openai.com/v1"
	}
	c.TtsAPIKey = strings.TrimSpace(c.TtsAPIKey)
	c.TtsModel = strings.TrimSpace(c.TtsModel)
	if c.TtsModel == "" {
		c.TtsModel = "tts-1"
	}
	c.TtsVoice = strings.TrimSpace(c.TtsVoice)
	if c.TtsVoice == "" {
		c.TtsVoice = "alloy"
	}
	if c.TtsSpeed < 0.5 || c.TtsSpeed > 2.0 {
		c.TtsSpeed = 1.0
	}

	c.VisionBaseURL = strings.TrimRight(strings.TrimSpace(c.VisionBaseURL), "/")
	if c.VisionBaseURL == "" {
		c.VisionBaseURL = "https://api.openai.com/v1"
	}
	c.VisionAPIKey = strings.TrimSpace(c.VisionAPIKey)
	c.VisionModel = strings.TrimSpace(c.VisionModel)
	if c.VisionModel == "" {
		c.VisionModel = "gpt-4o-mini"
	}

	sttMode := strings.ToLower(strings.TrimSpace(c.SttProviderMode))
	switch sttMode {
	case "windows_local", "offline", "windows_offline":
		sttMode = "windows_local"
	case "openai_api":
		sttMode = "openai_api"
	default:
		sttMode = "auto"
	}
	c.SttProviderMode = sttMode
	c.SttBaseURL = strings.TrimRight(strings.TrimSpace(c.SttBaseURL), "/")
	if c.SttBaseURL == "" {
		c.SttBaseURL = "https://api.openai.com/v1"
	}
	c.SttAPIKey = strings.TrimSpace(c.SttAPIKey)
	c.SttModel = strings.TrimSpace(c.SttModel)
	if c.SttModel == "" {
		c.SttModel = "whisper-1"
	}
	if c.Examples == nil {
		c.Examples = []model.AgentExample{}
	} else {
		cpEx := make([]model.AgentExample, len(c.Examples))
		copy(cpEx, c.Examples)
		c.Examples = cpEx
	}
	for i := range c.Examples {
		if strings.TrimSpace(c.Examples[i].ID) == "" {
			c.Examples[i].ID = "ex_" + RandomHex(4)
		}
	}
	return c
}

func cloneAgentConfig(c model.AgentConfig) model.AgentConfig {
	if c.Examples == nil {
		c.Examples = []model.AgentExample{}
	} else {
		cpEx := make([]model.AgentExample, len(c.Examples))
		copy(cpEx, c.Examples)
		c.Examples = cpEx
	}
	return c
}

func deepCloneValue(v any) any {
	switch x := v.(type) {
	case map[string]any:
		return deepCloneMap(x)
	case []any:
		if x == nil {
			return nil
		}
		cp := make([]any, len(x))
		for i, it := range x {
			cp[i] = deepCloneValue(it)
		}
		return cp
	case []string:
		if x == nil {
			return nil
		}
		cp := make([]string, len(x))
		copy(cp, x)
		return cp
	case []map[string]any:
		if x == nil {
			return nil
		}
		cp := make([]map[string]any, len(x))
		for i, m := range x {
			cp[i] = deepCloneMap(m)
		}
		return cp
	default:
		return v
	}
}

func deepCloneMap(m map[string]any) map[string]any {
	if m == nil {
		return nil
	}
	cp := make(map[string]any, len(m))
	for k, v := range m {
		cp[k] = deepCloneValue(v)
	}
	return cp
}

func cloneAgentExecutionRecord(r model.AgentExecutionRecord) model.AgentExecutionRecord {
	if r.ToolsUsed != nil {
		cp := make([]string, len(r.ToolsUsed))
		copy(cp, r.ToolsUsed)
		r.ToolsUsed = cp
	}
	if r.Warnings != nil {
		cp := make([]string, len(r.Warnings))
		copy(cp, r.Warnings)
		r.Warnings = cp
	}
	return r
}

func clonePendingDownlink(p model.PendingDownlink) model.PendingDownlink {
	if p.AtList != nil {
		cp := make([]string, len(p.AtList))
		copy(cp, p.AtList)
		p.AtList = cp
	}
	p.ContentAttributes = deepCloneMap(p.ContentAttributes)
	return p
}

// ---- Events ----

func (s *Store) AddEvent(level, category, platform, summary, detail string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.addEventLocked(level, category, platform, summary, detail)
}

func (s *Store) addEventLocked(level, category, platform, summary, detail string) {
	rec := model.EventLogRecord{
		Time:     time.Now().Format("15:04:05"),
		Level:    level,
		Category: category,
		Platform: platform,
		Summary:  summary,
		Detail:   detail,
	}
	s.events = append([]model.EventLogRecord{rec}, s.events...)
	if len(s.events) > 250 {
		s.events = s.events[:250]
	}
}

func (s *Store) ClearLogs() {
	s.mu.Lock()
	s.messages = nil
	s.events = nil
	s.agentLogs = nil
	s.addEventLocked("INFO", "SYSTEM", "", "已清空消息、事件与 Agent 执行日志", "")
	s.mu.Unlock()
}

// ---- Agent Config & Execution Logs ----

func (s *Store) GetAgentConfig() model.AgentConfig {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return cloneAgentConfig(s.agentConfig)
}

func (s *Store) SaveAgentConfig(updated model.AgentConfig) model.AgentConfig {
	norm := NormalizeAgentConfig(updated)
	s.mu.Lock()
	s.agentConfig = cloneAgentConfig(norm)
	s.saveLocked()
	s.addEventLocked("OK", "AGENT", "", fmt.Sprintf("已更新后端 Agent 配置（总开关=%s / 模式=%s / 主模型=%s / 生图=%s / 语音=%s）",
		boolLabel(norm.Enabled, "开", "关"), norm.ReplyMode, norm.LlmModel,
		boolLabel(norm.ImageGenEnabled, "开", "关"), boolLabel(norm.TtsEnabled, norm.TtsProviderMode, "关")), "")
	s.mu.Unlock()
	return cloneAgentConfig(norm)
}

func (s *Store) AddAgentLog(rec model.AgentExecutionRecord) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.agentLogs = append([]model.AgentExecutionRecord{cloneAgentExecutionRecord(rec)}, s.agentLogs...)
	if len(s.agentLogs) > 200 {
		s.agentLogs = s.agentLogs[:200]
	}
}

// ---- Organizations & Personal Licenses ----

func (s *Store) CreateOrg(name, note, customKey string) *model.OrgRecord {
	s.mu.Lock()
	defer s.mu.Unlock()
	key := strings.TrimSpace(customKey)
	if key == "" {
		key = "ORG_" + RandomHex(6)
	}
	if strings.TrimSpace(name) == "" {
		suffix := key
		if len(suffix) > 4 {
			suffix = suffix[len(suffix)-4:]
		}
		name = "机构-" + suffix
	}
	org := &model.OrgRecord{
		OrgLicense: key,
		OrgName:    strings.TrimSpace(name),
		Note:       strings.TrimSpace(note),
		CreatedAt:  NowISO(),
	}
	s.orgs[key] = org
	s.saveLocked()
	s.addEventLocked("OK", "ORG", "", fmt.Sprintf("签发机构 License：%s（%s）", org.OrgName, org.OrgLicense), "")
	cp := *org
	return &cp
}

// closeSessionAsync terminates an evicted WS connection completely outside store.mu so stalled sockets
// can never block other sessions or HTTP requests.
func closeSessionAsync(conn *ws.Conn, env *model.WSEnvelope, closeCode uint16, closeReason string) {
	if conn == nil {
		return
	}
	go func() {
		if env != nil {
			_ = SendEnvelope(conn, *env)
			time.Sleep(120 * time.Millisecond)
		}
		_ = conn.CloseWithReason(closeCode, closeReason)
	}()
}

func (s *Store) SetOrgDisabled(orgLicense string, disabled bool) bool {
	var victims []*ws.Conn
	s.mu.Lock()
	org, ok := s.orgs[orgLicense]
	if !ok {
		s.mu.Unlock()
		return false
	}
	org.Disabled = disabled
	if disabled {
		for key, sess := range s.sessions {
			if strings.EqualFold(sess.OrgLicense, org.OrgLicense) {
				victims = append(victims, sess.WS)
				delete(s.sessions, key)
			}
		}
	}
	s.saveLocked()
	s.addEventLocked("WARN", "ORG", "", fmt.Sprintf("机构 %s（%s）%s", org.OrgName, org.OrgLicense, boolLabel(disabled, "已停用", "已启用")), "")
	s.mu.Unlock()

	for _, w := range victims {
		env := model.WSEnvelope{
			Type:      "auth_failed",
			MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
			Timestamp: NowISO(),
			Data: map[string]any{
				"error_code": 2001,
				"reason":     "所属机构授权已被停用，请联系管理员",
			},
		}
		closeSessionAsync(w, &env, 4001, "organization disabled")
	}
	return true
}

func (s *Store) DeleteOrg(orgLicense string) bool {
	var victims []*ws.Conn
	s.mu.Lock()
	org, ok := s.orgs[orgLicense]
	if !ok {
		s.mu.Unlock()
		return false
	}
	removedLics := 0
	for key, lic := range s.licenses {
		if lic != nil && strings.EqualFold(lic.OrgLicense, org.OrgLicense) {
			delete(s.licenses, key)
			delete(s.pendingDownlinks, key)
			removedLics++
		}
	}
	for key, sess := range s.sessions {
		if strings.EqualFold(sess.OrgLicense, org.OrgLicense) {
			victims = append(victims, sess.WS)
			delete(s.sessions, key)
		}
	}
	delete(s.orgs, orgLicense)
	s.saveLocked()
	s.addEventLocked("WARN", "ORG", "", fmt.Sprintf("已删除机构 %s（%s）及其下属 %d 张个人 License", org.OrgName, org.OrgLicense, removedLics), "")
	s.mu.Unlock()

	for _, w := range victims {
		env := model.WSEnvelope{
			Type:      "auth_failed",
			MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
			Timestamp: NowISO(),
			Data: map[string]any{
				"error_code": 2001,
				"reason":     "所属机构授权已被服务端删除，无法继续使用",
			},
		}
		closeSessionAsync(w, &env, 4001, "organization deleted")
	}
	return true
}

func (s *Store) CreatePersonalLicense(orgLicense, label, customKey string) (*model.PersonalLicenseRecord, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	org, ok := s.orgs[orgLicense]
	if !ok {
		return nil, fmt.Errorf("机构 License 不存在：%s", orgLicense)
	}
	key := strings.TrimSpace(customKey)
	if key == "" {
		key = "LIC_" + RandomHex(8)
	}
	if _, exists := s.licenses[key]; exists {
		return nil, fmt.Errorf("个人 License 已存在：%s", key)
	}
	id := s.nextAcctID
	s.nextAcctID++
	if strings.TrimSpace(label) == "" {
		label = fmt.Sprintf("员工坐席 #%d", id)
	}
	rec := &model.PersonalLicenseRecord{
		PersonalLicense: key,
		OrgLicense:      org.OrgLicense,
		ThirdAccountID:  id,
		Label:           strings.TrimSpace(label),
		CreatedAt:       NowISO(),
	}
	s.licenses[key] = rec
	s.saveLocked()
	s.addEventLocked("OK", "LICENSE", "", fmt.Sprintf("签发个人 License：%s（%s / account_id=%d）", rec.Label, rec.PersonalLicense, rec.ThirdAccountID), org.OrgName)
	cp := *rec
	return &cp, nil
}

func (s *Store) SetLicenseDisabled(personalLicense string, disabled bool) bool {
	var victim *ws.Conn
	s.mu.Lock()
	lic, ok := s.licenses[personalLicense]
	if !ok {
		s.mu.Unlock()
		return false
	}
	lic.Disabled = disabled
	if disabled {
		if sess, alive := s.sessions[personalLicense]; alive {
			victim = sess.WS
			delete(s.sessions, personalLicense)
		}
	}
	s.saveLocked()
	s.addEventLocked("WARN", "LICENSE", lic.Platform, fmt.Sprintf("个人 License %s %s", personalLicense, boolLabel(disabled, "已停用", "已启用")), lic.Label)
	s.mu.Unlock()

	if victim != nil {
		env := model.WSEnvelope{
			Type:      "auth_failed",
			MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
			Timestamp: NowISO(),
			Data: map[string]any{
				"error_code": 2002,
				"reason":     "该个人 License 已被停用",
			},
		}
		closeSessionAsync(victim, &env, 4002, "license disabled")
	}
	return true
}

func (s *Store) ResetLicenseBinding(personalLicense string) bool {
	var victim *ws.Conn
	s.mu.Lock()
	lic, ok := s.licenses[personalLicense]
	if !ok {
		s.mu.Unlock()
		return false
	}
	if sess, alive := s.sessions[personalLicense]; alive {
		victim = sess.WS
		delete(s.sessions, personalLicense)
	}
	lic.Bound = false
	lic.Platform = ""
	lic.BoundUserID = ""
	lic.BoundDisplayName = ""
	lic.BoundAvatarURL = ""
	lic.BoundAt = ""
	s.saveLocked()
	s.addEventLocked("WARN", "LICENSE", "", fmt.Sprintf("测试端已重置个人 License 绑定：%s", personalLicense), lic.Label)
	s.mu.Unlock()

	if victim != nil {
		closeSessionAsync(victim, nil, 4000, "binding reset by admin")
	}
	return true
}

func (s *Store) DeletePersonalLicense(personalLicense string) bool {
	var victim *ws.Conn
	s.mu.Lock()
	if _, ok := s.licenses[personalLicense]; !ok {
		s.mu.Unlock()
		return false
	}
	if sess, alive := s.sessions[personalLicense]; alive {
		victim = sess.WS
		delete(s.sessions, personalLicense)
	}
	delete(s.pendingDownlinks, personalLicense)
	delete(s.licenses, personalLicense)
	s.saveLocked()
	s.addEventLocked("WARN", "LICENSE", "", fmt.Sprintf("已删除个人 License：%s", personalLicense), "")
	s.mu.Unlock()

	if victim != nil {
		env := model.WSEnvelope{
			Type:      "auth_failed",
			MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
			Timestamp: NowISO(),
			Data: map[string]any{
				"error_code": 2002,
				"reason":     "该个人 License 已被删除",
			},
		}
		closeSessionAsync(victim, &env, 4002, "license deleted")
	}
	return true
}

func (s *Store) VerifyOrg(orgLicense string) (int, string, *model.OrgRecord) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	orgKey := strings.TrimSpace(orgLicense)
	if orgKey == "" {
		return 2001, "客户端未配置有效的机构 License", nil
	}
	org, ok := s.orgs[orgKey]
	if !ok {
		return 2001, "机构授权不存在或已被服务端删除，无法使用本客户端", nil
	}
	cp := *org
	if org.Disabled {
		return 2001, "所属机构授权已被停用，请联系管理员", &cp
	}
	return 0, "OK", &cp
}

func (s *Store) InspectLicense(orgLicense, personalLicense string) (int, string, *model.OrgRecord, *model.PersonalLicenseRecord) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	orgKey := strings.TrimSpace(orgLicense)
	licKey := strings.TrimSpace(personalLicense)

	lic, licOk := s.licenses[licKey]
	// Partner §3.1 SDK compatibility: when org_license is omitted on WS handshake, resolve org via connector_key.
	if orgKey == "" && licOk && lic != nil {
		orgKey = lic.OrgLicense
	}

	org, ok := s.orgs[orgKey]
	if !ok {
		if orgKey == "" {
			return 2003, "连接器 Key 无效", nil, nil
		}
		return 2001, "机构 License 无效或未在服务端登记", nil, nil
	}
	orgCp := *org
	if org.Disabled {
		return 2001, "所属机构授权已停用，请联系管理员", &orgCp, nil
	}
	if !licOk || !strings.EqualFold(lic.OrgLicense, org.OrgLicense) {
		return 2003, "个人 License 无效或不属于当前机构", &orgCp, nil
	}
	licCp := *lic
	if lic.Disabled {
		return 2002, "该个人 License 已被停用", &orgCp, &licCp
	}
	return 0, "OK", &orgCp, &licCp
}

func (s *Store) BindLicense(orgLicense, personalLicense, platform, userID, displayName, avatarURL string) (int, string, *model.OrgRecord, *model.PersonalLicenseRecord) {
	s.mu.Lock()
	defer s.mu.Unlock()
	orgKey := strings.TrimSpace(orgLicense)
	licKey := strings.TrimSpace(personalLicense)
	plat := strings.ToLower(strings.TrimSpace(platform))
	uid := strings.TrimSpace(userID)
	dname := strings.TrimSpace(displayName)
	avatar := strings.TrimSpace(avatarURL)

	lic, licOk := s.licenses[licKey]
	if orgKey == "" && licOk && lic != nil {
		orgKey = lic.OrgLicense
	}

	org, ok := s.orgs[orgKey]
	if !ok || org.Disabled {
		if orgKey == "" {
			return 2003, "连接器 Key 无效", nil, nil
		}
		var orgCp *model.OrgRecord
		if org != nil {
			c := *org
			orgCp = &c
		}
		return 2001, "机构 License 无效或已停用", orgCp, nil
	}
	orgCp := *org
	if !licOk || !strings.EqualFold(lic.OrgLicense, org.OrgLicense) {
		return 2003, "个人 License 无效或不属于当前机构", &orgCp, nil
	}
	if lic.Disabled {
		licCp := *lic
		return 2002, "该个人 License 已被停用", &orgCp, &licCp
	}
	if plat != "wechat" && plat != "wechat_work" {
		licCp := *lic
		return 2005, "不支持的平台类型，仅允许 wechat 或 wechat_work", &orgCp, &licCp
	}
	if uid == "" {
		licCp := *lic
		return 2007, "未能获取到当前登录的微信/企微账号标识", &orgCp, &licCp
	}

	if lic.Bound {
		if !strings.EqualFold(lic.Platform, plat) {
			licCp := *lic
			return 2005, fmt.Sprintf("该个人 License 已永久绑定【%s：%s】，不可更换为%s",
				PlatformLabel(lic.Platform), FirstNonEmpty(lic.BoundDisplayName, lic.BoundUserID), PlatformLabel(plat)), &orgCp, &licCp
		}
		if !strings.EqualFold(lic.BoundUserID, uid) {
			licCp := *lic
			return 2006, fmt.Sprintf("该个人 License 已绑定账号【%s（%s）】，与当前登录账号【%s（%s）】不一致，不可改绑",
				FirstNonEmpty(lic.BoundDisplayName, lic.BoundUserID), lic.BoundUserID, FirstNonEmpty(dname, uid), uid), &orgCp, &licCp
		}
		if dname != "" {
			lic.BoundDisplayName = dname
		}
		if avatar != "" {
			lic.BoundAvatarURL = avatar
		}
		s.saveLocked()
		s.addEventLocked("OK", "BIND", plat, fmt.Sprintf("已校验原绑定 License：%s → %s", lic.PersonalLicense, FirstNonEmpty(lic.BoundDisplayName, uid)), uid)
		licCp := *lic
		return 0, "校验通过（已保持原绑定）", &orgCp, &licCp
	}

	lic.Bound = true
	lic.Platform = plat
	lic.BoundUserID = uid
	lic.BoundDisplayName = FirstNonEmpty(dname, uid)
	lic.BoundAvatarURL = avatar
	lic.BoundAt = NowISO()
	s.saveLocked()
	s.addEventLocked("OK", "BIND", plat, fmt.Sprintf("首次永久绑定成功：%s → %s（%s）", lic.PersonalLicense, lic.BoundDisplayName, PlatformLabel(plat)), uid)
	licCp := *lic
	return 0, "首次绑定成功", &orgCp, &licCp
}

// ---- Sessions, Messages, Contacts, Groups, Files ----

func (s *Store) RegisterSession(sess *model.LiveSession) {
	if sess == nil {
		return
	}
	var oldWS *ws.Conn
	var notifyReplaced bool

	s.mu.Lock()
	if old, exists := s.sessions[sess.PersonalLicense]; exists && old != nil && old.WS != sess.WS {
		oldWS = old.WS
		// §3.1: Only emit fatal 2008 when a DIFFERENT launcher instance replaces the connection;
		// same connector_instance_id reconnecting after half-open drop closes old socket quietly.
		sameInstance := old.InstanceID != "" && sess.InstanceID != "" && strings.EqualFold(old.InstanceID, sess.InstanceID)
		notifyReplaced = !sameInstance
	}
	s.sessions[sess.PersonalLicense] = sess
	s.addEventLocked("OK", "WS_CONN", sess.Platform,
		fmt.Sprintf("%s 连接器认证成功（%s / account_id=%d）", PlatformLabel(sess.Platform), FirstNonEmpty(sess.DisplayName, sess.UserID), sess.ThirdAccountID),
		sess.ConnectorID)
	s.mu.Unlock()

	if oldWS != nil {
		if notifyReplaced {
			env := model.WSEnvelope{
				Type:      "auth_failed",
				MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
				Timestamp: NowISO(),
				Data: map[string]any{
					"error_code": 2008,
					"reason":     "该个人 License 已被新连接实例接管",
				},
			}
			closeSessionAsync(oldWS, &env, 4008, "replaced by new instance")
		} else {
			closeSessionAsync(oldWS, nil, 1000, "superseded by same instance reconnect")
		}
	}
}

func (s *Store) UnregisterSession(sess *model.LiveSession) {
	if sess == nil {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if cur, ok := s.sessions[sess.PersonalLicense]; ok && cur == sess {
		delete(s.sessions, sess.PersonalLicense)
		s.addEventLocked("WARN", "WS_DISC", sess.Platform,
			fmt.Sprintf("%s 连接器已断开（%s）", PlatformLabel(sess.Platform), FirstNonEmpty(sess.DisplayName, sess.UserID)),
			sess.ConnectorID)
	}
}

func (s *Store) GetSession(personalLicense string) (*model.LiveSession, bool) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	sess, ok := s.sessions[strings.TrimSpace(personalLicense)]
	if !ok || sess == nil {
		return nil, false
	}
	cp := *sess
	return &cp, true
}

func (s *Store) GetLicenseByKey(personalLicense string) (*model.PersonalLicenseRecord, bool) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	lic, ok := s.licenses[strings.TrimSpace(personalLicense)]
	if !ok || lic == nil {
		return nil, false
	}
	cp := *lic
	return &cp, true
}

func (s *Store) enqueuePendingDownlinkLocked(item model.PendingDownlink, maxPerLicense int) *model.PendingDownlink {
	key := strings.TrimSpace(item.PersonalLicense)
	if key == "" {
		return nil
	}
	if maxPerLicense <= 0 {
		maxPerLicense = 30
	}
	if item.QueuedAt.IsZero() {
		item.QueuedAt = time.Now()
	}
	item = clonePendingDownlink(item)
	// Deduplicate by MsgID so retries / resends never queue duplicate copies of the same message
	q := s.pendingDownlinks[key]
	replaced := false
	for i := range q {
		if q[i].MsgID == item.MsgID {
			q[i] = item
			replaced = true
			break
		}
	}
	if !replaced {
		q = append(q, item)
	}
	var dropped *model.PendingDownlink
	if len(q) > maxPerLicense {
		d := clonePendingDownlink(q[0])
		dropped = &d
		q = q[1:]
	}
	s.pendingDownlinks[key] = q
	return dropped
}

func (s *Store) EnqueuePendingDownlink(item model.PendingDownlink, maxPerLicense int) *model.PendingDownlink {
	if strings.TrimSpace(item.PersonalLicense) == "" {
		return nil
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.enqueuePendingDownlinkLocked(item, maxPerLicense)
}

// QueuePendingDownlink atomically records or updates a downlink message into "queued" status and
// enqueues it into pendingDownlinks under a single store.mu lock (preventing concurrent Drain races).
func (s *Store) QueuePendingDownlink(
	item model.PendingDownlink,
	maxPerLicense int,
	recordNew bool,
	reason string,
	eventLevel, eventCat, eventSummary string,
	expectedStatuses ...string,
) (dropped *model.PendingDownlink, ok bool) {
	if strings.TrimSpace(item.PersonalLicense) == "" {
		return nil, false
	}
	s.mu.Lock()
	defer s.mu.Unlock()

	if !recordNew {
		matched := false
		for i := range s.messages {
			m := &s.messages[i]
			if m.Direction == "downlink" && (m.ID == item.MsgID || m.ActiveDispatchID == item.MsgID) {
				if len(expectedStatuses) > 0 {
					allowed := false
					for _, st := range expectedStatuses {
						if m.Status == st {
							allowed = true
							break
						}
					}
					if !allowed {
						return nil, false
					}
				}
				m.Status = "queued"
				m.ErrorMessage = reason
				m.NextRetryAt = 0
				m.DispatchedAt = 0
				m.RetryCount = item.RetryCount
				if item.MaxRetries > 0 {
					m.MaxRetries = item.MaxRetries
				}
				m.UpdatedAt = NowISO()
				s.dirVersion++
				matched = true
				break
			}
		}
		if !matched && len(expectedStatuses) > 0 {
			return nil, false
		}
	} else {
		nowISO := NowISO()
		rec := model.MessageRecord{
			ID:                item.MsgID,
			Direction:         "downlink",
			Platform:          item.Platform,
			PersonalLicense:   strings.TrimSpace(item.PersonalLicense),
			ThirdAccountID:    item.ThirdAccountID,
			ExternalID:        item.ExternalID,
			TargetType:        item.TargetType,
			ContentType:       item.ContentType,
			Content:           item.Content,
			ContentAttributes: deepCloneMap(item.ContentAttributes),
			AtList:            append([]string(nil), item.AtList...),
			Status:            "queued",
			ErrorMessage:      reason,
			RetryCount:        item.RetryCount,
			MaxRetries:        item.MaxRetries,
			Timestamp:         nowISO,
			UpdatedAt:         nowISO,
		}
		s.messages = append([]model.MessageRecord{rec}, s.messages...)
		if len(s.messages) > 300 {
			s.messages = s.messages[:300]
		}
		s.dirVersion++
	}

	dropped = s.enqueuePendingDownlinkLocked(item, maxPerLicense)
	if dropped != nil {
		for i := range s.messages {
			if s.messages[i].Direction == "downlink" && (s.messages[i].ID == dropped.MsgID || s.messages[i].ActiveDispatchID == dropped.MsgID) {
				s.messages[i].Status = "failed"
				s.messages[i].ErrorMessage = "待补发队列已满，较早消息已淘汰"
				s.messages[i].NextRetryAt = 0
				s.messages[i].DispatchedAt = 0
				s.messages[i].UpdatedAt = NowISO()
				s.dirVersion++
				break
			}
		}
	}
	if eventSummary != "" {
		detail := item.MsgID
		if !recordNew && item.ExternalID != "" {
			detail = item.ExternalID
		}
		s.addEventLocked(eventLevel, eventCat, item.Platform, eventSummary, detail)
	}
	return dropped, true
}

func (s *Store) RemovePendingDownlink(personalLicense, msgID string) bool {
	key := strings.TrimSpace(personalLicense)
	id := strings.TrimSpace(msgID)
	if key == "" || id == "" {
		return false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	q := s.pendingDownlinks[key]
	for i := range q {
		if q[i].MsgID == id {
			q = append(q[:i], q[i+1:]...)
			if len(q) == 0 {
				delete(s.pendingDownlinks, key)
			} else {
				s.pendingDownlinks[key] = q
			}
			return true
		}
	}
	return false
}

func (s *Store) PrependPendingDownlinks(personalLicense string, items []model.PendingDownlink, maxPerLicense int) []model.PendingDownlink {
	key := strings.TrimSpace(personalLicense)
	if key == "" || len(items) == 0 {
		return nil
	}
	if maxPerLicense <= 0 {
		maxPerLicense = 30
	}
	cloned := make([]model.PendingDownlink, len(items))
	for i, it := range items {
		cloned[i] = clonePendingDownlink(it)
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	combined := append(cloned, s.pendingDownlinks[key]...)
	var dropped []model.PendingDownlink
	if len(combined) > maxPerLicense {
		cut := len(combined) - maxPerLicense
		dropped = make([]model.PendingDownlink, cut)
		copy(dropped, combined[:cut])
		combined = combined[cut:]
	}
	s.pendingDownlinks[key] = combined
	return dropped
}

func (s *Store) DrainPendingDownlinks(personalLicense string, maxAge time.Duration) (ready []model.PendingDownlink, expired []model.PendingDownlink) {
	key := strings.TrimSpace(personalLicense)
	if key == "" {
		return nil, nil
	}
	s.mu.Lock()
	q := s.pendingDownlinks[key]
	if len(q) == 0 {
		s.mu.Unlock()
		return nil, nil
	}
	delete(s.pendingDownlinks, key)
	s.mu.Unlock()

	now := time.Now()
	for _, it := range q {
		cp := clonePendingDownlink(it)
		if maxAge > 0 && now.Sub(cp.QueuedAt) > maxAge {
			expired = append(expired, cp)
		} else {
			ready = append(ready, cp)
		}
	}
	return ready, expired
}

func (s *Store) PendingDownlinkCount(personalLicense string) int {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return len(s.pendingDownlinks[strings.TrimSpace(personalLicense)])
}

func (s *Store) UpdateDownlinkRecordStatus(origID, status, errMsg string) {
	id := strings.TrimSpace(origID)
	if id == "" {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := range s.messages {
		if s.messages[i].Direction == "downlink" && (s.messages[i].ID == id || s.messages[i].ActiveDispatchID == id) {
			s.messages[i].Status = status
			s.messages[i].ErrorMessage = errMsg
			if status != "retrying" {
				s.messages[i].NextRetryAt = 0
			}
			if status != "pending" {
				s.messages[i].DispatchedAt = 0
			}
			s.messages[i].UpdatedAt = NowISO()
			s.dirVersion++
			break
		}
	}
}

// MarkDownlinkDispatched atomically updates an existing downlink bubble BEFORE wire transmission
// (when expectedStatuses is non-empty, transitions only if current status matches one of them).
func (s *Store) MarkDownlinkDispatched(msgID, dispatchID string, retryCount, maxRetries int, expectedStatuses ...string) bool {
	id := strings.TrimSpace(msgID)
	if id == "" {
		return false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := range s.messages {
		m := &s.messages[i]
		if m.Direction == "downlink" && m.ID == id {
			if len(expectedStatuses) > 0 {
				allowed := false
				for _, st := range expectedStatuses {
					if m.Status == st {
						allowed = true
						break
					}
				}
				if !allowed {
					return false
				}
			}
			m.Status = "pending"
			m.ErrorMessage = ""
			m.ActiveDispatchID = dispatchID
			m.DispatchedAt = time.Now().UnixMilli()
			m.NextRetryAt = 0
			m.RetryCount = retryCount
			if maxRetries > 0 {
				m.MaxRetries = maxRetries
			}
			m.UpdatedAt = NowISO()
			s.dirVersion++
			return true
		}
	}
	return false
}

// MarkDownlinkQueued atomically moves an eligible downlink (e.g. retrying) into "queued" status
// without transiently entering "pending".
func (s *Store) MarkDownlinkQueued(msgID, errMsg string, retryCount, maxRetries int, expectedStatuses ...string) bool {
	id := strings.TrimSpace(msgID)
	if id == "" {
		return false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := range s.messages {
		m := &s.messages[i]
		if m.Direction == "downlink" && m.ID == id {
			if len(expectedStatuses) > 0 {
				allowed := false
				for _, st := range expectedStatuses {
					if m.Status == st {
						allowed = true
						break
					}
				}
				if !allowed {
					return false
				}
			}
			m.Status = "queued"
			m.ErrorMessage = errMsg
			m.NextRetryAt = 0
			m.DispatchedAt = 0
			m.RetryCount = retryCount
			if maxRetries > 0 {
				m.MaxRetries = maxRetries
			}
			m.UpdatedAt = NowISO()
			s.dirVersion++
			return true
		}
	}
	return false
}

// MarkDownlinkRetrying atomically moves a pending downlink into auto-retry backoff state in place.
// Guards against reverting an already-sent message or an attempt superseded by a newer dispatchID.
func (s *Store) MarkDownlinkRetrying(msgID, expectedDispatchID string, retryCount int, errMsg string, nextRetryAt int64) bool {
	id := strings.TrimSpace(msgID)
	if id == "" {
		return false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := range s.messages {
		m := &s.messages[i]
		if m.Direction == "downlink" && m.ID == id {
			if m.Status != "pending" {
				return false
			}
			if expectedDispatchID != "" && m.ActiveDispatchID != "" && m.ActiveDispatchID != expectedDispatchID {
				return false
			}
			m.Status = "retrying"
			m.RetryCount = retryCount
			m.ErrorMessage = errMsg
			m.NextRetryAt = nextRetryAt
			m.DispatchedAt = 0
			m.UpdatedAt = NowISO()
			s.dirVersion++
			return true
		}
	}
	return false
}

// MarkDownlinkFailedIfPending atomically marks a pending downlink as failed only if its active dispatch matches.
func (s *Store) MarkDownlinkFailedIfPending(msgID, expectedDispatchID, platform, errMsg string) bool {
	id := strings.TrimSpace(msgID)
	if id == "" {
		return false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := range s.messages {
		m := &s.messages[i]
		if m.Direction == "downlink" && m.ID == id {
			if m.Status != "pending" {
				return false
			}
			if expectedDispatchID != "" && m.ActiveDispatchID != "" && m.ActiveDispatchID != expectedDispatchID {
				return false
			}
			m.Status = "failed"
			m.ErrorMessage = errMsg
			m.NextRetryAt = 0
			m.DispatchedAt = 0
			m.UpdatedAt = NowISO()
			s.dirVersion++
			s.addEventLocked("ERR", "RECEIPT", FirstNonEmpty(platform, m.Platform), fmt.Sprintf("下行消息发送失败：%s（%s）", m.ID, errMsg), errMsg)
			return true
		}
	}
	return false
}

// ResolveDownlinkReceipt matches a client delivery receipt (dispatchID) back to its canonical downlink MessageRecord.
// If the receipt belongs to an older superseded attempt or non-pending message, stale=true is returned so it is safely ignored.
func (s *Store) ResolveDownlinkReceipt(dispatchID, platform, status, errMsg string) (rec model.MessageRecord, matched bool, stale bool) {
	id := strings.TrimSpace(dispatchID)
	if id == "" {
		return model.MessageRecord{}, false, false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := range s.messages {
		m := &s.messages[i]
		if m.Direction != "downlink" {
			continue
		}
		if m.ActiveDispatchID != id && m.ID != id {
			continue
		}
		// Ignore stale receipts from earlier attempts or already-settled messages
		if (m.ActiveDispatchID != "" && m.ActiveDispatchID != id) || m.Status != "pending" {
			return cloneMessageRecord(*m), true, true
		}
		if status == "sent" {
			m.Status = "sent"
			m.ErrorMessage = ""
			m.NextRetryAt = 0
			m.DispatchedAt = 0
			m.UpdatedAt = NowISO()
			s.dirVersion++
			s.addEventLocked("OK", "RECEIPT", FirstNonEmpty(platform, m.Platform), fmt.Sprintf("下行消息发送成功：%s", m.ID), "")
		}
		return cloneMessageRecord(*m), true, false
	}
	return model.MessageRecord{}, false, false
}

// FindTimedOutPendingDownlinks returns pending downlinks whose client receipt has exceeded timeout.
func (s *Store) FindTimedOutPendingDownlinks(timeout time.Duration) []model.MessageRecord {
	cutoff := time.Now().Add(-timeout).UnixMilli()
	s.mu.RLock()
	defer s.mu.RUnlock()
	var out []model.MessageRecord
	for _, m := range s.messages {
		if m.Direction == "downlink" && m.Status == "pending" && m.DispatchedAt > 0 && m.DispatchedAt <= cutoff {
			out = append(out, cloneMessageRecord(m))
		}
	}
	return out
}

func cloneMessageRecord(m model.MessageRecord) model.MessageRecord {
	if m.AtList != nil {
		cp := make([]string, len(m.AtList))
		copy(cp, m.AtList)
		m.AtList = cp
	}
	m.ContentAttributes = deepCloneMap(m.ContentAttributes)
	return m
}

func (s *Store) TouchHeartbeat(sess *model.LiveSession) {
	if sess == nil {
		return
	}
	now := NowISO()
	s.mu.Lock()
	if cur, ok := s.sessions[sess.PersonalLicense]; ok && cur != nil && (cur == sess || cur.ConnectorID == sess.ConnectorID) {
		cur.LastHeartbeatAt = now
	}
	sess.LastHeartbeatAt = now
	s.mu.Unlock()
}

func (s *Store) RecordMessage(rec model.MessageRecord, eventLevel, eventCat, eventSummary string) {
	cloned := cloneMessageRecord(rec)
	s.mu.Lock()
	defer s.mu.Unlock()
	s.messages = append([]model.MessageRecord{cloned}, s.messages...)
	if len(s.messages) > 300 {
		s.messages = s.messages[:300]
	}
	s.dirVersion++
	if eventSummary != "" {
		s.addEventLocked(eventLevel, eventCat, cloned.Platform, eventSummary, cloned.ID)
	}
}

func (s *Store) UpdateDownlinkStatus(origID, platform, status, errMsg string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := range s.messages {
		if s.messages[i].Direction == "downlink" && (s.messages[i].ID == origID || s.messages[i].ActiveDispatchID == origID) {
			s.messages[i].Status = status
			s.messages[i].ErrorMessage = errMsg
			if status != "retrying" {
				s.messages[i].NextRetryAt = 0
			}
			if status != "pending" {
				s.messages[i].DispatchedAt = 0
			}
			s.messages[i].UpdatedAt = NowISO()
			s.dirVersion++
			break
		}
	}
	lvl := "OK"
	summary := fmt.Sprintf("下行消息发送成功：%s", origID)
	if status == "failed" {
		lvl = "ERR"
		summary = fmt.Sprintf("下行消息发送失败：%s（%s）", origID, errMsg)
	}
	s.addEventLocked(lvl, "RECEIPT", platform, summary, errMsg)
}

// UpdateMessageTranscript attaches a voice-to-text transcript or vision caption onto an existing message record.
func (s *Store) UpdateMessageTranscript(msgID, transcript string) {
	id := strings.TrimSpace(msgID)
	text := strings.TrimSpace(transcript)
	if id == "" || text == "" {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	for i := range s.messages {
		if s.messages[i].ID == id {
			s.messages[i].Transcript = text
			s.dirVersion++
			break
		}
	}
}

// FindMessageByID returns a stored message record by its exact ID.
func (s *Store) FindMessageByID(msgID string) (model.MessageRecord, bool) {
	id := strings.TrimSpace(msgID)
	if id == "" {
		return model.MessageRecord{}, false
	}
	s.mu.RLock()
	defer s.mu.RUnlock()
	for _, m := range s.messages {
		if m.ID == id {
			return cloneMessageRecord(m), true
		}
	}
	return model.MessageRecord{}, false
}

// MarkMessageRecalled marks a recalled message inside a conversation (matched by server/external ID,
// falling back to the most recent non-recalled uplink message in that conversation if no ID was provided).
func (s *Store) MarkMessageRecalled(platform, personalLicense, externalID, recalledServerID, recalledExternalID, summary string) (string, bool) {
	svrID := strings.TrimSpace(recalledServerID)
	extMsgID := strings.TrimSpace(recalledExternalID)
	convID := strings.TrimSpace(externalID)

	s.mu.Lock()
	defer s.mu.Unlock()

	matchedIdx := -1
	if svrID != "" || extMsgID != "" {
		for i := range s.messages {
			m := s.messages[i]
			if !strings.EqualFold(m.Platform, platform) ||
				(personalLicense != "" && !strings.EqualFold(m.PersonalLicense, personalLicense)) ||
				(convID != "" && !strings.EqualFold(m.ExternalID, convID)) {
				continue
			}
			if (svrID != "" && (m.ID == svrID || strings.HasSuffix(m.ID, ":"+svrID))) ||
				(extMsgID != "" && m.ID == extMsgID) {
				matchedIdx = i
				break
			}
		}
	}

	if matchedIdx < 0 && svrID == "" && extMsgID == "" && convID != "" {
		// Fallback when recall notice omitted <newmsgid>: mark latest non-recalled uplink message in this conversation
		for i := range s.messages {
			m := s.messages[i]
			if m.Direction == "uplink" && !m.Recalled &&
				strings.EqualFold(m.Platform, platform) &&
				(personalLicense == "" || strings.EqualFold(m.PersonalLicense, personalLicense)) &&
				strings.EqualFold(m.ExternalID, convID) {
				matchedIdx = i
				break
			}
		}
	}

	matchedID := svrID
	if matchedIdx >= 0 {
		s.messages[matchedIdx].Recalled = true
		matchedID = s.messages[matchedIdx].ID
		s.dirVersion++
	}
	note := strings.TrimSpace(summary)
	if note == "" {
		note = "消息已撤回"
	}
	s.addEventLocked("INFO", "RECALL", platform,
		fmt.Sprintf("收到撤回同步：%s（%s）", FirstNonEmpty(convID, "会话"), note), matchedID)
	return matchedID, matchedIdx >= 0
}

// GetGroupMemberName looks up a group member's public nickname from synced group rosters.
func (s *Store) GetGroupMemberName(platform string, thirdAccountID int, gid, memberID string) string {
	mid := strings.TrimSpace(memberID)
	if mid == "" {
		return ""
	}
	s.mu.RLock()
	defer s.mu.RUnlock()
	key := fmt.Sprintf("%s|%d|%s", platform, thirdAccountID, gid)
	if g, ok := s.groups[key]; ok && g != nil {
		for _, m := range g.Members {
			if strings.EqualFold(strings.TrimSpace(strFromMap(m, "user_id")), mid) ||
				strings.EqualFold(strings.TrimSpace(strFromMap(m, "external_id")), mid) {
				if v := FirstNonEmpty(strFromMap(m, "group_nickname"), strFromMap(m, "name"), strFromMap(m, "display_name")); v != "" {
					return v
				}
			}
		}
	}
	ck := fmt.Sprintf("%s|%d|%s", platform, thirdAccountID, mid)
	if c, ok := s.contacts[ck]; ok && c != nil {
		return FirstNonEmpty(c.Name, c.RemarkName)
	}
	return ""
}

func strFromMap(m map[string]any, key string) string {
	if m == nil {
		return ""
	}
	if v, ok := m[key].(string); ok {
		return strings.TrimSpace(v)
	}
	return ""
}

// ListConversationMessages returns recent messages (chronological oldest -> newest) for a given conversation.
func (s *Store) ListConversationMessages(platform, personalLicense, externalID string, limit int) []model.MessageRecord {
	if limit <= 0 {
		limit = 20
	}
	s.mu.RLock()
	defer s.mu.RUnlock()
	collected := make([]model.MessageRecord, 0, limit)
	for _, m := range s.messages {
		if strings.EqualFold(m.Platform, platform) &&
			strings.EqualFold(m.PersonalLicense, personalLicense) &&
			strings.EqualFold(m.ExternalID, externalID) {
			collected = append(collected, cloneMessageRecord(m))
			if len(collected) >= limit {
				break
			}
		}
	}
	// Reverse to chronological order
	for i, j := 0, len(collected)-1; i < j; i, j = i+1, j-1 {
		collected[i], collected[j] = collected[j], collected[i]
	}
	return collected
}

func isLocalUploadedFileURL(u string) bool {
	return strings.Contains(u, "/files/f_")
}

func mergeAvatarURL(existing, incoming string) string {
	ex := strings.TrimSpace(existing)
	inc := strings.TrimSpace(incoming)
	if inc == "" {
		return ex
	}
	if ex != "" && isLocalUploadedFileURL(ex) && !isLocalUploadedFileURL(inc) {
		return ex
	}
	return inc
}

func (s *Store) upsertContactLocked(c *model.ContactRecord) {
	if c == nil || c.Key == "" {
		return
	}
	if old, exists := s.contacts[c.Key]; exists {
		c.AvatarURL = mergeAvatarURL(old.AvatarURL, c.AvatarURL)
		if c.Name == "" {
			c.Name = old.Name
		}
		if c.RemarkName == "" {
			c.RemarkName = old.RemarkName
		}
		if c.Notes == "" {
			c.Notes = old.Notes
		}
		if c.Phone == "" {
			c.Phone = old.Phone
		}
		if c.WeChat == "" {
			c.WeChat = old.WeChat
		}
		if c.Gender == 0 {
			c.Gender = old.Gender
		}
		if old.LastActiveTs > c.LastActiveTs {
			c.LastActiveTs = old.LastActiveTs
		}
		if c.LastMessageSummary == "" {
			c.LastMessageSummary = old.LastMessageSummary
		}
		if len(old.AdditionalInfo) > 0 || len(c.AdditionalInfo) > 0 {
			merged := make(map[string]any, len(old.AdditionalInfo)+len(c.AdditionalInfo))
			for k, v := range old.AdditionalInfo {
				merged[k] = v
			}
			for k, v := range c.AdditionalInfo {
				if sv, ok := v.(string); ok && strings.TrimSpace(sv) == "" {
					if _, hasOld := merged[k]; hasOld {
						continue
					}
				}
				merged[k] = v
			}
			c.AdditionalInfo = merged
		}
	}
	s.contacts[c.Key] = c
}

func (s *Store) UpsertContact(c *model.ContactRecord) {
	s.mu.Lock()
	s.upsertContactLocked(c)
	s.dirVersion++
	s.mu.Unlock()
}

func (s *Store) UpsertContactsBatch(items []*model.ContactRecord) {
	if len(items) == 0 {
		return
	}
	s.mu.Lock()
	for _, c := range items {
		s.upsertContactLocked(c)
	}
	s.dirVersion++
	s.mu.Unlock()
}

func (s *Store) UpdateSessionReady(sess *model.LiveSession, ready bool, reason string) {
	if sess == nil {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if cur, ok := s.sessions[sess.PersonalLicense]; ok && cur != nil && (cur == sess || cur.ConnectorID == sess.ConnectorID) {
		cur.WeChatReady = ready
		cur.ReadyReason = reason
	}
	sess.WeChatReady = ready
	sess.ReadyReason = reason
	lvl := "OK"
	state := "就绪可发送"
	if !ready {
		lvl = "WARN"
		state = "未就绪"
	}
	s.addEventLocked(lvl, "EVENT", sess.Platform, fmt.Sprintf("客户端就绪状态变更：%s", state), reason)
}

func (s *Store) UpdateSessionProfile(sess *model.LiveSession, nick, avatar string) {
	if sess == nil {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if cur, ok := s.sessions[sess.PersonalLicense]; ok && cur != nil && (cur == sess || cur.ConnectorID == sess.ConnectorID) {
		if nick != "" {
			cur.DisplayName = nick
		}
		if avatar != "" {
			cur.AvatarURL = mergeAvatarURL(cur.AvatarURL, avatar)
		}
	}
	if nick != "" {
		sess.DisplayName = nick
	}
	if avatar != "" {
		sess.AvatarURL = mergeAvatarURL(sess.AvatarURL, avatar)
	}
	if lic, ok := s.licenses[sess.PersonalLicense]; ok && lic != nil {
		if nick != "" {
			lic.BoundDisplayName = nick
		}
		if avatar != "" {
			lic.BoundAvatarURL = mergeAvatarURL(lic.BoundAvatarURL, avatar)
		}
		s.saveLocked()
	}
	s.addEventLocked("OK", "EVENT", sess.Platform, "账号资料同步完成", sess.DisplayName)
}

func (s *Store) upsertGroupLocked(platform string, thirdAccountID int, gid, name, avatarURL string, memberCount int, lastActiveTs int64, lastSummary string, members []map[string]any, myNickname, announcement, groupCategory string) {
	key := fmt.Sprintf("%s|%d|%s", platform, thirdAccountID, gid)
	g, exists := s.groups[key]
	if !exists {
		g = &model.GroupRecord{
			Key:            key,
			Platform:       platform,
			ThirdAccountID: thirdAccountID,
			ExternalID:     gid,
		}
		s.groups[key] = g
	}
	g.Name = FirstNonEmpty(name, g.Name, gid)
	g.AvatarURL = mergeAvatarURL(g.AvatarURL, avatarURL)
	if memberCount > 0 {
		g.MemberCount = memberCount
	}
	if strings.TrimSpace(myNickname) != "" {
		g.MyNickname = strings.TrimSpace(myNickname)
	}
	if strings.TrimSpace(announcement) != "" {
		g.Announcement = strings.TrimSpace(announcement)
	}
	if strings.TrimSpace(groupCategory) != "" {
		g.GroupCategory = strings.TrimSpace(groupCategory)
	}
	if lastActiveTs > g.LastActiveTs {
		g.LastActiveTs = lastActiveTs
	}
	if strings.TrimSpace(lastSummary) != "" {
		g.LastMessageSummary = strings.TrimSpace(lastSummary)
	}
	if members != nil {
		g.Members = members
		if len(members) > 0 {
			g.MemberCount = len(members)
		}
	}
	g.UpdatedAt = NowISO()
}

func (s *Store) UpsertGroupMembers(platform string, thirdAccountID int, gid string, members []map[string]any, isFullSnapshot bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	key := fmt.Sprintf("%s|%d|%s", platform, thirdAccountID, gid)
	g, exists := s.groups[key]
	if !exists {
		g = &model.GroupRecord{
			Key:            key,
			Platform:       platform,
			ThirdAccountID: thirdAccountID,
			ExternalID:     gid,
			Name:           gid,
		}
		s.groups[key] = g
	}
	if isFullSnapshot || len(g.Members) == 0 {
		g.Members = members
	} else {
		// Partial snapshot (§3.6 is_full_snapshot=false): merge by member ID without wiping existing members!
		idxByID := make(map[string]int, len(g.Members))
		for i, existing := range g.Members {
			if id := FirstNonEmpty(strFromMap(existing, "external_id"), strFromMap(existing, "wx_id"), strFromMap(existing, "user_id")); id != "" {
				idxByID[strings.ToLower(id)] = i
			}
		}
		for _, incoming := range members {
			id := FirstNonEmpty(strFromMap(incoming, "external_id"), strFromMap(incoming, "wx_id"), strFromMap(incoming, "user_id"))
			if id == "" {
				continue
			}
			if pos, found := idxByID[strings.ToLower(id)]; found {
				for k, v := range incoming {
					if sv, ok := v.(string); ok && strings.TrimSpace(sv) == "" {
						continue
					}
					g.Members[pos][k] = v
				}
			} else {
				idxByID[strings.ToLower(id)] = len(g.Members)
				g.Members = append(g.Members, incoming)
			}
		}
	}
	if len(g.Members) > g.MemberCount {
		g.MemberCount = len(g.Members)
	}
	g.UpdatedAt = NowISO()
	s.dirVersion++
}

// MergeGroupMemberNames merges resolved group nicknames from §3.6 group_member_names_result into existing group rosters.
func (s *Store) MergeGroupMemberNames(platform string, thirdAccountID int, gid string, items []map[string]any) int {
	if len(items) == 0 {
		return 0
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	key := fmt.Sprintf("%s|%d|%s", platform, thirdAccountID, gid)
	g, ok := s.groups[key]
	if !ok || g == nil || len(g.Members) == 0 {
		return 0
	}
	byID := make(map[string]map[string]any, len(items))
	for _, it := range items {
		id := FirstNonEmpty(strFromMap(it, "external_id"), strFromMap(it, "wx_id"), strFromMap(it, "user_id"))
		if id != "" {
			byID[strings.ToLower(id)] = it
		}
	}
	updated := 0
	for _, m := range g.Members {
		id := FirstNonEmpty(strFromMap(m, "external_id"), strFromMap(m, "wx_id"), strFromMap(m, "user_id"))
		if it, hit := byID[strings.ToLower(id)]; hit {
			if gn := strFromMap(it, "group_nickname"); gn != "" {
				m["group_nickname"] = gn
			}
			if dn := strFromMap(it, "display_name"); dn != "" {
				m["display_name"] = dn
			}
			updated++
		}
	}
	if updated > 0 {
		g.UpdatedAt = NowISO()
		s.dirVersion++
	}
	return updated
}

func (s *Store) UpsertGroup(platform string, thirdAccountID int, gid, name, avatarURL string, memberCount int, lastActiveTs int64, lastSummary string, members []map[string]any) {
	s.mu.Lock()
	s.upsertGroupLocked(platform, thirdAccountID, gid, name, avatarURL, memberCount, lastActiveTs, lastSummary, members, "", "", "")
	s.dirVersion++
	s.mu.Unlock()
}

func (s *Store) UpsertGroupMeta(platform string, thirdAccountID int, gid, name, avatarURL string, memberCount int, lastActiveTs int64, lastSummary, myNickname, announcement, groupCategory string) {
	s.mu.Lock()
	s.upsertGroupLocked(platform, thirdAccountID, gid, name, avatarURL, memberCount, lastActiveTs, lastSummary, nil, myNickname, announcement, groupCategory)
	s.dirVersion++
	s.mu.Unlock()
}

func (s *Store) UpsertGroupsBatch(platform string, thirdAccountID int, items []GroupBatchInput) {
	if len(items) == 0 {
		return
	}
	s.mu.Lock()
	for _, it := range items {
		if strings.TrimSpace(it.ExternalID) == "" {
			continue
		}
		s.upsertGroupLocked(platform, thirdAccountID, strings.TrimSpace(it.ExternalID), it.Name, it.AvatarURL, it.MemberCount, it.LastActiveTs, it.LastMessageSummary, nil, it.MyNickname, it.Announcement, it.GroupCategory)
	}
	s.dirVersion++
	s.mu.Unlock()
}

func (s *Store) UpdateAvatarsBatch(sess *model.LiveSession, items []model.AvatarUpdateItem) int {
	if sess == nil || len(items) == 0 {
		return 0
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	updated := 0
	licChanged := false
	for _, it := range items {
		extID := strings.TrimSpace(it.ExternalID)
		url := strings.TrimSpace(it.AvatarURL)
		if extID == "" || url == "" {
			continue
		}
		key := fmt.Sprintf("%s|%d|%s", sess.Platform, sess.ThirdAccountID, extID)
		if strings.EqualFold(it.TargetType, "group") {
			if g, ok := s.groups[key]; ok && g != nil {
				g.AvatarURL = url
				updated++
			}
		} else {
			if c, ok := s.contacts[key]; ok && c != nil {
				c.AvatarURL = url
				updated++
			}
			if strings.EqualFold(extID, sess.UserID) {
				if cur, ok := s.sessions[sess.PersonalLicense]; ok && cur != nil && (cur == sess || cur.ConnectorID == sess.ConnectorID) {
					cur.AvatarURL = url
				}
				sess.AvatarURL = url
				if lic, ok := s.licenses[sess.PersonalLicense]; ok && lic != nil && lic.BoundAvatarURL != url {
					lic.BoundAvatarURL = url
					licChanged = true
				}
				updated++
			}
		}
	}
	if updated > 0 {
		s.dirVersion++
	}
	if licChanged {
		s.saveLocked()
	}
	return updated
}

func (s *Store) GetGroupMembers(personalLicense, externalID string) ([]map[string]any, int) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	platform, acctID := s.resolveAccountScopeLocked(personalLicense)
	if platform == "" || acctID <= 0 {
		return nil, 0
	}
	key := fmt.Sprintf("%s|%d|%s", platform, acctID, strings.TrimSpace(externalID))
	if g, ok := s.groups[key]; ok {
		return s.enrichGroupMembersLocked(platform, acctID, g.Members), g.MemberCount
	}
	return nil, 0
}

func (s *Store) enrichGroupMembersLocked(platform string, acctID int, raw []map[string]any) []map[string]any {
	if len(raw) == 0 {
		return []map[string]any{}
	}
	out := make([]map[string]any, 0, len(raw))
	for _, m := range raw {
		cp := make(map[string]any, len(m)+6)
		for k, v := range m {
			cp[k] = v
		}
		mid := FirstNonEmpty(strFromMap(cp, "external_id"), strFromMap(cp, "wx_id"), strFromMap(cp, "user_id"))
		if mid != "" {
			ck := fmt.Sprintf("%s|%d|%s", platform, acctID, mid)
			if c, ok := s.contacts[ck]; ok && c != nil {
				if strFromMap(cp, "avatar_url") == "" && c.AvatarURL != "" {
					cp["avatar_url"] = c.AvatarURL
				}
				if strFromMap(cp, "wechat") == "" && c.WeChat != "" {
					cp["wechat"] = c.WeChat
				}
				if strFromMap(cp, "remark") == "" && c.RemarkName != "" {
					cp["remark"] = c.RemarkName
				}
				if strFromMap(cp, "name") == "" && c.Name != "" {
					cp["name"] = c.Name
				}
				if strFromMap(cp, "phone") == "" && c.Phone != "" {
					cp["phone"] = c.Phone
				}
				if strFromMap(cp, "region") == "" && c.AdditionalInfo != nil {
					if r := strFromMap(c.AdditionalInfo, "region"); r != "" {
						cp["region"] = r
					}
				}
				if strFromMap(cp, "signature") == "" && c.AdditionalInfo != nil {
					if sig := strFromMap(c.AdditionalInfo, "signature"); sig != "" {
						cp["signature"] = sig
					}
				}
				if _, hasGender := cp["gender"]; !hasGender && c.Gender > 0 {
					cp["gender"] = c.Gender
				}
				if _, hasFriend := cp["is_friend"]; !hasFriend {
					cp["is_friend"] = true
				}
			}
		}
		out = append(out, cp)
	}
	return out
}

// GetProfileDetail returns a rich read-only profile snapshot for either a personal contact or a group chat
// (including cross-referenced contact metadata for group members and non-friend fallback from group rosters).
func (s *Store) GetProfileDetail(personalLicense, targetType, externalID string) map[string]any {
	extID := strings.TrimSpace(externalID)
	ttype := strings.ToLower(strings.TrimSpace(targetType))
	if ttype != "group" {
		ttype = "person"
	}

	s.mu.RLock()
	defer s.mu.RUnlock()

	platform, acctID := s.resolveAccountScopeLocked(personalLicense)
	if platform == "" || acctID <= 0 || extID == "" {
		return map[string]any{"success": false, "message": "未找到对应的账号或目标资料"}
	}

	var selfUserID, selfDisplayName string
	if sess, ok := s.sessions[strings.TrimSpace(personalLicense)]; ok && sess != nil {
		selfUserID = sess.UserID
		selfDisplayName = sess.DisplayName
	}

	if ttype == "group" {
		key := fmt.Sprintf("%s|%d|%s", platform, acctID, extID)
		g, ok := s.groups[key]
		if !ok || g == nil {
			return map[string]any{
				"success":      true,
				"found":        false,
				"target_type":  "group",
				"platform":     platform,
				"external_id":  extID,
				"name":         extID,
				"member_count": 0,
				"my_nickname":  selfDisplayName,
				"members":      []map[string]any{},
				"self_user_id": selfUserID,
			}
		}
		members := s.enrichGroupMembersLocked(platform, acctID, g.Members)
		myNick := strings.TrimSpace(g.MyNickname)
		if myNick == "" && selfUserID != "" {
			for _, m := range members {
				mid := FirstNonEmpty(strFromMap(m, "external_id"), strFromMap(m, "wx_id"), strFromMap(m, "user_id"))
				if strings.EqualFold(mid, selfUserID) {
					myNick = FirstNonEmpty(strFromMap(m, "group_nickname"), strFromMap(m, "display_name"), strFromMap(m, "name"))
					break
				}
			}
		}
		if myNick == "" {
			myNick = selfDisplayName
		}
		memberCnt := g.MemberCount
		if len(members) > memberCnt {
			memberCnt = len(members)
		}
		return map[string]any{
			"success":        true,
			"found":          true,
			"target_type":    "group",
			"platform":       g.Platform,
			"external_id":    g.ExternalID,
			"name":           FirstNonEmpty(g.Name, g.ExternalID),
			"avatar_url":     g.AvatarURL,
			"member_count":   memberCnt,
			"my_nickname":    myNick,
			"announcement":   g.Announcement,
			"group_category": g.GroupCategory,
			"members":        members,
			"self_user_id":   selfUserID,
			"updated_at":     g.UpdatedAt,
		}
	}

	// Personal contact profile (direct synced contact -> fallback to group roster member)
	ck := fmt.Sprintf("%s|%d|%s", platform, acctID, extID)
	if c, ok := s.contacts[ck]; ok && c != nil {
		addCopy := make(map[string]any, len(c.AdditionalInfo))
		for k, v := range c.AdditionalInfo {
			addCopy[k] = v
		}
		return map[string]any{
			"success":         true,
			"found":           true,
			"is_friend":       true,
			"target_type":     "person",
			"platform":        c.Platform,
			"external_id":     c.ExternalID,
			"name":            c.Name,
			"remark_name":     c.RemarkName,
			"display_name":    FirstNonEmpty(c.RemarkName, c.Name, c.WeChat, c.ExternalID),
			"avatar_url":      c.AvatarURL,
			"wechat":          c.WeChat,
			"phone":           c.Phone,
			"gender":          c.Gender,
			"notes":           c.Notes,
			"additional_info": addCopy,
			"updated_at":      c.UpdatedAt,
		}
	}

	// Fallback: search synced group rosters (e.g. clicking a non-friend group member!)
	for _, g := range s.groups {
		if g.Platform != platform || g.ThirdAccountID != acctID {
			continue
		}
		for _, m := range g.Members {
			mid := FirstNonEmpty(strFromMap(m, "external_id"), strFromMap(m, "wx_id"), strFromMap(m, "user_id"))
			if !strings.EqualFold(mid, extID) {
				continue
			}
			add := map[string]any{}
			if r := strFromMap(m, "region"); r != "" {
				add["region"] = r
			}
			if sig := strFromMap(m, "signature"); sig != "" {
				add["signature"] = sig
			}
			if gn := strFromMap(m, "group_nickname"); gn != "" {
				add["group_nickname"] = gn
			}
			if role := strFromMap(m, "role"); role != "" {
				add["role"] = role
			}
			gender := 0
			if gs := strFromMap(m, "gender"); gs == "男" {
				gender = 1
			} else if gs == "女" {
				gender = 2
			}
			return map[string]any{
				"success":         true,
				"found":           true,
				"is_friend":       false,
				"target_type":     "person",
				"platform":        platform,
				"external_id":     extID,
				"name":            strFromMap(m, "name"),
				"remark_name":     strFromMap(m, "remark"),
				"display_name":    FirstNonEmpty(strFromMap(m, "display_name"), strFromMap(m, "group_nickname"), strFromMap(m, "remark"), strFromMap(m, "name"), extID),
				"avatar_url":      strFromMap(m, "avatar_url"),
				"wechat":          strFromMap(m, "wechat"),
				"phone":           strFromMap(m, "phone"),
				"gender":          gender,
				"notes":           "",
				"additional_info": add,
			}
		}
	}

	return map[string]any{
		"success":      true,
		"found":        false,
		"is_friend":    false,
		"target_type":  "person",
		"platform":     platform,
		"external_id":  extID,
		"display_name": extID,
	}
}

func (s *Store) resolveAccountScopeLocked(personalLicense string) (string, int) {
	licKey := strings.TrimSpace(personalLicense)
	if sess, ok := s.sessions[licKey]; ok && sess != nil {
		return sess.Platform, sess.ThirdAccountID
	}
	if lic, ok := s.licenses[licKey]; ok && lic != nil && lic.Bound {
		return lic.Platform, lic.ThirdAccountID
	}
	// Fallback to first online session
	for _, sess := range s.sessions {
		if sess != nil {
			return sess.Platform, sess.ThirdAccountID
		}
	}
	return "", 0
}

func (s *Store) QueryDirectory(personalLicense, kind, query string, limit int) (items []model.DirectoryItem, total int, contactsCount int, groupsCount int, dirVer int64) {
	if limit <= 0 {
		limit = 80
	}
	if limit > 300 {
		limit = 300
	}
	q := strings.ToLower(strings.TrimSpace(query))
	k := strings.ToLower(strings.TrimSpace(kind))
	if k == "" {
		k = "all"
	}

	s.mu.RLock()
	defer s.mu.RUnlock()
	dirVer = s.dirVersion

	platform, acctID := s.resolveAccountScopeLocked(personalLicense)
	if platform == "" || acctID <= 0 {
		return []model.DirectoryItem{}, 0, 0, 0, dirVer
	}

	// Build live message recency map for this channel (latest message wins)
	type liveInfo struct {
		rawExt  string
		preview string
		ts      int64
		name    string
		ttype   string
	}
	liveByExt := make(map[string]liveInfo)
	for i, m := range s.messages {
		if !strings.EqualFold(m.Platform, platform) || m.ThirdAccountID != acctID {
			continue
		}
		ext := strings.TrimSpace(m.ExternalID)
		if ext == "" {
			continue
		}
		extLower := strings.ToLower(ext)
		if _, exists := liveByExt[extLower]; exists {
			continue
		}
		pv := strings.TrimSpace(m.Content)
		switch m.ContentType {
		case "image":
			pv = "[图片]"
		case "audio":
			pv = "[语音]"
		case "file":
			pv = "[文件]"
		case "video":
			pv = "[视频]"
		}
		if len([]rune(pv)) > 36 {
			pv = string([]rune(pv)[:36]) + "…"
		}
		// Synthetic high timestamp preserving message order (newest first)
		ts := time.Now().Unix() + int64(len(s.messages)-i)
		liveByExt[extLower] = liveInfo{
			rawExt:  ext,
			preview: pv,
			ts:      ts,
			name:    m.ContactName,
			ttype:   FirstNonEmpty(m.TargetType, "person"),
		}
	}

	matched := make([]model.DirectoryItem, 0, 128)
	seen := make(map[string]struct{}, 128)

	matchesQuery := func(fields ...string) bool {
		if q == "" {
			return true
		}
		for _, f := range fields {
			if f != "" && strings.Contains(strings.ToLower(f), q) {
				return true
			}
		}
		return false
	}

	// 1. Contacts
	for _, c := range s.contacts {
		if c.Platform != platform || c.ThirdAccountID != acctID {
			continue
		}
		contactsCount++
		if k != "all" && k != "person" {
			continue
		}
		display := FirstNonEmpty(c.RemarkName, c.Name, c.WeChat, c.ExternalID)
		if !matchesQuery(display, c.Name, c.RemarkName, c.ExternalID, c.WeChat, c.Phone) {
			continue
		}
		item := model.DirectoryItem{
			ExternalID:   c.ExternalID,
			TargetType:   "person",
			Platform:     c.Platform,
			Name:         c.Name,
			RemarkName:   c.RemarkName,
			DisplayName:  display,
			AvatarURL:    c.AvatarURL,
			WeChat:       c.WeChat,
			Phone:        c.Phone,
			LastPreview:  c.LastMessageSummary,
			LastActiveTs: c.LastActiveTs,
		}
		if lv, ok := liveByExt[strings.ToLower(c.ExternalID)]; ok {
			item.HasLiveMsg = true
			if lv.preview != "" {
				item.LastPreview = lv.preview
			}
			if lv.ts > item.LastActiveTs {
				item.LastActiveTs = lv.ts
			}
		}
		seen["person|"+strings.ToLower(c.ExternalID)] = struct{}{}
		matched = append(matched, item)
	}

	// 2. Groups
	for _, g := range s.groups {
		if g.Platform != platform || g.ThirdAccountID != acctID {
			continue
		}
		groupsCount++
		if k != "all" && k != "group" {
			continue
		}
		display := FirstNonEmpty(g.Name, g.ExternalID)
		if !matchesQuery(display, g.ExternalID) {
			continue
		}
		item := model.DirectoryItem{
			ExternalID:    g.ExternalID,
			TargetType:    "group",
			Platform:      g.Platform,
			Name:          g.Name,
			DisplayName:   display,
			AvatarURL:     g.AvatarURL,
			MemberCount:   g.MemberCount,
			MembersLoaded: len(g.Members),
			LastPreview:   g.LastMessageSummary,
			LastActiveTs:  g.LastActiveTs,
		}
		if lv, ok := liveByExt[strings.ToLower(g.ExternalID)]; ok {
			item.HasLiveMsg = true
			if lv.preview != "" {
				item.LastPreview = lv.preview
			}
			if lv.ts > item.LastActiveTs {
				item.LastActiveTs = lv.ts
			}
		}
		seen["group|"+strings.ToLower(g.ExternalID)] = struct{}{}
		matched = append(matched, item)
	}

	// 3. Any live conversation not yet synced into contacts/groups
	for extLower, lv := range liveByExt {
		tt := lv.ttype
		if tt != "group" {
			tt = "person"
		}
		if k != "all" && k != tt {
			continue
		}
		if _, ok := seen[tt+"|"+extLower]; ok {
			continue
		}
		display := FirstNonEmpty(lv.name, lv.rawExt)
		if !matchesQuery(display, lv.rawExt) {
			continue
		}
		matched = append(matched, model.DirectoryItem{
			ExternalID:   lv.rawExt,
			TargetType:   tt,
			Platform:     platform,
			Name:         display,
			DisplayName:  display,
			LastPreview:  lv.preview,
			LastActiveTs: lv.ts,
			HasLiveMsg:   true,
		})
	}

	sort.Slice(matched, func(i, j int) bool {
		if matched[i].HasLiveMsg != matched[j].HasLiveMsg {
			return matched[i].HasLiveMsg
		}
		if matched[i].LastActiveTs != matched[j].LastActiveTs {
			return matched[i].LastActiveTs > matched[j].LastActiveTs
		}
		if matched[i].MemberCount != matched[j].MemberCount {
			return matched[i].MemberCount > matched[j].MemberCount
		}
		return strings.ToLower(matched[i].DisplayName) < strings.ToLower(matched[j].DisplayName)
	})

	total = len(matched)
	if len(matched) > limit {
		matched = matched[:limit]
	}
	return matched, total, contactsCount, groupsCount, dirVer
}

func (s *Store) GetGroupName(platform string, thirdAccountID int, gid string) string {
	s.mu.RLock()
	defer s.mu.RUnlock()
	key := fmt.Sprintf("%s|%d|%s", platform, thirdAccountID, gid)
	if g, ok := s.groups[key]; ok && strings.TrimSpace(g.Name) != "" {
		return g.Name
	}
	return ""
}

func (s *Store) SaveFileRecord(rec *model.UploadedFileRecord) {
	if rec == nil {
		return
	}
	// Keep auto-uploaded contact/group avatars cleanly on disk without cluttering media library or state.json
	if strings.HasPrefix(strings.ToLower(rec.OriginalFilename), "avatar_") {
		return
	}
	cp := *rec
	s.mu.Lock()
	defer s.mu.Unlock()
	s.files[cp.FileID] = &cp
	s.saveLocked()
	s.addEventLocked("OK", "FILE", "", fmt.Sprintf("文件已保存：%s（%d KB）", cp.OriginalFilename, (cp.FileSize+1023)/1024), cp.FileURL)
}

func (s *Store) snapshotSessionsLocked() []model.LiveSessionDTO {
	sessions := make([]model.LiveSessionDTO, 0, len(s.sessions))
	for _, sess := range s.sessions {
		orgName := ""
		if o, ok := s.orgs[sess.OrgLicense]; ok {
			orgName = o.OrgName
		}
		licLabel := ""
		if l, ok := s.licenses[sess.PersonalLicense]; ok {
			licLabel = l.Label
		}
		sessions = append(sessions, model.LiveSessionDTO{
			ConnectorID:     sess.ConnectorID,
			OrgLicense:      sess.OrgLicense,
			OrgName:         orgName,
			PersonalLicense: sess.PersonalLicense,
			LicenseLabel:    licLabel,
			ThirdAccountID:  sess.ThirdAccountID,
			Platform:        sess.Platform,
			UserID:          sess.UserID,
			DisplayName:     sess.DisplayName,
			AvatarURL:       sess.AvatarURL,
			Version:         sess.Version,
			ConnectorType:   sess.ConnectorType,
			InstanceID:      sess.InstanceID,
			ConnectedAt:     sess.ConnectedAt,
			LastHeartbeatAt: sess.LastHeartbeatAt,
			WeChatReady:     sess.WeChatReady,
			ReadyReason:     sess.ReadyReason,
		})
	}
	sort.Slice(sessions, func(i, j int) bool { return sessions[i].ThirdAccountID < sessions[j].ThirdAccountID })
	return sessions
}

// SnapshotSummary returns a lightweight payload for high-frequency live polling (no bulky contacts/groups).
func (s *Store) SnapshotSummary() map[string]any {
	s.mu.RLock()
	defer s.mu.RUnlock()

	sessions := s.snapshotSessionsLocked()
	msgLimit := len(s.messages)
	if msgLimit > 150 {
		msgLimit = 150
	}
	msgs := make([]model.MessageRecord, msgLimit)
	for i := 0; i < msgLimit; i++ {
		msgs[i] = cloneMessageRecord(s.messages[i])
	}

	return map[string]any{
		"sessions":    sessions,
		"messages":    msgs,
		"dir_version": s.dirVersion,
		"counts": map[string]int{
			"orgs":       len(s.orgs),
			"licenses":   len(s.licenses),
			"sessions":   len(sessions),
			"contacts":   len(s.contacts),
			"groups":     len(s.groups),
			"messages":   len(s.messages),
			"events":     len(s.events),
			"agent_logs": len(s.agentLogs),
			"files":      len(s.files),
		},
		"agent_brief": map[string]any{
			"enabled":    s.agentConfig.Enabled,
			"reply_mode": s.agentConfig.ReplyMode,
			"llm_model":  s.agentConfig.LlmModel,
			"has_key":    strings.TrimSpace(s.agentConfig.LlmAPIKey) != "",
		},
	}
}

func (s *Store) SnapshotOverview() map[string]any {
	s.mu.RLock()
	defer s.mu.RUnlock()

	orgs := make([]*model.OrgRecord, 0, len(s.orgs))
	for _, o := range s.orgs {
		cp := *o
		orgs = append(orgs, &cp)
	}
	sort.Slice(orgs, func(i, j int) bool { return orgs[i].CreatedAt > orgs[j].CreatedAt })

	lics := make([]*model.PersonalLicenseRecord, 0, len(s.licenses))
	for _, l := range s.licenses {
		cp := *l
		lics = append(lics, &cp)
	}
	sort.Slice(lics, func(i, j int) bool { return lics[i].ThirdAccountID < lics[j].ThirdAccountID })

	sessions := s.snapshotSessionsLocked()

	files := make([]*model.UploadedFileRecord, 0, len(s.files))
	for _, f := range s.files {
		cp := *f
		files = append(files, &cp)
	}
	sort.Slice(files, func(i, j int) bool { return files[i].UploadTime > files[j].UploadTime })

	msgs := make([]model.MessageRecord, len(s.messages))
	for i, m := range s.messages {
		msgs[i] = cloneMessageRecord(m)
	}

	events := make([]model.EventLogRecord, len(s.events))
	copy(events, s.events)

	agentLogs := make([]model.AgentExecutionRecord, len(s.agentLogs))
	for i, r := range s.agentLogs {
		agentLogs[i] = cloneAgentExecutionRecord(r)
	}

	cfgCopy := cloneAgentConfig(s.agentConfig)

	return map[string]any{
		"orgs":        orgs,
		"licenses":    lics,
		"sessions":    sessions,
		"messages":    msgs,
		"files":       files,
		"events":      events,
		"agent":       cfgCopy,
		"agent_logs":  agentLogs,
		"dir_version": s.dirVersion,
		"counts": map[string]int{
			"orgs":       len(s.orgs),
			"licenses":   len(s.licenses),
			"sessions":   len(sessions),
			"contacts":   len(s.contacts),
			"groups":     len(s.groups),
			"messages":   len(s.messages),
			"events":     len(s.events),
			"agent_logs": len(s.agentLogs),
			"files":      len(s.files),
		},
		"defaults": map[string]string{
			"org_license":    DefaultOrgLicense,
			"org_name":       DefaultOrgName,
			"wechat_license": DefaultWeChatLicense,
			"wecom_license":  DefaultWeComLicense,
		},
	}
}

// SendEnvelope marshals and sends a WebSocket envelope frame.
func SendEnvelope(conn *ws.Conn, env model.WSEnvelope) error {
	if conn == nil {
		return fmt.Errorf("websocket connection is nil")
	}
	raw, err := json.Marshal(env)
	if err != nil {
		return err
	}
	return conn.WriteText(string(raw))
}
