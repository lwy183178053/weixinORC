package server

import (
	"encoding/json"
	"fmt"
	"mime"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"time"

	"zhimei-mock-im-server/internal/agent"
	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
	"zhimei-mock-im-server/internal/web"
)

type App struct {
	addr         string
	publicOrigin string
	store        *store.Store
	agent        *agent.Service
}

func New(addr string, st *store.Store) *App {
	origin := "http://" + addr
	if strings.HasPrefix(addr, ":") {
		origin = "http://127.0.0.1" + addr
	}
	app := &App{
		addr:         addr,
		publicOrigin: origin,
		store:        st,
	}
	app.agent = agent.NewService(
		st,
		func(origName string, data []byte) (*model.UploadedFileRecord, error) {
			return app.SaveMediaBytes(app.publicOrigin, origName, data)
		},
		func(req agent.DownlinkRequest) (string, error) {
			return app.DispatchDownlink(req)
		},
	)
	app.agent.SetPreWarmSender(app.SendPrepareChatCommand)
	return app
}

func (app *App) Handler() http.Handler {
	mux := http.NewServeMux()

	// Embedded Sidebar Web Console
	mux.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/" && r.URL.Path != "/index.html" {
			http.NotFound(w, r)
			return
		}
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		_, _ = w.Write(web.IndexHTML)
	})

	// Connector Protocol Endpoints (Client -> Mock IM Server)
	mux.HandleFunc("/api/v1/license/org/verify", app.handleOrgVerify)
	mux.HandleFunc("/api/v1/license/status", app.handleLicenseStatus)
	mux.HandleFunc("/api/v1/license/bind", app.handleLicenseBind)
	mux.HandleFunc("/platform/ws", app.handlePlatformWS)
	mux.HandleFunc("/files/upload", app.handleFileUpload)
	mux.HandleFunc("/files/", app.handleFileServe)
	mux.HandleFunc("/health", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "service": "zhimei-mock-im-server"})
	})

	// Admin Web Console Endpoints (Orgs, Licenses, Directory, Downlink, Commands, Media)
	mux.HandleFunc("/admin/api/overview", app.handleAdminOverview)
	mux.HandleFunc("/admin/api/summary", app.handleAdminSummary)
	mux.HandleFunc("/admin/api/directory", app.handleAdminDirectory)
	mux.HandleFunc("/admin/api/group-members", app.handleAdminGroupMembers)
	mux.HandleFunc("/admin/api/restore-defaults", app.handleAdminRestoreDefaults)
	mux.HandleFunc("/admin/api/orgs", app.handleAdminCreateOrg)
	mux.HandleFunc("/admin/api/orgs/toggle", app.handleAdminToggleOrg)
	mux.HandleFunc("/admin/api/orgs/delete", app.handleAdminDeleteOrg)
	mux.HandleFunc("/admin/api/licenses", app.handleAdminCreateLicense)
	mux.HandleFunc("/admin/api/licenses/action", app.handleAdminLicenseAction)
	mux.HandleFunc("/admin/api/send", app.handleAdminSendDownlink)
	mux.HandleFunc("/admin/api/resend", app.handleAdminResendDownlink)
	mux.HandleFunc("/admin/api/command", app.handleAdminCommand)
	mux.HandleFunc("/admin/api/generate-sample", app.handleAdminGenerateSample)
	mux.HandleFunc("/admin/api/clear-logs", app.handleAdminClearLogs)

	// Backend Multimodal Agent Endpoints (Migrated from Client -> Server)
	mux.HandleFunc("/admin/api/agent/config", app.handleAdminAgentConfig)
	mux.HandleFunc("/admin/api/agent/voices", app.handleAdminAgentVoices)
	mux.HandleFunc("/admin/api/agent/test-llm", app.handleAdminAgentTestLLM)
	mux.HandleFunc("/admin/api/agent/test-search", app.handleAdminAgentTestSearch)
	mux.HandleFunc("/admin/api/agent/test-vision", app.handleAdminAgentTestVision)
	mux.HandleFunc("/admin/api/agent/test-stt", app.handleAdminAgentTestSTT)
	mux.HandleFunc("/admin/api/agent/test-image", app.handleAdminAgentTestImage)
	mux.HandleFunc("/admin/api/agent/test-tts", app.handleAdminAgentTestTTS)
	mux.HandleFunc("/admin/api/agent/test-chat", app.handleAdminAgentTestChat)
	mux.HandleFunc("/admin/api/agent/clear-logs", app.handleAdminAgentClearLogs)

	return withCORS(mux)
}

func (app *App) requestBaseURL(r *http.Request) string {
	if r == nil {
		return app.publicOrigin
	}
	scheme := "http"
	if r.TLS != nil || strings.EqualFold(r.Header.Get("X-Forwarded-Proto"), "https") {
		scheme = "https"
	}
	host := r.Host
	if host == "" {
		return app.publicOrigin
	}
	return scheme + "://" + host
}

// SaveMediaBytes persists media bytes into uploads/ and returns an UploadedFileRecord with full HTTP URL.
func (app *App) SaveMediaBytes(baseOrigin, origName string, data []byte) (*model.UploadedFileRecord, error) {
	ext := strings.ToLower(filepath.Ext(origName))
	if ext == "" {
		ext = media.GuessExtFromBytes(data)
		origName += ext
	}
	fileID := "f_" + store.RandomHex(8) + ext
	storedPath := filepath.Join(app.store.UploadsDir(), fileID)
	if err := os.WriteFile(storedPath, data, 0o644); err != nil {
		return nil, err
	}

	mimeType := mime.TypeByExtension(ext)
	if mimeType == "" {
		mimeType = http.DetectContentType(data)
	}
	category := media.DetectCategory(ext, mimeType)
	origin := strings.TrimRight(baseOrigin, "/")
	if origin == "" {
		origin = app.publicOrigin
	}
	fileURL := origin + "/files/" + fileID

	rec := &model.UploadedFileRecord{
		FileID:           fileID,
		OriginalFilename: origName,
		StoredPath:       storedPath,
		FileURL:          fileURL,
		FileSize:         int64(len(data)),
		FileCategory:     category,
		MimeType:         mimeType,
		UploadTime:       store.NowISO(),
	}
	app.store.SaveFileRecord(rec)
	return rec, nil
}

const (
	pendingDownlinkMaxPerLicense = 30
	pendingDownlinkTTL           = 5 * time.Minute
)

// SendPrepareChatCommand sends a lightweight non-blocking pre-warm command to an online, ready personal WeChat
// connector right before the Agent starts LLM inference so the target chat is opened in parallel.
func (app *App) SendPrepareChatCommand(personalLicense, externalID, targetType string) {
	extID := strings.TrimSpace(externalID)
	if extID == "" {
		return
	}
	sess, ok := app.store.GetSession(personalLicense)
	if !ok || sess == nil || !sess.WeChatReady || !strings.EqualFold(sess.Platform, "wechat") {
		return
	}
	_ = store.SendEnvelope(sess.WS, model.WSEnvelope{
		Type:           "command",
		MessageID:      fmt.Sprintf("pre_%d", time.Now().UnixMilli()),
		Timestamp:      store.NowISO(),
		ConnectorID:    sess.ConnectorID,
		ThirdAccountID: sess.ThirdAccountID,
		Data: map[string]any{
			"command":     "prepare_chat",
			"external_id": extID,
			"target_type": store.FirstNonEmpty(targetType, "person"),
		},
	})
}

func buildDownlinkEnvelope(sess *model.LiveSession, msgID, externalID, targetType, contentType, content string, attrs map[string]any, atList []string) model.WSEnvelope {
	data := map[string]any{
		"external_id":  externalID,
		"target_type":  targetType,
		"content":      content,
		"content_type": contentType,
		"at_list":      atList,
		"message_id":   msgID,
	}
	if len(attrs) > 0 {
		data["content_attributes"] = attrs
	}
	return model.WSEnvelope{
		Type:           "message",
		MessageID:      msgID,
		Timestamp:      store.NowISO(),
		ConnectorID:    sess.ConnectorID,
		ThirdAccountID: sess.ThirdAccountID,
		Data:           data,
		RequiresAck:    true,
	}
}

func (app *App) enqueueDownlinkItem(req agent.DownlinkRequest, msgID, platform string, thirdAccountID int, reason string) {
	dropped := app.store.EnqueuePendingDownlink(model.PendingDownlink{
		MsgID:             msgID,
		Platform:          platform,
		PersonalLicense:   strings.TrimSpace(req.PersonalLicense),
		ThirdAccountID:    thirdAccountID,
		ExternalID:        req.ExternalID,
		TargetType:        req.TargetType,
		ContentType:       req.ContentType,
		Content:           req.Content,
		ContentAttributes: req.ContentAttributes,
		AtList:            append([]string(nil), req.AtList...),
		QueuedAt:          time.Now(),
	}, pendingDownlinkMaxPerLicense)
	if dropped != nil {
		app.store.UpdateDownlinkRecordStatus(dropped.MsgID, "failed", "待补发队列已满，较早消息已淘汰")
	}

	rec := model.MessageRecord{
		ID:                msgID,
		Direction:         "downlink",
		Platform:          platform,
		PersonalLicense:   strings.TrimSpace(req.PersonalLicense),
		ThirdAccountID:    thirdAccountID,
		ExternalID:        req.ExternalID,
		TargetType:        req.TargetType,
		ContentType:       req.ContentType,
		Content:           req.Content,
		ContentAttributes: req.ContentAttributes,
		AtList:            req.AtList,
		Status:            "queued",
		ErrorMessage:      reason,
		Timestamp:         store.NowISO(),
	}
	app.store.RecordMessage(rec, "WARN", "DOWNLINK",
		fmt.Sprintf("客户端暂未就绪，已入队待补发[%s/%s] → %s（%s）", req.TargetType, req.ContentType, req.ExternalID, reason))
}

// DispatchDownlink pushes a single standard downlink message frame to an online connector session.
// When QueueIfUnavailable is true (e.g. automated Agent replies), downlinks targeting a transiently offline
// or non-ready connector (screen locked / reconnecting) are buffered in a 5-minute FIFO outbox and flushed
// automatically once the connector reconnects or becomes ready!
func (app *App) DispatchDownlink(req agent.DownlinkRequest) (string, error) {
	req.ExternalID = strings.TrimSpace(req.ExternalID)
	req.TargetType = store.FirstNonEmpty(req.TargetType, "person")
	req.ContentType = store.FirstNonEmpty(req.ContentType, "text")
	if req.ExternalID == "" {
		return "", fmt.Errorf("目标联系人/群 ID（external_id）不能为空")
	}
	if strings.TrimSpace(req.Content) == "" {
		return "", fmt.Errorf("发送内容不能为空")
	}

	sess, ok := app.store.GetSession(req.PersonalLicense)
	if !ok || sess == nil {
		if req.QueueIfUnavailable {
			plat := "wechat"
			acctID := 0
			if lic, licOk := app.store.GetLicenseByKey(req.PersonalLicense); licOk && lic != nil {
				plat = store.FirstNonEmpty(lic.Platform, plat)
				acctID = lic.ThirdAccountID
			}
			seq := app.store.NextDownlinkSeq()
			msgID := fmt.Sprintf("dl_%d_%d", time.Now().UnixMilli(), seq)
			app.enqueueDownlinkItem(req, msgID, plat, acctID, "连接器暂离线，等待重连自动补发")
			return msgID, nil
		}
		return "", fmt.Errorf("目标连接器当前未在线，请先在客户端连接")
	}

	seq := app.store.NextDownlinkSeq()
	msgID := fmt.Sprintf("dl_%d_%d", time.Now().UnixMilli(), seq)

	if req.QueueIfUnavailable && !sess.WeChatReady {
		reason := store.FirstNonEmpty(sess.ReadyReason, "客户端环境暂不可用（锁屏/窗口未就绪）")
		app.enqueueDownlinkItem(req, msgID, sess.Platform, sess.ThirdAccountID, reason)
		return msgID, nil
	}

	env := buildDownlinkEnvelope(sess, msgID, req.ExternalID, req.TargetType, req.ContentType, req.Content, req.ContentAttributes, req.AtList)
	if err := store.SendEnvelope(sess.WS, env); err != nil {
		if req.QueueIfUnavailable {
			app.enqueueDownlinkItem(req, msgID, sess.Platform, sess.ThirdAccountID, "WS 下发中断，等待重连自动补发")
			return msgID, nil
		}
		return "", fmt.Errorf("WS 下发失败：%w", err)
	}

	rec := model.MessageRecord{
		ID:                msgID,
		Direction:         "downlink",
		Platform:          sess.Platform,
		PersonalLicense:   sess.PersonalLicense,
		ThirdAccountID:    sess.ThirdAccountID,
		ExternalID:        req.ExternalID,
		TargetType:        req.TargetType,
		ContentType:       req.ContentType,
		Content:           req.Content,
		ContentAttributes: req.ContentAttributes,
		AtList:            req.AtList,
		Status:            "pending",
		Timestamp:         store.NowISO(),
	}
	app.store.RecordMessage(rec, "INFO", "DOWNLINK",
		fmt.Sprintf("已下发[%s/%s] → %s", req.TargetType, req.ContentType, req.ExternalID))
	return msgID, nil
}

// DrainPendingDownlinksForSession flushes queued automated downlinks FIFO once a connector reconnects or becomes ready.
func (app *App) DrainPendingDownlinksForSession(sess *model.LiveSession) {
	if sess == nil || !sess.WeChatReady {
		return
	}
	ready, expired := app.store.DrainPendingDownlinks(sess.PersonalLicense, pendingDownlinkTTL)
	for _, exp := range expired {
		app.store.UpdateDownlinkRecordStatus(exp.MsgID, "failed", "等待客户端恢复超时（超过 5 分钟）")
		app.store.AddEvent("WARN", "DOWNLINK", exp.Platform,
			fmt.Sprintf("排队下行消息超时已过期：%s → %s", exp.MsgID, exp.ExternalID), exp.MsgID)
	}
	if len(ready) == 0 {
		return
	}

	sentCount := 0
	for i, item := range ready {
		env := buildDownlinkEnvelope(sess, item.MsgID, item.ExternalID, item.TargetType, item.ContentType, item.Content, item.ContentAttributes, item.AtList)
		if err := store.SendEnvelope(sess.WS, env); err != nil {
			// Put unsent items back at the front of the queue for the next reconnect
			app.store.PrependPendingDownlinks(sess.PersonalLicense, ready[i:], pendingDownlinkMaxPerLicense)
			app.store.AddEvent("WARN", "DOWNLINK", sess.Platform,
				fmt.Sprintf("自动补发排队消息中断（已补 %d/%d 条），剩余将继续等待重连", sentCount, len(ready)), err.Error())
			return
		}
		app.store.UpdateDownlinkRecordStatus(item.MsgID, "pending", "")
		sentCount++
	}
	if sentCount > 0 {
		app.store.AddEvent("OK", "DOWNLINK", sess.Platform,
			fmt.Sprintf("客户端已恢复就绪，自动补发 %d 条排队下行消息", sentCount), sess.ConnectorID)
	}
}

func withCORS(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Access-Control-Allow-Origin", "*")
		w.Header().Set("Access-Control-Allow-Headers", "Content-Type, Authorization")
		w.Header().Set("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
		if r.Method == http.MethodOptions {
			w.WriteHeader(http.StatusNoContent)
			return
		}
		next.ServeHTTP(w, r)
	})
}

func writeJSON(w http.ResponseWriter, status int, payload any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(payload)
}

func decodeJSONBody(r *http.Request, dst any) error {
	defer r.Body.Close()
	return json.NewDecoder(r.Body).Decode(dst)
}
