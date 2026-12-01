package main

import (
	"flag"
	"fmt"
	"log"
	"net/http"
	"path/filepath"

	"zhimei-mock-im-server/internal/server"
	"zhimei-mock-im-server/internal/store"
)

func main() {
	addr := flag.String("addr", "127.0.0.1:18080", "HTTP/WS listen address")
	dataDir := flag.String("data", "data", "Persistence directory for licenses, Agent config, and uploaded media")
	flag.Parse()

	absData, err := filepath.Abs(*dataDir)
	if err != nil {
		log.Fatalf("resolve data dir failed: %v", err)
	}
	st, err := store.New(absData)
	if err != nil {
		log.Fatalf("init store failed: %v", err)
	}

	app := server.New(*addr, st)
	defer app.Close()

	fmt.Println("============================================================")
	fmt.Println("  智美 IM & Agent 模拟服务端（Go / internal 架构）已启动")
	fmt.Printf("  Web 控制台  : http://%s/\n", *addr)
	fmt.Printf("  WS  接入点  : ws://%s/platform/ws\n", *addr)
	fmt.Printf("  文件上传    : http://%s/files/upload\n", *addr)
	fmt.Printf("  数据目录    : %s\n", absData)
	fmt.Printf("  默认测试机构: %s (%s)\n", store.DefaultOrgName, store.DefaultOrgLicense)
	fmt.Printf("  默认测试证  : 个微 %s | 企微 %s\n", store.DefaultWeChatLicense, store.DefaultWeComLicense)
	fmt.Println("============================================================")

	if err := http.ListenAndServe(*addr, app.Handler()); err != nil {
		log.Fatalf("server failed: %v", err)
	}
}
