@echo off
chcp 65001 >nul
setlocal EnableExtensions

title 智美工作台 - 单机免后端版一键打包 (智美工作台.exe)

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"

set "CLIENT_CSPROJ=%ROOT%\Client\Client.csproj"
set "BUILD_INI=%ROOT%\build_config.ini"
set "LAUNCHER_CS=%ROOT%\scripts\Launcher.cs"
set "APP_ICON=%ROOT%\Client\Assets\AppIcon.ico"
set "CSC_EXE=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "OUTPUT_DIR=%ROOT%\output"
set "OUT_CLIENT=%OUTPUT_DIR%\client"
set "STAGE_ROOT=%OUTPUT_DIR%\_client_stage"
set "STAGE_APP=%STAGE_ROOT%\app"
set "OUT_ZIP=%OUTPUT_DIR%\智美工作台-单机版.zip"
set "OUT_ZIP_TMP=%OUTPUT_DIR%\_release_pack.zip.tmp"
set "ZIP_ROOT=智美工作台"

echo ============================================================
echo   智美工作台 - 单机免后端版一键打包脚本（编译期写入机构授权）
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
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

powershell -NoProfile -NonInteractive -Command "$p = '%BUILD_INI%'; $m = @{}; foreach ($l in [IO.File]::ReadAllLines($p,[Text.Encoding]::UTF8)) { $t=$l.Trim(); if ($t -and -not $t.StartsWith(';') -and -not $t.StartsWith('#') -and -not $t.StartsWith('[') -and $t.Contains('=')) { $i=$t.IndexOf('='); $m[$t.Substring(0,$i).Trim()]=$t.Substring($i+1).Trim() } }; $lic=$m['OrgLicense']; if ([string]::IsNullOrWhiteSpace($lic)) { Write-Host '[错误] build_config.ini 中的 OrgLicense 不能为空！'; exit 1 }; $mask = if ($lic.Length -gt 8) { $lic.Substring(0,4)+'****'+$lic.Substring($lic.Length-4) } else { $lic }; Write-Host ('  [编译注入] 所属机构 : ' + $m['OrgName']); Write-Host ('  [编译注入] 机构授权 : ' + $mask); Write-Host ('  [编译注入] WS 地址  : ' + $m['ImWsUrl']); Write-Host ('  [编译注入] HTTP地址 : ' + $m['ImHttpBaseUrl']); Write-Host ''"
if errorlevel 1 (
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

if not exist "%CLIENT_CSPROJ%" (
    echo [错误] 未找到客户端项目文件: %CLIENT_CSPROJ%
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [错误] 未在 PATH 中找到 dotnet SDK，请先安装 .NET 10 SDK。
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

tasklist /FI "IMAGENAME eq Client.exe" 2>nul | find /I "Client.exe" >nul
if not errorlevel 1 (
    echo [提示] 检测到 Client.exe 正在运行，若占用 output\client 将导致覆盖失败。
    echo.
)

if not exist "%OUTPUT_DIR%" mkdir "%OUTPUT_DIR%"

echo [1/3] 正在发布 WinUI 3 单机客户端至 app\ 子目录 (Release / x64)...
if exist "%STAGE_ROOT%" rmdir /s /q "%STAGE_ROOT%"
mkdir "%STAGE_APP%"

dotnet publish "%CLIENT_CSPROJ%" ^
    -c Release ^
    -p:Platform=x64 ^
    -r win-x64 ^
    --self-contained true ^
    -p:WindowsAppSDKSelfContained=true ^
    -p:PublishTrimmed=false ^
    -p:PublishReadyToRun=false ^
    -p:DebugType=None ^
    -p:DebugSymbols=false ^
    -o "%STAGE_APP%" ^
    -v minimal

if errorlevel 1 (
    echo [错误] 客户端发布失败，请检查上方编译日志。
    if exist "%STAGE_ROOT%" rmdir /s /q "%STAGE_ROOT%"
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

echo [2/3] 正在精简外语语言包、附带运行库并生成根目录启动器...
del /s /q "%STAGE_APP%\*.pdb" >nul 2>&1
del /q "%STAGE_APP%\config.json" >nul 2>&1
del /q "%STAGE_APP%\org_preset.json" >nul 2>&1
del /q "%STAGE_APP%\settings.json" >nul 2>&1

powershell -NoProfile -Command "$appDir = $env:STAGE_APP; $removed = 0; Get-ChildItem -LiteralPath $appDir -Directory | Where-Object { $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $_.Name -notin @('zh-CN','en-US','en-us') } | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue; $removed++ }; Write-Host ('[完成] 已精简冗余外语语言目录: ' + $removed + ' 个（仅保留 zh-CN / en-us）'); $crt = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio','C:\Program Files (x86)\Microsoft Visual Studio' -Recurse -Directory -Filter 'Microsoft.VC*.CRT' -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match '\\x64\\' -and $_.FullName -notmatch 'onecore|spectre' } | Sort-Object FullName -Descending | Select-Object -First 1; if ($crt) { foreach ($f in @('vcruntime140.dll','vcruntime140_1.dll','vcruntime140_threads.dll','msvcp140.dll','msvcp140_1.dll','msvcp140_2.dll','msvcp140_atomic_wait.dll','msvcp140_codecvt_ids.dll')) { $src = Join-Path $crt.FullName $f; if (Test-Path $src) { Copy-Item $src $appDir -Force } }; Write-Host ('[完成] 已附带 App-Local VC++ 运行库: ' + $crt.FullName) }"

if exist "%CSC_EXE%" if exist "%LAUNCHER_CS%" (
    if exist "%APP_ICON%" (
        "%CSC_EXE%" /nologo /target:winexe /platform:x64 /optimize+ /utf8output "/win32icon:%APP_ICON%" "/out:%STAGE_ROOT%\智美工作台.exe" "%LAUNCHER_CS%"
    ) else (
        "%CSC_EXE%" /nologo /target:winexe /platform:x64 /optimize+ /utf8output "/out:%STAGE_ROOT%\智美工作台.exe" "%LAUNCHER_CS%"
    )
    if errorlevel 1 (
        echo [错误] 编译根目录启动器 智美工作台.exe 失败。
        if exist "%STAGE_ROOT%" rmdir /s /q "%STAGE_ROOT%"
        if /i not "%~1"=="--no-pause" pause
        exit /b 1
    )
    echo [完成] 已生成清爽根目录启动器: 智美工作台.exe
) else (
    echo [警告] 未找到 csc.exe 或 Launcher.cs，将跳过根目录启动器生成。
)

powershell -NoProfile -Command "$lines = @('智美员工工作台（单机免后端版）','========================================','1. 双击本目录的「智美工作台.exe」即可直接启动软件（所有运行库与资源已统一收纳在 app 文件夹内，请勿删除或移动 app 目录）。','2. 机构授权已在编译打包阶段内置；首次启动后会自动进入左侧「接口 → 接口服务」，请先登录电脑版个人微信和/或企业微信，再填入对应的个人 License 完成绑定即可使用。','3. 首次启动会自动加载内置虚拟声卡用于个人微信原生语音条发送（不改变电脑原扬声器与麦克风）。'); [System.IO.File]::WriteAllText((Join-Path $env:STAGE_ROOT '使用说明.txt'), ($lines -join [Environment]::NewLine), (New-Object System.Text.UTF8Encoding($false)))"

if exist "%OUT_CLIENT%" (
    rmdir /s /q "%OUT_CLIENT%"
    if exist "%OUT_CLIENT%" (
        echo [错误] 无法清理旧目录 %OUT_CLIENT%，请先关闭正在运行的 Client.exe。
        if exist "%STAGE_ROOT%" rmdir /s /q "%STAGE_ROOT%"
        if /i not "%~1"=="--no-pause" pause
        exit /b 1
    )
)
move /Y "%STAGE_ROOT%" "%OUT_CLIENT%" >nul
if errorlevel 1 (
    echo [错误] 移动客户端发布目录失败。
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

if not exist "%OUT_CLIENT%\app\Client.exe" (
    echo [错误] 未找到发布产物: %OUT_CLIENT%\app\Client.exe
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)
if not exist "%OUT_CLIENT%\app\Client.pri" if not exist "%OUT_CLIENT%\app\resources.pri" (
    echo [错误] 缺少 WinUI 资源索引文件 ^(Client.pri / resources.pri^)。
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)
if not exist "%OUT_CLIENT%\app\Assets\OcrModels\ch_PP-OCRv5_rec_mobile.onnx" (
    echo [错误] 缺少本地 OCR 模型文件。
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

echo.
echo [3/3] 正在生成便携 ZIP 压缩包...
powershell -NoProfile -Command "$ErrorActionPreference = 'Stop'; Add-Type -AssemblyName System.IO.Compression; Add-Type -AssemblyName System.IO.Compression.FileSystem; $clientDir = (Resolve-Path $env:OUT_CLIENT).Path; $tmpZip = $env:OUT_ZIP_TMP; $finalZip = $env:OUT_ZIP; $rootName = $env:ZIP_ROOT; if (Test-Path $tmpZip) { Remove-Item $tmpZip -Force }; $fs = [System.IO.File]::Open($tmpZip, [System.IO.FileMode]::Create); try { $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create, $false, [System.Text.Encoding]::UTF8); try { foreach ($f in Get-ChildItem $clientDir -Recurse -File) { $rel = $f.FullName.Substring($clientDir.Length + 1).Replace('\', '/'); [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $f.FullName, ($rootName + '/' + $rel), [System.IO.Compression.CompressionLevel]::Optimal) } } finally { $zip.Dispose() } } finally { $fs.Dispose() }; Move-Item $tmpZip $finalZip -Force; $mb = (Get-Item $finalZip).Length / 1MB; Write-Host ('[OK] ZIP generated: {0} ({1:N1} MB)' -f $finalZip, $mb)"
if errorlevel 1 (
    echo [错误] ZIP 压缩包生成失败: %OUT_ZIP%
    if exist "%OUT_ZIP_TMP%" del /q "%OUT_ZIP_TMP%" >nul 2>&1
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

echo.
echo ============================================================
echo   打包成功（根目录清爽整洁，依赖已收纳至 app\）！
echo   启动入口: %OUT_CLIENT%\智美工作台.exe
echo   程序目录: %OUT_CLIENT%\app\Client.exe
echo   压缩包  : %OUT_ZIP%
echo ============================================================
echo.
if /i not "%~1"=="--no-pause" pause
exit /b 0
