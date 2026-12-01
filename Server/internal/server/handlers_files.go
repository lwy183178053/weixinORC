package server

import (
	"errors"
	"io"
	"mime"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"strings"

	"zhimei-mock-im-server/internal/media"
	"zhimei-mock-im-server/internal/store"
)

const maxUploadSize = 10 * 1024 * 1024 // 10 MB

// POST /files/upload (Aligned with doc/接口文档.md §4.1: 400 invalid/empty, 413 >10MB, 500 IO error)
func (app *App) handleFileUpload(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}

	r.Body = http.MaxBytesReader(w, r.Body, maxUploadSize+1024*1024)
	if err := r.ParseMultipartForm(maxUploadSize); err != nil {
		var maxErr *http.MaxBytesError
		if errors.As(err, &maxErr) {
			writeJSON(w, http.StatusRequestEntityTooLarge, map[string]any{"success": false, "message": "文件超过 10MB 限制"})
			return
		}
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "multipart 表单格式错误：" + err.Error()})
		return
	}
	if r.MultipartForm != nil {
		defer func() { _ = r.MultipartForm.RemoveAll() }()
	}

	file, hdr, err := r.FormFile("file")
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "缺少 multipart 字段 file"})
		return
	}
	defer file.Close()

	origName := filepath.Base(strings.TrimSpace(hdr.Filename))
	if origName == "" || origName == "." || origName == string(filepath.Separator) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "文件名不能为空"})
		return
	}

	data, err := io.ReadAll(io.LimitReader(file, maxUploadSize+1))
	if err != nil || len(data) == 0 {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "文件内容为空或读取失败"})
		return
	}
	if int64(len(data)) > maxUploadSize {
		writeJSON(w, http.StatusRequestEntityTooLarge, map[string]any{"success": false, "message": "文件大小超过 10MB 上限"})
		return
	}

	rec, err := app.SaveMediaBytes(app.requestBaseURL(r), origName, data)
	if err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"success": false, "message": err.Error()})
		return
	}

	writeJSON(w, http.StatusOK, map[string]any{
		"success":           true,
		"file_id":           rec.FileID,
		"file_url":          rec.FileURL,
		"original_filename": rec.OriginalFilename,
		"file_size":         rec.FileSize,
		"file_category":     rec.FileCategory,
		"mime_type":         rec.MimeType,
		"upload_time":       rec.UploadTime,
	})
}

// GET /files/{file_id}
func (app *App) handleFileServe(w http.ResponseWriter, r *http.Request) {
	rawID := strings.TrimPrefix(r.URL.Path, "/files/")
	if unesc, err := url.PathUnescape(rawID); err == nil {
		rawID = unesc
	}
	rawID = strings.TrimSpace(rawID)
	if rawID == "" || rawID == "." || strings.ContainsAny(rawID, "/\\") || strings.Contains(rawID, "..") {
		http.NotFound(w, r)
		return
	}
	fileID := filepath.Base(rawID)
	if fileID == "" || fileID == "." || fileID == string(filepath.Separator) || strings.Contains(fileID, "..") {
		http.NotFound(w, r)
		return
	}
	fullPath := filepath.Join(app.store.UploadsDir(), fileID)
	f, err := os.Open(fullPath)
	if err != nil {
		http.NotFound(w, r)
		return
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil || info.IsDir() {
		http.NotFound(w, r)
		return
	}
	w.Header().Set("X-Content-Type-Options", "nosniff")
	if ext := strings.ToLower(filepath.Ext(fileID)); ext != "" {
		switch ext {
		case ".html", ".htm", ".svg", ".svgz", ".xhtml", ".js", ".mjs", ".xml", ".xsl", ".xslt", ".shtml", ".mhtml", ".mht", ".swf":
			// Prevent same-origin script execution from user-uploaded web/active files
			w.Header().Set("Content-Type", "application/octet-stream")
			w.Header().Set("Content-Disposition", "attachment")
		case ".wav":
			w.Header().Set("Content-Type", "audio/wav")
		case ".mp3":
			w.Header().Set("Content-Type", "audio/mpeg")
		case ".ogg":
			w.Header().Set("Content-Type", "audio/ogg")
		case ".webm":
			w.Header().Set("Content-Type", "audio/webm")
		default:
			if mt := mime.TypeByExtension(ext); mt != "" {
				w.Header().Set("Content-Type", mt)
			}
		}
	}
	w.Header().Set("Accept-Ranges", "bytes")
	http.ServeContent(w, r, fileID, info.ModTime(), f)
}

// POST /admin/api/generate-sample
func (app *App) handleAdminGenerateSample(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false})
		return
	}
	var req struct {
		Kind string `json:"kind"` // "image" | "audio"
	}
	if err := decodeJSONBody(r, &req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": err.Error()})
		return
	}

	var (
		name string
		raw  []byte
	)
	switch req.Kind {
	case "image":
		name = "test_sample_" + store.RandomHex(3) + ".png"
		raw = media.BuildSamplePNG()
	case "audio":
		name = "test_voice_" + store.RandomHex(3) + ".wav"
		raw = media.BuildSampleWAV(3)
	default:
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "kind 必须是 image 或 audio"})
		return
	}

	rec, err := app.SaveMediaBytes(app.requestBaseURL(r), name, raw)
	if err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"success": false, "message": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"success": true, "file": rec})
}
