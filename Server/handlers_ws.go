package main

import (
	"encoding/json"
	"fmt"
	"net/http"
	"strconv"
	"strings"
	"sync/atomic"
	"time"
)

type wsEnvelope struct {
	Type           string         `json:"type"`
	MessageID      string         `json:"message_id"`
	Timestamp      string         `json:"timestamp"`
	ConnectorID    any            `json:"connector_id,omitempty"`
	ThirdAccountID any            `json:"third_account_id,omitempty"`
	Data           map[string]any `json:"data"`
	RequiresAck    bool           `json:"requires_ack,omitempty"`
}

func (app *App) handlePlatformWS(w http.ResponseWriter, r *http.Request) {
	ws, err := UpgradeWebSocket(w, r)
	if err != nil {
		return
	}

	q := r.URL.Query()
	orgLicense := strings.TrimSpace(q.Get("org_license"))
	connectorKey := strings.TrimSpace(q.Get("connector_key"))
	thirdAccountIDStr := strings.TrimSpace(q.Get("third_account_id"))
	thirdPartyUserID := strings.TrimSpace(q.Get("third_party_user_id"))
	platform := strings.ToLower(strings.TrimSpace(q.Get("platform")))
	version := firstNonEmpty(q.Get("version"), "1.3.0")
	instanceID := strings.TrimSpace(q.Get("connector_instance_id"))
	avatarURL := strings.TrimSpace(q.Get("avatar_url"))

	sendAuthFailed := func(code int, reason string) {
		app.store.AddEvent("ERR", "WS_AUTH", platform, fmt.Sprintf("WS 认证失败（code=%d）：%s", code, reason), maskKey(connectorKey))
		_ = sendEnvelope(ws, wsEnvelope{
			Type:      "auth_failed",
			MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
			Timestamp: nowISO(),
			Data: map[string]any{
				"error_code": code,
				"reason":     reason,
			},
		})
		time.Sleep(150 * time.Millisecond)
		_ = ws.CloseWithReason(4003, reason)
	}

	// 1. Validate org & personal license
	code, msg, _, lic := app.store.InspectLicense(orgLicense, connectorKey)
	if code != 0 || lic == nil {
		sendAuthFailed(code, msg)
		return
	}

	// 2. Validate platform & user ID
	if platform != "wechat" && platform != "wechat_work" {
		sendAuthFailed(2005, "无效的平台类型，仅支持 wechat 或 wechat_work")
		return
	}
	if thirdPartyUserID == "" {
		sendAuthFailed(2007, "无法获取当前微信/企微账号标识（third_party_user_id 为空）")
		return
	}
	if thirdAccountIDStr != "" {
		if parsedID, err := strconv.Atoi(thirdAccountIDStr); err == nil && parsedID > 0 && parsedID != lic.ThirdAccountID {
			sendAuthFailed(2002, fmt.Sprintf("third_account_id（%d）与该 License 所属账号（%d）不匹配", parsedID, lic.ThirdAccountID))
			return
		}
	}

	// 3. Enforce strict binding match (if somehow unbound, bind cleanly; if bound, must match exact platform + user)
	bindCode, bindMsg, _, boundLic := app.store.BindLicense(orgLicense, connectorKey, platform, thirdPartyUserID, "", avatarURL)
	if bindCode != 0 || boundLic == nil {
		sendAuthFailed(bindCode, bindMsg)
		return
	}

	connectorID := fmt.Sprintf("conn_%d_%s", boundLic.ThirdAccountID, randomHex(4))
	session := &LiveSession{
		ConnectorID:     connectorID,
		OrgLicense:      boundLic.OrgLicense,
		PersonalLicense: boundLic.PersonalLicense,
		ThirdAccountID:  boundLic.ThirdAccountID,
		Platform:        boundLic.Platform,
		UserID:          boundLic.BoundUserID,
		DisplayName:     boundLic.BoundDisplayName,
		AvatarURL:       boundLic.BoundAvatarURL,
		Version:         version,
		InstanceID:      instanceID,
		ConnectedAt:     nowISO(),
		LastHeartbeatAt: nowISO(),
		WeChatReady:     true,
		WS:              ws,
	}

	// Replace only an older connection of the SAME personal license (allows wechat + wechat_work simultaneously!)
	app.store.mu.Lock()
	if old, exists := app.store.sessions[boundLic.PersonalLicense]; exists && old.WS != ws {
		_ = sendEnvelope(old.WS, wsEnvelope{
			Type:      "auth_failed",
			MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
			Timestamp: nowISO(),
			Data: map[string]any{
				"error_code": 2008,
				"reason":     "该个人 License 已被新连接实例接管",
			},
		})
		_ = old.WS.CloseWithReason(4008, "replaced by new instance")
	}
	app.store.sessions[boundLic.PersonalLicense] = session
	app.store.addEventLocked("OK", "WS_CONN", platform,
		fmt.Sprintf("%s 连接器认证成功（%s / account_id=%d）", platformLabel(platform), firstNonEmpty(session.DisplayName, session.UserID), session.ThirdAccountID),
		connectorID)
	app.store.mu.Unlock()

	_ = sendEnvelope(ws, wsEnvelope{
		Type:           "auth_success",
		MessageID:      fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
		Timestamp:      nowISO(),
		ConnectorID:    connectorID,
		ThirdAccountID: session.ThirdAccountID,
		Data: map[string]any{
			"third_account_id": session.ThirdAccountID,
			"connector_id":     connectorID,
			"platform":         session.Platform,
			"message":          "认证成功",
		},
	})

	defer func() {
		_ = ws.Close()
		app.store.mu.Lock()
		if cur, ok := app.store.sessions[session.PersonalLicense]; ok && cur == session {
			delete(app.store.sessions, session.PersonalLicense)
			app.store.addEventLocked("WARN", "WS_DISC", session.Platform,
				fmt.Sprintf("%s 连接器已断开（%s）", platformLabel(session.Platform), firstNonEmpty(session.DisplayName, session.UserID)),
				session.ConnectorID)
		}
		app.store.mu.Unlock()
	}()

	for {
		text, err := ws.ReadText()
		if err != nil {
			return
		}
		app.handleIncomingWSFrame(session, text)
	}
}

func (app *App) handleIncomingWSFrame(sess *LiveSession, raw string) {
	var env wsEnvelope
	if err := json.Unmarshal([]byte(raw), &env); err != nil {
		app.store.AddEvent("WARN", "WS_RX", sess.Platform, "收到无法解析的 WS JSON 帧", err.Error())
		return
	}
	if env.Data == nil {
		env.Data = map[string]any{}
	}

	switch env.Type {
	case "ping":
		app.store.mu.Lock()
		sess.LastHeartbeatAt = nowISO()
		app.store.mu.Unlock()
		_ = sendEnvelope(sess.WS, wsEnvelope{
			Type:           "pong",
			MessageID:      fmt.Sprintf("pong_%d", time.Now().UnixMilli()),
			Timestamp:      nowISO(),
			ConnectorID:    sess.ConnectorID,
			ThirdAccountID: sess.ThirdAccountID,
			Data: map[string]any{
				"timestamp": float64(time.Now().UnixMilli()) / 1000.0,
			},
		})

	case "pong":
		app.store.mu.Lock()
		sess.LastHeartbeatAt = nowISO()
		app.store.mu.Unlock()

	case "message":
		origID := firstNonEmpty(strVal(env.Data["message_id"]), env.MessageID)
		extID := strVal(env.Data["external_id"])
		targetType := firstNonEmpty(strVal(env.Data["target_type"]), "person")
		contentType := firstNonEmpty(strVal(env.Data["content_type"]), "text")
		content := strVal(env.Data["content"])
		senderType := firstNonEmpty(strVal(env.Data["sender_type"]), "customer")
		senderExtID := strVal(env.Data["sender_external_id"])
		contactName := ""
		if ci, ok := env.Data["contact_info"].(map[string]any); ok {
			contactName = firstNonEmpty(strVal(ci["remark"]), strVal(ci["name"]))
		}
		var attrs map[string]any
		if ca, ok := env.Data["content_attributes"].(map[string]any); ok {
			attrs = ca
		}
		atList := strSlice(env.Data["at_list"])

		rec := MessageRecord{
			ID:                origID,
			Direction:         "uplink",
			Platform:          sess.Platform,
			PersonalLicense:   sess.PersonalLicense,
			ThirdAccountID:    sess.ThirdAccountID,
			ExternalID:        extID,
			TargetType:        targetType,
			ContentType:       contentType,
			Content:           content,
			ContentAttributes: attrs,
			SenderType:        senderType,
			SenderExternalID:  senderExtID,
			ContactName:       contactName,
			AtList:            atList,
			Status:            "received",
			Timestamp:         firstNonEmpty(strVal(env.Data["timestamp"]), nowISO()),
		}

		app.store.mu.Lock()
		app.store.messages = append([]MessageRecord{rec}, app.store.messages...)
		if len(app.store.messages) > 300 {
			app.store.messages = app.store.messages[:300]
		}
		preview := content
		if len([]rune(preview)) > 48 {
			preview = string([]rune(preview)[:48]) + "..."
		}
		app.store.addEventLocked("OK", "UPLINK", sess.Platform,
			fmt.Sprintf("收到上行[%s/%s] %s：%s", targetType, contentType, firstNonEmpty(contactName, extID), preview), origID)
		app.store.mu.Unlock()

		// Acknowledge per doc Section 3.4
		_ = sendEnvelope(sess.WS, wsEnvelope{
			Type:           "message_sent",
			MessageID:      fmt.Sprintf("ack_%d", time.Now().UnixMilli()),
			Timestamp:      nowISO(),
			ConnectorID:    sess.ConnectorID,
			ThirdAccountID: sess.ThirdAccountID,
			Data: map[string]any{
				"original_message_id": origID,
				"status":              "sent",
			},
		})

	case "contact_update":
		extID := strVal(env.Data["external_id"])
		if extID == "" {
			return
		}
		key := fmt.Sprintf("%s|%d|%s", sess.Platform, sess.ThirdAccountID, extID)
		var addInfo map[string]any
		if m, ok := env.Data["additional_info"].(map[string]any); ok {
			addInfo = m
		}
		c := &ContactRecord{
			Key:            key,
			Platform:       sess.Platform,
			ThirdAccountID: sess.ThirdAccountID,
			ExternalID:     extID,
			Name:           strVal(env.Data["name"]),
			RemarkName:     strVal(env.Data["remark_name"]),
			Notes:          strVal(env.Data["notes"]),
			AvatarURL:      strVal(env.Data["avatar_url"]),
			Phone:          strVal(env.Data["phone"]),
			WeChat:         strVal(env.Data["wechat"]),
			Gender:         intVal(env.Data["gender"]),
			AdditionalInfo: addInfo,
			UpdatedAt:      nowISO(),
		}
		app.store.mu.Lock()
		app.store.contacts[key] = c
		app.store.mu.Unlock()

	case "platform_event":
		evType := strVal(env.Data["event_type"])
		extra, _ := env.Data["extra"].(map[string]any)
		if extra == nil {
			extra = map[string]any{}
		}
		app.handlePlatformEvent(sess, evType, extra)

	case "message_connector_sent", "message_connector_failed":
		origID := strVal(env.Data["original_message_id"])
		status := "sent"
		if env.Type == "message_connector_failed" {
			status = "failed"
		}
		errMsg := strVal(env.Data["error_message"])

		app.store.mu.Lock()
		for i := range app.store.messages {
			if app.store.messages[i].ID == origID && app.store.messages[i].Direction == "downlink" {
				app.store.messages[i].Status = status
				app.store.messages[i].ErrorMessage = errMsg
				break
			}
		}
		lvl := "OK"
		summary := fmt.Sprintf("下行消息回执成功：%s", origID)
		if status == "failed" {
			lvl = "ERR"
			summary = fmt.Sprintf("下行消息发送失败：%s（%s）", origID, errMsg)
		}
		app.store.addEventLocked(lvl, "RECEIPT", sess.Platform, summary, errMsg)
		app.store.mu.Unlock()

	case "status_update":
		app.store.AddEvent("INFO", "STATUS", sess.Platform, fmt.Sprintf("状态更新：%s - %s", strVal(env.Data["status"]), strVal(env.Data["message"])), "")
	}
}

func (app *App) handlePlatformEvent(sess *LiveSession, evType string, extra map[string]any) {
	app.store.mu.Lock()
	defer app.store.mu.Unlock()

	switch evType {
	case "wechat_ready_changed":
		if rdy, ok := extra["ready"].(bool); ok {
			sess.WeChatReady = rdy
		}
		sess.ReadyReason = strVal(extra["reason"])
		state := "就绪可发送"
		lvl := "OK"
		if !sess.WeChatReady {
			state = "未就绪"
			lvl = "WARN"
		}
		app.store.addEventLocked(lvl, "EVENT", sess.Platform, fmt.Sprintf("客户端就绪状态变更：%s", state), sess.ReadyReason)

	case "account_profile_sync_result":
		if prof, ok := extra["profile"].(map[string]any); ok {
			nick := firstNonEmpty(strVal(prof["nick_name"]), strVal(prof["name"]))
			avatar := strVal(prof["avatar_url"])
			if nick != "" {
				sess.DisplayName = nick
			}
			if avatar != "" {
				sess.AvatarURL = avatar
			}
			if lic, ok := app.store.licenses[sess.PersonalLicense]; ok {
				if nick != "" {
					lic.BoundDisplayName = nick
				}
				if avatar != "" {
					lic.BoundAvatarURL = avatar
				}
				app.store.saveLocked()
			}
		}
		app.store.addEventLocked("OK", "EVENT", sess.Platform, "账号资料同步完成", sess.DisplayName)

	case "group_list_sync_result":
		items := sliceOfMaps(extra["items"])
		for _, it := range items {
			gid := firstNonEmpty(strVal(it["group_external_id"]), strVal(it["chat_room_id"]), strVal(it["external_id"]))
			if gid == "" {
				continue
			}
			key := fmt.Sprintf("%s|%d|%s", sess.Platform, sess.ThirdAccountID, gid)
			g, exists := app.store.groups[key]
			if !exists {
				g = &GroupRecord{
					Key:            key,
					Platform:       sess.Platform,
					ThirdAccountID: sess.ThirdAccountID,
					ExternalID:     gid,
				}
				app.store.groups[key] = g
			}
			g.Name = firstNonEmpty(strVal(it["name"]), strVal(it["group_name"]), g.Name, gid)
			if cnt := intVal(it["member_count"]); cnt > 0 {
				g.MemberCount = cnt
			}
			g.UpdatedAt = nowISO()
		}
		app.store.addEventLocked("OK", "EVENT", sess.Platform, fmt.Sprintf("同步群列表完成：共 %d 个群", len(items)), "")

	case "group_info_result":
		gid := strVal(extra["group_external_id"])
		if item, ok := extra["item"].(map[string]any); ok && gid != "" {
			key := fmt.Sprintf("%s|%d|%s", sess.Platform, sess.ThirdAccountID, gid)
			g, exists := app.store.groups[key]
			if !exists {
				g = &GroupRecord{Key: key, Platform: sess.Platform, ThirdAccountID: sess.ThirdAccountID, ExternalID: gid}
				app.store.groups[key] = g
			}
			g.Name = firstNonEmpty(strVal(item["name"]), strVal(item["group_name"]), g.Name, gid)
			if cnt := intVal(item["member_count"]); cnt > 0 {
				g.MemberCount = cnt
			}
			g.UpdatedAt = nowISO()
		}
		app.store.addEventLocked("OK", "EVENT", sess.Platform, fmt.Sprintf("获取群详情完成：%s", gid), "")

	case "group_members_sync_result":
		gid := strVal(extra["group_external_id"])
		items := sliceOfMaps(extra["items"])
		if gid != "" {
			key := fmt.Sprintf("%s|%d|%s", sess.Platform, sess.ThirdAccountID, gid)
			g, exists := app.store.groups[key]
			if !exists {
				g = &GroupRecord{Key: key, Platform: sess.Platform, ThirdAccountID: sess.ThirdAccountID, ExternalID: gid, Name: gid}
				app.store.groups[key] = g
			}
			g.Members = items
			if len(items) > 0 {
				g.MemberCount = len(items)
			}
			g.UpdatedAt = nowISO()
		}
		app.store.addEventLocked("OK", "EVENT", sess.Platform, fmt.Sprintf("同步群成员完成：%s（%d 人）", gid, len(items)), "")

	default:
		b, _ := json.Marshal(extra)
		app.store.addEventLocked("INFO", "EVENT", sess.Platform, fmt.Sprintf("平台事件：%s", evType), string(b))
	}
}

// POST /admin/api/send - dispatch a downlink message to a specific live connector session
func (app *App) handleAdminSendDownlink(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		PersonalLicense   string         `json:"personal_license"`
		ExternalID        string         `json:"external_id"`
		TargetType        string         `json:"target_type"`  // person | group
		ContentType       string         `json:"content_type"` // text | image | audio | file | video
		Content           string         `json:"content"`
		ContentAttributes map[string]any `json:"content_attributes"`
		AtList            []string       `json:"at_list"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	req.ExternalID = strings.TrimSpace(req.ExternalID)
	req.TargetType = firstNonEmpty(req.TargetType, "person")
	req.ContentType = firstNonEmpty(req.ContentType, "text")
	if req.ExternalID == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "目标联系人/群 ID（external_id）不能为空"})
		return
	}
	if strings.TrimSpace(req.Content) == "" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "发送内容不能为空"})
		return
	}

	app.store.mu.RLock()
	sess, ok := app.store.sessions[strings.TrimSpace(req.PersonalLicense)]
	app.store.mu.RUnlock()
	if !ok || sess == nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "目标连接器当前未在线，请先在客户端连接"})
		return
	}

	seq := atomic.AddInt64(&app.store.downlinkSeq, 1)
	msgID := fmt.Sprintf("dl_%d_%d", time.Now().UnixMilli(), seq)

	data := map[string]any{
		"external_id":  req.ExternalID,
		"target_type":  req.TargetType,
		"content":      req.Content,
		"content_type": req.ContentType,
		"at_list":      req.AtList,
		"message_id":   msgID,
	}
	if len(req.ContentAttributes) > 0 {
		data["content_attributes"] = req.ContentAttributes
	}

	env := wsEnvelope{
		Type:           "message",
		MessageID:      msgID,
		Timestamp:      nowISO(),
		ConnectorID:    sess.ConnectorID,
		ThirdAccountID: sess.ThirdAccountID,
		Data:           data,
		RequiresAck:    true,
	}
	if err := sendEnvelope(sess.WS, env); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"success": false, "message": "WS 下发失败：" + err.Error()})
		return
	}

	rec := MessageRecord{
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
		Timestamp:         nowISO(),
	}
	app.store.mu.Lock()
	app.store.messages = append([]MessageRecord{rec}, app.store.messages...)
	if len(app.store.messages) > 300 {
		app.store.messages = app.store.messages[:300]
	}
	app.store.addEventLocked("INFO", "DOWNLINK", sess.Platform,
		fmt.Sprintf("已下发[%s/%s] → %s", req.TargetType, req.ContentType, req.ExternalID), msgID)
	app.store.mu.Unlock()

	writeJSON(w, http.StatusOK, map[string]any{"success": true, "message_id": msgID})
}

// POST /admin/api/command - send sync / query command to a live connector
func (app *App) handleAdminCommand(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		PersonalLicense string `json:"personal_license"`
		Command         string `json:"command"` // sync_contacts | sync_group_list | get_group_info | sync_group_members | sync_account_profile
		GroupExternalID string `json:"group_external_id"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}

	app.store.mu.RLock()
	sess, ok := app.store.sessions[strings.TrimSpace(req.PersonalLicense)]
	app.store.mu.RUnlock()
	if !ok || sess == nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "目标连接器当前未在线"})
		return
	}

	data := map[string]any{}
	if strings.TrimSpace(req.GroupExternalID) != "" {
		data["group_external_id"] = strings.TrimSpace(req.GroupExternalID)
	}
	cmdID := fmt.Sprintf("cmd_%d", time.Now().UnixMilli())
	env := wsEnvelope{
		Type:           req.Command,
		MessageID:      cmdID,
		Timestamp:      nowISO(),
		ConnectorID:    sess.ConnectorID,
		ThirdAccountID: sess.ThirdAccountID,
		Data:           data,
	}
	if err := sendEnvelope(sess.WS, env); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"success": false, "message": err.Error()})
		return
	}
	app.store.AddEvent("INFO", "CMD", sess.Platform, fmt.Sprintf("已下发系统指令：%s", req.Command), strings.TrimSpace(req.GroupExternalID))
	writeJSON(w, http.StatusOK, map[string]any{"success": true, "message_id": cmdID})
}

func sendEnvelope(ws *WSConn, env wsEnvelope) error {
	raw, err := json.Marshal(env)
	if err != nil {
		return err
	}
	return ws.WriteText(string(raw))
}

func strVal(v any) string {
	if v == nil {
		return ""
	}
	switch t := v.(type) {
	case string:
		return strings.TrimSpace(t)
	case float64:
		return strconv.FormatInt(int64(t), 10)
	default:
		return strings.TrimSpace(fmt.Sprint(t))
	}
}

func intVal(v any) int {
	switch t := v.(type) {
	case float64:
		return int(t)
	case int:
		return t
	case string:
		n, _ := strconv.Atoi(strings.TrimSpace(t))
		return n
	default:
		return 0
	}
}

func strSlice(v any) []string {
	arr, ok := v.([]any)
	if !ok {
		return nil
	}
	out := make([]string, 0, len(arr))
	for _, x := range arr {
		if s := strVal(x); s != "" {
			out = append(out, s)
		}
	}
	return out
}

func sliceOfMaps(v any) []map[string]any {
	arr, ok := v.([]any)
	if !ok {
		return nil
	}
	out := make([]map[string]any, 0, len(arr))
	for _, x := range arr {
		if m, ok := x.(map[string]any); ok {
			out = append(out, m)
		}
	}
	return out
}
