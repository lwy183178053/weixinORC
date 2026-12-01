package ws

import (
	"bufio"
	"crypto/sha1"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"strings"
	"sync"
	"time"
	"unicode/utf8"
)

const (
	wsMagicGUID        = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
	opCont             = 0x0
	opText             = 0x1
	opBinary           = 0x2
	opClose            = 0x8
	opPing             = 0x9
	opPong             = 0xA
	maxFrameLen        = 16 * 1024 * 1024 // 16 MB
	maxControlPayload  = 125
	defaultReadTimeout = 360 * time.Second // >300s doc PONG timeout
)

// Conn is a lightweight, zero-dependency RFC 6455 server WebSocket connection.
type Conn struct {
	conn        net.Conn
	br          *bufio.Reader
	wmu         sync.Mutex
	closed      bool
	readTimeout time.Duration
}

// SetReadTimeout overrides the per-frame read deadline (defaults to 360s when zero).
func (c *Conn) SetReadTimeout(d time.Duration) {
	if c == nil {
		return
	}
	c.wmu.Lock()
	c.readTimeout = d
	c.wmu.Unlock()
}

// Upgrade performs an RFC 6455 HTTP/1.1 WebSocket upgrade.
func Upgrade(w http.ResponseWriter, r *http.Request) (*Conn, error) {
	if r.Method != http.MethodGet {
		http.Error(w, "Method Not Allowed", http.StatusMethodNotAllowed)
		return nil, errors.New("websocket upgrade requires GET")
	}
	if ver := strings.TrimSpace(r.Header.Get("Sec-WebSocket-Version")); ver != "" && ver != "13" {
		w.Header().Set("Sec-WebSocket-Version", "13")
		http.Error(w, "Unsupported WebSocket version", http.StatusUpgradeRequired)
		return nil, fmt.Errorf("unsupported Sec-WebSocket-Version: %s", ver)
	}
	if !headerContainsToken(r.Header, "Connection", "upgrade") ||
		!strings.EqualFold(strings.TrimSpace(r.Header.Get("Upgrade")), "websocket") {
		http.Error(w, "Expected WebSocket upgrade", http.StatusBadRequest)
		return nil, errors.New("not a websocket upgrade request")
	}

	key := strings.TrimSpace(r.Header.Get("Sec-WebSocket-Key"))
	if key == "" {
		http.Error(w, "Missing Sec-WebSocket-Key", http.StatusBadRequest)
		return nil, errors.New("missing Sec-WebSocket-Key")
	}

	hj, ok := w.(http.Hijacker)
	if !ok {
		http.Error(w, "WebSocket hijacking not supported", http.StatusInternalServerError)
		return nil, errors.New("http.Hijacker unsupported")
	}

	conn, rw, err := hj.Hijack()
	if err != nil {
		return nil, err
	}
	// Clear any HTTP server ReadHeaderTimeout/ReadTimeout/WriteTimeout inherited by the hijacked socket.
	_ = conn.SetDeadline(time.Time{})

	sum := sha1.Sum([]byte(key + wsMagicGUID))
	accept := base64.StdEncoding.EncodeToString(sum[:])

	resp := "HTTP/1.1 101 Switching Protocols\r\n" +
		"Upgrade: websocket\r\n" +
		"Connection: Upgrade\r\n" +
		"Sec-WebSocket-Accept: " + accept + "\r\n\r\n"

	if _, err := rw.WriteString(resp); err != nil {
		_ = conn.Close()
		return nil, err
	}
	if err := rw.Flush(); err != nil {
		_ = conn.Close()
		return nil, err
	}

	return &Conn{
		conn:        conn,
		br:          rw.Reader,
		readTimeout: defaultReadTimeout,
	}, nil
}

func headerContainsToken(h http.Header, key, token string) bool {
	for _, v := range h.Values(key) {
		for _, part := range strings.Split(v, ",") {
			if strings.EqualFold(strings.TrimSpace(part), token) {
				return true
			}
		}
	}
	return false
}

// ReadText reads the next complete text message (handling fragmentation & control frames).
func (c *Conn) ReadText() (string, error) {
	var msgBuf []byte
	var msgOp byte

	for {
		fin, op, payload, err := c.readFrame()
		if err != nil {
			return "", err
		}

		switch op {
		case opPing:
			_ = c.writeFrame(opPong, payload)
			continue
		case opPong:
			continue
		case opClose:
			c.closeOnPeerClose(payload)
			return "", io.EOF
		case opText, opBinary:
			if msgOp != 0 {
				return "", errors.New("websocket unexpected data frame during fragmented message")
			}
			if fin {
				return string(payload), nil
			}
			msgOp = op
			msgBuf = append(msgBuf[:0], payload...)
		case opCont:
			if msgOp == 0 {
				return "", errors.New("websocket unexpected continuation frame")
			}
			if len(msgBuf)+len(payload) > maxFrameLen {
				return "", errors.New("websocket message too large")
			}
			msgBuf = append(msgBuf, payload...)
			if fin {
				msgOp = 0
				return string(msgBuf), nil
			}
		}
	}
}

func (c *Conn) readFrame() (fin bool, op byte, payload []byte, err error) {
	c.wmu.Lock()
	rt := c.readTimeout
	c.wmu.Unlock()
	if rt <= 0 {
		rt = defaultReadTimeout
	}
	_ = c.conn.SetReadDeadline(time.Now().Add(rt))

	var hdr [2]byte
	if _, err = io.ReadFull(c.br, hdr[:]); err != nil {
		return false, 0, nil, err
	}

	if (hdr[0] & 0x70) != 0 {
		return false, 0, nil, errors.New("websocket non-zero RSV bits unsupported")
	}

	fin = (hdr[0] & 0x80) != 0
	op = hdr[0] & 0x0F
	switch op {
	case opCont, opText, opBinary, opClose, opPing, opPong:
	default:
		return false, 0, nil, fmt.Errorf("websocket unknown opcode 0x%x", op)
	}

	masked := (hdr[1] & 0x80) != 0
	length := uint64(hdr[1] & 0x7F)

	// RFC 6455 §5.5: control frames MUST NOT be fragmented and MUST have payload length <= 125.
	if op >= 0x8 {
		if !fin {
			return false, 0, nil, errors.New("websocket fragmented control frame")
		}
		if length > maxControlPayload {
			return false, 0, nil, fmt.Errorf("websocket control frame payload %d exceeds 125", length)
		}
	}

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

	if length > maxFrameLen {
		return false, 0, nil, fmt.Errorf("frame length %d exceeds max %d", length, maxFrameLen)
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

// WriteText sends an unmasked text frame (server -> client).
func (c *Conn) WriteText(text string) error {
	return c.writeFrame(opText, []byte(text))
}

func (c *Conn) closeOnPeerClose(peerPayload []byte) {
	if c == nil {
		return
	}
	var echo []byte
	if len(peerPayload) >= 2 {
		echo = peerPayload[:2]
	}
	c.wmu.Lock()
	defer c.wmu.Unlock()
	if c.closed {
		return
	}
	_ = c.writeFrameLocked(opClose, echo)
	c.closed = true
	_ = c.conn.Close()
}

// CloseWithReason sends a valid RFC 6455 close frame (<=125 bytes) and closes the underlying TCP socket atomically.
func (c *Conn) CloseWithReason(code uint16, reason string) error {
	if c == nil {
		return nil
	}
	// RFC 6455 §5.5: control frames MUST have payload <= 125 bytes (2-byte status + <=123-byte UTF-8 reason).
	reasonBytes := []byte(strings.ToValidUTF8(reason, ""))
	for len(reasonBytes) > 123 {
		_, size := utf8.DecodeLastRune(reasonBytes)
		if size <= 0 {
			reasonBytes = reasonBytes[:123]
			break
		}
		reasonBytes = reasonBytes[:len(reasonBytes)-size]
	}
	payload := make([]byte, 2+len(reasonBytes))
	binary.BigEndian.PutUint16(payload[:2], code)
	copy(payload[2:], reasonBytes)

	c.wmu.Lock()
	defer c.wmu.Unlock()
	if c.closed {
		return nil
	}
	_ = c.writeFrameLocked(opClose, payload)
	c.closed = true
	return c.conn.Close()
}

func (c *Conn) Close() error {
	if c == nil {
		return nil
	}
	c.wmu.Lock()
	defer c.wmu.Unlock()
	if c.closed {
		return nil
	}
	c.closed = true
	return c.conn.Close()
}

func (c *Conn) writeFrame(op byte, payload []byte) error {
	if c == nil {
		return net.ErrClosed
	}
	c.wmu.Lock()
	defer c.wmu.Unlock()
	if c.closed {
		return net.ErrClosed
	}
	return c.writeFrameLocked(op, payload)
}

func (c *Conn) writeFrameLocked(op byte, payload []byte) error {
	_ = c.conn.SetWriteDeadline(time.Now().Add(15 * time.Second))
	n := len(payload)
	var hdrLen int
	switch {
	case n < 126:
		hdrLen = 2
	case n <= 65535:
		hdrLen = 4
	default:
		hdrLen = 10
	}

	frame := make([]byte, hdrLen+n)
	frame[0] = 0x80 | (op & 0x0F)
	switch hdrLen {
	case 2:
		frame[1] = byte(n)
	case 4:
		frame[1] = 126
		binary.BigEndian.PutUint16(frame[2:4], uint16(n))
	default:
		frame[1] = 127
		binary.BigEndian.PutUint64(frame[2:10], uint64(n))
	}
	if n > 0 {
		copy(frame[hdrLen:], payload)
	}
	_, err := c.conn.Write(frame)
	if err != nil {
		c.closed = true
		_ = c.conn.Close()
		return err
	}
	_ = c.conn.SetWriteDeadline(time.Time{})
	return nil
}
