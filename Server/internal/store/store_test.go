package store

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"sync"
	"testing"
	"time"

	"zhimei-mock-im-server/internal/model"
)

func TestStoreReadersReturnIsolatedDeepCopies(t *testing.T) {
	st, err := New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}

	inAttrs := map[string]any{
		"quoted_message": map[string]any{
			"server_id":    "srv_q1",
			"content_type": "image",
			"media_url":    "https://example.com/q.png",
		},
	}
	inAt := []string{"wxid_a", "wxid_b"}
	rec := model.MessageRecord{
		ID:                "msg_deep_1",
		Direction:         "uplink",
		Platform:          "wechat",
		PersonalLicense:   DefaultWeChatLicense,
		ThirdAccountID:    1001,
		ExternalID:        "room_1@chatroom",
		TargetType:        "group",
		ContentType:       "text",
		Content:           "hello",
		ContentAttributes: inAttrs,
		AtList:            inAt,
		Status:            "received",
		Timestamp:         NowISO(),
	}
	st.RecordMessage(rec, "OK", "UPLINK", "test")

	// Mutate caller's slices/maps after RecordMessage -> stored record must be unaffected.
	inAt[0] = "MUTATED"
	inAttrs["quoted_message"].(map[string]any)["media_url"] = "javascript:alert(1)"

	got, ok := st.FindMessageByID("msg_deep_1")
	if !ok {
		t.Fatal("FindMessageByID missed msg_deep_1")
	}
	if got.AtList[0] != "wxid_a" {
		t.Fatalf("RecordMessage aliased AtList: %v", got.AtList)
	}
	qm := got.ContentAttributes["quoted_message"].(map[string]any)
	if qm["media_url"] != "https://example.com/q.png" {
		t.Fatalf("RecordMessage aliased nested quoted_message: %v", qm)
	}

	// Mutate FindMessageByID result -> must not affect subsequent reads.
	got.AtList[1] = "MUTATED2"
	qm["media_url"] = "MUTATED_URL"

	hist := st.ListConversationMessages("wechat", DefaultWeChatLicense, "room_1@chatroom", 10)
	if len(hist) != 1 {
		t.Fatalf("expected 1 message in history, got %d", len(hist))
	}
	if hist[0].AtList[1] != "wxid_b" {
		t.Fatalf("FindMessageByID leaked slice reference: %v", hist[0].AtList)
	}
	if hist[0].ContentAttributes["quoted_message"].(map[string]any)["media_url"] != "https://example.com/q.png" {
		t.Fatalf("FindMessageByID leaked nested map reference")
	}

	// Mutate ListConversationMessages result -> must not affect SnapshotOverview / SnapshotSummary.
	hist[0].ContentAttributes["quoted_message"].(map[string]any)["media_url"] = "MUTATED_HIST"

	// Agent logs deep copy
	tools := []string{"web_search"}
	warns := []string{"w1"}
	st.AddAgentLog(model.AgentExecutionRecord{
		ID:        "ag_1",
		ToolsUsed: tools,
		Warnings:  warns,
	})
	tools[0] = "MUTATED_TOOL"
	warns[0] = "MUTATED_WARN"

	// SaveAgentConfig deep copy of Examples
	cfg := model.DefaultAgentConfig()
	cfg.Examples = []model.AgentExample{{QuestionPattern: "q1", AnswerExample: "a1", Enabled: true}}
	savedCfg := st.SaveAgentConfig(cfg)
	savedCfg.Examples[0].AnswerExample = "MUTATED_EX"
	if st.GetAgentConfig().Examples[0].AnswerExample != "a1" {
		t.Fatal("SaveAgentConfig aliased Examples slice")
	}

	// SaveFileRecord pointer isolation
	fRec := &model.UploadedFileRecord{FileID: "f_iso.png", OriginalFilename: "iso.png"}
	st.SaveFileRecord(fRec)
	fRec.OriginalFilename = "MUTATED_FILE"

	ov := st.SnapshotOverview()
	ovMsgs := ov["messages"].([]model.MessageRecord)
	if ovMsgs[0].ContentAttributes["quoted_message"].(map[string]any)["media_url"] != "https://example.com/q.png" {
		t.Fatal("SnapshotOverview aliased nested quoted_message")
	}
	ovLogs := ov["agent_logs"].([]model.AgentExecutionRecord)
	if ovLogs[0].ToolsUsed[0] != "web_search" || ovLogs[0].Warnings[0] != "w1" {
		t.Fatalf("SnapshotOverview aliased agent_logs slices: %+v", ovLogs[0])
	}
	ovFiles := ov["files"].([]*model.UploadedFileRecord)
	if ovFiles[0].OriginalFilename != "iso.png" {
		t.Fatalf("SaveFileRecord aliased UploadedFileRecord pointer: %+v", ovFiles[0])
	}

	// Concurrent stress: readers marshaling snapshots while writers mutate messages/logs.
	var wg sync.WaitGroup
	for g := 0; g < 6; g++ {
		wg.Add(1)
		go func(id int) {
			defer wg.Done()
			for i := 0; i < 40; i++ {
				if id%2 == 0 {
					m, _ := st.FindMessageByID("msg_deep_1")
					_, _ = json.Marshal(m)
					h := st.ListConversationMessages("wechat", DefaultWeChatLicense, "room_1@chatroom", 10)
					_, _ = json.Marshal(h)
					_, _ = json.Marshal(st.SnapshotOverview())
					_, _ = json.Marshal(st.SnapshotSummary())
				} else {
					st.UpdateMessageTranscript("msg_deep_1", fmt.Sprintf("tr_%d_%d", id, i))
					st.AddAgentLog(model.AgentExecutionRecord{ID: fmt.Sprintf("ag_%d_%d", id, i), ToolsUsed: []string{"t"}})
				}
			}
		}(g)
	}
	wg.Wait()
}

func TestOrgAndRestoreDefaultsReturnIsolatedCopies(t *testing.T) {
	st, err := New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}

	org := st.CreateOrg("OrgA", "note", "ORG_ISO_1")
	org.OrgName = "MUTATED"
	_, _, verified := st.VerifyOrg("ORG_ISO_1")
	if verified.OrgName != "OrgA" {
		t.Fatalf("CreateOrg returned internal pointer: got %q", verified.OrgName)
	}

	defOrg, defLics := st.RestoreDefaults()
	defOrg.OrgName = "MUTATED_DEF"
	defLics[0].Label = "MUTATED_LIC"

	_, _, vDef := st.VerifyOrg(DefaultOrgLicense)
	if vDef.OrgName != DefaultOrgName {
		t.Fatalf("RestoreDefaults returned internal org pointer: got %q", vDef.OrgName)
	}
	lic, ok := st.GetLicenseByKey(DefaultWeChatLicense)
	if !ok || lic.Label == "MUTATED_LIC" {
		t.Fatalf("RestoreDefaults returned internal license pointer: %+v", lic)
	}

	var wg sync.WaitGroup
	for g := 0; g < 4; g++ {
		wg.Add(1)
		go func(id int) {
			defer wg.Done()
			for i := 0; i < 30; i++ {
				if id%2 == 0 {
					o, ls := st.RestoreDefaults()
					_, _ = json.Marshal(o)
					_, _ = json.Marshal(ls)
					o2 := st.CreateOrg("O", "", "")
					_, _ = json.Marshal(o2)
				} else {
					st.SetOrgDisabled(DefaultOrgLicense, i%2 == 0)
					st.SetLicenseDisabled(DefaultWeChatLicense, i%2 == 1)
				}
			}
		}(g)
	}
	wg.Wait()
}

func TestStoreSessionNilGuardsAndCanonicalUpdates(t *testing.T) {
	st, err := New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}

	// Nil guards must never panic
	st.TouchHeartbeat(nil)
	st.UpdateSessionReady(nil, true, "ok")
	st.UpdateSessionProfile(nil, "nick", "https://example.com/a.jpg")
	if got := st.UpdateAvatarsBatch(nil, []model.AvatarUpdateItem{{ExternalID: "x", AvatarURL: "u"}}); got != 0 {
		t.Fatalf("expected 0 from nil UpdateAvatarsBatch, got %d", got)
	}

	sess := &model.LiveSession{
		ConnectorID:     "conn_canon_1",
		OrgLicense:      DefaultOrgLicense,
		PersonalLicense: DefaultWeChatLicense,
		ThirdAccountID:  1001,
		Platform:        "wechat",
		UserID:          "wxid_self",
		DisplayName:     "OldName",
		WeChatReady:     true,
		WS:              nil,
	}
	st.RegisterSession(sess)

	// Pass a cloned snapshot from GetSession -> canonical store session must still update
	snap, ok := st.GetSession(DefaultWeChatLicense)
	if !ok {
		t.Fatal("GetSession failed")
	}
	st.UpdateSessionReady(snap, false, "locked")
	st.UpdateSessionProfile(snap, "NewName", "https://example.com/avatar1.jpg")
	st.UpdateAvatarsBatch(snap, []model.AvatarUpdateItem{{
		TargetType: "person",
		ExternalID: "wxid_self",
		AvatarURL:  "https://example.com/avatar2.jpg",
	}})

	latest, _ := st.GetSession(DefaultWeChatLicense)
	if latest.WeChatReady || latest.ReadyReason != "locked" {
		t.Fatalf("canonical session ready not updated via snapshot: %+v", latest)
	}
	if latest.DisplayName != "NewName" || latest.AvatarURL != "https://example.com/avatar2.jpg" {
		t.Fatalf("canonical session profile/avatar not updated via snapshot: %+v", latest)
	}

	// Verify UpdateAvatarsBatch persisted BoundAvatarURL to state.json
	st2, err := New(filepath.Dir(st.statePath))
	if err != nil {
		t.Fatalf("reload store failed: %v", err)
	}
	lic, ok := st2.GetLicenseByKey(DefaultWeChatLicense)
	if !ok || lic.BoundAvatarURL != "https://example.com/avatar2.jpg" {
		t.Fatalf("expected BoundAvatarURL persisted after UpdateAvatarsBatch, got %+v", lic)
	}
}

func TestStorePersistenceCorruptAndNullMapScrubbing(t *testing.T) {
	dir := t.TempDir()
	statePath := filepath.Join(dir, "state.json")

	// 1. Corrupt state.json is backed up and defaults are safely seeded
	if err := os.WriteFile(statePath, []byte("{broken json"), 0o600); err != nil {
		t.Fatalf("write corrupt state failed: %v", err)
	}
	st, err := New(dir)
	if err != nil {
		t.Fatalf("store.New on corrupt state failed: %v", err)
	}
	if _, _, org := st.VerifyOrg(DefaultOrgLicense); org == nil {
		t.Fatal("expected default org seeded after corrupt state backup")
	}
	backups, _ := filepath.Glob(statePath + ".corrupt.*")
	if len(backups) != 1 {
		t.Fatalf("expected 1 corrupt backup file, got %v", backups)
	}

	// 2. Null entries inside orgs/licenses/files maps are scrubbed cleanly on load
	dir2 := t.TempDir()
	statePath2 := filepath.Join(dir2, "state.json")
	rawWithNulls := `{"next_third_account_id":1005,"orgs":{"ORG_NULL":null,"ORG_OK":{"org_license":"ORG_OK","org_name":"OK"}},"licenses":{"LIC_NULL":null},"files":{"f_null":null}}`
	if err := os.WriteFile(statePath2, []byte(rawWithNulls), 0o600); err != nil {
		t.Fatalf("write null-map state failed: %v", err)
	}
	st2, err := New(dir2)
	if err != nil {
		t.Fatalf("store.New with null map entries failed: %v", err)
	}
	ov := st2.SnapshotOverview() // must not panic on null entries
	orgs := ov["orgs"].([]*model.OrgRecord)
	if len(orgs) != 1 || orgs[0].OrgLicense != "ORG_OK" {
		t.Fatalf("expected only non-nil ORG_OK, got %+v", orgs)
	}
}

func TestStorePendingDownlinkAtomicityOverflowAndPruning(t *testing.T) {
	st, err := New(t.TempDir())
	if err != nil {
		t.Fatalf("store.New failed: %v", err)
	}

	// QueuePendingDownlink atomic record + enqueue
	st.QueuePendingDownlink(model.PendingDownlink{
		MsgID:           "dl_q1",
		Platform:        "wechat",
		PersonalLicense: DefaultWeChatLicense,
		ThirdAccountID:  1001,
		ExternalID:      "WxId_MixedCase",
		TargetType:      "person",
		ContentType:     "text",
		Content:         "queued text",
	}, 2, true, "offline", "WARN", "DOWNLINK", "queued")

	rec, ok := st.FindMessageByID("dl_q1")
	if !ok || rec.Status != "queued" || st.PendingDownlinkCount(DefaultWeChatLicense) != 1 {
		t.Fatalf("unexpected state after QueuePendingDownlink: ok=%v rec=%+v cnt=%d", ok, rec, st.PendingDownlinkCount(DefaultWeChatLicense))
	}

	// QueryDirectory case-insensitive liveByExt match
	st.UpsertContact(&model.ContactRecord{
		Key:            "wechat|1001|wxid_mixedcase",
		Platform:       "wechat",
		ThirdAccountID: 1001,
		ExternalID:     "wxid_mixedcase",
		Name:           "MixedUser",
	})
	st.RegisterSession(&model.LiveSession{
		ConnectorID:     "conn_dir_1",
		PersonalLicense: DefaultWeChatLicense,
		ThirdAccountID:  1001,
		Platform:        "wechat",
	})
	items, _, _, _, _ := st.QueryDirectory(DefaultWeChatLicense, "all", "", 20)
	if len(items) != 1 || !items[0].HasLiveMsg {
		t.Fatalf("expected case-insensitive QueryDirectory live match on 1 item, got %+v", items)
	}

	// PrependPendingDownlinks returns overflow items
	dropped := st.PrependPendingDownlinks(DefaultWeChatLicense, []model.PendingDownlink{
		{MsgID: "dl_p1", PersonalLicense: DefaultWeChatLicense, QueuedAt: time.Now()},
		{MsgID: "dl_p2", PersonalLicense: DefaultWeChatLicense, QueuedAt: time.Now()},
	}, 2)
	if len(dropped) != 1 || dropped[0].MsgID != "dl_p1" {
		t.Fatalf("expected 1 dropped overflow item dl_p1, got %+v", dropped)
	}

	// RemovePendingDownlink deletes empty key, DeletePersonalLicense/DeleteOrg prune pendingDownlinks
	if !st.RemovePendingDownlink(DefaultWeChatLicense, "dl_p2") {
		t.Fatal("expected RemovePendingDownlink dl_p2 to succeed")
	}
	if !st.RemovePendingDownlink(DefaultWeChatLicense, "dl_q1") {
		t.Fatal("expected RemovePendingDownlink dl_q1 to succeed")
	}
	if _, exists := st.pendingDownlinks[DefaultWeChatLicense]; exists {
		t.Fatal("expected empty pendingDownlinks slice key to be deleted")
	}

	st.EnqueuePendingDownlink(model.PendingDownlink{MsgID: "dl_x", PersonalLicense: DefaultWeChatLicense}, 10)
	if !st.DeletePersonalLicense(DefaultWeChatLicense) {
		t.Fatal("DeletePersonalLicense failed")
	}
	if st.PendingDownlinkCount(DefaultWeChatLicense) != 0 {
		t.Fatal("expected DeletePersonalLicense to prune pendingDownlinks")
	}

	st.EnqueuePendingDownlink(model.PendingDownlink{MsgID: "dl_y", PersonalLicense: DefaultWeComLicense}, 10)
	if !st.DeleteOrg(DefaultOrgLicense) {
		t.Fatal("DeleteOrg failed")
	}
	if st.PendingDownlinkCount(DefaultWeComLicense) != 0 {
		t.Fatal("expected DeleteOrg to prune pendingDownlinks")
	}
}
