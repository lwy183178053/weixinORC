@echo off
chcp 65001 >nul
setlocal EnableExtensions

title 智美工作台 - 本地开发启动

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "CSPROJ=%ROOT%\Client\Client.csproj"
set "BUILD_INI=%ROOT%\build_config.ini"
set "PRINT_CFG_PS=%ROOT%\scripts\print_build_config.ps1"
set "CHECK_REBUILD_PS=%ROOT%\scripts\check_client_rebuild.ps1"
set "CLIENT_DIR=%ROOT%\Client\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64"
set "CLIENT_EXE=%CLIENT_DIR%\Client.exe"

if not exist "%BUILD_INI%" (
    echo [错误] 未找到编译期配置文件: %BUILD_INI%
    echo        请在根目录创建 build_config.ini 并配置机构 License 与服务端地址。
    pause
    exit /b 1
)

echo ============================================================
echo   智美工作台 - 本地开发一键启动
echo   配置文件   : %BUILD_INI%
powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%PRINT_CFG_PS%" -IniPath "%BUILD_INI%" -Prefix "  [机构配置]"
if errorlevel 1 (
    pause
    exit /b 1
)
echo ============================================================
echo.

set "NEED_BUILD=0"
if /i "%~1"=="--rebuild" set "NEED_BUILD=1"
if /i "%~1"=="--build-only" set "NEED_BUILD=1"

if "%NEED_BUILD%"=="0" (
    powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%CHECK_REBUILD_PS%" -RootDir "%ROOT%" -ClientExe "%CLIENT_EXE%"
    if errorlevel 2 (
        echo [提示] 检测到客户端代码或 build_config.ini 已更新，正在自动编译...
        set "NEED_BUILD=1"
    )
)

if "%NEED_BUILD%"=="1" (
    if not exist "%CSPROJ%" (
        echo [错误] 未找到客户端项目文件: %CSPROJ%
        pause
        exit /b 1
    )

    where dotnet >nul 2>&1
    if errorlevel 1 (
        echo [错误] 未在 PATH 中找到 dotnet SDK，请先安装 .NET 10 SDK。
        pause
        exit /b 1
    )

    echo [INFO] 正在编译 WinUI 3 客户端 ^(Debug / x64^)...
    dotnet build "%CSPROJ%" -c Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64 -v minimal
    if errorlevel 1 (
        echo.
        echo [错误] 客户端编译失败，请检查上方日志。
        if /i not "%~1"=="--build-only" pause
        exit /b 1
    )
)

if not exist "%CLIENT_EXE%" (
    echo [错误] 编译后未找到可执行文件: %CLIENT_EXE%
    if /i not "%~1"=="--build-only" pause
    exit /b 1
)

if /i "%~1"=="--build-only" (
    echo [OK] 客户端编译校验通过: %CLIENT_EXE%
    exit /b 0
)

echo [OK] 正在启动智美工作台客户端...
echo      (请确保已先双击根目录「启动模拟服务端.bat」以通过启动机构认证)
start "" /D "%CLIENT_DIR%" "%CLIENT_EXE%"
exit /b 0
