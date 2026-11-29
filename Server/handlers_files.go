package main

import (
	"bytes"
	"encoding/binary"
	"fmt"
	"image"
	"image/color"
	"image/png"
	"io"
	"math"
	"mime"
	"net/http"
	"os"
	"path/filepath"
	"strings"
)

const maxUploadSize = 10 * 1024 * 1024 // 10 MB per doc Section 4.1

// POST /files/upload - aligns with doc Section 4.1
func (app *App) handleFileUpload(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"success": false, "message": "method not allowed"})
		return
	}

	r.Body = http.MaxBytesReader(w, r.Body, maxUploadSize+1024*1024)
	if err := r.ParseMultipartForm(maxUploadSize); err != nil {
		writeJSON(w, http.StatusRequestEntityTooLarge, map[string]any{"success": false, "message": "文件超过 10MB 限制或表单格式错误"})
		return
	}

	file, hdr, err := r.FormFile("file")
	if err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "缺少 multipart 字段 file"})
		return
	}
	defer file.Close()

	data, err := io.ReadAll(io.LimitReader(file, maxUploadSize+1))
	if err != nil || len(data) == 0 {
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "文件内容为空或读取失败"})
		return
	}
	if int64(len(data)) > maxUploadSize {
		writeJSON(w, http.StatusRequestEntityTooLarge, map[string]any{"success": false, "message": "文件大小超过 10MB 上限"})
		return
	}

	origName := filepath.Base(strings.TrimSpace(hdr.Filename))
	if origName == "" || origName == "." {
		origName = "upload.bin"
	}

	rec, err := app.saveUploadedBytes(r, origName, data)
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

func (app *App) saveUploadedBytes(r *http.Request, origName string, data []byte) (*UploadedFileRecord, error) {
	ext := strings.ToLower(filepath.Ext(origName))
	if ext == "" {
		ext = guessExtFromBytes(data)
		origName += ext
	}
	fileID := "f_" + randomHex(8) + ext
	storedPath := filepath.Join(app.store.uploadsDir, fileID)
	if err := os.WriteFile(storedPath, data, 0o644); err != nil {
		return nil, err
	}

	mimeType := mime.TypeByExtension(ext)
	if mimeType == "" {
		mimeType = http.DetectContentType(data)
	}
	category := detectCategory(ext, mimeType)
	fileURL := app.requestBaseURL(r) + "/files/" + fileID

	rec := &UploadedFileRecord{
		FileID:           fileID,
		OriginalFilename: origName,
		StoredPath:       storedPath,
		FileURL:          fileURL,
		FileSize:         int64(len(data)),
		FileCategory:     category,
		MimeType:         mimeType,
		UploadTime:       nowISO(),
	}

	app.store.mu.Lock()
	app.store.files[fileID] = rec
	app.store.saveLocked()
	app.store.addEventLocked("OK", "FILE", "", fmt.Sprintf("文件已上传：%s（%d KB）", origName, (len(data)+1023)/1024), fileURL)
	app.store.mu.Unlock()
	return rec, nil
}

// GET /files/{file_id}
func (app *App) handleFileServe(w http.ResponseWriter, r *http.Request) {
	fileID := strings.TrimPrefix(r.URL.Path, "/files/")
	fileID = filepath.Base(strings.TrimSpace(fileID))
	if fileID == "" || fileID == "." || strings.Contains(fileID, "..") {
		http.NotFound(w, r)
		return
	}
	fullPath := filepath.Join(app.store.uploadsDir, fileID)
	if _, err := os.Stat(fullPath); err != nil {
		http.NotFound(w, r)
		return
	}
	if ext := strings.ToLower(filepath.Ext(fileID)); ext != "" {
		if mt := mime.TypeByExtension(ext); mt != "" {
			w.Header().Set("Content-Type", mt)
		}
	}
	http.ServeFile(w, r, fullPath)
}

// POST /admin/api/generate-sample - 1-click synthetic test PNG or WAV for instant downlink testing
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
		name = "test_sample_" + randomHex(3) + ".png"
		raw = buildSamplePNG()
	case "audio":
		name = "test_voice_" + randomHex(3) + ".wav"
		raw = buildSampleWAV(3)
	default:
		writeJSON(w, http.StatusBadRequest, map[string]any{"success": false, "message": "kind 必须是 image 或 audio"})
		return
	}

	rec, err := app.saveUploadedBytes(r, name, raw)
	if err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"success": false, "message": err.Error()})
		return
	}
	writeJSON(w, http.StatusOK, map[string]any{"success": true, "file": rec})
}

func guessExtFromBytes(b []byte) string {
	if len(b) >= 4 {
		if b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' {
			return ".png"
		}
		if b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF {
			return ".jpg"
		}
		if b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' {
			return ".wav"
		}
		if b[0] == 'G' && b[1] == 'I' && b[2] == 'F' {
			return ".gif"
		}
	}
	return ".bin"
}

func detectCategory(ext, mimeType string) string {
	switch ext {
	case ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp":
		return "image"
	case ".wav", ".mp3", ".amr", ".silk", ".ogg", ".m4a":
		return "audio"
	case ".mp4", ".mov", ".avi", ".mkv":
		return "video"
	default:
		if strings.HasPrefix(mimeType, "image/") {
			return "image"
		}
		if strings.HasPrefix(mimeType, "audio/") {
			return "audio"
		}
		if strings.HasPrefix(mimeType, "video/") {
			return "video"
		}
		return "file"
	}
}

func buildSamplePNG() []byte {
	const w, h = 420, 220
	img := image.NewRGBA(image.Rect(0, 0, w, h))
	for y := 0; y < h; y++ {
		for x := 0; x < w; x++ {
			r := uint8(96 + (x*80)/w)
			g := uint8(74 + (y*95)/h)
			b := uint8(230 - (x*45)/w)
			if x < 16 || x >= w-16 || y < 16 || y >= h-16 {
				r, g, b = 248, 250, 252
			}
			// Draw a crisp white checkmark-like badge in center
			dx := float64(x - w/2)
			dy := float64(y - h/2)
			dist := math.Sqrt(dx*dx + dy*dy)
			if dist <= 46 && dist >= 34 {
				r, g, b = 255, 255, 255
			} else if dist < 34 {
				r, g, b = 16, 185, 129
			}
			img.SetRGBA(x, y, color.RGBA{R: r, G: g, B: b, A: 255})
		}
	}
	var buf bytes.Buffer
	_ = png.Encode(&buf, img)
	return buf.Bytes()
}

// buildSampleWAV builds a pleasant 3-second dual-tone chime PCM WAV (16kHz, 16-bit mono) for voice testing.
func buildSampleWAV(seconds int) []byte {
	const sampleRate = 16000
	numSamples := sampleRate * seconds
	dataSize := uint32(numSamples * 2)

	var buf bytes.Buffer
	buf.WriteString("RIFF")
	_ = binary.Write(&buf, binary.LittleEndian, uint32(36+dataSize))
	buf.WriteString("WAVE")
	buf.WriteString("fmt ")
	_ = binary.Write(&buf, binary.LittleEndian, uint32(16))
	_ = binary.Write(&buf, binary.LittleEndian, uint16(1))
	_ = binary.Write(&buf, binary.LittleEndian, uint16(1))
	_ = binary.Write(&buf, binary.LittleEndian, uint32(sampleRate))
	_ = binary.Write(&buf, binary.LittleEndian, uint32(sampleRate*2))
	_ = binary.Write(&buf, binary.LittleEndian, uint16(2))
	_ = binary.Write(&buf, binary.LittleEndian, uint16(16))
	buf.WriteString("data")
	_ = binary.Write(&buf, binary.LittleEndian, dataSize)

	notes := []float64{523.25, 659.25, 783.99, 1046.50}
	for i := 0; i < numSamples; i++ {
		t := float64(i) / sampleRate
		noteIdx := int(t*2) % len(notes)
		localT := math.Mod(t, 0.5)
		env := math.Sin(math.Min(1.0, localT/0.03)*math.Pi/2) * math.Exp(-localT*3.2)
		val := 0.45 * env * math.Sin(2*math.Pi*notes[noteIdx]*t)
		sample := int16(val * 32767)
		_ = binary.Write(&buf, binary.LittleEndian, sample)
	}
	return buf.Bytes()
}
