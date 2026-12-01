package server

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"zhimei-mock-im-server/internal/agent"
	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

func TestHandleAdminResendDownlinkValidation(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	// 1. Unknown message_id -> 404
	req1 := httptest.NewRequest(http.MethodPost, "/admin/api/resend", bytes.NewBufferString(`{"message_id":"dl_missing"}`))
	rr1 := httptest.NewRecorder()
	h.ServeHTTP(rr1, req1)
	if rr1.Code != http.StatusNotFound {
		t.Fatalf("expected 404 for unknown message_id, got %d (%s)", rr1.Code, rr1.Body.String())
	}

	// 2. Uplink message cannot be resent -> 400
	st.RecordMessage(model.MessageRecord{
		ID: "up_1", Direction: "uplink", Platform: "wechat", PersonalLicense: store.DefaultWeChatLicense,
		ExternalID: "wxid_c1", TargetType: "person", ContentType: "text", Content: "hi", Status: "received",
	}, "OK", "UPLINK", "")
	req2 := httptest.NewRequest(http.MethodPost, "/admin/api/resend", bytes.NewBufferString(`{"message_id":"up_1"}`))
	rr2 := httptest.NewRecorder()
	h.ServeHTTP(rr2, req2)
	if rr2.Code != http.StatusBadRequest || !strings.Contains(rr2.Body.String(), "仅支持重发下行") {
		t.Fatalf("expected 400 for uplink resend, got %d (%s)", rr2.Code, rr2.Body.String())
	}

	// 3. Failed downlink message found -> reaches DispatchDownlink (reports offline connector cleanly when no WS online)
	st.RecordMessage(model.MessageRecord{
		ID: "dl_fail_1", Direction: "downlink", Platform: "wechat", PersonalLicense: store.DefaultWeChatLicense,
		ExternalID: "wxid_c1", TargetType: "person", ContentType: "text", Content: "你好，已安排", Status: "failed", ErrorMessage: "未确权",
	}, "INFO", "DOWNLINK", "")
	req3 := httptest.NewRequest(http.MethodPost, "/admin/api/resend", bytes.NewBufferString(`{"message_id":"dl_fail_1"}`))
	rr3 := httptest.NewRecorder()
	h.ServeHTTP(rr3, req3)
	var resp3 map[string]any
	_ = json.Unmarshal(rr3.Body.Bytes(), &resp3)
	if rr3.Code != http.StatusBadRequest || !strings.Contains(rr3.Body.String(), "未在线") {
		t.Fatalf("expected 400 offline connector error from DispatchDownlink, got %d (%v)", rr3.Code, resp3)
	}
}

func TestPendingDownlinkOutboxQueueAndExpiry(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()

	// 1. Offline + QueueIfUnavailable=true -> queued cleanly with status="queued" instead of erroring
	msgID, err := app.DispatchDownlink(agent.DownlinkRequest{
		PersonalLicense:    store.DefaultWeChatLicense,
		ExternalID:         "wxid_vip_01",
		TargetType:         "person",
		ContentType:        "text",
		Content:            "您好，这是断线期间排队的 AI 自动回复",
		QueueIfUnavailable: true,
	})
	if err != nil {
		t.Fatalf("expected offline QueueIfUnavailable downlink to queue without error, got: %v", err)
	}
	if st.PendingDownlinkCount(store.DefaultWeChatLicense) != 1 {
		t.Fatalf("expected 1 pending downlink, got %d", st.PendingDownlinkCount(store.DefaultWeChatLicense))
	}
	rec, ok := st.FindMessageByID(msgID)
	if !ok || rec.Status != "queued" {
		t.Fatalf("expected stored message status=queued, got ok=%v status=%q", ok, rec.Status)
	}

	// 2. Online but WeChatReady=false (e.g. screen locked) -> also queued cleanly
	notReadySess := &model.LiveSession{
		ConnectorID:     "conn_test_1",
		PersonalLicense: store.DefaultWeChatLicense,
		ThirdAccountID:  1001,
		Platform:        "wechat",
		WeChatReady:     false,
		ReadyReason:     "screen_locked",
	}
	st.RegisterSession(notReadySess)
	msgID2, err := app.DispatchDownlink(agent.DownlinkRequest{
		PersonalLicense:    store.DefaultWeChatLicense,
		ExternalID:         "wxid_vip_01",
		TargetType:         "person",
		ContentType:        "text",
		Content:            "锁屏期间排队消息2",
		QueueIfUnavailable: true,
	})
	if err != nil {
		t.Fatalf("expected not-ready QueueIfUnavailable downlink to queue without error, got: %v", err)
	}
	if st.PendingDownlinkCount(store.DefaultWeChatLicense) != 2 {
		t.Fatalf("expected 2 pending downlinks, got %d", st.PendingDownlinkCount(store.DefaultWeChatLicense))
	}

	// 3. Inject an expired item (>5m old) and verify DrainPendingDownlinks separates ready vs expired FIFO
	st.EnqueuePendingDownlink(model.PendingDownlink{
		MsgID:           "dl_expired_1",
		Platform:        "wechat",
		PersonalLicense: store.DefaultWeChatLicense,
		ExternalID:      "wxid_vip_01",
		Content:         "过期消息",
		QueuedAt:        time.Now().Add(-10 * time.Minute),
	}, 30)
	ready, expired := st.DrainPendingDownlinks(store.DefaultWeChatLicense, 5*time.Minute)
	if len(ready) != 2 || ready[0].MsgID != msgID || ready[1].MsgID != msgID2 {
		t.Fatalf("expected 2 ready items in FIFO order [%s, %s], got %+v", msgID, msgID2, ready)
	}
	if len(expired) != 1 || expired[0].MsgID != "dl_expired_1" {
		t.Fatalf("expected 1 expired item dl_expired_1, got %+v", expired)
	}
	if st.PendingDownlinkCount(store.DefaultWeChatLicense) != 0 {
		t.Fatalf("expected queue empty after drain, got %d", st.PendingDownlinkCount(store.DefaultWeChatLicense))
	}
}

func TestAutoRetryReceiptStateMachineAndStaleIgnore(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()
	sess := &model.LiveSession{
		ConnectorID:     "conn_retry_1",
		PersonalLicense: store.DefaultWeChatLicense,
		ThirdAccountID:  1001,
		Platform:        "wechat",
		WeChatReady:     false, // keep offline/unready so timer falls into queued instead of real WS write
	}
	st.RegisterSession(sess)

	// Record an in-flight pending downlink with MaxRetries=2
	st.RecordMessage(model.MessageRecord{
		ID:               "dl_auto_1",
		Direction:        "downlink",
		Platform:         "wechat",
		PersonalLicense:  store.DefaultWeChatLicense,
		ThirdAccountID:   1001,
		ExternalID:       "wxid_c1",
		TargetType:       "person",
		ContentType:      "text",
		Content:          "测试自动重试",
		Status:           "pending",
		MaxRetries:       2,
		ActiveDispatchID: "dl_auto_1",
		DispatchedAt:     time.Now().UnixMilli(),
	}, "INFO", "DOWNLINK", "")

	// 1. Transient failure -> enters status="retrying" with RetryCount=1 (not hard failed!)
	app.HandleDownlinkReceipt(sess, "dl_auto_1", "failed", "本地DB未确权")
	rec, ok := st.FindMessageByID("dl_auto_1")
	if !ok || rec.Status != "retrying" || rec.RetryCount != 1 {
		t.Fatalf("expected status=retrying retry=1, got status=%q retry=%d", rec.Status, rec.RetryCount)
	}

	// 2. Simulate new dispatch attempt wire ID + stale receipt from older wire ID -> stale must be ignored!
	st.MarkDownlinkDispatched("dl_auto_1", "dl_auto_1_r1", 1, 2)
	app.HandleDownlinkReceipt(sess, "dl_auto_1", "failed", "旧回执")
	rec2, _ := st.FindMessageByID("dl_auto_1")
	if rec2.Status != "pending" || rec2.ActiveDispatchID != "dl_auto_1_r1" {
		t.Fatalf("expected stale receipt ignored, got status=%q active=%q", rec2.Status, rec2.ActiveDispatchID)
	}

	// 3. Matching success receipt for current wire ID -> status="sent" in place!
	app.HandleDownlinkReceipt(sess, "dl_auto_1_r1", "sent", "")
	rec3, _ := st.FindMessageByID("dl_auto_1")
	if rec3.Status != "sent" || rec3.ErrorMessage != "" {
		t.Fatalf("expected status=sent error='', got status=%q err=%q", rec3.Status, rec3.ErrorMessage)
	}

	// 4. Non-retryable error goes straight to status="failed"
	st.RecordMessage(model.MessageRecord{
		ID:               "dl_hard_1",
		Direction:        "downlink",
		Platform:         "wechat",
		PersonalLicense:  store.DefaultWeChatLicense,
		ExternalID:       "wxid_bad",
		TargetType:       "person",
		ContentType:      "text",
		Content:          "hello",
		Status:           "pending",
		MaxRetries:       2,
		ActiveDispatchID: "dl_hard_1",
	}, "INFO", "DOWNLINK", "")
	app.HandleDownlinkReceipt(sess, "dl_hard_1", "failed", "找不到联系人")
	recHard, _ := st.FindMessageByID("dl_hard_1")
	if recHard.Status != "failed" || recHard.RetryCount != 0 {
		t.Fatalf("expected non-retryable error to fail immediately, got status=%q retry=%d", recHard.Status, recHard.RetryCount)
	}
}

func TestHandleAdminProfileContactAndGroup(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	st.RegisterSession(&model.LiveSession{
		ConnectorID:     "conn_prof_1",
		PersonalLicense: store.DefaultWeChatLicense,
		ThirdAccountID:  1001,
		Platform:        "wechat",
		UserID:          "wxid_self",
		DisplayName:     "Apple",
		WeChatReady:     true,
	})
	st.UpsertContact(&model.ContactRecord{
		Key:            "wechat|1001|wxid_ldk",
		Platform:       "wechat",
		ThirdAccountID: 1001,
		ExternalID:     "wxid_ldk",
		Name:           "世味煮成茶",
		RemarkName:     "大数据25 刘德康",
		WeChat:         "ldk13562865798",
		Gender:         1,
		AdditionalInfo: map[string]any{"region": "Shandong Taian", "signature": "热爱代码"},
	})
	st.UpsertGroupsBatch("wechat", 1001, []store.GroupBatchInput{{
		ExternalID:    "12345@chatroom",
		Name:          "测试用群",
		MemberCount:   2,
		MyNickname:    "Apple",
		Announcement:  "欢迎大家",
		GroupCategory: "wechat_group",
	}})
	st.UpsertGroup("wechat", 1001, "12345@chatroom", "", "", 2, 0, "", []map[string]any{
		{"external_id": "wxid_ldk", "display_name": "大数据25 刘德康"},
		{"external_id": "wxid_stranger", "display_name": "return", "name": "return", "region": "Shanghai"},
	})

	// 1. Group profile enriches member from contacts
	rrG := httptest.NewRecorder()
	h.ServeHTTP(rrG, httptest.NewRequest(http.MethodGet, "/admin/api/profile?personal_license="+store.DefaultWeChatLicense+"&target_type=group&external_id=12345@chatroom", nil))
	var grpResp map[string]any
	_ = json.Unmarshal(rrG.Body.Bytes(), &grpResp)
	if rrG.Code != http.StatusOK || grpResp["my_nickname"] != "Apple" || grpResp["announcement"] != "欢迎大家" {
		t.Fatalf("unexpected group profile response: %d %s", rrG.Code, rrG.Body.String())
	}
	members, _ := grpResp["members"].([]any)
	if len(members) != 2 {
		t.Fatalf("expected 2 enriched members, got %d", len(members))
	}
	m0 := members[0].(map[string]any)
	if m0["wechat"] != "ldk13562865798" || m0["region"] != "Shandong Taian" {
		t.Fatalf("expected member 0 enriched from contacts, got %+v", m0)
	}

	// 2. Non-friend member personal profile falls back cleanly to group roster
	rrP := httptest.NewRecorder()
	h.ServeHTTP(rrP, httptest.NewRequest(http.MethodGet, "/admin/api/profile?personal_license="+store.DefaultWeChatLicense+"&target_type=person&external_id=wxid_stranger", nil))
	var pResp map[string]any
	_ = json.Unmarshal(rrP.Body.Bytes(), &pResp)
	if rrP.Code != http.StatusOK || pResp["display_name"] != "return" || pResp["found"] != true {
		t.Fatalf("unexpected non-friend member profile response: %d %s", rrP.Code, rrP.Body.String())
	}
}

func TestProtocolFixesAndSecurityHardening(t *testing.T) {
	st, err := store.New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}
	app := New(":18080", st)
	defer app.Close()
	h := app.Handler()

	// 1. Standard SDK auth: InspectLicense with empty org_license resolves org from connector_key
	errCode, errMsg, orgRec, licRec := st.InspectLicense("", store.DefaultWeChatLicense)
	if errCode != 0 || orgRec == nil || licRec == nil || orgRec.OrgLicense != store.DefaultOrgLicense {
		t.Fatalf("expected InspectLicense without org_license to succeed, got code=%d msg=%q org=%v", errCode, errMsg, orgRec)
	}

	// 2. buildDownlinkEnvelope marshals empty at_list as [] (never null)
	env := buildDownlinkEnvelope(&model.LiveSession{ThirdAccountID: 1001, Platform: "wechat"}, "msg_1", "wxid_c1", "group", "text", "hello", nil, nil)
	rawEnv, err := json.Marshal(env)
	if err != nil {
		t.Fatalf("marshal envelope failed: %v", err)
	}
	if !strings.Contains(string(rawEnv), `"at_list":[]`) {
		t.Fatalf("expected at_list to marshal as [], got: %s", string(rawEnv))
	}

	// 3. handleFileServe blocks directories & forces attachment + nosniff on .html/.svg
	if err := os.MkdirAll(filepath.Join(st.UploadsDir(), "subdir"), 0o755); err != nil {
		t.Fatalf("mkdir subdir failed: %v", err)
	}
	rrDir := httptest.NewRecorder()
	h.ServeHTTP(rrDir, httptest.NewRequest(http.MethodGet, "/files/subdir", nil))
	if rrDir.Code != http.StatusNotFound {
		t.Fatalf("expected 404 for directory serve, got %d", rrDir.Code)
	}
	if err := os.WriteFile(filepath.Join(st.UploadsDir(), "xss.html"), []byte("<script>alert(1)</script>"), 0o644); err != nil {
		t.Fatalf("write xss.html failed: %v", err)
	}
	rrHtml := httptest.NewRecorder()
	h.ServeHTTP(rrHtml, httptest.NewRequest(http.MethodGet, "/files/xss.html", nil))
	if rrHtml.Code != http.StatusOK || rrHtml.Header().Get("X-Content-Type-Options") != "nosniff" || rrHtml.Header().Get("Content-Disposition") != "attachment" {
		t.Fatalf("expected nosniff+attachment on html, got code=%d ct=%q nosniff=%q cd=%q",
			rrHtml.Code, rrHtml.Header().Get("Content-Type"), rrHtml.Header().Get("X-Content-Type-Options"), rrHtml.Header().Get("Content-Disposition"))
	}

	// 4. ResendDownlinkInPlace rejects already-sent or actively-pending downlinks
	sentRec := model.MessageRecord{
		ID: "dl_sent_1", Direction: "downlink", Platform: "wechat", PersonalLicense: store.DefaultWeChatLicense,
		ExternalID: "wxid_c1", TargetType: "person", ContentType: "text", Content: "done", Status: "sent",
	}
	st.RecordMessage(sentRec, "OK", "DOWNLINK", "")
	if _, err := app.ResendDownlinkInPlace(sentRec); err == nil || !strings.Contains(err.Error(), "已发送成功") {
		t.Fatalf("expected ResendDownlinkInPlace to reject already-sent message, got: %v", err)
	}

	// 5. MergeGroupMemberNames updates member nicknames cleanly (§3.6 group_member_names_result)
	st.UpsertGroup("wechat", 1001, "room_1@chatroom", "研发群", "", 1, 0, "", []map[string]any{
		{"external_id": "wxid_u1", "display_name": "wxid_u1"},
	})
	updated := st.MergeGroupMemberNames("wechat", 1001, "room_1@chatroom", []map[string]any{
		{"external_id": "wxid_u1", "display_name": "张三（研发）"},
	})
	if updated != 1 {
		t.Fatalf("expected MergeGroupMemberNames to update 1 member, got %d", updated)
	}
	if got := st.GetGroupMemberName("wechat", 1001, "room_1@chatroom", "wxid_u1"); got != "张三（研发）" {
		t.Fatalf("expected MergeGroupMemberNames to update display_name, got %q", got)
	}
}
