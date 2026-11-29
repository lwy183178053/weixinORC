package main

import (
	_ "embed"
	"flag"
	"fmt"
	"log"
	"net/http"
	"path/filepath"
	"strings"
)

//go:embed web/index.html
var webIndexHTML []byte

type App struct {
	addr  string
	store *Store
}

func (app *App) requestBaseURL(r *http.Request) string {
	scheme := "http"
	if r.TLS != nil || strings.EqualFold(r.Header.Get("X-Forwarded-Proto"), "https") {
		scheme = "https"
	}
	host := r.Host
	if host == "" {
		host = "127.0.0.1" + app.addr
		if !strings.HasPrefix(app.addr, ":") {
			host = app.addr
		}
	}
	return scheme + "://" + host
}

func withCORS(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Access-Control-Allow-Origin", "*")
		w.Header().Set("Access-Control-Allow-Headers", "Content-Type, Authorization")
		w.Header().Set("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
		if r.Method == http.MethodOptions {
			w.WriteHeader(http.StatusNoContent)
			return
		}
		next.ServeHTTP(w, r)
	})
}

func main() {
	addr := flag.String("addr", "127.0.0.1:18080", "HTTP/WS listen address")
	dataDir := flag.String("data", "data", "Persistence directory for licenses and uploaded media")
	flag.Parse()

	absData, err := filepath.Abs(*dataDir)
	if err != nil {
		log.Fatalf("resolve data dir failed: %v", err)
	}
	store, err := NewStore(absData)
	if err != nil {
		log.Fatalf("init store failed: %v", err)
	}

	app := &App{
		addr:  *addr,
		store: store,
	}

	mux := http.NewServeMux()

	// Embedded Sidebar Web Console
	mux.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/" && r.URL.Path != "/index.html" {
			http.NotFound(w, r)
			return
		}
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		_, _ = w.Write(webIndexHTML)
	})

	// Connector Protocol Endpoints (Client -> Mock IM Server)
	mux.HandleFunc("/api/v1/license/org/verify", app.handleOrgVerify)
	mux.HandleFunc("/api/v1/license/status", app.handleLicenseStatus)
	mux.HandleFunc("/api/v1/license/bind", app.handleLicenseBind)
	mux.HandleFunc("/platform/ws", app.handlePlatformWS)
	mux.HandleFunc("/files/upload", app.handleFileUpload)
	mux.HandleFunc("/files/", app.handleFileServe)
	mux.HandleFunc("/health", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, http.StatusOK, map[string]any{"ok": true, "service": "zhimei-mock-im-server"})
	})

	// Admin Web Console Endpoints
	mux.HandleFunc("/admin/api/overview", app.handleAdminOverview)
	mux.HandleFunc("/admin/api/orgs", app.handleAdminCreateOrg)
	mux.HandleFunc("/admin/api/orgs/toggle", app.handleAdminToggleOrg)
	mux.HandleFunc("/admin/api/orgs/delete", app.handleAdminDeleteOrg)
	mux.HandleFunc("/admin/api/licenses", app.handleAdminCreateLicense)
	mux.HandleFunc("/admin/api/licenses/action", app.handleAdminLicenseAction)
	mux.HandleFunc("/admin/api/send", app.handleAdminSendDownlink)
	mux.HandleFunc("/admin/api/command", app.handleAdminCommand)
	mux.HandleFunc("/admin/api/generate-sample", app.handleAdminGenerateSample)
	mux.HandleFunc("/admin/api/clear-logs", app.handleAdminClearLogs)

	fmt.Println("============================================================")
	fmt.Println("  智美 IM 模拟服务端（独立 Go 版）已启动")
	fmt.Printf("  Web 控制台 : http://%s/\n", *addr)
	fmt.Printf("  WS  接入点 : ws://%s/platform/ws\n", *addr)
	fmt.Printf("  文件上传   : http://%s/files/upload\n", *addr)
	fmt.Printf("  数据目录   : %s\n", absData)
	fmt.Println("============================================================")

	if err := http.ListenAndServe(*addr, withCORS(mux)); err != nil {
		log.Fatalf("server failed: %v", err)
	}
}
