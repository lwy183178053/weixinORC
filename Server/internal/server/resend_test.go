package server

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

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
