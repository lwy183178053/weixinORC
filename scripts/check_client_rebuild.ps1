param(
    [Parameter(Mandatory = $true)]
    [string]$RootDir,
    [Parameter(Mandatory = $true)]
    [string]$ClientExe
)

if (-not (Test-Path -LiteralPath $ClientExe)) {
    exit 2
}

$exeTime = (Get-Item -LiteralPath $ClientExe).LastWriteTimeUtc
$iniPath = Join-Path $RootDir "build_config.ini"
if ((Test-Path -LiteralPath $iniPath) -and ((Get-Item -LiteralPath $iniPath).LastWriteTimeUtc -gt $exeTime)) {
    exit 2
}

$clientDir = Join-Path $RootDir "Client"
$newer = Get-ChildItem -Path $clientDir -Recurse -File -Include *.cs,*.xaml,*.csproj -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.LastWriteTimeUtc -gt $exeTime } |
    Select-Object -First 1

if ($null -ne $newer) {
    exit 2
}

exit 0
