package main

import (
	"net/http"
	"strings"
	"testing"
	"time"
)

func TestNewHTTPServerTimeoutsAndRunValidation(t *testing.T) {
	srv := newHTTPServer("127.0.0.1:0", http.NewServeMux())
	if srv.ReadHeaderTimeout != 10*time.Second {
		t.Fatalf("expected ReadHeaderTimeout=10s, got %v", srv.ReadHeaderTimeout)
	}
	if srv.IdleTimeout != 120*time.Second {
		t.Fatalf("expected IdleTimeout=120s, got %v", srv.IdleTimeout)
	}

	if err := run("", t.TempDir()); err == nil || !strings.Contains(err.Error(), "-addr") {
		t.Fatalf("expected empty addr error, got %v", err)
	}
	if err := run("127.0.0.1:0", "   "); err == nil || !strings.Contains(err.Error(), "-data") {
		t.Fatalf("expected empty dataDir error, got %v", err)
	}
}
