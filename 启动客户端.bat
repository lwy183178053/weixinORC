@echo off
chcp 65001 >nul
setlocal EnableExtensions

title 智美工作台 - 本地开发启动 (全核加速)

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"

set "CPU_CORES=%NUMBER_OF_PROCESSORS%"
if "%CPU_CORES%"=="" set "CPU_CORES=8"

set "CSPROJ=%ROOT%\Client\Client.csproj"
set "BUILD_INI=%ROOT%\build_config.ini"
set "FASTPACKER_CSPROJ=%ROOT%\scripts\FastPacker\FastPacker.csproj"
set "FASTPACKER_SRC=%ROOT%\scripts\FastPacker\Program.cs"
set "TOOLS_DIR=%ROOT%\output\_tools"
set "FASTPACKER_DIR=%TOOLS_DIR%\FastPacker"
set "FASTPACKER_EXE=%FASTPACKER_DIR%\FastPacker.exe"
set "RESTORE_STAMP=%TOOLS_DIR%\client.restore.stamp"
set "ASSETS_JSON=%ROOT%\Client\obj\project.assets.json"
set "CLIENT_DIR=%ROOT%\Client\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64"
set "CLIENT_EXE=%CLIENT_DIR%\Client.exe"

set "FORCE_REBUILD=0"
set "BUILD_ONLY=0"
for %%A in (%*) do (
    if /i "%%~A"=="--rebuild" set "FORCE_REBUILD=1"
    if /i "%%~A"=="--build-only" (
        set "FORCE_REBUILD=1"
        set "BUILD_ONLY=1"
    )
)

if not exist "%BUILD_INI%" (
    echo [错误] 未找到编译期配置文件: %BUILD_INI%
    echo        请在根目录创建 build_config.ini 并配置机构 License 与服务端地址。
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)

if not exist "%TOOLS_DIR%" mkdir "%TOOLS_DIR%"

REM 使用极速原生助手读取配置和检测增量（无 PowerShell 冷启动开销）
if not exist "%FASTPACKER_EXE%" goto :build_helper
echo ============================================================
echo   智美工作台 - 本地开发一键启动（全核 %CPU_CORES% 线程加速）
echo   配置文件   : %BUILD_INI%
"%FASTPACKER_EXE%" print-config "%BUILD_INI%" "  [机构配置]" "%FASTPACKER_SRC%"
set "CFG_RC=%ERRORLEVEL%"
if "%CFG_RC%"=="99" goto :build_helper
if not "%CFG_RC%"=="0" (
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)
echo ============================================================
echo.
goto :helper_ready

:build_helper
where dotnet >nul 2>&1
if errorlevel 1 (
    echo [错误] 未在 PATH 中找到 dotnet SDK，请先安装 .NET 10 SDK。
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)
dotnet build "%FASTPACKER_CSPROJ%" -c Release -m:%CPU_CORES% -o "%FASTPACKER_DIR%" -v quiet
if errorlevel 1 (
    echo [错误] 编译本地构建助手失败。
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)
echo ============================================================
echo   智美工作台 - 本地开发一键启动（全核 %CPU_CORES% 线程加速）
echo   配置文件   : %BUILD_INI%
"%FASTPACKER_EXE%" print-config "%BUILD_INI%" "  [机构配置]"
if errorlevel 1 (
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)
echo ============================================================
echo.

:helper_ready
set "NEED_RESTORE=0"
set "NEED_BUILD=0"
"%FASTPACKER_EXE%" check-status "%ROOT%" "%CLIENT_EXE%" "%ASSETS_JSON%" "%RESTORE_STAMP%"
set "STATUS_RC=%ERRORLEVEL%"
if "%STATUS_RC%"=="2" (
    set "NEED_RESTORE=1"
    set "NEED_BUILD=1"
    echo [提示] 检测到项目依赖或源码已更新，正在全核自动还原并编译...
) else if "%STATUS_RC%"=="1" (
    set "NEED_RESTORE=0"
    set "NEED_BUILD=1"
    echo [提示] 检测到客户端代码或 build_config.ini 已更新，正在全核自动编译...
)
if "%FORCE_REBUILD%"=="1" set "NEED_BUILD=1"

if "%NEED_BUILD%"=="0" goto :after_build

if not exist "%CSPROJ%" (
    echo [错误] 未找到客户端项目文件: %CSPROJ%
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [错误] 未在 PATH 中找到 dotnet SDK，请先安装 .NET 10 SDK。
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)

if "%NEED_RESTORE%"=="1" (
    dotnet restore "%CSPROJ%" -r win-x64 -v minimal
    if errorlevel 1 (
        echo [错误] NuGet 依赖还原失败。
        if "%BUILD_ONLY%"=="0" pause
        exit /b 1
    )
    echo ok>"%RESTORE_STAMP%"
)

set "VS_MSBUILD="
for /f "usebackq delims=" %%I in (`"%FASTPACKER_EXE%" find-msbuild`) do (
    if exist "%%I" set "VS_MSBUILD=%%I"
)

if defined VS_MSBUILD (
    echo [INFO] 正在调用 VS MSBuild 全核编译 WinUI 3 客户端 ^(Debug / x64 / %CPU_CORES% 核^)...
    "%VS_MSBUILD%" "%CSPROJ%" /t:Build /m:%CPU_CORES% /nr:true /p:Configuration=Debug /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:RunAnalyzers=false /p:CsWinRTAotOptimizerEnabled=false /p:BuildInParallel=true /p:UseSharedCompilation=true /v:minimal /nologo
) else (
    echo [INFO] 正在调用 dotnet 全核编译 WinUI 3 客户端 ^(Debug / x64 / %CPU_CORES% 核^)...
    dotnet build "%CSPROJ%" -c Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64 --no-restore -m:%CPU_CORES% -p:RunAnalyzers=false -p:CsWinRTAotOptimizerEnabled=false -p:BuildInParallel=true -p:UseSharedCompilation=true -v minimal
)

if errorlevel 1 (
    echo.
    echo [错误] 客户端编译失败，请检查上方日志。
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)

:after_build

if not exist "%CLIENT_EXE%" (
    echo [错误] 编译后未找到可执行文件: %CLIENT_EXE%
    if "%BUILD_ONLY%"=="0" pause
    exit /b 1
)

if "%BUILD_ONLY%"=="1" (
    echo [OK] 客户端编译校验通过: %CLIENT_EXE%
    exit /b 0
)

echo [OK] 正在启动智美工作台客户端...
echo      (请确保已先双击根目录「启动模拟服务端.bat」以通过启动机构认证)
start "" /D "%CLIENT_DIR%" "%CLIENT_EXE%"
exit /b 0
