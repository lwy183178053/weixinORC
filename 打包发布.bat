@echo off
chcp 65001 >nul
setlocal EnableExtensions

title 智美工作台 - 单机客户端极速打包 (全核并行)

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"

set "CPU_CORES=%NUMBER_OF_PROCESSORS%"
if "%CPU_CORES%"=="" set "CPU_CORES=8"

set "CLIENT_CSPROJ=%ROOT%\Client\Client.csproj"
set "BUILD_INI=%ROOT%\build_config.ini"
set "LAUNCHER_CS=%ROOT%\scripts\Launcher.cs"
set "APP_ICON=%ROOT%\Client\Assets\AppIcon.ico"
set "FASTPACKER_CSPROJ=%ROOT%\scripts\FastPacker\FastPacker.csproj"
set "FASTPACKER_SRC=%ROOT%\scripts\FastPacker\Program.cs"
if not defined ZHIMEI_OUTPUT_DIR (
    set "OUTPUT_DIR=%ROOT%\output"
) else (
    set "OUTPUT_DIR=%ZHIMEI_OUTPUT_DIR%"
)
set "TOOLS_DIR=%OUTPUT_DIR%\_tools"
set "FASTPACKER_DIR=%TOOLS_DIR%\FastPacker"
set "FASTPACKER_EXE=%FASTPACKER_DIR%\FastPacker.exe"
set "RESTORE_STAMP=%TOOLS_DIR%\client.restore.stamp"
set "SC_STAMP=%TOOLS_DIR%\release_selfcontained.stamp"
set "ASSETS_JSON=%ROOT%\Client\obj\project.assets.json"
set "RELEASE_CLIENT_DLL=%ROOT%\Client\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\Client.dll"
set "OUT_CLIENT=%OUTPUT_DIR%\client"
set "STAGE_ROOT=%OUTPUT_DIR%\_client_stage"
set "STAGE_APP=%STAGE_ROOT%\app"
set "OUT_ZIP=%OUTPUT_DIR%\智美工作台-单机版.zip"
set "ZIP_ROOT=智美工作台"

set "NO_PAUSE=0"
set "FORCE_REBUILD=0"
set "NO_ZIP=0"
for %%A in (%*) do (
    if /i "%%~A"=="--no-pause" set "NO_PAUSE=1"
    if /i "%%~A"=="--rebuild" set "FORCE_REBUILD=1"
    if /i "%%~A"=="--no-zip" set "NO_ZIP=1"
)

echo ============================================================
echo   智美工作台 - 单机客户端一键极速打包（全核 %CPU_CORES% 线程并行）
echo   配置文件: %BUILD_INI%
echo   输出目录: %OUTPUT_DIR%
echo     - 启动入口: %OUT_CLIENT%\智美工作台.exe
echo     - 运行目录: %OUT_CLIENT%\app\
echo     - 压缩包  : %OUT_ZIP%
echo ============================================================
echo.

if not exist "%BUILD_INI%" (
    echo [错误] 未找到编译期配置文件: %BUILD_INI%
    echo        请先配置机构 License 与服务端地址后再打包。
    goto :fail
)

if not exist "%CLIENT_CSPROJ%" (
    echo [错误] 未找到客户端项目文件: %CLIENT_CSPROJ%
    goto :fail
)

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [错误] 未在 PATH 中找到 dotnet SDK，请先安装 .NET 10 SDK。
    goto :fail
)

if not exist "%TOOLS_DIR%" mkdir "%TOOLS_DIR%"

REM 确保全核并行打包助手已编译并缓存（仅首次或源码变更时编译，耗时 ~1.5s）
if not exist "%FASTPACKER_EXE%" goto :build_fastpacker
"%FASTPACKER_EXE%" print-config "%BUILD_INI%" "  [编译注入]" "%FASTPACKER_SRC%"
set "CFG_RC=%ERRORLEVEL%"
if "%CFG_RC%"=="99" goto :build_fastpacker
if not "%CFG_RC%"=="0" goto :fail
goto :fastpacker_ready

:build_fastpacker
if exist "%FASTPACKER_CSPROJ%" goto :compile_fastpacker
if exist "%ROOT%\scripts\FastPacker\FastPacker.exe" set "PREBUILT_FP_DIR=%ROOT%\scripts\FastPacker" & goto :copy_prebuilt_fastpacker
if exist "%ROOT%\scripts\FastPacker\FastPacker.dll" set "PREBUILT_FP_DIR=%ROOT%\scripts\FastPacker" & goto :copy_prebuilt_fastpacker
if exist "%ROOT%\tools\FastPacker\FastPacker.exe" set "PREBUILT_FP_DIR=%ROOT%\tools\FastPacker" & goto :copy_prebuilt_fastpacker
if exist "%ROOT%\tools\FastPacker\FastPacker.dll" set "PREBUILT_FP_DIR=%ROOT%\tools\FastPacker" & goto :copy_prebuilt_fastpacker
echo [错误] 未找到并行打包助手项目文件或预编译程序: %FASTPACKER_CSPROJ%
goto :fail

:copy_prebuilt_fastpacker
if not exist "%FASTPACKER_DIR%" mkdir "%FASTPACKER_DIR%"
copy /Y "%PREBUILT_FP_DIR%\FastPacker.*" "%FASTPACKER_DIR%\" >nul
if not "%ERRORLEVEL%"=="0" goto :fail
if not exist "%FASTPACKER_EXE%" (
    echo [错误] 预编译并行打包助手缺少可执行文件: %FASTPACKER_EXE%
    goto :fail
)
"%FASTPACKER_EXE%" print-config "%BUILD_INI%" "  [编译注入]"
if not "%ERRORLEVEL%"=="0" goto :fail
goto :fastpacker_ready

:compile_fastpacker
echo [准备] 正在编译缓存并行打包助手 FastPacker ^(仅首次或源码更新时执行^)...
dotnet build "%FASTPACKER_CSPROJ%" -c Release -m:%CPU_CORES% -o "%FASTPACKER_DIR%" -v quiet
if not "%ERRORLEVEL%"=="0" (
    echo [错误] 编译并行打包助手失败。
    goto :fail
)
"%FASTPACKER_EXE%" print-config "%BUILD_INI%" "  [编译注入]"
if not "%ERRORLEVEL%"=="0" goto :fail

:fastpacker_ready
echo.

tasklist /FI "IMAGENAME eq Client.exe" 2>nul | find /I "Client.exe" >nul
if not errorlevel 1 (
    echo [提示] 检测到 Client.exe 正在运行，若占用 output\client 将导致覆盖失败。
    echo.
)

REM 自动探测 Visual Studio 64位 MSBuild.exe（进程内 XamlCompiler + 节点复用，更快；未安装 VS 时自动回退 dotnet）
set "VS_MSBUILD="
for /f "usebackq delims=" %%I in (`"%FASTPACKER_EXE%" find-msbuild`) do (
    if exist "%%I" set "VS_MSBUILD=%%I"
)

REM 极速检测是否需要 Restore 或重新编译
set "NEED_RESTORE=0"
set "NEED_BUILD=1"
"%FASTPACKER_EXE%" check-status "%ROOT%" "%RELEASE_CLIENT_DLL%" "%ASSETS_JSON%" "%RESTORE_STAMP%" "%SC_STAMP%"
set "STATUS_RC=%ERRORLEVEL%"
if "%STATUS_RC%"=="2" (
    set "NEED_RESTORE=1"
    set "NEED_BUILD=1"
) else if "%STATUS_RC%"=="1" (
    set "NEED_RESTORE=0"
    set "NEED_BUILD=1"
) else if "%STATUS_RC%"=="0" (
    set "NEED_RESTORE=0"
    set "NEED_BUILD=0"
) else (
    echo [错误] 检测编译状态失败 ^(FastPacker check-status exit=%STATUS_RC%^)。
    goto :fail
)
if "%FORCE_REBUILD%"=="1" set "NEED_BUILD=1"

if "%NEED_RESTORE%"=="1" (
    echo [0/3] 检测到依赖项更新，正在并行还原 NuGet 包...
    dotnet restore "%CLIENT_CSPROJ%" -r win-x64 -v minimal
    if errorlevel 1 (
        echo [错误] NuGet 依赖还原失败。
        goto :fail
    )
    echo ok>"%RESTORE_STAMP%"
)

if exist "%STAGE_ROOT%" rmdir /s /q "%STAGE_ROOT%"
mkdir "%STAGE_APP%"

if "%NEED_BUILD%"=="1" (
    if exist "%SC_STAMP%" del /f /q "%SC_STAMP%" >nul 2>&1
    if exist "%ROOT%\Client\obj\x64\Release" rmdir /s /q "%ROOT%\Client\obj\x64\Release"
    if exist "%ROOT%\Client\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\Client.pri" del /f /q "%ROOT%\Client\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\Client.pri" >nul 2>&1
    if exist "%ROOT%\Client\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\publish\Client.pri" del /f /q "%ROOT%\Client\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\publish\Client.pri" >nul 2>&1
)

if "%NEED_BUILD%"=="0" (
    echo [1/3] 检测到源码与机构配置均未变动，启用极速免编译发布 ^(NoBuild / %CPU_CORES% 核^)...
) else if defined VS_MSBUILD (
    echo [1/3] 正在调用 VS MSBuild 全核编译发布 WinUI 3 客户端 ^(Release / x64 / %CPU_CORES% 核^)...
) else (
    echo [1/3] 正在调用 dotnet 全核编译发布 WinUI 3 客户端 ^(Release / x64 / %CPU_CORES% 核^)...
)

if defined VS_MSBUILD (
    if "%NEED_BUILD%"=="0" (
        "%VS_MSBUILD%" "%CLIENT_CSPROJ%" /t:Publish /m:%CPU_CORES% /nr:true /p:NoBuild=true /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=true /p:WindowsAppSDKSelfContained=true /p:PublishTrimmed=false /p:PublishReadyToRun=false /p:DebugType=None /p:DebugSymbols=false /p:BuildInParallel=true /p:UseSharedCompilation=true /p:PublishDir="%STAGE_APP%\\" /v:minimal /nologo
    ) else (
        "%VS_MSBUILD%" "%CLIENT_CSPROJ%" /t:Publish /m:%CPU_CORES% /nr:true /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=true /p:WindowsAppSDKSelfContained=true /p:PublishTrimmed=false /p:PublishReadyToRun=false /p:DebugType=None /p:DebugSymbols=false /p:RunAnalyzers=false /p:CsWinRTAotOptimizerEnabled=false /p:BuildInParallel=true /p:UseSharedCompilation=true /p:PublishDir="%STAGE_APP%\\" /v:minimal /nologo
    )
) else (
    if "%NEED_BUILD%"=="0" (
        dotnet publish "%CLIENT_CSPROJ%" -c Release -p:Platform=x64 -r win-x64 --no-build --self-contained true -p:WindowsAppSDKSelfContained=true -p:PublishTrimmed=false -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false -m:%CPU_CORES% -p:BuildInParallel=true -o "%STAGE_APP%" -v minimal
    ) else (
        dotnet publish "%CLIENT_CSPROJ%" -c Release -p:Platform=x64 -r win-x64 --no-restore --self-contained true -p:WindowsAppSDKSelfContained=true -p:PublishTrimmed=false -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false -p:RunAnalyzers=false -p:CsWinRTAotOptimizerEnabled=false -m:%CPU_CORES% -p:BuildInParallel=true -p:UseSharedCompilation=true -o "%STAGE_APP%" -v minimal
    )
)

if errorlevel 1 (
    echo [错误] 客户端发布失败，请检查上方编译日志。
    if exist "%STAGE_ROOT%" rmdir /s /q "%STAGE_ROOT%"
    goto :fail
)

if "%NEED_BUILD%"=="1" echo ok>"%SC_STAMP%"

echo [2/3] 正在精简产物、附带运行库、复用启动器并全核并行压缩...
set "PACK_EXTRA="
if "%NO_ZIP%"=="1" set "PACK_EXTRA=--no-zip"

"%FASTPACKER_EXE%" pack ^
    --stage-root "%STAGE_ROOT%" ^
    --out-client "%OUT_CLIENT%" ^
    --out-zip "%OUT_ZIP%" ^
    --zip-root "%ZIP_ROOT%" ^
    --launcher-cs "%LAUNCHER_CS%" ^
    --app-icon "%APP_ICON%" ^
    --tools-cache "%TOOLS_DIR%" ^
    %PACK_EXTRA%

if not "%ERRORLEVEL%"=="0" (
    if exist "%STAGE_ROOT%" rmdir /s /q "%STAGE_ROOT%"
    goto :fail
)

echo.
echo ============================================================
echo   打包成功（根目录清爽整洁，依赖已收纳至 app\）！
echo   启动入口: %OUT_CLIENT%\智美工作台.exe
echo   程序目录: %OUT_CLIENT%\app\Client.exe
if "%NO_ZIP%"=="0" echo   压缩包  : %OUT_ZIP%
echo ============================================================
echo.
if "%NO_PAUSE%"=="0" pause
exit /b 0

:fail
if "%NO_PAUSE%"=="0" pause
exit /b 1
