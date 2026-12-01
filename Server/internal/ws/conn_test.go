package ws

import (
	"bufio"
	"encoding/binary"
	"errors"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"
	"unicode/utf8"
)

func writeClientFrame(w io.Writer, fin bool, rsv byte, op byte, masked bool, payload []byte) error {
	var b0 byte
	if fin {
		b0 |= 0x80
	}
	b0 |= (rsv & 0x07) << 4
	b0 |= op & 0x0F

	n := len(payload)
	var hdr []byte
	maskBit := byte(0)
	if masked {
		maskBit = 0x80
	}
	switch {
	case n < 126:
		hdr = []byte{b0, maskBit | byte(n)}
	case n <= 65535:
		hdr = make([]byte, 4)
		hdr[0] = b0
		hdr[1] = maskBit | 126
		binary.BigEndian.PutUint16(hdr[2:4], uint16(n))
	default:
		hdr = make([]byte, 10)
		hdr[0] = b0
		hdr[1] = maskBit | 127
		binary.BigEndian.PutUint64(hdr[2:10], uint64(n))
	}
	if _, err := w.Write(hdr); err != nil {
		return err
	}
	if masked {
		mask := [4]byte{0x11, 0x22, 0x33, 0x44}
		if _, err := w.Write(mask[:]); err != nil {
			return err
		}
		maskedPayload := make([]byte, n)
		for i := 0; i < n; i++ {
			maskedPayload[i] = payload[i] ^ mask[i&3]
		}
		if n > 0 {
			_, err := w.Write(maskedPayload)
			return err
		}
		return nil
	}
	if n > 0 {
		_, err := w.Write(payload)
		return err
	}
	return nil
}

func readServerFrame(r *bufio.Reader) (fin bool, op byte, payload []byte, err error) {
	var hdr [2]byte
	if _, err = io.ReadFull(r, hdr[:]); err != nil {
		return false, 0, nil, err
	}
	fin = (hdr[0] & 0x80) != 0
	op = hdr[0] & 0x0F
	length := uint64(hdr[1] & 0x7F)
	switch length {
	case 126:
		var ext [2]byte
		if _, err = io.ReadFull(r, ext[:]); err != nil {
			return false, 0, nil, err
		}
		length = uint64(binary.BigEndian.Uint16(ext[:]))
	case 127:
		var ext [8]byte
		if _, err = io.ReadFull(r, ext[:]); err != nil {
			return false, 0, nil, err
		}
		length = binary.BigEndian.Uint64(ext[:])
	}
	payload = make([]byte, length)
	if length > 0 {
		_, err = io.ReadFull(r, payload)
	}
	return fin, op, payload, err
}

func TestUpgradeValidationAndClearsDeadlines(t *testing.T) {
	// 1. Non-GET -> 405
	rrPost := httptest.NewRecorder()
	reqPost := httptest.NewRequest(http.MethodPost, "/platform/ws", nil)
	if _, err := Upgrade(rrPost, reqPost); err == nil || rrPost.Code != http.StatusMethodNotAllowed {
		t.Fatalf("expected 405 for POST upgrade, got code=%d err=%v", rrPost.Code, err)
	}

	// 2. Unsupported Sec-WebSocket-Version -> 426
	rrVer := httptest.NewRecorder()
	reqVer := httptest.NewRequest(http.MethodGet, "/platform/ws", nil)
	reqVer.Header.Set("Connection", "Upgrade")
	reqVer.Header.Set("Upgrade", "websocket")
	reqVer.Header.Set("Sec-WebSocket-Version", "8")
	reqVer.Header.Set("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==")
	if _, err := Upgrade(rrVer, reqVer); err == nil || rrVer.Code != http.StatusUpgradeRequired {
		t.Fatalf("expected 426 for Sec-WebSocket-Version: 8, got code=%d err=%v", rrVer.Code, err)
	}

	// 3. Upgrade clears http.Server ReadHeaderTimeout/ReadTimeout on hijacked socket
	wsErrCh := make(chan error, 1)
	srv := &http.Server{
		ReadHeaderTimeout: 50 * time.Millisecond,
		ReadTimeout:       50 * time.Millisecond,
		WriteTimeout:      50 * time.Millisecond,
		Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			c, err := Upgrade(w, r)
			if err != nil {
				wsErrCh <- err
				return
			}
			defer c.Close()
			time.Sleep(90 * time.Millisecond)
			wsErrCh <- c.WriteText("alive-after-http-timeout")
		}),
	}
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen failed: %v", err)
	}
	defer ln.Close()
	go func() { _ = srv.Serve(ln) }()
	defer srv.Close()

	tcpConn, err := net.DialTimeout("tcp", ln.Addr().String(), 2*time.Second)
	if err != nil {
		t.Fatalf("dial failed: %v", err)
	}
	defer tcpConn.Close()
	_, _ = io.WriteString(tcpConn, "GET /platform/ws HTTP/1.1\r\nHost: "+ln.Addr().String()+"\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n")
	br := bufio.NewReader(tcpConn)
	for {
		line, err := br.ReadString('\n')
		if err != nil {
			t.Fatalf("read upgrade response failed: %v", err)
		}
		if line == "\r\n" {
			break
		}
	}
	_, op, payload, err := readServerFrame(br)
	if err != nil || op != opText || string(payload) != "alive-after-http-timeout" {
		t.Fatalf("expected frame after HTTP timeout, got op=%d payload=%q err=%v", op, string(payload), err)
	}
	if wErr := <-wsErrCh; wErr != nil {
		t.Fatalf("server WriteText failed after HTTP timeout: %v", wErr)
	}
}

func TestReadFrameControlLimitsAndFragmentation(t *testing.T) {
	newPipeConn := func() (net.Conn, *Conn) {
		client, server := net.Pipe()
		return client, &Conn{
			conn:        server,
			br:          bufio.NewReader(server),
			readTimeout: 2 * time.Second,
		}
	}

	// 1. Oversized Ping (>125 bytes) rejected without Pong amplification
	t.Run("oversized ping rejected", func(t *testing.T) {
		cli, srv := newPipeConn()
		defer cli.Close()
		defer srv.Close()

		go func() {
			_ = writeClientFrame(cli, true, 0, opPing, true, make([]byte, 126))
		}()
		if _, err := srv.ReadText(); err == nil {
			t.Fatal("expected protocol error for >125-byte Ping frame")
		}
	})

	// 2. Fragmented Ping rejected
	t.Run("fragmented control frame rejected", func(t *testing.T) {
		cli, srv := newPipeConn()
		defer cli.Close()
		defer srv.Close()

		go func() {
			_ = writeClientFrame(cli, false, 0, opPing, true, []byte("hi"))
		}()
		if _, err := srv.ReadText(); err == nil {
			t.Fatal("expected error for fragmented Ping")
		}
	})

	// 3. Non-zero RSV rejected
	t.Run("non-zero RSV rejected", func(t *testing.T) {
		cli, srv := newPipeConn()
		defer cli.Close()
		defer srv.Close()

		go func() {
			_ = writeClientFrame(cli, true, 1, opText, true, []byte("hi"))
		}()
		if _, err := srv.ReadText(); err == nil {
			t.Fatal("expected error for non-zero RSV bits")
		}
	})

	// 4. Orphaned opCont rejected
	t.Run("orphaned continuation frame rejected", func(t *testing.T) {
		cli, srv := newPipeConn()
		defer cli.Close()
		defer srv.Close()

		go func() {
			_ = writeClientFrame(cli, true, 0, opCont, true, []byte("orphan"))
		}()
		if _, err := srv.ReadText(); err == nil {
			t.Fatal("expected error for orphaned opCont")
		}
	})

	// 5. Data frame mid-fragmentation rejected
	t.Run("interleaved data frame mid-fragmentation rejected", func(t *testing.T) {
		cli, srv := newPipeConn()
		defer cli.Close()
		defer srv.Close()

		go func() {
			_ = writeClientFrame(cli, false, 0, opText, true, []byte("part1"))
			_ = writeClientFrame(cli, true, 0, opText, true, []byte("interleaved"))
		}()
		if _, err := srv.ReadText(); err == nil {
			t.Fatal("expected error for data frame during incomplete fragmented message")
		}
	})

	// 6. Valid fragmented text message succeeds
	t.Run("valid fragmented text succeeds", func(t *testing.T) {
		cli, srv := newPipeConn()
		defer cli.Close()
		defer srv.Close()

		go func() {
			_ = writeClientFrame(cli, false, 0, opText, true, []byte("hello "))
			_ = writeClientFrame(cli, true, 0, opCont, true, []byte("world"))
		}()
		got, err := srv.ReadText()
		if err != nil || got != "hello world" {
			t.Fatalf("expected 'hello world', got %q err=%v", got, err)
		}
	})

	// 7. Oversized continuation fails before exceeding maxFrameLen
	t.Run("oversized continuation rejected", func(t *testing.T) {
		cli, srv := newPipeConn()
		defer cli.Close()
		defer srv.Close()

		go func() {
			_ = writeClientFrame(cli, false, 0, opText, true, make([]byte, maxFrameLen-10))
			_ = writeClientFrame(cli, true, 0, opCont, true, make([]byte, 20))
		}()
		if _, err := srv.ReadText(); err == nil || !strings.Contains(err.Error(), "too large") {
			t.Fatalf("expected too large error, got %v", err)
		}
	})
}

func TestCloseLifecycleReadDeadlineAndWriteError(t *testing.T) {
	// 1. Peer opClose echoes 2-byte status code, sets c.closed=true, and stops subsequent WriteText
	cli, srvPipe := net.Pipe()
	srv := &Conn{conn: srvPipe, br: bufio.NewReader(srvPipe), readTimeout: 2 * time.Second}

	closePayload := []byte{0x03, 0xE8, 'b', 'y', 'e'} // 1000
	var readFrameErr error
	var echoedCode uint16
	var wg sync.WaitGroup
	wg.Add(1)
	go func() {
		defer wg.Done()
		_ = writeClientFrame(cli, true, 0, opClose, true, closePayload)
		br := bufio.NewReader(cli)
		_, op, p, err := readServerFrame(br)
		readFrameErr = err
		if err == nil && op == opClose && len(p) >= 2 {
			echoedCode = binary.BigEndian.Uint16(p[:2])
		}
	}()

	_, err := srv.ReadText()
	wg.Wait()
	if !errors.Is(err, io.EOF) {
		t.Fatalf("expected io.EOF on peer close, got %v", err)
	}
	if readFrameErr != nil || echoedCode != 1000 {
		t.Fatalf("expected echoed close code 1000, got code=%d err=%v", echoedCode, readFrameErr)
	}
	if wErr := srv.WriteText("after-close"); !errors.Is(wErr, net.ErrClosed) {
		t.Fatalf("expected net.ErrClosed after peer opClose, got %v", wErr)
	}
	_ = cli.Close()

	// 2. Read deadline reaps half-open idle connection
	cli2, srvPipe2 := net.Pipe()
	defer cli2.Close()
	srv2 := &Conn{conn: srvPipe2, br: bufio.NewReader(srvPipe2), readTimeout: 40 * time.Millisecond}
	defer srv2.Close()
	if _, err := srv2.ReadText(); err == nil {
		t.Fatal("expected read deadline timeout on idle pipe")
	}

	// 3. Write error marks Conn closed cleanly
	cli3, srvPipe3 := net.Pipe()
	srv3 := &Conn{conn: srvPipe3, br: bufio.NewReader(srvPipe3), readTimeout: time.Second}
	_ = cli3.Close()
	if err := srv3.WriteText("boom"); err == nil {
		t.Fatal("expected write error on closed peer")
	}
	if err := srv3.WriteText("second"); !errors.Is(err, net.ErrClosed) {
		t.Fatalf("expected net.ErrClosed after write failure, got %v", err)
	}
}

func TestCloseWithReasonUTF8Truncation(t *testing.T) {
	cli, srvPipe := net.Pipe()
	srv := &Conn{conn: srvPipe, br: bufio.NewReader(srvPipe), readTimeout: time.Second}

	gotCh := make(chan []byte, 1)
	go func() {
		br := bufio.NewReader(cli)
		_, _, p, err := readServerFrame(br)
		if err == nil {
			gotCh <- p
		} else {
			gotCh <- nil
		}
		_ = cli.Close()
	}()

	// 50 Chinese characters = 150 UTF-8 bytes -> must truncate cleanly on 3-byte rune boundary (<= 123 bytes)
	_ = srv.CloseWithReason(4001, strings.Repeat("中", 50))
	payload := <-gotCh
	if len(payload) < 2 || len(payload) > 125 {
		t.Fatalf("expected close payload length in [2,125], got %d", len(payload))
	}
	if !utf8.Valid(payload[2:]) {
		t.Fatalf("CloseWithReason produced invalid UTF-8 bytes: %x", payload[2:])
	}
}
