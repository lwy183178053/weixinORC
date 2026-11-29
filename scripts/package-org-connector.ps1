param(
    [Parameter(Mandatory = $true)]
    [string]$OrgName,

    [Parameter(Mandatory = $true)]
    [string]$OrgLicence,

    [string]$ImWsUrl = "wss://www.zhimeiai.net/api-im/platform/ws",
    [string]$ImHttpBaseUrl = "https://www.zhimeiai.net/api-im",

    [ValidateSet("wechat", "wechat_work", "both")]
    [string]$PlatformMode = "both",

    [string]$ConnectorVersion = "1.3.0",
    [string]$PreAuthHttpUrl = "",
    [string]$OrgLicenceFieldName = "org_licence",
    [string]$AvatarFieldName = "avatar_url",
    [string]$OutputDir = "",
    [switch]$ReuseExistingPublish
)

$ErrorActionPreference = "Stop"

$Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$ClientCsproj = Join-Path $Root "Client\Client.csproj"
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $Root "output"
}

$SafeOrg = ($OrgName -replace '[\\/:*?"<>|\s]+', '_').Trim('_')
if ([string]::IsNullOrWhiteSpace($SafeOrg)) { $SafeOrg = "org" }

$BaseClientDir = Join-Path $OutputDir "client"
$StageDir = Join-Path $OutputDir ("_org_stage_" + $SafeOrg + "_" + $PlatformMode)
$ZipRootName = "智美连接器-$SafeOrg-$PlatformMode"
$ZipPath = Join-Path $OutputDir ("$ZipRootName.zip")
$TmpZipPath = "$ZipPath.tmp"

Write-Host "============================================================"
Write-Host "  智美 AI 微信连接器 - 机构专属版一键打包脚本"
Write-Host "  机构名称: $OrgName"
Write-Host "  目标平台: $PlatformMode"
Write-Host "  IM WS   : $ImWsUrl"
Write-Host "  输出压缩包: $ZipPath"
Write-Host "============================================================"

if (!(Test-Path $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir | Out-Null }
if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
New-Item -ItemType Directory -Path $StageDir | Out-Null

if ($ReuseExistingPublish -and (Test-Path (Join-Path $BaseClientDir "Client.exe"))) {
    Write-Host "[1/3] 复用已有 Release 发布目录: $BaseClientDir"
    Copy-Item -Path (Join-Path $BaseClientDir "*") -Destination $StageDir -Recurse -Force
} else {
    Write-Host "[1/3] 正在发布 WinUI 3 连接器客户端 (Release / win-x64 独立包)..."
    dotnet publish $ClientCsproj `
        -c Release `
        -p:Platform=x64 `
        -r win-x64 `
        --self-contained true `
        -p:WindowsAppSDKSelfContained=true `
        -p:PublishTrimmed=false `
        -p:PublishReadyToRun=false `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $StageDir `
        -v minimal
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败，退出码 $LASTEXITCODE"
    }

    # Copy App-Local VC++ x64 CRT if available
    $crt = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio', 'C:\Program Files (x86)\Microsoft Visual Studio' `
        -Recurse -Directory -Filter 'Microsoft.VC*.CRT' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' -and $_.FullName -notmatch 'onecore|spectre' } |
        Sort-Object FullName -Descending | Select-Object -First 1
    if ($crt) {
        foreach ($dll in @('vcruntime140.dll','vcruntime140_1.dll','vcruntime140_threads.dll','msvcp140.dll','msvcp140_1.dll','msvcp140_2.dll','msvcp140_atomic_wait.dll','msvcp140_codecvt_ids.dll')) {
            $src = Join-Path $crt.FullName $dll
            if (Test-Path $src) { Copy-Item $src $StageDir -Force }
        }
    }
}

# Clean debug symbols and ensure no employee personal config.json leaks into org distribution
Get-ChildItem -Path $StageDir -Recurse -Include '*.pdb','config.json','settings.json' -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue

# Verify required WinUI & OCR runtime assets
if (!(Test-Path (Join-Path $StageDir "Client.exe"))) { throw "缺少 Client.exe" }
if (!(Test-Path (Join-Path $StageDir "Client.pri")) -and !(Test-Path (Join-Path $StageDir "resources.pri"))) {
    throw "缺少 WinUI 资源索引文件 Client.pri / resources.pri"
}
if (!(Test-Path (Join-Path $StageDir "Assets\OcrModels\ch_PP-OCRv5_rec_mobile.onnx"))) {
    throw "缺少本地 OCR 模型 Assets\OcrModels\ch_PP-OCRv5_rec_mobile.onnx"
}

Write-Host "[2/3] 正在写入机构预置配置 org_preset.json ..."
$presetObj = [ordered]@{
    org_name               = $OrgName
    org_licence            = $OrgLicence
    im_ws_url              = $ImWsUrl
    im_http_base_url       = $ImHttpBaseUrl.TrimEnd('/')
    platform_mode          = $PlatformMode
    connector_version      = $ConnectorVersion
    pre_auth_http_url      = $PreAuthHttpUrl
    org_licence_field_name = $OrgLicenceFieldName
    avatar_field_name      = $AvatarFieldName
}
$presetJson = $presetObj | ConvertTo-Json -Depth 4
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $StageDir "org_preset.json"), $presetJson, $utf8NoBom)

$readmeText = @"
智美 AI 微信连接器（机构专属版：$OrgName）
================================================
1. 请先在本机正常启动并登录对应的个人微信（Weixin.exe）或企业微信（WXWork.exe）。
2. 双击运行 Client.exe，进入左侧「接口服务 -> ① 智美 IM 直连与授权」。
3. 填入管理员分配的「账号 licence (connector_key)」，点击「保存至 config.json」，然后点击「运行连接器」。
4. 首次运行将自动采集当前微信账号标识与头像完成绑定；如需后台静默运行，可点击「最小化到托盘」。
5. 注意：请勿在日志或截图中泄露完整账号 licence；若切换登录微信账号，连接器将自动暂停并重新鉴权。
"@
[System.IO.File]::WriteAllText((Join-Path $StageDir "使用说明.txt"), $readmeText, $utf8NoBom)

Write-Host "[3/3] 正在生成便携 ZIP 压缩包..."
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $TmpZipPath) { Remove-Item $TmpZipPath -Force }

$fs = [System.IO.File]::Open($TmpZipPath, [System.IO.FileMode]::Create)
try {
    $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create, $false, [System.Text.Encoding]::UTF8)
    try {
        foreach ($f in Get-ChildItem $StageDir -Recurse -File) {
            $rel = $f.FullName.Substring($StageDir.Length + 1).Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, $f.FullName, "$ZipRootName/$rel", [System.IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {
        $zip.Dispose()
    }
} finally {
    $fs.Dispose()
}

Move-Item $TmpZipPath $ZipPath -Force
Remove-Item $StageDir -Recurse -Force -ErrorAction SilentlyContinue

$sizeMb = (Get-Item $ZipPath).Length / 1MB
Write-Host ("[OK] 机构专属连接器包已生成: {0} ({1:N1} MB)" -f $ZipPath, $sizeMb)
