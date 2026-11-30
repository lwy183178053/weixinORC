@echo off
chcp 65001 >nul
setlocal EnableExtensions

title 智美 IM 与 Agent 模拟服务端 (Go)

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "SERVER_DIR=%ROOT%\Server"
set "SERVER_BIN_DIR=%SERVER_DIR%\bin"
set "SERVER_EXE=%SERVER_BIN_DIR%\zhimei-mock-im.exe"
set "SERVER_DATA=%SERVER_DIR%\data"

echo ============================================================
echo   智美 IM ^& Agent 模拟服务端 - 一键编译并启动
echo   控制台地址 : http://127.0.0.1:18080/
echo   默认机构   : 智美测试机构 (ORG_ZHIMEI_TEST_2026)
echo   默认测试证 : 个微 LIC_WX_DEMO_0001 ^| 企微 LIC_WC_DEMO_0002
echo ============================================================
echo.

if not exist "%SERVER_DIR%\go.mod" (
    echo [错误] 未找到服务端目录: %SERVER_DIR%
    pause
    exit /b 1
)

if not exist "%SERVER_BIN_DIR%" mkdir "%SERVER_BIN_DIR%"

where go >nul 2>&1
if errorlevel 1 (
    if exist "%SERVER_EXE%" (
        echo [提示] 未检测到 Go 工具链，将直接启动已编译的服务端程序...
        goto :launch_server
    )
    echo [错误] 未检测到 Go 工具链，且尚未编译 %SERVER_EXE%，请先安装 Go 1.22+。
    pause
    exit /b 1
)

tasklist /FI "IMAGENAME eq zhimei-mock-im.exe" 2>nul | find /I "zhimei-mock-im.exe" >nul
if not errorlevel 1 (
    echo [提示] 检测到旧的模拟服务端进程正在运行，正在关闭以重新编译...
    taskkill /F /IM zhimei-mock-im.exe >nul 2>&1
    timeout /t 1 /nobreak >nul
)

echo [1/2] 正在全核编译 Go 模拟服务端 (Server\bin\zhimei-mock-im.exe)...
pushd "%SERVER_DIR%"
go build -p %NUMBER_OF_PROCESSORS% -o "%SERVER_EXE%" ./cmd/server
set "BUILD_RC=%ERRORLEVEL%"
popd
if not "%BUILD_RC%"=="0" (
    echo.
    echo [错误] Go 服务端编译失败，请检查上方日志。
    if /i not "%~1"=="--build-only" pause
    exit /b 1
)
echo [完成] 已生成唯一服务端程序: %SERVER_EXE%
echo.

if /i "%~1"=="--build-only" (
    echo [OK] 仅编译模式完成。
    exit /b 0
)

:launch_server
echo [2/2] 正在启动服务端并打开浏览器控制台...
echo       关闭本窗口即可停止模拟服务端。
echo.
start "" "http://127.0.0.1:18080/"
"%SERVER_EXE%" -addr 127.0.0.1:18080 -data "%SERVER_DATA%"
pause
exit /b 0
