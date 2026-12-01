package server

import (
	"encoding/json"
	"fmt"
	"mime"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"zhimei-mock-im-server/internal/agent"
	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
	"zhimei-mock-im-server/internal/web"
)

type App struct {
	publicOrigin string
	store        *store.Store
	agent        *agent.Service
	drainMu      sync.Mutex
	stopOnce     sync.Once
	stopCh       chan struct{}
}

func New(addr string, st *store.Store) *App {
	origin := "http://" + addr
	if strings.HasPrefix(addr, ":") {
		origin = "http://127.0.0.1" + addr
	}
	app := &App{
		publicOrigin: origin,
		store:        st,
		stopCh:       make(chan struct{}),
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
	go app.runPendingReceiptWatchdog()
	return app
}

// Close stops background watchdog timers cleanly.
func (app *App) Close() {
	app.stopOnce.Do(func() {
		close(app.stopCh)
	})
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
	mux.HandleFunc("/admin/api/profile", app.handleAdminProfile)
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
	defaultDownlinkMaxRetries    = 2
	pendingReceiptTimeout        = 60 * time.Second
)

func (app *App) runPendingReceiptWatchdog() {
	ticker := time.NewTicker(5 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-app.stopCh:
			return
		case <-ticker.C:
			timedOut := app.store.FindTimedOutPendingDownlinks(pendingReceiptTimeout)
			for _, rec := range timedOut {
				app.handleDownlinkFailure(rec, "等待客户端回执超时（60s）")
			}
		}
	}
}

func isRetryableDownlinkError(errMsg string) bool {
	s := strings.ToLower(strings.TrimSpace(errMsg))
	if s == "" {
		return true
	}
	nonRetryable := []string{
		"缺少", "不能为空", "内容为空", "找不到", "不存在", "未找到", "已取消", "esc", "仅支持",
	}
	for _, kw := range nonRetryable {
		if strings.Contains(s, kw) {
			return false
		}
	}
	return true
}

func retryBackoffForAttempt(attempt int) time.Duration {
	if attempt <= 1 {
		return 2 * time.Second
	}
	return 4 * time.Second
}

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
	safeAt := atList
	if safeAt == nil {
		safeAt = []string{}
	}
	data := map[string]any{
		"external_id":  externalID,
		"target_type":  targetType,
		"content":      content,
		"content_type": contentType,
		"at_list":      safeAt,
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

func (app *App) enqueueDownlinkItem(req agent.DownlinkRequest, msgID, platform string, thirdAccountID int, reason string, recordNew bool, retryCount, maxRetries int) {
	if maxRetries <= 0 {
		maxRetries = defaultDownlinkMaxRetries
	}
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
		RetryCount:        retryCount,
		MaxRetries:        maxRetries,
		QueuedAt:          time.Now(),
	}, pendingDownlinkMaxPerLicense)
	if dropped != nil {
		app.store.UpdateDownlinkRecordStatus(dropped.MsgID, "failed", "待补发队列已满，较早消息已淘汰")
	}

	if recordNew {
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
			RetryCount:        retryCount,
			MaxRetries:        maxRetries,
			Timestamp:         store.NowISO(),
			UpdatedAt:         store.NowISO(),
		}
		app.store.RecordMessage(rec, "WARN", "DOWNLINK",
			fmt.Sprintf("客户端暂未就绪，已入队待补发[%s/%s] → %s（%s）", req.TargetType, req.ContentType, req.ExternalID, reason))
	} else {
		app.store.UpdateDownlinkRecordStatus(msgID, "queued", reason)
		app.store.AddEvent("WARN", "RETRY", platform,
			fmt.Sprintf("客户端暂未就绪，自动重试消息已入队待补发：%s（%s）", msgID, reason), req.ExternalID)
	}
}

// DispatchDownlink pushes a single standard downlink message frame to an online connector session.
// Always marks status="pending" (正在发送) immediately and waits for client message_connector_sent / failed receipt.
// When connector is not ready (or offline with QueueIfUnavailable=true), buffers into the 5-minute FIFO outbox.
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
			app.enqueueDownlinkItem(req, msgID, plat, acctID, "连接器暂离线，等待重连自动补发", true, 0, defaultDownlinkMaxRetries)
			return msgID, nil
		}
		return "", fmt.Errorf("目标连接器当前未在线，请先在客户端连接")
	}

	seq := app.store.NextDownlinkSeq()
	msgID := fmt.Sprintf("dl_%d_%d", time.Now().UnixMilli(), seq)

	if !sess.WeChatReady {
		reason := store.FirstNonEmpty(sess.ReadyReason, "客户端环境暂不可用（锁屏/窗口未就绪）")
		app.enqueueDownlinkItem(req, msgID, sess.Platform, sess.ThirdAccountID, reason, true, 0, defaultDownlinkMaxRetries)
		return msgID, nil
	}

	// Record pending state BEFORE writing to wire so sub-millisecond localhost receipts can never race ahead!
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
		AtList:            append([]string(nil), req.AtList...),
		Status:            "pending",
		RetryCount:        0,
		MaxRetries:        defaultDownlinkMaxRetries,
		ActiveDispatchID:  msgID,
		DispatchedAt:      time.Now().UnixMilli(),
		Timestamp:         store.NowISO(),
		UpdatedAt:         store.NowISO(),
	}
	app.store.RecordMessage(rec, "INFO", "DOWNLINK",
		fmt.Sprintf("正在发送[%s/%s] → %s", req.TargetType, req.ContentType, req.ExternalID))

	env := buildDownlinkEnvelope(sess, msgID, req.ExternalID, req.TargetType, req.ContentType, req.Content, req.ContentAttributes, req.AtList)
	if err := store.SendEnvelope(sess.WS, env); err != nil {
		if req.QueueIfUnavailable {
			app.enqueueDownlinkItem(req, msgID, sess.Platform, sess.ThirdAccountID, "WS 下发中断，等待重连自动补发", false, 0, defaultDownlinkMaxRetries)
			return msgID, nil
		}
		app.store.MarkDownlinkFailedIfPending(msgID, msgID, sess.Platform, "WS 下发失败："+err.Error())
		return "", fmt.Errorf("WS 下发失败：%w", err)
	}
	return msgID, nil
}

// ResendDownlinkInPlace retries an existing downlink message in place using a fresh wire dispatch ID
// (so client deduplication never drops it while the Web Console updates the exact same bubble!).
func (app *App) ResendDownlinkInPlace(orig model.MessageRecord) (string, error) {
	if orig.Status == "sent" {
		return "", fmt.Errorf("该消息已发送成功，无需重复发送")
	}
	if orig.Status == "pending" {
		return "", fmt.Errorf("该消息正在发送中，请等待客户端回执")
	}
	sess, ok := app.store.GetSession(orig.PersonalLicense)
	if !ok || sess == nil {
		return "", fmt.Errorf("目标连接器当前未在线，请先在客户端连接")
	}

	maxRetries := orig.MaxRetries
	if maxRetries <= 0 {
		maxRetries = defaultDownlinkMaxRetries
	}
	app.store.RemovePendingDownlink(orig.PersonalLicense, orig.ID)

	if !sess.WeChatReady {
		reason := store.FirstNonEmpty(sess.ReadyReason, "客户端环境暂未就绪，等待恢复自动补发")
		app.enqueueDownlinkItem(agent.DownlinkRequest{
			PersonalLicense:   orig.PersonalLicense,
			ExternalID:        orig.ExternalID,
			TargetType:        orig.TargetType,
			ContentType:       orig.ContentType,
			Content:           orig.Content,
			ContentAttributes: orig.ContentAttributes,
			AtList:            orig.AtList,
		}, orig.ID, sess.Platform, sess.ThirdAccountID, reason, false, 0, maxRetries)
		return orig.ID, nil
	}

	seq := app.store.NextDownlinkSeq()
	dispatchID := fmt.Sprintf("%s_m%d", orig.ID, seq)
	// Transition to pending BEFORE wire send so concurrent auto-retry timers or fast receipts cannot race!
	if !app.store.MarkDownlinkDispatched(orig.ID, dispatchID, 0, maxRetries, "failed", "retrying", "queued") {
		return "", fmt.Errorf("该消息状态已变更，无需重发")
	}
	env := buildDownlinkEnvelope(sess, dispatchID, orig.ExternalID, orig.TargetType, orig.ContentType, orig.Content, orig.ContentAttributes, orig.AtList)
	if err := store.SendEnvelope(sess.WS, env); err != nil {
		app.store.MarkDownlinkFailedIfPending(orig.ID, dispatchID, sess.Platform, "WS 重新下发失败："+err.Error())
		return "", fmt.Errorf("WS 重新下发失败：%w", err)
	}
	app.store.AddEvent("INFO", "RETRY", sess.Platform,
		fmt.Sprintf("已手动重新下发下行消息：%s → %s（wire=%s）", orig.ID, orig.ExternalID, dispatchID), orig.ID)
	return dispatchID, nil
}

// HandleDownlinkReceipt processes client message_connector_sent / message_connector_failed frames,
// updating the canonical message bubble and automatically scheduling bounded retries on transient failures.
func (app *App) HandleDownlinkReceipt(sess *model.LiveSession, dispatchID, status, errMsg string) {
	platform := ""
	if sess != nil {
		platform = sess.Platform
	}
	rec, matched, stale := app.store.ResolveDownlinkReceipt(dispatchID, platform, status, errMsg)
	if stale {
		app.store.AddEvent("INFO", "RECEIPT", platform, fmt.Sprintf("忽略过期重试回执：%s", dispatchID), status)
		return
	}
	if !matched {
		app.store.UpdateDownlinkStatus(dispatchID, platform, status, errMsg)
		return
	}
	if status == "sent" {
		return
	}
	app.handleDownlinkFailure(rec, errMsg)
}

func (app *App) handleDownlinkFailure(rec model.MessageRecord, errMsg string) {
	reason := strings.TrimSpace(errMsg)
	if reason == "" {
		reason = "客户端发送未确权"
	}
	maxRetries := rec.MaxRetries
	if maxRetries <= 0 {
		maxRetries = defaultDownlinkMaxRetries
	}

	if isRetryableDownlinkError(reason) && rec.RetryCount < maxRetries {
		nextAttempt := rec.RetryCount + 1
		backoff := retryBackoffForAttempt(nextAttempt)
		nextAt := time.Now().Add(backoff).UnixMilli()
		if app.store.MarkDownlinkRetrying(rec.ID, rec.ActiveDispatchID, nextAttempt, reason, nextAt) {
			app.store.AddEvent("WARN", "RETRY", rec.Platform,
				fmt.Sprintf("下行发送失败，%d 秒后自动第 %d/%d 次重试：%s（%s）", int(backoff.Seconds()), nextAttempt, maxRetries, rec.ID, reason), rec.ExternalID)
			time.AfterFunc(backoff, func() {
				select {
				case <-app.stopCh:
					return
				default:
					app.executeAutoRetry(rec.ID, nextAttempt, maxRetries)
				}
			})
			return
		}
		return
	}

	app.store.MarkDownlinkFailedIfPending(rec.ID, rec.ActiveDispatchID, rec.Platform, reason)
}

func (app *App) executeAutoRetry(msgID string, expectedAttempt, maxRetries int) {
	rec, ok := app.store.FindMessageByID(msgID)
	if !ok || rec.Status != "retrying" || rec.RetryCount != expectedAttempt {
		return
	}

	sess, online := app.store.GetSession(rec.PersonalLicense)
	if !online || sess == nil || !sess.WeChatReady {
		reason := "客户端暂离线/未就绪，等待恢复自动重试"
		if online && sess != nil && strings.TrimSpace(sess.ReadyReason) != "" {
			reason = sess.ReadyReason
		}
		// Only transition to queued if still in expected retrying state
		if !app.store.MarkDownlinkDispatched(rec.ID, rec.ActiveDispatchID, expectedAttempt, maxRetries, "retrying") {
			return
		}
		app.enqueueDownlinkItem(agent.DownlinkRequest{
			PersonalLicense:   rec.PersonalLicense,
			ExternalID:        rec.ExternalID,
			TargetType:        rec.TargetType,
			ContentType:       rec.ContentType,
			Content:           rec.Content,
			ContentAttributes: rec.ContentAttributes,
			AtList:            rec.AtList,
		}, rec.ID, rec.Platform, rec.ThirdAccountID, reason, false, expectedAttempt, maxRetries)
		return
	}

	seq := app.store.NextDownlinkSeq()
	dispatchID := fmt.Sprintf("%s_r%d_%d", rec.ID, expectedAttempt, seq)
	// Atomically claim retrying -> pending BEFORE wire write so manual retry cannot race!
	if !app.store.MarkDownlinkDispatched(rec.ID, dispatchID, expectedAttempt, maxRetries, "retrying") {
		return
	}

	env := buildDownlinkEnvelope(sess, dispatchID, rec.ExternalID, rec.TargetType, rec.ContentType, rec.Content, rec.ContentAttributes, rec.AtList)
	if err := store.SendEnvelope(sess.WS, env); err != nil {
		app.enqueueDownlinkItem(agent.DownlinkRequest{
			PersonalLicense:   rec.PersonalLicense,
			ExternalID:        rec.ExternalID,
			TargetType:        rec.TargetType,
			ContentType:       rec.ContentType,
			Content:           rec.Content,
			ContentAttributes: rec.ContentAttributes,
			AtList:            rec.AtList,
		}, rec.ID, rec.Platform, rec.ThirdAccountID, "自动重试时 WS 写入中断，等待重连补发", false, expectedAttempt, maxRetries)
		return
	}

	app.store.AddEvent("INFO", "RETRY", sess.Platform,
		fmt.Sprintf("已下发第 %d/%d 次自动重试：%s → %s", expectedAttempt, maxRetries, rec.ID, rec.ExternalID), dispatchID)
}

// DrainPendingDownlinksForSession flushes queued automated downlinks FIFO once a connector reconnects or becomes ready.
func (app *App) DrainPendingDownlinksForSession(sess *model.LiveSession) {
	if sess == nil {
		return
	}
	app.drainMu.Lock()
	defer app.drainMu.Unlock()

	liveSess, ok := app.store.GetSession(sess.PersonalLicense)
	if !ok || liveSess == nil || !liveSess.WeChatReady {
		return
	}
	ready, expired := app.store.DrainPendingDownlinks(liveSess.PersonalLicense, pendingDownlinkTTL)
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
		seq := app.store.NextDownlinkSeq()
		dispatchID := fmt.Sprintf("%s_q%d", item.MsgID, seq)
		maxRetries := item.MaxRetries
		if maxRetries <= 0 {
			maxRetries = defaultDownlinkMaxRetries
		}
		// Only dispatch if still queued (skip items already manually resent or delivered!)
		if !app.store.MarkDownlinkDispatched(item.MsgID, dispatchID, item.RetryCount, maxRetries, "queued") {
			continue
		}
		env := buildDownlinkEnvelope(liveSess, dispatchID, item.ExternalID, item.TargetType, item.ContentType, item.Content, item.ContentAttributes, item.AtList)
		if err := store.SendEnvelope(liveSess.WS, env); err != nil {
			app.store.UpdateDownlinkRecordStatus(item.MsgID, "queued", "补发中断，等待重连自动补发")
			app.store.PrependPendingDownlinks(liveSess.PersonalLicense, ready[i:], pendingDownlinkMaxPerLicense)
			app.store.AddEvent("WARN", "DOWNLINK", liveSess.Platform,
				fmt.Sprintf("自动补发排队消息中断（已补 %d/%d 条），剩余将继续等待重连", sentCount, len(ready)), err.Error())
			return
		}
		sentCount++
	}
	if sentCount > 0 {
		app.store.AddEvent("OK", "DOWNLINK", liveSess.Platform,
			fmt.Sprintf("客户端已恢复就绪，自动补发 %d 条排队下行消息", sentCount), liveSess.ConnectorID)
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
