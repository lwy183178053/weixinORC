package server_e2e

import (
	"bufio"
	"bytes"
	"crypto/rand"
	"crypto/sha1"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math"
	"mime/multipart"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

const (
	defaultOrgLicense    = "ORG_ZHIMEI_TEST_2026"
	defaultWeChatLicense = "LIC_WX_DEMO_0001"
	defaultWeComLicense  = "LIC_WC_DEMO_0002"
)

var (
	compiledServerBin string
	repoRootDir       string
)

func TestMain(m *testing.M) {
	root, err := locateRepoRoot()
	if err != nil {
		fmt.Fprintf(os.Stderr, "failed to locate repo root: %v\n", err)
		os.Exit(2)
	}
	repoRootDir = root

	binDir, err := os.MkdirTemp("", "weixinorc-e2e-bin-*")
	if err != nil {
		fmt.Fprintf(os.Stderr, "failed to create temp bin dir: %v\n", err)
		os.Exit(2)
	}

	binPath := filepath.Join(binDir, "zhimei-server.exe")
	cmd := exec.Command("go", "build", "-o", binPath, "./cmd/server")
	cmd.Dir = filepath.Join(repoRootDir, "Server")
	var buildOut bytes.Buffer
	cmd.Stdout = &buildOut
	cmd.Stderr = &buildOut
	if err := cmd.Run(); err != nil {
		fmt.Fprintf(os.Stderr, "failed to compile Server/cmd/server: %v\n%s\n", err, buildOut.String())
		_ = os.RemoveAll(binDir)
		os.Exit(2)
	}
	compiledServerBin = binPath

	code := m.Run()
	_ = os.RemoveAll(binDir)
	os.Exit(code)
}

func locateRepoRoot() (string, error) {
	wd, err := os.Getwd()
	if err != nil {
		return "", err
	}
	cur := wd
	for i := 0; i < 8; i++ {
		if _, err := os.Stat(filepath.Join(cur, "Server", "go.mod")); err == nil {
			if _, err2 := os.Stat(filepath.Join(cur, "doc")); err2 == nil {
				return cur, nil
			}
		}
		parent := filepath.Dir(cur)
		if parent == cur {
			break
		}
		cur = parent
	}
	return "", fmt.Errorf("could not find repo root from %s", wd)
}

// isolatedServer represents a live isolated zhimei-server subprocess with its own ephemeral port and temp data dir.
type isolatedServer struct {
	BaseURL string
	WSBase  string
	DataDir string
	Addr    string
	cmd     *exec.Cmd
	logs    *syncBuffer
}

type syncBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (sb *syncBuffer) Write(p []byte) (int, error) {
	sb.mu.Lock()
	defer sb.mu.Unlock()
	return sb.buf.Write(p)
}

func (sb *syncBuffer) String() string {
	sb.mu.Lock()
	defer sb.mu.Unlock()
	return sb.buf.String()
}

func reserveEphemeralAddr(t *testing.T) string {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("reserve ephemeral port: %v", err)
	}
	addr := ln.Addr().String()
	_ = ln.Close()
	return addr
}

func startIsolatedServer(t *testing.T) *isolatedServer {
	t.Helper()
	addr := reserveEphemeralAddr(t)
	dataDir := t.TempDir()

	logs := &syncBuffer{}
	cmd := exec.Command(compiledServerBin, "-addr", addr, "-data", dataDir)
	cmd.Stdout = logs
	cmd.Stderr = logs

	if err := cmd.Start(); err != nil {
		t.Fatalf("start isolated server: %v", err)
	}

	srv := &isolatedServer{
		BaseURL: "http://" + addr,
		WSBase:  "ws://" + addr,
		DataDir: dataDir,
		Addr:    addr,
		cmd:     cmd,
		logs:    logs,
	}

	t.Cleanup(func() {
		if cmd.Process != nil {
			_ = cmd.Process.Kill()
		}
		_ = cmd.Wait()
		if t.Failed() {
			t.Logf("Server stdout/stderr for %s:\n%s", t.Name(), logs.String())
		}
	})

	client := &http.Client{Timeout: 500 * time.Millisecond}
	deadline := time.Now().Add(10 * time.Second)
	for time.Now().Before(deadline) {
		resp, err := client.Get(srv.BaseURL + "/health")
		if err == nil {
			_ = resp.Body.Close()
			if resp.StatusCode == http.StatusOK {
				return srv
			}
		}
		time.Sleep(40 * time.Millisecond)
	}

	t.Fatalf("isolated server at %s did not become healthy within 10s; logs:\n%s", srv.BaseURL, logs.String())
	return nil
}

// ---- HTTP Helpers ----

var httpClient = &http.Client{Timeout: 60 * time.Second}

func httpJSON(t *testing.T, method, targetURL string, body any) (int, map[string]any, []byte) {
	t.Helper()
	var bodyReader io.Reader
	if body != nil {
		raw, err := json.Marshal(body)
		if err != nil {
			t.Fatalf("marshal request JSON: %v", err)
		}
		bodyReader = bytes.NewReader(raw)
	}
	req, err := http.NewRequest(method, targetURL, bodyReader)
	if err != nil {
		t.Fatalf("new HTTP request %s %s: %v", method, targetURL, err)
	}
	if body != nil {
		req.Header.Set("Content-Type", "application/json")
	}
	resp, err := httpClient.Do(req)
	if err != nil {
		t.Fatalf("HTTP %s %s failed: %v", method, targetURL, err)
	}
	defer resp.Body.Close()
	rawResp, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("read HTTP response %s %s: %v", method, targetURL, err)
	}
	var parsed map[string]any
	_ = json.Unmarshal(rawResp, &parsed)
	return resp.StatusCode, parsed, rawResp
}

func httpRaw(t *testing.T, method, targetURL, contentType string, rawBody []byte) (int, http.Header, []byte) {
	t.Helper()
	var r io.Reader
	if rawBody != nil {
		r = bytes.NewReader(rawBody)
	}
	req, err := http.NewRequest(method, targetURL, r)
	if err != nil {
		t.Fatalf("new raw HTTP request: %v", err)
	}
	if contentType != "" {
		req.Header.Set("Content-Type", contentType)
	}
	resp, err := httpClient.Do(req)
	if err != nil {
		t.Fatalf("HTTP %s %s failed: %v", method, targetURL, err)
	}
	defer resp.Body.Close()
	data, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("read raw HTTP response: %v", err)
	}
	return resp.StatusCode, resp.Header, data
}

func uploadMultipartFile(t *testing.T, baseURL, fieldName, filename string, content []byte) (int, map[string]any, []byte) {
	t.Helper()
	var buf bytes.Buffer
	mw := multipart.NewWriter(&buf)
	if fieldName != "" {
		part, err := mw.CreateFormFile(fieldName, filename)
		if err != nil {
			t.Fatalf("create multipart form file: %v", err)
		}
		if _, err := part.Write(content); err != nil {
			t.Fatalf("write multipart file bytes: %v", err)
		}
	} else {
		_ = mw.WriteField("other", "value")
	}
	if err := mw.Close(); err != nil {
		t.Fatalf("close multipart writer: %v", err)
	}
	req, err := http.NewRequest(http.MethodPost, baseURL+"/files/upload", &buf)
	if err != nil {
		t.Fatalf("new upload request: %v", err)
	}
	req.Header.Set("Content-Type", mw.FormDataContentType())
	resp, err := httpClient.Do(req)
	if err != nil {
		t.Fatalf("upload request failed: %v", err)
	}
	defer resp.Body.Close()
	raw, err := io.ReadAll(resp.Body)
	if err != nil {
		t.Fatalf("read upload response: %v", err)
	}
	var m map[string]any
	_ = json.Unmarshal(raw, &m)
	return resp.StatusCode, m, raw
}

func postSend(t *testing.T, baseURL string, payload map[string]any) (int, map[string]any) {
	t.Helper()
	code, m, _ := httpJSON(t, http.MethodPost, baseURL+"/admin/api/send", payload)
	return code, m
}

func getSummary(t *testing.T, baseURL string) map[string]any {
	t.Helper()
	code, m, raw := httpJSON(t, http.MethodGet, baseURL+"/admin/api/summary", nil)
	if code != http.StatusOK {
		t.Fatalf("GET /admin/api/summary status %d: %s", code, string(raw))
	}
	return m
}

func getOverview(t *testing.T, baseURL string) map[string]any {
	t.Helper()
	code, m, raw := httpJSON(t, http.MethodGet, baseURL+"/admin/api/overview", nil)
	if code != http.StatusOK {
		t.Fatalf("GET /admin/api/overview status %d: %s", code, string(raw))
	}
	return m
}

func findMessageInMapList(t *testing.T, snap map[string]any, msgID string) (map[string]any, bool) {
	t.Helper()
	msgs, _ := snap["messages"].([]any)
	for _, item := range msgs {
		m, ok := item.(map[string]any)
		if !ok {
			continue
		}
		if strFrom(m, "id") == msgID {
			return m, true
		}
	}
	return nil, false
}

func waitForMessageStatus(t *testing.T, baseURL, msgID, wantStatus string, timeout time.Duration) map[string]any {
	t.Helper()
	deadline := time.Now().Add(timeout)
	for time.Now().Before(deadline) {
		snap := getSummary(t, baseURL)
		if rec, ok := findMessageInMapList(t, snap, msgID); ok {
			if strFrom(rec, "status") == wantStatus {
				return rec
			}
		}
		time.Sleep(40 * time.Millisecond)
	}
	snap := getSummary(t, baseURL)
	rec, ok := findMessageInMapList(t, snap, msgID)
	t.Fatalf("message %s did not reach status %q within %v (found=%v, rec=%v)", msgID, wantStatus, timeout, ok, rec)
	return nil
}

func strFrom(m map[string]any, key string) string {
	if m == nil {
		return ""
	}
	v, ok := m[key]
	if !ok || v == nil {
		return ""
	}
	switch x := v.(type) {
	case string:
		return x
	case float64:
		return fmt.Sprintf("%.0f", x)
	default:
		return fmt.Sprint(x)
	}
}

func intFrom(m map[string]any, key string) int {
	if m == nil {
		return 0
	}
	v, ok := m[key]
	if !ok || v == nil {
		return 0
	}
	switch x := v.(type) {
	case float64:
		return int(x)
	case int:
		return x
	default:
		return 0
	}
}

func boolFrom(m map[string]any, key string) bool {
	if m == nil {
		return false
	}
	v, _ := m[key].(bool)
	return v
}

// ---- Zero-Dependency RFC 6455 WebSocket Client ----

type wsEnvelope struct {
	Type           string         `json:"type"`
	MessageID      string         `json:"message_id"`
	Timestamp      string         `json:"timestamp"`
	ConnectorID    any            `json:"connector_id,omitempty"`
	ThirdAccountID any            `json:"third_account_id,omitempty"`
	Data           map[string]any `json:"data"`
	RequiresAck    bool           `json:"requires_ack,omitempty"`
}

type wsFrameEvent struct {
	text []byte
	op   byte
}

type wsCloseInfo struct {
	code   uint16
	reason string
	clean  bool
}

type wsClient struct {
	conn     net.Conn
	br       *bufio.Reader
	wmu      sync.Mutex
	closed   atomic.Bool
	frames   chan wsFrameEvent
	done     chan struct{}
	closeMu  sync.Mutex
	closeEvt *wsCloseInfo
}

func buildWSURL(wsBase string, params map[string]string) string {
	q := url.Values{}
	for k, v := range params {
		q.Set(k, v)
	}
	return wsBase + "/platform/ws?" + q.Encode()
}

func dialWS(t *testing.T, rawURL string) *wsClient {
	t.Helper()
	c, err := dialWSRaw(rawURL, false)
	if err != nil {
		t.Fatalf("dial WS %s: %v", rawURL, err)
	}
	t.Cleanup(func() {
		c.close()
	})
	return c
}

func dialStalledWS(t *testing.T, rawURL string) *wsClient {
	t.Helper()
	c, err := dialWSRaw(rawURL, true)
	if err != nil {
		t.Fatalf("dial stalled WS %s: %v", rawURL, err)
	}
	t.Cleanup(func() {
		c.close()
	})
	return c
}

func dialWSRaw(rawURL string, skipReadLoop bool) (*wsClient, error) {
	u, err := url.Parse(rawURL)
	if err != nil {
		return nil, err
	}
	conn, err := net.DialTimeout("tcp", u.Host, 5*time.Second)
	if err != nil {
		return nil, err
	}

	var keyBytes [16]byte
	_, _ = rand.Read(keyBytes[:])
	secKey := base64.StdEncoding.EncodeToString(keyBytes[:])

	pathAndQuery := u.RequestURI()
	req := fmt.Sprintf("GET %s HTTP/1.1\r\n"+
		"Host: %s\r\n"+
		"Upgrade: websocket\r\n"+
		"Connection: Upgrade\r\n"+
		"Sec-WebSocket-Key: %s\r\n"+
		"Sec-WebSocket-Version: 13\r\n\r\n", pathAndQuery, u.Host, secKey)
	if _, err := io.WriteString(conn, req); err != nil {
		_ = conn.Close()
		return nil, err
	}

	br := bufio.NewReader(conn)
	resp, err := http.ReadResponse(br, &http.Request{Method: http.MethodGet})
	if err != nil {
		_ = conn.Close()
		return nil, err
	}
	_ = resp.Body.Close()
	if resp.StatusCode != http.StatusSwitchingProtocols {
		_ = conn.Close()
		return nil, fmt.Errorf("unexpected HTTP status %d during WS upgrade", resp.StatusCode)
	}

	sum := sha1.Sum([]byte(secKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"))
	wantAccept := base64.StdEncoding.EncodeToString(sum[:])
	if got := resp.Header.Get("Sec-WebSocket-Accept"); got != wantAccept {
		_ = conn.Close()
		return nil, fmt.Errorf("bad Sec-WebSocket-Accept: got %q want %q", got, wantAccept)
	}

	c := &wsClient{
		conn:   conn,
		br:     br,
		frames: make(chan wsFrameEvent, 256),
		done:   make(chan struct{}),
	}
	if !skipReadLoop {
		go c.readLoop()
	}
	return c, nil
}

func (c *wsClient) readLoop() {
	defer close(c.done)
	var fragBuf []byte
	var fragOp byte

	for {
		fin, op, payload, err := c.readFrame()
		if err != nil {
			c.recordClose(0, err.Error(), false)
			return
		}
		switch op {
		case 0x8: // close
			var code uint16
			var reason string
			if len(payload) >= 2 {
				code = binary.BigEndian.Uint16(payload[:2])
				reason = string(payload[2:])
			}
			c.recordClose(code, reason, true)
			_ = c.writeFrame(0x8, payload[:minInt(2, len(payload))])
			return
		case 0x9: // ping -> auto pong
			_ = c.writeFrame(0xA, payload)
		case 0xA: // pong
			// ignore control pong
		case 0x1, 0x2: // text / binary
			if fin {
				select {
				case c.frames <- wsFrameEvent{text: payload, op: op}:
				case <-time.After(2 * time.Second):
				}
			} else {
				fragOp = op
				fragBuf = append(fragBuf[:0], payload...)
			}
		case 0x0: // continuation
			if fragOp != 0 {
				fragBuf = append(fragBuf, payload...)
				if fin {
					cp := append([]byte(nil), fragBuf...)
					opCopy := fragOp
					fragOp = 0
					fragBuf = nil
					select {
					case c.frames <- wsFrameEvent{text: cp, op: opCopy}:
					case <-time.After(2 * time.Second):
					}
				}
			}
		}
	}
}

func minInt(a, b int) int {
	if a < b {
		return a
	}
	return b
}

func (c *wsClient) recordClose(code uint16, reason string, clean bool) {
	c.closeMu.Lock()
	defer c.closeMu.Unlock()
	if c.closeEvt == nil {
		c.closeEvt = &wsCloseInfo{code: code, reason: reason, clean: clean}
	}
}

func (c *wsClient) readFrame() (fin bool, op byte, payload []byte, err error) {
	var hdr [2]byte
	if _, err = io.ReadFull(c.br, hdr[:]); err != nil {
		return false, 0, nil, err
	}
	fin = (hdr[0] & 0x80) != 0
	op = hdr[0] & 0x0F
	masked := (hdr[1] & 0x80) != 0
	length := uint64(hdr[1] & 0x7F)

	switch length {
	case 126:
		var ext [2]byte
		if _, err = io.ReadFull(c.br, ext[:]); err != nil {
			return false, 0, nil, err
		}
		length = uint64(binary.BigEndian.Uint16(ext[:]))
	case 127:
		var ext [8]byte
		if _, err = io.ReadFull(c.br, ext[:]); err != nil {
			return false, 0, nil, err
		}
		length = binary.BigEndian.Uint64(ext[:])
	}

	var maskKey [4]byte
	if masked {
		if _, err = io.ReadFull(c.br, maskKey[:]); err != nil {
			return false, 0, nil, err
		}
	}
	payload = make([]byte, length)
	if length > 0 {
		if _, err = io.ReadFull(c.br, payload); err != nil {
			return false, 0, nil, err
		}
		if masked {
			for i := uint64(0); i < length; i++ {
				payload[i] ^= maskKey[i&3]
			}
		}
	}
	return fin, op, payload, nil
}

func (c *wsClient) writeFrame(op byte, payload []byte) error {
	if c.closed.Load() {
		return net.ErrClosed
	}
	c.wmu.Lock()
	defer c.wmu.Unlock()
	if c.closed.Load() {
		return net.ErrClosed
	}
	_ = c.conn.SetWriteDeadline(time.Now().Add(10 * time.Second))

	n := len(payload)
	var hdr []byte
	switch {
	case n < 126:
		hdr = []byte{0x80 | (op & 0x0F), 0x80 | byte(n)}
	case n <= 65535:
		hdr = make([]byte, 4)
		hdr[0] = 0x80 | (op & 0x0F)
		hdr[1] = 0x80 | 126
		binary.BigEndian.PutUint16(hdr[2:4], uint16(n))
	default:
		hdr = make([]byte, 10)
		hdr[0] = 0x80 | (op & 0x0F)
		hdr[1] = 0x80 | 127
		binary.BigEndian.PutUint64(hdr[2:10], uint64(n))
	}

	var maskKey [4]byte
	_, _ = rand.Read(maskKey[:])
	masked := make([]byte, n)
	for i := 0; i < n; i++ {
		masked[i] = payload[i] ^ maskKey[i&3]
	}

	frame := make([]byte, 0, len(hdr)+4+n)
	frame = append(frame, hdr...)
	frame = append(frame, maskKey[:]...)
	frame = append(frame, masked...)
	_, err := c.conn.Write(frame)
	return err
}

func (c *wsClient) sendText(text string) error {
	return c.writeFrame(0x1, []byte(text))
}

func (c *wsClient) sendJSON(v any) error {
	raw, err := json.Marshal(v)
	if err != nil {
		return err
	}
	return c.writeFrame(0x1, raw)
}

func (c *wsClient) close() {
	if c.closed.CompareAndSwap(false, true) {
		c.wmu.Lock()
		_ = c.conn.Close()
		c.wmu.Unlock()
	}
}

func (c *wsClient) readEnvelope(timeout time.Duration) (wsEnvelope, []byte, error) {
	timer := time.NewTimer(timeout)
	defer timer.Stop()
	select {
	case ev := <-c.frames:
		var env wsEnvelope
		if err := json.Unmarshal(ev.text, &env); err != nil {
			return env, ev.text, fmt.Errorf("unmarshal WS frame: %w (raw=%s)", err, string(ev.text))
		}
		return env, ev.text, nil
	case <-c.done:
		select {
		case ev := <-c.frames:
			var env wsEnvelope
			if err := json.Unmarshal(ev.text, &env); err != nil {
				return env, ev.text, fmt.Errorf("unmarshal WS frame: %w", err)
			}
			return env, ev.text, nil
		default:
			return wsEnvelope{}, nil, io.EOF
		}
	case <-timer.C:
		return wsEnvelope{}, nil, fmt.Errorf("timeout waiting for WS frame after %v", timeout)
	}
}

func (c *wsClient) expectType(t *testing.T, wantType string, timeout time.Duration) (wsEnvelope, []byte) {
	t.Helper()
	deadline := time.Now().Add(timeout)
	for {
		rem := time.Until(deadline)
		if rem <= 0 {
			t.Fatalf("timed out waiting for WS frame type %q", wantType)
		}
		env, raw, err := c.readEnvelope(rem)
		if err != nil {
			t.Fatalf("expected WS frame type %q, got error: %v", wantType, err)
		}
		if env.Type == wantType {
			return env, raw
		}
	}
}

func (c *wsClient) expectAuthSuccess(t *testing.T, timeout time.Duration) (wsEnvelope, []byte) {
	t.Helper()
	env, raw, err := c.readEnvelope(timeout)
	if err != nil {
		t.Fatalf("expected auth_success, got error: %v", err)
	}
	if env.Type != "auth_success" {
		t.Fatalf("expected auth_success, got %q (raw=%s)", env.Type, string(raw))
	}
	return env, raw
}

func (c *wsClient) expectAuthFailed(t *testing.T, timeout time.Duration) (int, wsEnvelope, []byte) {
	t.Helper()
	env, raw, err := c.readEnvelope(timeout)
	if err != nil {
		t.Fatalf("expected auth_failed, got error: %v", err)
	}
	if env.Type != "auth_failed" {
		t.Fatalf("expected auth_failed, got %q (raw=%s)", env.Type, string(raw))
	}
	return intFrom(env.Data, "error_code"), env, raw
}

func (c *wsClient) expectClose(t *testing.T, timeout time.Duration) (uint16, string, bool) {
	t.Helper()
	select {
	case <-c.done:
		c.closeMu.Lock()
		defer c.closeMu.Unlock()
		if c.closeEvt == nil {
			return 0, "", false
		}
		return c.closeEvt.code, c.closeEvt.reason, c.closeEvt.clean
	case <-time.After(timeout):
		t.Fatalf("WS connection did not close within %v", timeout)
		return 0, "", false
	}
}

func (c *wsClient) sendUplinkMessage(t *testing.T, msgID, externalID, targetType, contentType, content, senderType, senderExternalID string, atList []string) {
	t.Helper()
	if atList == nil {
		atList = []string{}
	}
	err := c.sendJSON(map[string]any{
		"type":         "message",
		"message_id":   msgID,
		"timestamp":    time.Now().Format("2006-01-02T15:04:05"),
		"requires_ack": true,
		"data": map[string]any{
			"external_id":        externalID,
			"target_type":        targetType,
			"content":            content,
			"content_type":       contentType,
			"message_id":         msgID,
			"sender_type":        senderType,
			"sender_external_id": senderExternalID,
			"at_list":            atList,
			"timestamp":          time.Now().Format("2006-01-02T15:04:05"),
		},
	})
	if err != nil {
		t.Fatalf("send uplink WS message: %v", err)
	}
}

func (c *wsClient) sendDownlinkReceipt(t *testing.T, originalMsgID, status, errMsg string) {
	t.Helper()
	frameType := "message_connector_sent"
	if status == "failed" {
		frameType = "message_connector_failed"
	}
	err := c.sendJSON(map[string]any{
		"type":       frameType,
		"message_id": fmt.Sprintf("rcpt_%d", time.Now().UnixNano()),
		"timestamp":  time.Now().Format("2006-01-02T15:04:05"),
		"data": map[string]any{
			"original_message_id": originalMsgID,
			"status":              status,
			"error_message":       errMsg,
			"timestamp":           time.Now().Format("2006-01-02T15:04:05"),
		},
	})
	if err != nil {
		t.Fatalf("send downlink receipt: %v", err)
	}
}

func (c *wsClient) sendWeChatReady(t *testing.T, ready bool, reason string) {
	t.Helper()
	err := c.sendJSON(map[string]any{
		"type":       "platform_event",
		"message_id": fmt.Sprintf("ev_%d", time.Now().UnixNano()),
		"timestamp":  time.Now().Format("2006-01-02T15:04:05"),
		"data": map[string]any{
			"event_type": "wechat_ready_changed",
			"extra": map[string]any{
				"ready":  ready,
				"reason": reason,
			},
		},
	})
	if err != nil {
		t.Fatalf("send wechat_ready_changed: %v", err)
	}
}

func connectDefaultWeChatWS(t *testing.T, srv *isolatedServer, instID, wxID string) *wsClient {
	t.Helper()
	u := buildWSURL(srv.WSBase, map[string]string{
		"org_license":           defaultOrgLicense,
		"connector_key":         defaultWeChatLicense,
		"third_account_id":      "1001",
		"third_party_user_id":   wxID,
		"platform":              "wechat",
		"version":               "1.3.0",
		"connector_type":        "windows",
		"connector_instance_id": instID,
	})
	c := dialWS(t, u)
	c.expectAuthSuccess(t, 5*time.Second)
	return c
}

func connectDefaultWeComWS(t *testing.T, srv *isolatedServer, instID, userID string) *wsClient {
	t.Helper()
	u := buildWSURL(srv.WSBase, map[string]string{
		"org_license":           defaultOrgLicense,
		"connector_key":         defaultWeComLicense,
		"third_account_id":      "1002",
		"third_party_user_id":   userID,
		"platform":              "wechat_work",
		"version":               "1.3.0",
		"connector_type":        "windows",
		"connector_instance_id": instID,
	})
	c := dialWS(t, u)
	c.expectAuthSuccess(t, 5*time.Second)
	return c
}

// ---- Mock OpenAI STT & Audio/Image Generators ----

type mockSTTCall struct {
	AuthHeader string
	Model      string
	Filename   string
	AudioLen   int
}

func startMockOpenAISTT(t *testing.T, status int, respBody string) (*httptest.Server, *[]mockSTTCall, *sync.Mutex) {
	t.Helper()
	var mu sync.Mutex
	var calls []mockSTTCall

	ts := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/audio/transcriptions") {
			http.NotFound(w, r)
			return
		}
		_ = r.ParseMultipartForm(16 * 1024 * 1024)
		modelName := r.FormValue("model")
		var fname string
		var audioLen int
		if f, hdr, err := r.FormFile("file"); err == nil {
			fname = hdr.Filename
			data, _ := io.ReadAll(f)
			audioLen = len(data)
			_ = f.Close()
		}
		mu.Lock()
		calls = append(calls, mockSTTCall{
			AuthHeader: r.Header.Get("Authorization"),
			Model:      modelName,
			Filename:   fname,
			AudioLen:   audioLen,
		})
		mu.Unlock()

		w.Header().Set("Content-Type", "application/json")
		w.WriteHeader(status)
		_, _ = io.WriteString(w, respBody)
	}))
	t.Cleanup(ts.Close)
	return ts, &calls, &mu
}

func buildValidPCMWAV(sampleRate, durationMs int, freqHz float64) []byte {
	numSamples := (sampleRate * durationMs) / 1000
	dataLen := numSamples * 2
	buf := make([]byte, 44+dataLen)
	copy(buf[0:4], "RIFF")
	binary.LittleEndian.PutUint32(buf[4:8], uint32(36+dataLen))
	copy(buf[8:12], "WAVE")
	copy(buf[12:16], "fmt ")
	binary.LittleEndian.PutUint32(buf[16:20], 16)
	binary.LittleEndian.PutUint16(buf[20:22], 1)
	binary.LittleEndian.PutUint16(buf[22:24], 1)
	binary.LittleEndian.PutUint32(buf[24:28], uint32(sampleRate))
	binary.LittleEndian.PutUint32(buf[28:32], uint32(sampleRate*2))
	binary.LittleEndian.PutUint16(buf[32:34], 2)
	binary.LittleEndian.PutUint16(buf[34:36], 16)
	copy(buf[36:40], "data")
	binary.LittleEndian.PutUint32(buf[40:44], uint32(dataLen))
	for i := 0; i < numSamples; i++ {
		if freqHz > 0 {
			v := int16(12000 * math.Sin(2*math.Pi*freqHz*float64(i)/float64(sampleRate)))
			binary.LittleEndian.PutUint16(buf[44+i*2:44+i*2+2], uint16(v))
		}
	}
	return buf
}

func buildMinimalPNG() []byte {
	// 1x1 valid PNG
	b, _ := base64.StdEncoding.DecodeString("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")
	return b
}

// synthesizeSpokenWAVViaServer uses the isolated server's offline Windows TTS endpoint
// to generate a real spoken Chinese WAV file and returns its file_url and bytes.
// Note: passes no "config" field so it does not overwrite persisted AgentConfig.
func synthesizeSpokenWAVViaServer(t *testing.T, baseURL, text string) (string, []byte) {
	t.Helper()
	code, m, raw := httpJSON(t, http.MethodPost, baseURL+"/admin/api/agent/test-tts", map[string]any{
		"text": text,
	})
	if code != http.StatusOK || !boolFrom(m, "success") {
		t.Fatalf("synthesize spoken WAV via test-tts failed (code=%d): %s", code, string(raw))
	}
	fileRec, _ := m["file"].(map[string]any)
	fileURL := strFrom(fileRec, "file_url")
	if fileURL == "" {
		t.Fatalf("missing file_url from test-tts: %s", string(raw))
	}
	dlCode, _, wavBytes := httpRaw(t, http.MethodGet, fileURL, "", nil)
	if dlCode != http.StatusOK || len(wavBytes) < 44 {
		t.Fatalf("download synthesized WAV failed (code=%d, len=%d)", dlCode, len(wavBytes))
	}
	return fileURL, wavBytes
}

func updateAgentConfig(t *testing.T, baseURL string, patch map[string]any) map[string]any {
	t.Helper()
	gCode, gMap, gRaw := httpJSON(t, http.MethodGet, baseURL+"/admin/api/agent/config", nil)
	if gCode != http.StatusOK || !boolFrom(gMap, "success") {
		t.Fatalf("GET /admin/api/agent/config failed (%d): %s", gCode, string(gRaw))
	}
	cfg, _ := gMap["config"].(map[string]any)
	for k, v := range patch {
		cfg[k] = v
	}
	pCode, pMap, pRaw := httpJSON(t, http.MethodPost, baseURL+"/admin/api/agent/config", cfg)
	if pCode != http.StatusOK || !boolFrom(pMap, "success") {
		t.Fatalf("POST /admin/api/agent/config failed (%d): %s", pCode, string(pRaw))
	}
	saved, _ := pMap["config"].(map[string]any)
	return saved
}

// ---- Strict doc/接口文档.md Protocol Validators ----

var approvedEnvelopeFields = map[string]bool{
	"type":             true,
	"message_id":       true,
	"timestamp":        true,
	"connector_id":     true,
	"third_account_id": true,
	"data":             true,
	"requires_ack":     true,
}

var approvedDownlinkDataFields = map[string]bool{
	"external_id":        true,
	"target_type":        true,
	"content":            true,
	"content_type":       true,
	"at_list":            true,
	"message_id":         true,
	"content_attributes": true,
}

var approvedAckDataFields = map[string]bool{
	"original_message_id": true,
	"status":              true,
	"error_message":       true,
}

func validateEnvelopeCommonRaw(t *testing.T, raw []byte) map[string]json.RawMessage {
	t.Helper()
	var top map[string]json.RawMessage
	if err := json.Unmarshal(raw, &top); err != nil {
		t.Fatalf("invalid JSON WS envelope: %v (raw=%s)", err, string(raw))
	}
	for k := range top {
		if !approvedEnvelopeFields[k] {
			t.Errorf("unapproved top-level WS envelope field %q in %s", k, string(raw))
		}
	}
	for _, req := range []string{"type", "message_id", "timestamp", "data"} {
		v, ok := top[req]
		if !ok || bytes.Equal(bytes.TrimSpace(v), []byte("null")) {
			t.Errorf("missing or null required envelope field %q in %s", req, string(raw))
		}
	}
	var ts string
	if err := json.Unmarshal(top["timestamp"], &ts); err != nil || len(ts) < 10 || !strings.Contains(ts, "T") {
		t.Errorf("invalid ISO timestamp %s in %s", string(top["timestamp"]), string(raw))
	}
	return top
}

func validateDownlinkEnvelopeRaw(t *testing.T, raw []byte, expectAtList []string) {
	t.Helper()
	top := validateEnvelopeCommonRaw(t, raw)

	var typ string
	_ = json.Unmarshal(top["type"], &typ)
	if typ != "message" {
		t.Errorf("expected downlink type=message, got %q", typ)
	}
	var reqAck bool
	if ackRaw, ok := top["requires_ack"]; !ok || json.Unmarshal(ackRaw, &reqAck) != nil || !reqAck {
		t.Errorf("expected requires_ack=true in downlink frame: %s", string(raw))
	}

	var data map[string]json.RawMessage
	if err := json.Unmarshal(top["data"], &data); err != nil {
		t.Fatalf("downlink data is not a JSON object: %v", err)
	}
	for k := range data {
		if !approvedDownlinkDataFields[k] {
			t.Errorf("unapproved downlink data field %q in %s", k, string(raw))
		}
	}
	for _, req := range []string{"external_id", "target_type", "content", "content_type", "at_list", "message_id"} {
		if _, ok := data[req]; !ok {
			t.Errorf("missing required downlink data field %q in %s", req, string(raw))
		}
	}

	// Crucial §3.7 / §5.1 invariant: data.at_list MUST be a JSON array [...], NEVER null!
	atRaw := bytes.TrimSpace(data["at_list"])
	if len(atRaw) == 0 || atRaw[0] != '[' {
		t.Fatalf("protocol violation: data.at_list MUST be JSON array [], got %s (raw=%s)", string(atRaw), string(raw))
	}
	if expectAtList != nil {
		var gotAt []string
		if err := json.Unmarshal(atRaw, &gotAt); err != nil {
			t.Fatalf("unmarshal data.at_list: %v", err)
		}
		if len(gotAt) != len(expectAtList) {
			t.Fatalf("at_list length mismatch: got %v want %v", gotAt, expectAtList)
		}
		for i := range gotAt {
			if gotAt[i] != expectAtList[i] {
				t.Fatalf("at_list[%d] mismatch: got %q want %q", i, gotAt[i], expectAtList[i])
			}
		}
	}
}

func validateUplinkAckEnvelopeRaw(t *testing.T, raw []byte, wantType, wantOrigID string) {
	t.Helper()
	top := validateEnvelopeCommonRaw(t, raw)
	var typ string
	_ = json.Unmarshal(top["type"], &typ)
	if typ != wantType {
		t.Fatalf("expected ACK type %q, got %q (raw=%s)", wantType, typ, string(raw))
	}
	var data map[string]json.RawMessage
	if err := json.Unmarshal(top["data"], &data); err != nil {
		t.Fatalf("ACK data is not object: %v", err)
	}
	for k := range data {
		if !approvedAckDataFields[k] {
			t.Errorf("unapproved ACK data field %q in %s", k, string(raw))
		}
	}
	var origID, status string
	_ = json.Unmarshal(data["original_message_id"], &origID)
	_ = json.Unmarshal(data["status"], &status)
	if origID != wantOrigID {
		t.Errorf("ACK original_message_id=%q, want %q", origID, wantOrigID)
	}
	if wantType == "message_sent" && status != "sent" {
		t.Errorf("message_sent ACK status=%q, want sent", status)
	}
	if wantType == "message_failed" && status != "failed" {
		t.Errorf("message_failed ACK status=%q, want failed", status)
	}
}

func validateUploadResponse(t *testing.T, m map[string]any) {
	t.Helper()
	required := []string{
		"success",
		"file_id",
		"file_url",
		"original_filename",
		"file_size",
		"file_category",
		"mime_type",
		"upload_time",
	}
	for _, k := range required {
		if _, ok := m[k]; !ok {
			t.Errorf("/files/upload response missing §4.1 field %q: %v", k, m)
		}
	}
	if !boolFrom(m, "success") {
		t.Errorf("/files/upload success != true: %v", m)
	}
	if strFrom(m, "file_id") == "" || strFrom(m, "file_url") == "" {
		t.Errorf("/files/upload empty file_id or file_url: %v", m)
	}
	if intFrom(m, "file_size") <= 0 {
		t.Errorf("/files/upload invalid file_size: %v", m)
	}
}

func containsHTTP401Error(s string) bool {
	lower := strings.ToLower(s)
	return strings.Contains(lower, "http 401") ||
		strings.Contains(lower, "you didn't provide an api key") ||
		strings.Contains(lower, "incorrect api key")
}

// checkHTTPStatusNoRedirect performs an HTTP GET without following redirects.
func getStatusNoRedirect(t *testing.T, targetURL string) (int, http.Header, []byte) {
	t.Helper()
	c := &http.Client{
		Timeout: 10 * time.Second,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			return http.ErrUseLastResponse
		},
	}
	resp, err := c.Get(targetURL)
	if err != nil {
		t.Fatalf("GET %s failed: %v", targetURL, err)
	}
	defer resp.Body.Close()
	body, _ := io.ReadAll(resp.Body)
	return resp.StatusCode, resp.Header, body
}

var errIgnore = errors.New("ignore")
