package server

import (
	"encoding/json"
	"fmt"
	"net/http"
	"strconv"
	"strings"
	"time"

	"zhimei-mock-im-server/internal/agent"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
	"zhimei-mock-im-server/internal/ws"
)

func (app *App) handlePlatformWS(w http.ResponseWriter, r *http.Request) {
	conn, err := ws.Upgrade(w, r)
	if err != nil {
		return
	}

	q := r.URL.Query()
	orgLicense := strings.TrimSpace(q.Get("org_license"))
	connectorKey := strings.TrimSpace(q.Get("connector_key"))
	thirdAccountIDStr := strings.TrimSpace(q.Get("third_account_id"))
	thirdPartyUserID := strings.TrimSpace(q.Get("third_party_user_id"))
	platform := strings.ToLower(strings.TrimSpace(q.Get("platform")))
	version := store.FirstNonEmpty(q.Get("version"), "1.3.0")
	connectorType := store.FirstNonEmpty(q.Get("connector_type"), "windows")
	instanceID := strings.TrimSpace(q.Get("connector_instance_id"))
	avatarURL := strings.TrimSpace(q.Get("avatar_url"))

	sendAuthFailed := func(code int, reason string) {
		app.store.AddEvent("ERR", "WS_AUTH", platform, fmt.Sprintf("WS 认证失败（code=%d）：%s", code, reason), store.MaskKey(connectorKey))
		_ = store.SendEnvelope(conn, model.WSEnvelope{
			Type:      "auth_failed",
			MessageID: fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
			Timestamp: store.NowISO(),
			Data: map[string]any{
				"error_code": code,
				"reason":     reason,
			},
		})
		time.Sleep(150 * time.Millisecond)
		_ = conn.CloseWithReason(4003, reason)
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
		parsedID, err := strconv.Atoi(thirdAccountIDStr)
		if err != nil || parsedID <= 0 || parsedID != lic.ThirdAccountID {
			sendAuthFailed(2002, fmt.Sprintf("third_account_id（%s）无效或与该 License 所属账号（%d）不匹配", thirdAccountIDStr, lic.ThirdAccountID))
			return
		}
	}

	// 3. Enforce strict binding match
	bindCode, bindMsg, _, boundLic := app.store.BindLicense(orgLicense, connectorKey, platform, thirdPartyUserID, "", avatarURL)
	if bindCode != 0 || boundLic == nil {
		sendAuthFailed(bindCode, bindMsg)
		return
	}

	connectorID := fmt.Sprintf("conn_%d_%s", boundLic.ThirdAccountID, store.RandomHex(4))
	session := &model.LiveSession{
		ConnectorID:     connectorID,
		OrgLicense:      boundLic.OrgLicense,
		PersonalLicense: boundLic.PersonalLicense,
		ThirdAccountID:  boundLic.ThirdAccountID,
		Platform:        boundLic.Platform,
		UserID:          boundLic.BoundUserID,
		DisplayName:     boundLic.BoundDisplayName,
		AvatarURL:       boundLic.BoundAvatarURL,
		Version:         version,
		ConnectorType:   connectorType,
		InstanceID:      instanceID,
		ConnectedAt:     store.NowISO(),
		LastHeartbeatAt: store.NowISO(),
		WeChatReady:     true,
		WS:              conn,
	}

	// Send auth_success before RegisterSession so concurrent DispatchDownlink cannot precede auth_success.
	if err := store.SendEnvelope(conn, model.WSEnvelope{
		Type:           "auth_success",
		MessageID:      fmt.Sprintf("srv_%d", time.Now().UnixMilli()),
		Timestamp:      store.NowISO(),
		ConnectorID:    connectorID,
		ThirdAccountID: session.ThirdAccountID,
		Data: map[string]any{
			"third_account_id": session.ThirdAccountID,
			"connector_id":     connectorID,
			"platform":         session.Platform,
			"message":          "认证成功",
		},
	}); err != nil {
		_ = conn.Close()
		return
	}

	app.store.RegisterSession(session)

	// Automatically flush any queued automated downlinks buffered while this connector was offline!
	if snap, ok := app.store.GetSession(session.PersonalLicense); ok {
		go app.DrainPendingDownlinksForSession(snap)
	}

	defer func() {
		_ = conn.Close()
		app.store.UnregisterSession(session)
	}()

	for {
		text, err := conn.ReadText()
		if err != nil {
			return
		}
		app.handleIncomingWSFrame(session, text)
	}
}

func (app *App) handleIncomingWSFrame(sess *model.LiveSession, raw string) {
	var env model.WSEnvelope
	if err := json.Unmarshal([]byte(raw), &env); err != nil {
		app.store.AddEvent("WARN", "WS_RX", sess.Platform, "收到无法解析的 WS JSON 帧", err.Error())
		return
	}
	if env.Data == nil {
		env.Data = map[string]any{}
	}

	switch env.Type {
	case "ping":
		app.store.TouchHeartbeat(sess)
		_ = store.SendEnvelope(sess.WS, model.WSEnvelope{
			Type:           "pong",
			MessageID:      fmt.Sprintf("pong_%d", time.Now().UnixMilli()),
			Timestamp:      store.NowISO(),
			ConnectorID:    sess.ConnectorID,
			ThirdAccountID: sess.ThirdAccountID,
			Data: map[string]any{
				"timestamp": float64(time.Now().UnixMilli()) / 1000.0,
			},
		})

	case "pong":
		app.store.TouchHeartbeat(sess)

	case "message":
		origID := store.FirstNonEmpty(strVal(env.Data["message_id"]), env.MessageID)
		extID := strVal(env.Data["external_id"])
		targetType := store.FirstNonEmpty(strVal(env.Data["target_type"]), "person")
		contentType := store.FirstNonEmpty(strVal(env.Data["content_type"]), "text")
		content := strVal(env.Data["content"])
		if extID == "" || content == "" {
			_ = store.SendEnvelope(sess.WS, model.WSEnvelope{
				Type:           "message_failed",
				MessageID:      fmt.Sprintf("ack_%d", time.Now().UnixMilli()),
				Timestamp:      store.NowISO(),
				ConnectorID:    sess.ConnectorID,
				ThirdAccountID: sess.ThirdAccountID,
				Data: map[string]any{
					"original_message_id": origID,
					"status":              "failed",
					"error_message":       "缺少必填字段 external_id 或 content",
				},
			})
			return
		}
		senderType := store.FirstNonEmpty(strVal(env.Data["sender_type"]), "customer")
		senderExtID := strVal(env.Data["sender_external_id"])
		contactName := ""
		if ci, ok := env.Data["contact_info"].(map[string]any); ok {
			contactName = store.FirstNonEmpty(strVal(ci["remark"]), strVal(ci["name"]))
		}
		if contactName == "" {
			if ex, ok := env.Data["extra"].(map[string]any); ok {
				contactName = strVal(ex["sender_name"])
			}
		}
		if contactName == "" && strings.EqualFold(targetType, "group") && senderExtID != "" {
			contactName = app.store.GetGroupMemberName(sess.Platform, sess.ThirdAccountID, extID, senderExtID)
		}
		var attrs map[string]any
		if ca, ok := env.Data["content_attributes"].(map[string]any); ok {
			attrs = ca
		}
		if ex, ok := env.Data["extra"].(map[string]any); ok {
			if qm, ok := ex["quoted_message"].(map[string]any); ok && len(qm) > 0 {
				if attrs == nil {
					attrs = make(map[string]any)
				}
				attrs["quoted_message"] = qm
			}
		}
		atList := strSlice(env.Data["at_list"])

		rec := model.MessageRecord{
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
			Timestamp:         store.FirstNonEmpty(strVal(env.Data["timestamp"]), store.NowISO()),
		}

		preview := content
		if len([]rune(preview)) > 48 {
			preview = string([]rune(preview)[:48]) + "..."
		}
		app.store.RecordMessage(rec, "OK", "UPLINK",
			fmt.Sprintf("收到上行[%s/%s] %s：%s", targetType, contentType, store.FirstNonEmpty(contactName, extID), preview))

		// Acknowledge uplink message
		_ = store.SendEnvelope(sess.WS, model.WSEnvelope{
			Type:           "message_sent",
			MessageID:      fmt.Sprintf("ack_%d", time.Now().UnixMilli()),
			Timestamp:      store.NowISO(),
			ConnectorID:    sess.ConnectorID,
			ThirdAccountID: sess.ThirdAccountID,
			Data: map[string]any{
				"original_message_id": origID,
				"status":              "sent",
			},
		})

		// Trigger backend Multimodal Agent auto-reply pipeline asynchronously using a session snapshot!
		if snap, ok := app.store.GetSession(sess.PersonalLicense); ok {
			app.agent.HandleUplinkMessage(snap, rec)
		} else {
			app.agent.HandleUplinkMessage(sess, rec)
		}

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
		lastTs := int64Val(env.Data["last_active_ts"])
		lastSum := strVal(env.Data["last_message_summary"])
		if addInfo != nil {
			if lastTs == 0 {
				lastTs = int64Val(addInfo["last_active_ts"])
			}
			if lastSum == "" {
				lastSum = strVal(addInfo["last_message_summary"])
			}
		}
		app.store.UpsertContact(&model.ContactRecord{
			Key:                key,
			Platform:           sess.Platform,
			ThirdAccountID:     sess.ThirdAccountID,
			ExternalID:         extID,
			Name:               strVal(env.Data["name"]),
			RemarkName:         strVal(env.Data["remark_name"]),
			Notes:              strVal(env.Data["notes"]),
			AvatarURL:          strVal(env.Data["avatar_url"]),
			Phone:              strVal(env.Data["phone"]),
			WeChat:             strVal(env.Data["wechat"]),
			Gender:             intVal(env.Data["gender"]),
			LastActiveTs:       lastTs,
			LastMessageSummary: lastSum,
			AdditionalInfo:     addInfo,
			UpdatedAt:          store.NowISO(),
		})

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
		app.HandleDownlinkReceipt(sess, origID, status, errMsg)

	case "status_update":
		app.store.AddEvent("INFO", "STATUS", sess.Platform,
			fmt.Sprintf("状态更新：%s - %s", strVal(env.Data["status"]), strVal(env.Data["message"])), "")
	}
}

func (app *App) handlePlatformEvent(sess *model.LiveSession, evType string, extra map[string]any) {
	switch evType {
	case "wechat_ready_changed":
		rdy, _ := extra["ready"].(bool)
		app.store.UpdateSessionReady(sess, rdy, strVal(extra["reason"]))
		if rdy {
			if snap, ok := app.store.GetSession(sess.PersonalLicense); ok {
				go app.DrainPendingDownlinksForSession(snap)
			}
		}

	case "account_profile_sync_result":
		if prof, ok := extra["profile"].(map[string]any); ok {
			nick := store.FirstNonEmpty(strVal(prof["nick_name"]), strVal(prof["name"]))
			avatar := strVal(prof["avatar_url"])
			app.store.UpdateSessionProfile(sess, nick, avatar)
		}

	case "group_list_sync_result":
		items := sliceOfMaps(extra["items"])
		batch := make([]store.GroupBatchInput, 0, len(items))
		for _, it := range items {
			gid := store.FirstNonEmpty(strVal(it["group_external_id"]), strVal(it["chat_room_id"]), strVal(it["external_id"]))
			if gid == "" {
				continue
			}
			batch = append(batch, store.GroupBatchInput{
				ExternalID:         gid,
				Name:               store.FirstNonEmpty(strVal(it["name"]), strVal(it["group_name"])),
				AvatarURL:          strVal(it["avatar_url"]),
				MemberCount:        intVal(it["member_count"]),
				MyNickname:         strVal(it["my_nickname"]),
				Announcement:       strVal(it["announcement"]),
				GroupCategory:      strVal(it["group_category"]),
				LastActiveTs:       int64Val(it["last_active_ts"]),
				LastMessageSummary: strVal(it["last_message_summary"]),
			})
		}
		app.store.UpsertGroupsBatch(sess.Platform, sess.ThirdAccountID, batch)
		app.store.AddEvent("OK", "EVENT", sess.Platform, fmt.Sprintf("同步群列表完成：共 %d 个群", len(batch)), "")

	case "contact_list_sync_result":
		items := sliceOfMaps(extra["items"])
		batch := make([]*model.ContactRecord, 0, len(items))
		nowIso := store.NowISO()
		for _, it := range items {
			extID := strVal(it["external_id"])
			if extID == "" {
				continue
			}
			addInfo := map[string]any{}
			for _, k := range []string{"region", "signature", "tags", "company", "owner_corp", "email", "contact_category", "added_date"} {
				if v := strVal(it[k]); v != "" {
					addInfo[k] = v
				}
			}
			if b, ok := it["is_external"].(bool); ok {
				addInfo["is_external"] = b
			}
			if b, ok := it["is_wecom_contact"].(bool); ok {
				addInfo["is_wecom_contact"] = b
			}
			if len(addInfo) == 0 {
				addInfo = nil
			}
			batch = append(batch, &model.ContactRecord{
				Key:                fmt.Sprintf("%s|%d|%s", sess.Platform, sess.ThirdAccountID, extID),
				Platform:           sess.Platform,
				ThirdAccountID:     sess.ThirdAccountID,
				ExternalID:         extID,
				Name:               strVal(it["name"]),
				RemarkName:         strVal(it["remark_name"]),
				Notes:              strVal(it["notes"]),
				AvatarURL:          strVal(it["avatar_url"]),
				Phone:              strVal(it["phone"]),
				WeChat:             strVal(it["wechat"]),
				Gender:             intVal(it["gender"]),
				LastActiveTs:       int64Val(it["last_active_ts"]),
				LastMessageSummary: strVal(it["last_message_summary"]),
				AdditionalInfo:     addInfo,
				UpdatedAt:          nowIso,
			})
		}
		app.store.UpsertContactsBatch(batch)
		app.store.AddEvent("OK", "EVENT", sess.Platform, fmt.Sprintf("快速同步联系人完成：共 %d 位", len(batch)), "")

	case "avatar_batch_updated":
		items := sliceOfMaps(extra["items"])
		updates := make([]model.AvatarUpdateItem, 0, len(items))
		for _, it := range items {
			extID := strVal(it["external_id"])
			url := strVal(it["avatar_url"])
			if extID == "" || url == "" {
				continue
			}
			updates = append(updates, model.AvatarUpdateItem{
				TargetType: store.FirstNonEmpty(strVal(it["target_type"]), "person"),
				ExternalID: extID,
				AvatarURL:  url,
			})
		}
		app.store.UpdateAvatarsBatch(sess, updates)

	case "group_info_result":
		gid := strVal(extra["group_external_id"])
		if item, ok := extra["item"].(map[string]any); ok && gid != "" {
			app.store.UpsertGroupMeta(sess.Platform, sess.ThirdAccountID, gid,
				store.FirstNonEmpty(strVal(item["name"]), strVal(item["group_name"])),
				strVal(item["avatar_url"]),
				intVal(item["member_count"]),
				int64Val(item["last_active_ts"]),
				strVal(item["last_message_summary"]),
				strVal(item["my_nickname"]),
				strVal(item["announcement"]),
				strVal(item["group_category"]))
		}
		app.store.AddEvent("OK", "EVENT", sess.Platform, fmt.Sprintf("获取群详情完成：%s", gid), "")

	case "logout":
		app.store.UpdateSessionReady(sess, false, "客户端已退出微信登录")

	case "group_members_sync_result":
		gid := strVal(extra["group_external_id"])
		items := sliceOfMaps(extra["items"])
		isFull := true
		if b, ok := extra["is_full_snapshot"].(bool); ok {
			isFull = b
		}
		if gid != "" {
			app.store.UpsertGroupMembers(sess.Platform, sess.ThirdAccountID, gid, items, isFull)
		}
		app.store.AddEvent("OK", "EVENT", sess.Platform, fmt.Sprintf("同步群成员完成：%s（%d 人，%s）", gid, len(items), map[bool]string{true: "全量", false: "增量"}[isFull]), "")

	case "group_member_names_result":
		gid := strVal(extra["group_external_id"])
		items := sliceOfMaps(extra["items"])
		if gid != "" && len(items) > 0 {
			updated := app.store.MergeGroupMemberNames(sess.Platform, sess.ThirdAccountID, gid, items)
			app.store.AddEvent("OK", "EVENT", sess.Platform, fmt.Sprintf("群成员昵称补查完成：%s（更新 %d 人）", gid, updated), "")
		}

	case "message_recalled":
		convID := strVal(extra["external_id"])
		recalledSvr := strVal(extra["recalled_server_id"])
		recalledExt := strVal(extra["recalled_external_id"])
		summary := strVal(extra["summary"])
		matchedID, _ := app.store.MarkMessageRecalled(sess.Platform, sess.PersonalLicense, convID, recalledSvr, recalledExt, summary)
		app.agent.NotifyMessageRecalled(sess.Platform, sess.PersonalLicense, convID, store.FirstNonEmpty(matchedID, recalledSvr, recalledExt))

	default:
		b, _ := json.Marshal(extra)
		app.store.AddEvent("INFO", "EVENT", sess.Platform, fmt.Sprintf("平台事件：%s", evType), string(b))
	}
}

// POST /admin/api/send
func (app *App) handleAdminSendDownlink(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		PersonalLicense   string         `json:"personal_license"`
		ExternalID        string         `json:"external_id"`
		TargetType        string         `json:"target_type"`
		ContentType       string         `json:"content_type"`
		Content           string         `json:"content"`
		ContentAttributes map[string]any `json:"content_attributes"`
		AtList            []string       `json:"at_list"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}

	msgID, err := app.DispatchDownlink(agent.DownlinkRequest{
		PersonalLicense:   req.PersonalLicense,
		ExternalID:        req.ExternalID,
		TargetType:        req.TargetType,
		ContentType:       req.ContentType,
		Content:           req.Content,
		ContentAttributes: req.ContentAttributes,
		AtList:            req.AtList,
	})
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"success": true, "message_id": msgID})
}

// POST /admin/api/resend — one-click resend of a previously failed downlink message with exact original payload.
func (app *App) handleAdminResendDownlink(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		MessageID string `json:"message_id"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	orig, ok := app.store.FindMessageByID(req.MessageID)
	if !ok {
		writeJSON(w, http.StatusNotFound, map[string]any{"success": false, "message": "未找到对应的历史消息记录"})
		return
	}
	if orig.Direction != "downlink" {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "仅支持重发下行消息"})
		return
	}

	dispatchID, err := app.ResendDownlinkInPlace(orig)
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"success": true, "message_id": orig.ID, "dispatch_id": dispatchID})
}

// POST /admin/api/command
func (app *App) handleAdminCommand(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		PersonalLicense string           `json:"personal_license"`
		Command         string           `json:"command"`
		GroupExternalID string           `json:"group_external_id"`
		ExternalID      string           `json:"external_id"`
		TargetType      string           `json:"target_type"`
		Items           []map[string]any `json:"items"`
		Quiet           bool             `json:"quiet"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}

	sess, ok := app.store.GetSession(req.PersonalLicense)
	if !ok || sess == nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "目标连接器当前未在线"})
		return
	}

	data := map[string]any{}
	if gid := store.FirstNonEmpty(req.GroupExternalID, req.ExternalID); gid != "" {
		data["group_external_id"] = gid
		data["external_id"] = gid
	}
	if strings.TrimSpace(req.TargetType) != "" {
		data["target_type"] = strings.TrimSpace(req.TargetType)
	}
	if len(req.Items) > 0 {
		data["items"] = req.Items
	}
	cmdID := fmt.Sprintf("cmd_%d", time.Now().UnixMilli())
	env := model.WSEnvelope{
		Type:           req.Command,
		MessageID:      cmdID,
		Timestamp:      store.NowISO(),
		ConnectorID:    sess.ConnectorID,
		ThirdAccountID: sess.ThirdAccountID,
		Data:           data,
	}
	if err := store.SendEnvelope(sess.WS, env); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"success": false, "message": err.Error()})
		return
	}
	if !req.Quiet && req.Command != "sync_avatar" && req.Command != "sync_avatars" {
		app.store.AddEvent("INFO", "CMD", sess.Platform, fmt.Sprintf("已下发系统指令：%s", req.Command), store.FirstNonEmpty(req.GroupExternalID, req.ExternalID))
	}
	writeJSON(w, http.StatusOK, map[string]any{"success": true, "message_id": cmdID})
}

func int64Val(v any) int64 {
	switch t := v.(type) {
	case float64:
		return int64(t)
	case int64:
		return t
	case int:
		return int64(t)
	case string:
		n, _ := strconv.ParseInt(strings.TrimSpace(t), 10, 64)
		return n
	default:
		return 0
	}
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
