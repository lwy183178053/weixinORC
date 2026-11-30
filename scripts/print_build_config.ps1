param(
    [Parameter(Mandatory = $true)]
    [string]$IniPath,
    [string]$Prefix = "  [编译注入]"
)

[Console]::OutputEncoding = [Text.Encoding]::UTF8

if (-not (Test-Path -LiteralPath $IniPath)) {
    Write-Host "[错误] 未找到编译期配置文件: $IniPath"
    exit 1
}

$m = @{}
foreach ($line in [IO.File]::ReadAllLines($IniPath, [Text.Encoding]::UTF8)) {
    $t = $line.Trim()
    if (-not $t -or $t.StartsWith(';') -or $t.StartsWith('#') -or $t.StartsWith('[') -or -not $t.Contains('=')) {
        continue
    }
    $i = $t.IndexOf('=')
    $k = $t.Substring(0, $i).Trim()
    $v = $t.Substring($i + 1).Trim()
    $m[$k] = $v
}

$lic = $m['OrgLicense']
if ([string]::IsNullOrWhiteSpace($lic)) {
    Write-Host "[错误] build_config.ini 中的 OrgLicense 不能为空！"
    exit 1
}

$mask = if ($lic.Length -gt 8) { $lic.Substring(0, 4) + '****' + $lic.Substring($lic.Length - 4) } else { $lic }
Write-Host ("{0} 所属机构 : {1}" -f $Prefix, $m['OrgName'])
Write-Host ("{0} 机构授权 : {1} (编译期写入)" -f $Prefix, $mask)
Write-Host ("{0} WS 地址  : {1}" -f $Prefix, $m['ImWsUrl'])
Write-Host ("{0} HTTP地址 : {1}" -f $Prefix, $m['ImHttpBaseUrl'])
exit 0
