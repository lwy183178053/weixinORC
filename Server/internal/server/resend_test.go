package server

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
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
