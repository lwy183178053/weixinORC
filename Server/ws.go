package main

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
)

const (
	wsMagicGUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
	opCont      = 0x0
	opText      = 0x1
	opBinary    = 0x2
	opClose     = 0x8
	opPing      = 0x9
	opPong      = 0xA
	maxFrameLen = 16 * 1024 * 1024 // 16 MB
)

// WSConn is a lightweight, zero-dependency RFC 6455 server WebSocket connection.
type WSConn struct {
	conn   net.Conn
	br     *bufio.Reader
	wmu    sync.Mutex
	closed bool
}

// UpgradeWebSocket performs an RFC 6455 HTTP/1.1 WebSocket upgrade.
func UpgradeWebSocket(w http.ResponseWriter, r *http.Request) (*WSConn, error) {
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

	return &WSConn{
		conn: conn,
		br:   rw.Reader,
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
func (ws *WSConn) ReadText() (string, error) {
	var msgBuf []byte
	var msgOp byte

	for {
		fin, op, payload, err := ws.readFrame()
		if err != nil {
			return "", err
		}

		switch op {
		case opPing:
			_ = ws.writeFrame(opPong, payload)
			continue
		case opPong:
			continue
		case opClose:
			_ = ws.writeFrame(opClose, nil)
			return "", io.EOF
		case opText, opBinary:
			msgOp = op
			msgBuf = append(msgBuf[:0], payload...)
			if fin {
				if msgOp == opText {
					return string(msgBuf), nil
				}
				return string(msgBuf), nil
			}
		case opCont:
			if msgOp == 0 {
				continue
			}
			msgBuf = append(msgBuf, payload...)
			if len(msgBuf) > maxFrameLen {
				return "", errors.New("websocket message too large")
			}
			if fin {
				return string(msgBuf), nil
			}
		}
	}
}

func (ws *WSConn) readFrame() (fin bool, op byte, payload []byte, err error) {
	var hdr [2]byte
	if _, err = io.ReadFull(ws.br, hdr[:]); err != nil {
		return false, 0, nil, err
	}

	fin = (hdr[0] & 0x80) != 0
	op = hdr[0] & 0x0F
	masked := (hdr[1] & 0x80) != 0
	length := uint64(hdr[1] & 0x7F)

	switch length {
	case 126:
		var ext [2]byte
		if _, err = io.ReadFull(ws.br, ext[:]); err != nil {
			return false, 0, nil, err
		}
		length = uint64(binary.BigEndian.Uint16(ext[:]))
	case 127:
		var ext [8]byte
		if _, err = io.ReadFull(ws.br, ext[:]); err != nil {
			return false, 0, nil, err
		}
		length = binary.BigEndian.Uint64(ext[:])
	}

	if length > maxFrameLen {
		return false, 0, nil, fmt.Errorf("frame length %d exceeds max %d", length, maxFrameLen)
	}

	var maskKey [4]byte
	if masked {
		if _, err = io.ReadFull(ws.br, maskKey[:]); err != nil {
			return false, 0, nil, err
		}
	}

	payload = make([]byte, length)
	if length > 0 {
		if _, err = io.ReadFull(ws.br, payload); err != nil {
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
func (ws *WSConn) WriteText(text string) error {
	return ws.writeFrame(opText, []byte(text))
}

// CloseWithReason sends a close frame and closes the underlying TCP socket.
func (ws *WSConn) CloseWithReason(code uint16, reason string) error {
	payload := make([]byte, 2+len(reason))
	binary.BigEndian.PutUint16(payload[:2], code)
	copy(payload[2:], reason)
	_ = ws.writeFrame(opClose, payload)
	return ws.Close()
}

func (ws *WSConn) Close() error {
	ws.wmu.Lock()
	defer ws.wmu.Unlock()
	if ws.closed {
		return nil
	}
	ws.closed = true
	return ws.conn.Close()
}

func (ws *WSConn) writeFrame(op byte, payload []byte) error {
	ws.wmu.Lock()
	defer ws.wmu.Unlock()
	if ws.closed {
		return net.ErrClosed
	}

	_ = ws.conn.SetWriteDeadline(time.Now().Add(15 * time.Second))
	n := len(payload)
	var header [10]byte
	header[0] = 0x80 | (op & 0x0F)
	hdrLen := 2
	switch {
	case n < 126:
		header[1] = byte(n)
	case n <= 65535:
		header[1] = 126
		binary.BigEndian.PutUint16(header[2:4], uint16(n))
		hdrLen = 4
	default:
		header[1] = 127
		binary.BigEndian.PutUint64(header[2:10], uint64(n))
		hdrLen = 10
	}

	if _, err := ws.conn.Write(header[:hdrLen]); err != nil {
		return err
	}
	if n > 0 {
		if _, err := ws.conn.Write(payload); err != nil {
			return err
		}
	}
	return nil
}
