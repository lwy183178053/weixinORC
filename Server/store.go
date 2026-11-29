package main

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"time"
)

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
	InstanceID      string
	ConnectedAt     string
	LastHeartbeatAt string
	WeChatReady     bool
	ReadyReason     string
	WS              *WSConn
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
	Status            string         `json:"status"` // "received" | "pending" | "sent" | "failed"
	ErrorMessage      string         `json:"error_message,omitempty"`
	Timestamp         string         `json:"timestamp"`
}

type ContactRecord struct {
	Key            string         `json:"key"`
	Platform       string         `json:"platform"`
	ThirdAccountID int            `json:"third_account_id"`
	ExternalID     string         `json:"external_id"`
	Name           string         `json:"name"`
	RemarkName     string         `json:"remark_name"`
	Notes          string         `json:"notes"`
	AvatarURL      string         `json:"avatar_url"`
	Phone          string         `json:"phone"`
	WeChat         string         `json:"wechat"`
	Gender         int            `json:"gender"`
	AdditionalInfo map[string]any `json:"additional_info,omitempty"`
	UpdatedAt      string         `json:"updated_at"`
}

type GroupRecord struct {
	Key            string           `json:"key"`
	Platform       string           `json:"platform"`
	ThirdAccountID int              `json:"third_account_id"`
	ExternalID     string           `json:"external_id"`
	Name           string           `json:"name"`
	MemberCount    int              `json:"member_count"`
	Members        []map[string]any `json:"members,omitempty"`
	UpdatedAt      string           `json:"updated_at"`
}

type EventLogRecord struct {
	Time     string `json:"time"`
	Level    string `json:"level"` // "INFO" | "OK" | "WARN" | "ERR"
	Category string `json:"category"`
	Platform string `json:"platform,omitempty"`
	Summary  string `json:"summary"`
	Detail   string `json:"detail,omitempty"`
}

type persistedState struct {
	NextThirdAccountID int                               `json:"next_third_account_id"`
	Orgs               map[string]*OrgRecord             `json:"orgs"`
	Licenses           map[string]*PersonalLicenseRecord `json:"licenses"`
	Files              map[string]*UploadedFileRecord    `json:"files"`
}

type Store struct {
	mu          sync.RWMutex
	dataDir     string
	uploadsDir  string
	statePath   string
	nextAcctID  int
	orgs        map[string]*OrgRecord
	licenses    map[string]*PersonalLicenseRecord
	files       map[string]*UploadedFileRecord
	sessions    map[string]*LiveSession // keyed by personal_license
	messages    []MessageRecord
	contacts    map[string]*ContactRecord
	groups      map[string]*GroupRecord
	events      []EventLogRecord
	downlinkSeq int64
}

func NewStore(dataDir string) (*Store, error) {
	uploadsDir := filepath.Join(dataDir, "uploads")
	if err := os.MkdirAll(uploadsDir, 0o755); err != nil {
		return nil, err
	}

	s := &Store{
		dataDir:    dataDir,
		uploadsDir: uploadsDir,
		statePath:  filepath.Join(dataDir, "state.json"),
		nextAcctID: 1001,
		orgs:       make(map[string]*OrgRecord),
		licenses:   make(map[string]*PersonalLicenseRecord),
		files:      make(map[string]*UploadedFileRecord),
		sessions:   make(map[string]*LiveSession),
		contacts:   make(map[string]*ContactRecord),
		groups:     make(map[string]*GroupRecord),
	}

	hadStateFile := s.load()

	// Seed default test organization & sample licenses ONLY on very first boot (never re-seed after admin deletes all orgs)
	if !hadStateFile && len(s.orgs) == 0 {
		org := &OrgRecord{
			OrgLicense: "ORG_ZHIMEI_TEST_2026",
			OrgName:    "智美测试机构",
			Note:       "默认内置测试机构（已预填入根目录 build_config.ini）",
			CreatedAt:  nowISO(),
		}
		s.orgs[org.OrgLicense] = org
		s.licenses["LIC_WX_DEMO_0001"] = &PersonalLicenseRecord{
			PersonalLicense: "LIC_WX_DEMO_0001",
			OrgLicense:      org.OrgLicense,
			ThirdAccountID:  s.nextAcctID,
			Label:           "测试坐席-01（可绑个微或企微）",
			CreatedAt:       nowISO(),
		}
		s.nextAcctID++
		s.licenses["LIC_WC_DEMO_0002"] = &PersonalLicenseRecord{
			PersonalLicense: "LIC_WC_DEMO_0002",
			OrgLicense:      org.OrgLicense,
			ThirdAccountID:  s.nextAcctID,
			Label:           "测试坐席-02（可绑企微或个微）",
			CreatedAt:       nowISO(),
		}
		s.nextAcctID++
		s.saveLocked()
	}

	s.AddEvent("OK", "SYSTEM", "", "智美模拟 IM 服务端初始化完成", fmt.Sprintf("已加载 %d 个机构、%d 个个人 License", len(s.orgs), len(s.licenses)))
	return s, nil
}

func nowISO() string {
	return time.Now().Format("2006-01-02T15:04:05")
}

func randomHex(nBytes int) string {
	b := make([]byte, nBytes)
	_, _ = rand.Read(b)
	return strings.ToUpper(hex.EncodeToString(b))
}

func (s *Store) load() bool {
	raw, err := os.ReadFile(s.statePath)
	if err != nil {
		return false
	}
	var ps persistedState
	if err := json.Unmarshal(raw, &ps); err != nil {
		return true
	}
	if ps.NextThirdAccountID > s.nextAcctID {
		s.nextAcctID = ps.NextThirdAccountID
	}
	if ps.Orgs != nil {
		s.orgs = ps.Orgs
	}
	if ps.Licenses != nil {
		s.licenses = ps.Licenses
	}
	if ps.Files != nil {
		s.files = ps.Files
	}
	return true
}

func (s *Store) saveLocked() {
	ps := persistedState{
		NextThirdAccountID: s.nextAcctID,
		Orgs:               s.orgs,
		Licenses:           s.licenses,
		Files:              s.files,
	}
	raw, err := json.MarshalIndent(ps, "", "  ")
	if err != nil {
		return
	}
	tmp := s.statePath + ".tmp"
	if err := os.WriteFile(tmp, raw, 0o644); err == nil {
		_ = os.Rename(tmp, s.statePath)
	}
}

func (s *Store) AddEvent(level, category, platform, summary, detail string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.addEventLocked(level, category, platform, summary, detail)
}

func (s *Store) addEventLocked(level, category, platform, summary, detail string) {
	rec := EventLogRecord{
		Time:     time.Now().Format("15:04:05"),
		Level:    level,
		Category: category,
		Platform: platform,
		Summary:  summary,
		Detail:   detail,
	}
	s.events = append([]EventLogRecord{rec}, s.events...)
	if len(s.events) > 250 {
		s.events = s.events[:250]
	}
}

func (s *Store) CreateOrg(name, note, customKey string) *OrgRecord {
	s.mu.Lock()
	defer s.mu.Unlock()
	key := strings.TrimSpace(customKey)
	if key == "" {
		key = "ORG_" + randomHex(6)
	}
	if strings.TrimSpace(name) == "" {
		name = "机构-" + key[len(key)-4:]
	}
	org := &OrgRecord{
		OrgLicense: key,
		OrgName:    strings.TrimSpace(name),
		Note:       strings.TrimSpace(note),
		CreatedAt:  nowISO(),
	}
	s.orgs[key] = org
	s.saveLocked()
	s.addEventLocked("OK", "ORG", "", fmt.Sprintf("签发机构 License：%s（%s）", org.OrgName, org.OrgLicense), "")
	return org
}

func (s *Store) SetOrgDisabled(orgLicense string, disabled bool) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	org, ok := s.orgs[orgLicense]
	if !ok {
		return false
	}
	org.Disabled = disabled
	if disabled {
		for key, sess := range s.sessions {
			if strings.EqualFold(sess.OrgLicense, org.OrgLicense) {
				_ = sendEnvelope(sess.WS, wsEnvelope{
					Type:      "auth_failed",
					MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
					Timestamp: nowISO(),
					Data: map[string]any{
						"error_code": 2001,
						"reason":     "所属机构授权已被停用，请联系管理员",
					},
				})
				_ = sess.WS.CloseWithReason(4001, "organization disabled")
				delete(s.sessions, key)
			}
		}
	}
	s.saveLocked()
	state := "已启用"
	if disabled {
		state = "已停用"
	}
	s.addEventLocked("WARN", "ORG", "", fmt.Sprintf("机构 %s（%s）%s", org.OrgName, org.OrgLicense, state), "")
	return true
}

func (s *Store) DeleteOrg(orgLicense string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	org, ok := s.orgs[orgLicense]
	if !ok {
		return false
	}
	removedLics := 0
	for key, lic := range s.licenses {
		if strings.EqualFold(lic.OrgLicense, org.OrgLicense) {
			delete(s.licenses, key)
			removedLics++
		}
	}
	for key, sess := range s.sessions {
		if strings.EqualFold(sess.OrgLicense, org.OrgLicense) {
			_ = sendEnvelope(sess.WS, wsEnvelope{
				Type:      "auth_failed",
				MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
				Timestamp: nowISO(),
				Data: map[string]any{
					"error_code": 2001,
					"reason":     "所属机构授权已被服务端删除，无法继续使用",
				},
			})
			_ = sess.WS.CloseWithReason(4001, "organization deleted")
			delete(s.sessions, key)
		}
	}
	delete(s.orgs, orgLicense)
	s.saveLocked()
	s.addEventLocked("WARN", "ORG", "", fmt.Sprintf("已删除机构 %s（%s）及其下属 %d 张个人 License", org.OrgName, org.OrgLicense, removedLics), "")
	return true
}

func (s *Store) CreatePersonalLicense(orgLicense, label, customKey string) (*PersonalLicenseRecord, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	org, ok := s.orgs[orgLicense]
	if !ok {
		return nil, fmt.Errorf("机构 License 不存在：%s", orgLicense)
	}
	key := strings.TrimSpace(customKey)
	if key == "" {
		key = "LIC_" + randomHex(8)
	}
	if _, exists := s.licenses[key]; exists {
		return nil, fmt.Errorf("个人 License 已存在：%s", key)
	}
	id := s.nextAcctID
	s.nextAcctID++
	if strings.TrimSpace(label) == "" {
		label = fmt.Sprintf("员工坐席 #%d", id)
	}
	rec := &PersonalLicenseRecord{
		PersonalLicense: key,
		OrgLicense:      org.OrgLicense,
		ThirdAccountID:  id,
		Label:           strings.TrimSpace(label),
		CreatedAt:       nowISO(),
	}
	s.licenses[key] = rec
	s.saveLocked()
	s.addEventLocked("OK", "LICENSE", "", fmt.Sprintf("签发个人 License：%s（%s / account_id=%d）", rec.Label, rec.PersonalLicense, rec.ThirdAccountID), org.OrgName)
	return rec, nil
}

func (s *Store) SetLicenseDisabled(personalLicense string, disabled bool) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	lic, ok := s.licenses[personalLicense]
	if !ok {
		return false
	}
	lic.Disabled = disabled
	if disabled {
		if sess, alive := s.sessions[personalLicense]; alive {
			_ = sess.WS.CloseWithReason(4002, "license disabled")
			delete(s.sessions, personalLicense)
		}
	}
	s.saveLocked()
	action := "已启用"
	if disabled {
		action = "已停用"
	}
	s.addEventLocked("WARN", "LICENSE", lic.Platform, fmt.Sprintf("个人 License %s %s", personalLicense, action), lic.Label)
	return true
}

func (s *Store) ResetLicenseBinding(personalLicense string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	lic, ok := s.licenses[personalLicense]
	if !ok {
		return false
	}
	if sess, alive := s.sessions[personalLicense]; alive {
		_ = sess.WS.CloseWithReason(4000, "binding reset by admin")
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
	return true
}

func (s *Store) DeletePersonalLicense(personalLicense string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	if _, ok := s.licenses[personalLicense]; !ok {
		return false
	}
	if sess, alive := s.sessions[personalLicense]; alive {
		_ = sess.WS.CloseWithReason(4002, "license deleted")
		delete(s.sessions, personalLicense)
	}
	delete(s.licenses, personalLicense)
	s.saveLocked()
	s.addEventLocked("WARN", "LICENSE", "", fmt.Sprintf("已删除个人 License：%s", personalLicense), "")
	return true
}

// VerifyOrg implements POST /api/v1/license/org/verify (mandatory startup org-auth gate).
func (s *Store) VerifyOrg(orgLicense string) (int, string, *OrgRecord) {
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
	if org.Disabled {
		return 2001, "所属机构授权已被停用，请联系管理员", org
	}
	return 0, "OK", org
}

// InspectLicense implements POST /api/v1/license/status validation.
func (s *Store) InspectLicense(orgLicense, personalLicense string) (int, string, *OrgRecord, *PersonalLicenseRecord) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	orgKey := strings.TrimSpace(orgLicense)
	licKey := strings.TrimSpace(personalLicense)

	org, ok := s.orgs[orgKey]
	if !ok {
		return 2001, "机构 License 无效或未在服务端登记", nil, nil
	}
	if org.Disabled {
		return 2001, "所属机构授权已停用，请联系管理员", org, nil
	}
	lic, ok := s.licenses[licKey]
	if !ok || !strings.EqualFold(lic.OrgLicense, org.OrgLicense) {
		return 2003, "个人 License 无效或不属于当前机构", org, nil
	}
	if lic.Disabled {
		return 2002, "该个人 License 已被停用", org, lic
	}
	return 0, "OK", org, lic
}

// BindLicense implements POST /api/v1/license/bind (one-time immutable binding).
func (s *Store) BindLicense(orgLicense, personalLicense, platform, userID, displayName, avatarURL string) (int, string, *OrgRecord, *PersonalLicenseRecord) {
	s.mu.Lock()
	defer s.mu.Unlock()
	orgKey := strings.TrimSpace(orgLicense)
	licKey := strings.TrimSpace(personalLicense)
	plat := strings.ToLower(strings.TrimSpace(platform))
	uid := strings.TrimSpace(userID)
	dname := strings.TrimSpace(displayName)
	avatar := strings.TrimSpace(avatarURL)

	org, ok := s.orgs[orgKey]
	if !ok || org.Disabled {
		return 2001, "机构 License 无效或已停用", org, nil
	}
	lic, ok := s.licenses[licKey]
	if !ok || !strings.EqualFold(lic.OrgLicense, org.OrgLicense) {
		return 2003, "个人 License 无效或不属于当前机构", org, nil
	}
	if lic.Disabled {
		return 2002, "该个人 License 已被停用", org, lic
	}
	if plat != "wechat" && plat != "wechat_work" {
		return 2005, "不支持的平台类型，仅允许 wechat 或 wechat_work", org, lic
	}
	if uid == "" {
		return 2007, "未能获取到当前登录的微信/企微账号标识", org, lic
	}

	if lic.Bound {
		if !strings.EqualFold(lic.Platform, plat) {
			return 2005, fmt.Sprintf("该个人 License 已永久绑定【%s：%s】，不可更换为%s",
				platformLabel(lic.Platform), firstNonEmpty(lic.BoundDisplayName, lic.BoundUserID), platformLabel(plat)), org, lic
		}
		if !strings.EqualFold(lic.BoundUserID, uid) {
			return 2006, fmt.Sprintf("该个人 License 已绑定账号【%s（%s）】，与当前登录账号【%s（%s）】不一致，不可改绑",
				firstNonEmpty(lic.BoundDisplayName, lic.BoundUserID), lic.BoundUserID, firstNonEmpty(dname, uid), uid), org, lic
		}
		// Same platform & same user -> refresh display name & avatar cleanly
		if dname != "" {
			lic.BoundDisplayName = dname
		}
		if avatar != "" {
			lic.BoundAvatarURL = avatar
		}
		s.saveLocked()
		s.addEventLocked("OK", "BIND", plat, fmt.Sprintf("已校验原绑定 License：%s → %s", lic.PersonalLicense, firstNonEmpty(lic.BoundDisplayName, uid)), uid)
		return 0, "校验通过（已保持原绑定）", org, lic
	}

	// First-time permanent binding
	lic.Bound = true
	lic.Platform = plat
	lic.BoundUserID = uid
	lic.BoundDisplayName = firstNonEmpty(dname, uid)
	lic.BoundAvatarURL = avatar
	lic.BoundAt = nowISO()
	s.saveLocked()
	s.addEventLocked("OK", "BIND", plat, fmt.Sprintf("首次永久绑定成功：%s → %s（%s）", lic.PersonalLicense, lic.BoundDisplayName, platformLabel(plat)), uid)
	return 0, "首次绑定成功", org, lic
}

func platformLabel(p string) string {
	if strings.EqualFold(p, "wechat_work") {
		return "企业微信"
	}
	if strings.EqualFold(p, "wechat") {
		return "个人微信"
	}
	return p
}

func firstNonEmpty(vals ...string) string {
	for _, v := range vals {
		if strings.TrimSpace(v) != "" {
			return strings.TrimSpace(v)
		}
	}
	return ""
}

func (s *Store) SnapshotOverview() map[string]any {
	s.mu.RLock()
	defer s.mu.RUnlock()

	orgs := make([]*OrgRecord, 0, len(s.orgs))
	for _, o := range s.orgs {
		cp := *o
		orgs = append(orgs, &cp)
	}
	sort.Slice(orgs, func(i, j int) bool { return orgs[i].CreatedAt > orgs[j].CreatedAt })

	lics := make([]*PersonalLicenseRecord, 0, len(s.licenses))
	for _, l := range s.licenses {
		cp := *l
		lics = append(lics, &cp)
	}
	sort.Slice(lics, func(i, j int) bool { return lics[i].ThirdAccountID < lics[j].ThirdAccountID })

	sessions := make([]LiveSessionDTO, 0, len(s.sessions))
	for _, sess := range s.sessions {
		orgName := ""
		if o, ok := s.orgs[sess.OrgLicense]; ok {
			orgName = o.OrgName
		}
		licLabel := ""
		if l, ok := s.licenses[sess.PersonalLicense]; ok {
			licLabel = l.Label
		}
		sessions = append(sessions, LiveSessionDTO{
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
			InstanceID:      sess.InstanceID,
			ConnectedAt:     sess.ConnectedAt,
			LastHeartbeatAt: sess.LastHeartbeatAt,
			WeChatReady:     sess.WeChatReady,
			ReadyReason:     sess.ReadyReason,
		})
	}
	sort.Slice(sessions, func(i, j int) bool { return sessions[i].ThirdAccountID < sessions[j].ThirdAccountID })

	contacts := make([]*ContactRecord, 0, len(s.contacts))
	for _, c := range s.contacts {
		cp := *c
		contacts = append(contacts, &cp)
	}
	sort.Slice(contacts, func(i, j int) bool { return contacts[i].UpdatedAt > contacts[j].UpdatedAt })

	groups := make([]*GroupRecord, 0, len(s.groups))
	for _, g := range s.groups {
		cp := *g
		groups = append(groups, &cp)
	}
	sort.Slice(groups, func(i, j int) bool { return groups[i].UpdatedAt > groups[j].UpdatedAt })

	files := make([]*UploadedFileRecord, 0, len(s.files))
	for _, f := range s.files {
		cp := *f
		files = append(files, &cp)
	}
	sort.Slice(files, func(i, j int) bool { return files[i].UploadTime > files[j].UploadTime })

	msgs := make([]MessageRecord, len(s.messages))
	copy(msgs, s.messages)

	events := make([]EventLogRecord, len(s.events))
	copy(events, s.events)

	return map[string]any{
		"orgs":     orgs,
		"licenses": lics,
		"sessions": sessions,
		"messages": msgs,
		"contacts": contacts,
		"groups":   groups,
		"files":    files,
		"events":   events,
	}
}
