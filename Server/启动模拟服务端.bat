@echo off
chcp 65001 >nul
setlocal EnableExtensions

title 智美 IM 模拟服务端 (Go)
cd /d "%~dp0"

where go >nul 2>&1
if errorlevel 1 (
    echo [错误] 未检测到 Go 工具链，请先安装 Go 1.22+。
    pause
    exit /b 1
)

echo [1/2] 正在编译独立 Go 模拟服务端...
go build -o zhimei-mock-im-server.exe .
if errorlevel 1 (
    echo [错误] Go 服务端编译失败。
    pause
    exit /b 1
)

echo [2/2] 正在启动智美 IM 模拟服务端（默认 http://127.0.0.1:18080）...
start "" "http://127.0.0.1:18080/"
zhimei-mock-im-server.exe -addr 127.0.0.1:18080 -data data
pause
