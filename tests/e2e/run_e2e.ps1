[CmdletBinding()]
param(
    [ValidateSet("All", "Server", "Client")]
    [string]$Suite = "All",

    [switch]$IncludeRepoBuildGate
)

$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir "..\..")).Path
$Results = New-Object System.Collections.Generic.List[object]
$OverallExit = 0

function Add-StepResult {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $Results.Add([PSCustomObject]@{
        Step   = $Name
        Status = if ($Passed) { "PASS" } else { "FAIL" }
        Detail = $Detail
    })
    if (-not $Passed) {
        $script:OverallExit = 1
    }
}

function Invoke-Step {
    param(
        [string]$Name,
        [string]$WorkingDirectory,
        [scriptblock]$Action
    )
    Write-Host ""
    Write-Host "=== [$Name] ===" -ForegroundColor Cyan
    Push-Location $WorkingDirectory
    try {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        & $Action
        $sw.Stop()
        Add-StepResult -Name $Name -Passed $true -Detail ("{0:N1}s" -f $sw.Elapsed.TotalSeconds)
        Write-Host ">>> PASS: $Name ($('{0:N1}s' -f $sw.Elapsed.TotalSeconds))" -ForegroundColor Green
    }
    catch {
        Add-StepResult -Name $Name -Passed $false -Detail $_.Exception.Message
        Write-Host ">>> FAIL: $Name - $($_.Exception.Message)" -ForegroundColor Red
    }
    finally {
        Pop-Location
    }
}

# 1. Private documentation immutability check
Invoke-Step -Name "PrivateDocIntegrity" -WorkingDirectory $RepoRoot -Action {
    $privateDocs = @(
        "doc/接口文档.md",
        "doc/智美AI微信连接器_开发现状与任务说明.md",
        "doc/需求介绍.png"
    )
    $staged = & git diff --cached --name-only -- @privateDocs
    if ($LASTEXITCODE -ne 0) { throw "git diff --cached failed" }
    if ($staged) { throw "Staged changes detected in private docs: $($staged -join ', ')" }

    $working = & git diff --name-only -- @privateDocs
    if ($LASTEXITCODE -ne 0) { throw "git diff failed" }
    if ($working) { throw "Working tree modifications detected in private docs: $($working -join ', ')" }

    $porcelain = & git status --porcelain -- @privateDocs
    if ($LASTEXITCODE -ne 0) { throw "git status failed" }
    foreach ($line in $porcelain) {
        if ($line -and -not $line.StartsWith("?? ")) {
            throw "Unexpected git status on private doc: $line"
        }
    }
}

# 2. Server Black-Box E2E Suite
if ($Suite -in @("All", "Server")) {
    $serverE2eDir = Join-Path $ScriptDir "server_e2e"
    if (Test-Path $serverE2eDir) {
        Invoke-Step -Name "ServerE2E" -WorkingDirectory $serverE2eDir -Action {
            & go test -count=1 -v ./...
            if ($LASTEXITCODE -ne 0) {
                throw "go test ./... in tests/e2e/server_e2e failed with exit code $LASTEXITCODE"
            }
        }
    }
    else {
        Add-StepResult -Name "ServerE2E" -Passed $false -Detail "Missing tests/e2e/server_e2e directory"
    }
}

# 3. Client Isolated Build + Client E2E Suite
if ($Suite -in @("All", "Client")) {
    Invoke-Step -Name "ClientIsolatedBuild" -WorkingDirectory $RepoRoot -Action {
        $clientObj = Join-Path $RepoRoot "Client\obj"
        $clientBin = Join-Path $RepoRoot "Client\bin"
        $beforeLatest = @(Get-ChildItem -Recurse -File $clientBin, $clientObj -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1)
        $beforeStamp = if ($beforeLatest.Count -gt 0) { $beforeLatest[0].LastWriteTimeUtc } else { [DateTime]::MinValue }

        & dotnet build Client\Client.csproj -c Release -p:Platform=x64 --no-restore `
            "-p:BaseOutputPath=..\tests\e2e\.build\client_bin\" `
            "-p:BaseIntermediateOutputPath=..\tests\e2e\.build\client_obj\" `
            "-p:MSBuildProjectExtensionsPath=$clientObj\" `
            "-p:ProjectAssetsFile=$clientObj\project.assets.json" `
            "-p:DefaultExcludesInProjectFolder=obj/**"
        if ($LASTEXITCODE -ne 0) {
            throw "Isolated Client.csproj build failed with exit code $LASTEXITCODE"
        }

        $afterLatest = @(Get-ChildItem -Recurse -File $clientBin, $clientObj -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1)
        $afterStamp = if ($afterLatest.Count -gt 0) { $afterLatest[0].LastWriteTimeUtc } else { [DateTime]::MinValue }
        if ($afterStamp -gt $beforeStamp) {
            Write-Warning "Detected timestamp change in Client/bin or Client/obj ($beforeStamp -> $afterStamp); verify no concurrent build was running."
        }
    }

    Invoke-Step -Name "ClientE2ERestoreOffline" -WorkingDirectory $RepoRoot -Action {
        $nugetCache = Join-Path $env:USERPROFILE ".nuget\packages"
        & dotnet restore tests\e2e\client_e2e\ClientE2E.Tests.csproj --source $nugetCache
        if ($LASTEXITCODE -ne 0) {
            throw "Offline dotnet restore failed with exit code $LASTEXITCODE"
        }
    }

    Invoke-Step -Name "ClientE2ETests" -WorkingDirectory $RepoRoot -Action {
        & dotnet test tests\e2e\client_e2e\ClientE2E.Tests.csproj -c Release -p:Platform=x64 --no-restore -p:BuildInParallel=false --logger "console;verbosity=normal"
        if ($LASTEXITCODE -ne 0) {
            throw "ClientE2E.Tests failed with exit code $LASTEXITCODE"
        }
    }
}

# 4. Optional Official Repo Build & Static Gates
if ($IncludeRepoBuildGate) {
    Invoke-Step -Name "ServerGoVetAndUnitTests" -WorkingDirectory (Join-Path $RepoRoot "Server") -Action {
        & go vet ./...
        if ($LASTEXITCODE -ne 0) { throw "go vet ./... failed ($LASTEXITCODE)" }
        & go test -count=1 -v ./...
        if ($LASTEXITCODE -ne 0) { throw "go test ./... failed ($LASTEXITCODE)" }
    }

    Invoke-Step -Name "ClientOfficialReleaseGate" -WorkingDirectory $RepoRoot -Action {
        & dotnet build Client\Client.csproj -c Release -p:Platform=x64 --no-restore -p:EnforceCodeStyleInBuild=true -p:AnalysisLevel=latest-default
        if ($LASTEXITCODE -ne 0) { throw "Official Client Release x64 build failed ($LASTEXITCODE)" }
    }
}

Write-Host ""
Write-Host "================ E2E RUN SUMMARY ================" -ForegroundColor Yellow
$Results | Format-Table -AutoSize
if ($OverallExit -ne 0) {
    Write-Host "E2E RUN FAILED (exit=$OverallExit)" -ForegroundColor Red
}
else {
    Write-Host "E2E RUN PASSED (exit=0)" -ForegroundColor Green
}
exit $OverallExit
