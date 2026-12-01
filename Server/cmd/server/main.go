package main

import (
	"context"
	"errors"
	"flag"
	"fmt"
	"log"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"strings"
	"syscall"
	"time"

	"zhimei-mock-im-server/internal/server"
	"zhimei-mock-im-server/internal/store"
)

func newHTTPServer(addr string, handler http.Handler) *http.Server {
	return &http.Server{
		Addr:              addr,
		Handler:           handler,
		ReadHeaderTimeout: 10 * time.Second,
		IdleTimeout:       120 * time.Second,
	}
}

func run(addr, dataDir string) error {
	listenAddr := strings.TrimSpace(addr)
	if listenAddr == "" {
		return errors.New("listen address (-addr) cannot be empty")
	}
	dir := strings.TrimSpace(dataDir)
	if dir == "" {
		return errors.New("data directory (-data) cannot be empty")
	}

	absData, err := filepath.Abs(dir)
	if err != nil {
		return fmt.Errorf("resolve data dir failed: %w", err)
	}
	st, err := store.New(absData)
	if err != nil {
		return fmt.Errorf("init store failed: %w", err)
	}

	app := server.New(listenAddr, st)
	defer app.Close()

	fmt.Println("============================================================")
	fmt.Println("  智美 IM & Agent 模拟服务端（Go / internal 架构）已启动")
	fmt.Printf("  Web 控制台  : http://%s/\n", listenAddr)
	fmt.Printf("  WS  接入点  : ws://%s/platform/ws\n", listenAddr)
	fmt.Printf("  文件上传    : http://%s/files/upload\n", listenAddr)
	fmt.Printf("  数据目录    : %s\n", absData)
	fmt.Printf("  默认测试机构: %s (%s)\n", store.DefaultOrgName, store.DefaultOrgLicense)
	fmt.Printf("  默认测试证  : 个微 %s | 企微 %s\n", store.DefaultWeChatLicense, store.DefaultWeComLicense)
	fmt.Println("============================================================")

	srv := newHTTPServer(listenAddr, app.Handler())
	errCh := make(chan error, 1)
	go func() {
		errCh <- srv.ListenAndServe()
	}()

	sigCtx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	select {
	case err := <-errCh:
		if err != nil && !errors.Is(err, http.ErrServerClosed) {
			return fmt.Errorf("server failed: %w", err)
		}
		return nil
	case <-sigCtx.Done():
		shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		_ = srv.Shutdown(shutdownCtx)
		if err := <-errCh; err != nil && !errors.Is(err, http.ErrServerClosed) {
			return fmt.Errorf("server shutdown error: %w", err)
		}
		return nil
	}
}

func main() {
	addr := flag.String("addr", "127.0.0.1:18080", "HTTP/WS listen address")
	dataDir := flag.String("data", "data", "Persistence directory for licenses, Agent config, and uploaded media")
	flag.Parse()

	if err := run(*addr, *dataDir); err != nil {
		log.Printf("%v", err)
		os.Exit(1)
	}
}
