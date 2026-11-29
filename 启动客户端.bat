@echo off
chcp 65001 >nul
setlocal EnableExtensions

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "CSPROJ=%ROOT%\Client\Client.csproj"
set "BUILD_INI=%ROOT%\build_config.ini"
set "CLIENT_DIR=%ROOT%\Client\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64"
set "CLIENT_EXE=%CLIENT_DIR%\Client.exe"

if not exist "%BUILD_INI%" (
    echo [错误] 未找到编译期配置文件: %BUILD_INI%
    echo        请在根目录创建 build_config.ini 并配置机构 License 与服务端地址。
    pause
    exit /b 1
)

echo ============================================================
echo   智美员工工作台 - 本地开发启动脚本
echo   编译配置: %BUILD_INI%
powershell -NoProfile -NonInteractive -Command "$p = '%BUILD_INI%'; $m = @{}; foreach ($l in [IO.File]::ReadAllLines($p,[Text.Encoding]::UTF8)) { $t=$l.Trim(); if ($t -and -not $t.StartsWith(';') -and -not $t.StartsWith('#') -and -not $t.StartsWith('[') -and $t.Contains('=')) { $i=$t.IndexOf('='); $m[$t.Substring(0,$i).Trim()]=$t.Substring($i+1).Trim() } }; $lic=$m['OrgLicense']; $mask = if ($lic.Length -gt 8) { $lic.Substring(0,4)+'****'+$lic.Substring($lic.Length-4) } else { $lic }; Write-Host ('  所属机构: ' + $m['OrgName']); Write-Host ('  机构授权: ' + $mask + ' (编译期写入)'); Write-Host ('  WS  地址: ' + $m['ImWsUrl']); Write-Host ('  HTTP地址: ' + $m['ImHttpBaseUrl'])"
echo ============================================================
echo.

set "NEED_BUILD=0"
if /i "%~1"=="--rebuild" set "NEED_BUILD=1"
if not exist "%CLIENT_EXE%" set "NEED_BUILD=1"

if "%NEED_BUILD%"=="0" (
    powershell -NoProfile -NonInteractive -Command "if ((Get-Item -LiteralPath '%BUILD_INI%').LastWriteTimeUtc -gt (Get-Item -LiteralPath '%CLIENT_EXE%').LastWriteTimeUtc) { exit 2 } else { exit 0 }"
    if errorlevel 2 (
        echo [提示] 检测到 build_config.ini 已更新，将自动重新编译以注入新机构 License...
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
        pause
        exit /b 1
    )
)

if not exist "%CLIENT_EXE%" (
    echo [错误] 编译后未找到可执行文件: %CLIENT_EXE%
    pause
    exit /b 1
)

echo [OK] 正在启动 Client.exe...
start "" /D "%CLIENT_DIR%" "%CLIENT_EXE%"
exit /b 0
