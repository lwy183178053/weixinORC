package server

import (
	"fmt"
	"net/http"
	"strconv"
	"strings"

	"zhimei-mock-im-server/internal/model"
	"zhimei-mock-im-server/internal/store"
)

// POST /api/v1/license/org/verify
func (app *App) handleOrgVerify(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}
	var req struct {
		OrgLicense       string `json:"org_license"`
		ConnectorVersion string `json:"connector_version"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "error_code": 2305, "message": "无效的 JSON 请求体"})
		return
	}

	code, msg, org := app.store.VerifyOrg(req.OrgLicense)
	if code != 0 || org == nil {
		app.store.AddEvent("WARN", "ORG", "", fmt.Sprintf("客户端启动机构认证被拒（code=%d）：%s", code, msg), store.MaskKey(req.OrgLicense))
		writeJSON(w, http.StatusOK, map[string]any{
			"success":     false,
			"error_code":  code,
			"message":     msg,
			"org_license": strings.TrimSpace(req.OrgLicense),
		})
		return
	}

	app.store.AddEvent("OK", "ORG", "", fmt.Sprintf("客户端启动机构认证通过：%s（%s）", org.OrgName, store.MaskKey(org.OrgLicense)), req.ConnectorVersion)
	writeJSON(w, http.StatusOK, map[string]any{
		"success":     true,
		"error_code":  0,
		"message":     "OK",
		"org_license": org.OrgLicense,
		"org_name":    org.OrgName,
		"note":        org.Note,
		"disabled":    org.Disabled,
	})
}

// POST /api/v1/license/status
func (app *App) handleLicenseStatus(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}
	var req struct {
		OrgLicense      string `json:"org_license"`
		PersonalLicense string `json:"personal_license"`
		ConnectorKey    string `json:"connector_key"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "error_code": 2305, "message": "无效的 JSON 请求体"})
		return
	}
	personalKey := store.FirstNonEmpty(req.PersonalLicense, req.ConnectorKey)
	code, msg, org, lic := app.store.InspectLicense(req.OrgLicense, personalKey)
	if code != 0 || lic == nil {
		app.store.AddEvent("WARN", "LICENSE", "", fmt.Sprintf("查询个人 License 失败（code=%d）：%s", code, msg), store.MaskKey(personalKey))
		writeJSON(w, http.StatusOK, map[string]any{
			"success":    false,
			"error_code": code,
			"message":    msg,
		})
		return
	}

	orgName := ""
	if org != nil {
		orgName = org.OrgName
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success":            true,
		"error_code":         0,
		"message":            "OK",
		"org_name":           orgName,
		"org_license":        lic.OrgLicense,
		"personal_license":   lic.PersonalLicense,
		"third_account_id":   lic.ThirdAccountID,
		"label":              lic.Label,
		"bound":              lic.Bound,
		"platform":           lic.Platform,
		"bound_user_id":      lic.BoundUserID,
		"bound_display_name": lic.BoundDisplayName,
		"bound_avatar_url":   lic.BoundAvatarURL,
		"bound_at":           lic.BoundAt,
		"disabled":           lic.Disabled,
	})
}

// POST /api/v1/license/bind
func (app *App) handleLicenseBind(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}
	var req struct {
		OrgLicense       string `json:"org_license"`
		PersonalLicense  string `json:"personal_license"`
		ConnectorKey     string `json:"connector_key"`
		Platform         string `json:"platform"`
		ThirdPartyUserID string `json:"third_party_user_id"`
		DisplayName      string `json:"display_name"`
		AvatarURL        string `json:"avatar_url"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "error_code": 2305, "message": "无效的 JSON 请求体"})
		return
	}
	personalKey := store.FirstNonEmpty(req.PersonalLicense, req.ConnectorKey)
	code, msg, org, lic := app.store.BindLicense(
		req.OrgLicense,
		personalKey,
		req.Platform,
		req.ThirdPartyUserID,
		req.DisplayName,
		req.AvatarURL,
	)
	if code != 0 || lic == nil {
		app.store.AddEvent("ERR", "BIND", req.Platform, fmt.Sprintf("License 绑定/校验被拒绝（code=%d）：%s", code, msg), store.MaskKey(personalKey))
		resp := map[string]any{
			"success":    false,
			"error_code": code,
			"message":    msg,
		}
		if lic != nil {
			resp["bound"] = lic.Bound
			resp["platform"] = lic.Platform
			resp["bound_user_id"] = lic.BoundUserID
			resp["bound_display_name"] = lic.BoundDisplayName
		}
		writeJSON(w, http.StatusOK, resp)
		return
	}

	orgName := ""
	if org != nil {
		orgName = org.OrgName
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success":            true,
		"error_code":         0,
		"message":            msg,
		"org_name":           orgName,
		"org_license":        lic.OrgLicense,
		"personal_license":   lic.PersonalLicense,
		"third_account_id":   lic.ThirdAccountID,
		"label":              lic.Label,
		"bound":              lic.Bound,
		"platform":           lic.Platform,
		"bound_user_id":      lic.BoundUserID,
		"bound_display_name": lic.BoundDisplayName,
		"bound_avatar_url":   lic.BoundAvatarURL,
		"bound_at":           lic.BoundAt,
	})
}

// ---- Admin Web Console APIs ----

func (app *App) handleAdminOverview(w http.ResponseWriter, r *http.Request) {
	snap := app.store.SnapshotOverview()
	base := app.requestBaseURL(r)
	snap["server_http_base"] = base
	snap["server_ws_url"] = strings.Replace(base, "http", "ws", 1) + "/platform/ws"
	writeJSON(w, http.StatusOK, snap)
}

// GET /admin/api/summary — lightweight live poll payload (sessions, recent messages, counts, dir_version)
func (app *App) handleAdminSummary(w http.ResponseWriter, r *http.Request) {
	snap := app.store.SnapshotSummary()
	base := app.requestBaseURL(r)
	snap["server_http_base"] = base
	snap["server_ws_url"] = strings.Replace(base, "http", "ws", 1) + "/platform/ws"
	writeJSON(w, http.StatusOK, snap)
}

// GET /admin/api/directory?personal_license=...&kind=all|person|group&q=...&limit=80
func (app *App) handleAdminDirectory(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	lic := strings.TrimSpace(q.Get("personal_license"))
	kind := strings.TrimSpace(q.Get("kind"))
	query := strings.TrimSpace(q.Get("q"))
	limit, _ := strconv.Atoi(strings.TrimSpace(q.Get("limit")))
	items, total, contactsCount, groupsCount, dirVer := app.store.QueryDirectory(lic, kind, query, limit)
	writeJSON(w, http.StatusOK, map[string]any{
		"success":        true,
		"items":          items,
		"total":          total,
		"contacts_count": contactsCount,
		"groups_count":   groupsCount,
		"dir_version":    dirVer,
	})
}

// GET /admin/api/group-members?personal_license=...&external_id=...
func (app *App) handleAdminGroupMembers(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	lic := strings.TrimSpace(q.Get("personal_license"))
	extID := strings.TrimSpace(q.Get("external_id"))
	members, total := app.store.GetGroupMembers(lic, extID)
	if members == nil {
		members = []map[string]any{}
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success":      true,
		"external_id":  extID,
		"member_count": total,
		"items":        members,
	})
}

// GET /admin/api/profile?personal_license=...&target_type=person|group&external_id=...
func (app *App) handleAdminProfile(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	lic := strings.TrimSpace(q.Get("personal_license"))
	ttype := strings.TrimSpace(q.Get("target_type"))
	extID := strings.TrimSpace(q.Get("external_id"))
	detail := app.store.GetProfileDetail(lic, ttype, extID)
	writeJSON(w, http.StatusOK, detail)
}

func (app *App) handleAdminRestoreDefaults(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	org, lics := app.store.RestoreDefaults()
	writeJSON(w, http.StatusOK, map[string]any{"success": true, "org": org, "licenses": lics})
}

func (app *App) handleAdminCreateOrg(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}
	var req struct {
		OrgName    string `json:"org_name"`
		Note       string `json:"note"`
		OrgLicense string `json:"org_license"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	org := app.store.CreateOrg(req.OrgName, req.Note, req.OrgLicense)
	writeJSON(w, http.StatusOK, map[string]any{"success": true, "org": org})
}

func (app *App) handleAdminToggleOrg(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}
	var req struct {
		OrgLicense string `json:"org_license"`
		Disabled   bool   `json:"disabled"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	ok := app.store.SetOrgDisabled(req.OrgLicense, req.Disabled)
	writeJSON(w, http.StatusOK, map[string]any{"success": ok})
}

func (app *App) handleAdminDeleteOrg(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}
	var req struct {
		OrgLicense string `json:"org_license"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	ok := app.store.DeleteOrg(strings.TrimSpace(req.OrgLicense))
	writeJSON(w, http.StatusOK, map[string]any{"success": ok})
}

func (app *App) handleAdminCreateLicense(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}
	var req struct {
		OrgLicense      string `json:"org_license"`
		Label           string `json:"label"`
		PersonalLicense string `json:"personal_license"`
		Count           int    `json:"count"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	count := req.Count
	if count <= 0 {
		count = 1
	}
	if count > 10 {
		count = 10
	}

	created := make([]*model.PersonalLicenseRecord, 0, count)
	for i := 0; i < count; i++ {
		lbl := strings.TrimSpace(req.Label)
		customKey := strings.TrimSpace(req.PersonalLicense)
		if count > 1 {
			customKey = ""
			if lbl != "" {
				lbl = fmt.Sprintf("%s-%02d", lbl, i+1)
			}
		}
		lic, err := app.store.CreatePersonalLicense(req.OrgLicense, lbl, customKey)
		if err != nil {
			writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
			return
		}
		created = append(created, lic)
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"success":  true,
		"license":  created[0],
		"licenses": created,
	})
}

func (app *App) handleAdminLicenseAction(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}
	var req struct {
		PersonalLicense string `json:"personal_license"`
		Action          string `json:"action"`
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}
	var ok bool
	switch req.Action {
	case "disable":
		ok = app.store.SetLicenseDisabled(req.PersonalLicense, true)
	case "enable":
		ok = app.store.SetLicenseDisabled(req.PersonalLicense, false)
	case "reset_binding":
		ok = app.store.ResetLicenseBinding(req.PersonalLicense)
	case "delete":
		ok = app.store.DeletePersonalLicense(req.PersonalLicense)
	default:
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "unknown action"})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"success": ok})
}

func (app *App) handleAdminClearLogs(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	app.store.ClearLogs()
	writeJSON(w, http.StatusOK, map[string]any{"success": true})
}
