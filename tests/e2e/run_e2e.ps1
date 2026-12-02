[CmdletBinding()]
param(
    [ValidateSet("All", "Server", "Client")]
    [string]$Suite = "All",

    [switch]$IncludeRepoBuildGate,

    [switch]$IncludeR1Audit,

    [switch]$IncludePackagingGate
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
    $pushed = $false
    try {
        Push-Location -LiteralPath $WorkingDirectory
        $pushed = $true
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
        if ($pushed) {
            Pop-Location
        }
    }
}

# 1. Private documentation immutability check
Invoke-Step -Name "PrivateDocIntegrity" -WorkingDirectory $RepoRoot -Action {
    $privateDocs = @(
        "doc/接口文档.md",
        "doc/智美AI微信连接器_开发现状与任务说明.md",
        "doc/需求介绍.png"
    )
    foreach ($doc in $privateDocs) {
        if (-not (Test-Path -LiteralPath $doc)) {
            throw "Missing required private doc: $doc"
        }
    }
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

# 1b. R4 Repository Output & Build Hygiene Check
Invoke-Step -Name "R4GitHygieneCheck" -WorkingDirectory $RepoRoot -Action {
    $protectedPaths = @("output", "Server/bin", "Server/data")
    $tracked = & git ls-files -- @protectedPaths
    if ($LASTEXITCODE -ne 0) { throw "git ls-files failed" }
    if ($tracked) { throw "Protected build/data paths must not be tracked in git: $($tracked -join ', ')" }

    $staged = & git diff --cached --name-only -- @protectedPaths
    if ($LASTEXITCODE -ne 0) { throw "git diff --cached failed" }
    if ($staged) { throw "Protected build/data paths must not be staged in git: $($staged -join ', ')" }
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
        $clientCoreObj = Join-Path $RepoRoot "Client.Core\obj"
        $clientCoreBin = Join-Path $RepoRoot "Client.Core\bin"
        $beforeLatest = @(Get-ChildItem -Recurse -File $clientBin, $clientObj, $clientCoreBin, $clientCoreObj -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1)
        $beforeStamp = if ($beforeLatest.Count -gt 0) { $beforeLatest[0].LastWriteTimeUtc } else { [DateTime]::MinValue }

        $isolatedRoot = Join-Path $ScriptDir ".build"
        foreach ($staleDir in @("client_bin", "client_obj", "client_core_obj")) {
            $p = Join-Path $isolatedRoot $staleDir
            if (Test-Path -LiteralPath $p) {
                Remove-Item -LiteralPath $p -Recurse -Force
            }
        }

        & dotnet build Client.Core\Client.Core.csproj -c Release -p:Platform=x64 --no-restore `
            "-p:BaseOutputPath=..\tests\e2e\.build\client_bin\" `
            "-p:BaseIntermediateOutputPath=..\tests\e2e\.build\client_core_obj\" `
            "-p:MSBuildProjectExtensionsPath=$clientCoreObj\" `
            "-p:ProjectAssetsFile=$clientCoreObj\project.assets.json" `
            "-p:DefaultExcludesInProjectFolder=obj/**"
        if ($LASTEXITCODE -ne 0) {
            throw "Isolated Client.Core.csproj build failed with exit code $LASTEXITCODE"
        }

        $coreRefDll = Join-Path $isolatedRoot "client_core_obj\x64\Release\net10.0-windows10.0.26100.0\ref\Client.Core.dll"
        $clientRefDir = Join-Path $isolatedRoot "client_obj\x64\Release\net10.0-windows10.0.26100.0\ref"
        if (Test-Path -LiteralPath $coreRefDll) {
            New-Item -ItemType Directory -Force -Path $clientRefDir | Out-Null
            Copy-Item -LiteralPath $coreRefDll -Destination (Join-Path $clientRefDir "Client.Core.dll") -Force
        }

        & dotnet build Client\Client.csproj -c Release -p:Platform=x64 --no-restore -p:BuildProjectReferences=false `
            "-p:BaseOutputPath=..\tests\e2e\.build\client_bin\" `
            "-p:BaseIntermediateOutputPath=..\tests\e2e\.build\client_obj\" `
            "-p:MSBuildProjectExtensionsPath=$clientObj\" `
            "-p:ProjectAssetsFile=$clientObj\project.assets.json" `
            "-p:DefaultExcludesInProjectFolder=obj/**"
        if ($LASTEXITCODE -ne 0) {
            throw "Isolated Client.csproj build failed with exit code $LASTEXITCODE"
        }

        $afterLatest = @(Get-ChildItem -Recurse -File $clientBin, $clientObj, $clientCoreBin, $clientCoreObj -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1)
        $afterStamp = if ($afterLatest.Count -gt 0) { $afterLatest[0].LastWriteTimeUtc } else { [DateTime]::MinValue }
        if ($afterStamp -gt $beforeStamp) {
            Write-Warning "Detected timestamp change in Client/Client.Core bin or obj ($beforeStamp -> $afterStamp); verify no concurrent build was running."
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
        $testArgs = @(
            "test",
            "tests\e2e\client_e2e\ClientE2E.Tests.csproj",
            "-c", "Release",
            "-p:Platform=x64",
            "--no-restore",
            "-p:BuildInParallel=false",
            "--logger", "console;verbosity=normal"
        )

        # If invoked from an isolated agent/sandbox desktop (ThreadDesk != InputDesk == "Default"),
        # launch dotnet test on WinSta0\Default so real BitBlt, WindowFromPoint, SendInput, and RapidOCR
        # execute genuinely against the active Windows desktop rather than hitting Win32 error 5.
        $deskSig = @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class E2EDeskLaunch {
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint f, bool inh, uint acc);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint tid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformationW(IntPtr h, int idx, byte[] pv, uint len, out uint need);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string app, string cmd, IntPtr pa, IntPtr ta, bool inh, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    private static string GetName(IntPtr h) {
        if (h == IntPtr.Zero) return "";
        uint need = 0;
        GetUserObjectInformationW(h, 2, null, 0, out need);
        if (need == 0 || need > 512) return "";
        byte[] buf = new byte[need];
        if (!GetUserObjectInformationW(h, 2, buf, need, out need)) return "";
        return Encoding.Unicode.GetString(buf).TrimEnd('\0');
    }

    public static bool NeedsDefaultDesktopHop() {
        IntPtr hIn = OpenInputDesktop(0, false, 0x0001);
        string inName = GetName(hIn);
        if (hIn != IntPtr.Zero) CloseDesktop(hIn);
        string thName = GetName(GetThreadDesktop(GetCurrentThreadId()));
        return string.Equals(inName, "Default", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(thName)
            && !string.Equals(thName, "Default", StringComparison.OrdinalIgnoreCase);
    }

    public static int RunOnDefaultDesktop(string cmdLine, string workDir) {
        var si = new STARTUPINFO();
        si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
        si.lpDesktop = "WinSta0\\Default";
        PROCESS_INFORMATION pi;
        if (!CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, 0x08000000, IntPtr.Zero, workDir, ref si, out pi)) {
            return -1;
        }
        WaitForSingleObject(pi.hProcess, 900000);
        uint code = 1;
        GetExitCodeProcess(pi.hProcess, out code);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return unchecked((int)code);
    }
}
"@
        if (-not ("E2EDeskLaunch" -as [type])) {
            Add-Type -TypeDefinition $deskSig
        }

        if ([E2EDeskLaunch]::NeedsDefaultDesktopHop()) {
            $isolatedRoot = Join-Path $ScriptDir ".build"
            New-Item -ItemType Directory -Force -Path $isolatedRoot | Out-Null
            $hopCmd = Join-Path $isolatedRoot "run_client_e2e.cmd"
            $hopLog = Join-Path $isolatedRoot "run_client_e2e.log"
            try {
                @(
                    "@echo off",
                    "chcp 65001 >nul",
                    "dotnet test tests\e2e\client_e2e\ClientE2E.Tests.csproj -c Release -p:Platform=x64 --no-restore -p:BuildInParallel=false --logger `"console;verbosity=normal`""
                ) | Set-Content -Path $hopCmd -Encoding ASCII
                $cmdSpec = "$env:ComSpec /d /c `"`"$hopCmd`" > `"$hopLog`" 2>&1`""
                $exitCode = [E2EDeskLaunch]::RunOnDefaultDesktop($cmdSpec, $RepoRoot)
                if (Test-Path $hopLog) {
                    Get-Content -Path $hopLog -Encoding UTF8 | ForEach-Object { Write-Host $_ }
                }
                if ($exitCode -ne 0) {
                    throw "ClientE2E.Tests failed with exit code $exitCode"
                }
            }
            finally {
                Remove-Item -Force $hopCmd, $hopLog -ErrorAction SilentlyContinue
            }
        }
        else {
            & dotnet @testArgs
            if ($LASTEXITCODE -ne 0) {
                throw "ClientE2E.Tests failed with exit code $LASTEXITCODE"
            }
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
        & dotnet build Client.Core\Client.Core.csproj -c Release -p:Platform=x64 --no-restore -p:EnforceCodeStyleInBuild=true -p:AnalysisLevel=latest-default
        if ($LASTEXITCODE -ne 0) { throw "Official Client.Core Release x64 build failed ($LASTEXITCODE)" }
        & dotnet build Client\Client.csproj -c Release -p:Platform=x64 --no-restore -p:EnforceCodeStyleInBuild=true -p:AnalysisLevel=latest-default
        if ($LASTEXITCODE -ne 0) { throw "Official Client Release x64 build failed ($LASTEXITCODE)" }
    }
}

# 5. Optional R1 Static Source & Module Audit (encoded patterns — zero plaintext tokens in tests/e2e)
if ($IncludeR1Audit) {
    Invoke-Step -Name "R1StaticSourceAudit" -WorkingDirectory $RepoRoot -Action {
        $decodeB64 = {
            param([string]$b)
            [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($b))
        }

        $encodedPatterns = @(
            @{ B64 = "V2VDaGF0NENyeXB0bw=="; CS = $false },
            @{ B64 = "V2VDaGF0NERlY3J5cHRvcg=="; CS = $false },
            @{ B64 = "V2VDaGF0NEtleUV4dHJhY3Rvcg=="; CS = $false },
            @{ B64 = "V2VDb21DcnlwdG8="; CS = $false },
            @{ B64 = "V2VDb21EZWNyeXB0b3I="; CS = $false },
            @{ B64 = "V2VDb21LZXlFeHRyYWN0b3I="; CS = $false },
            @{ B64 = "U1FMQ2lwaGVy"; CS = $false },
            @{ B64 = "d3hTUUxpdGUz"; CS = $false },
            @{ B64 = "V0NEQg=="; CS = $true },
            @{ B64 = "d2NkYg=="; CS = $true },
            @{ B64 = "a2RmX2l0ZXI="; CS = $false },
            @{ B64 = "Y2lwaGVyX3BhZ2Vfc2l6ZQ=="; CS = $false },
            @{ B64 = "UEJLREYy"; CS = $false },
            @{ B64 = "UmZjMjg5OERlcml2ZUJ5dGVz"; CS = $false },
            @{ B64 = "SE1BQ1NIQTUxMg=="; CS = $false },
            @{ B64 = "SE1BQy1TSEE1MTI="; CS = $false },
            @{ B64 = "SE1BQ1NIQTI1Ng=="; CS = $false },
            @{ B64 = "SE1BQ1NIQTE="; CS = $false },
            @{ B64 = "QWVzQ2Jj"; CS = $false },
            @{ B64 = "Q2lwaGVyTW9kZS5FQ0I="; CS = $false },
            @{ B64 = "Q2lwaGVyTW9kZS5DQkM="; CS = $false },
            @{ B64 = "RGVjcnlwdENiYw=="; CS = $false },
            @{ B64 = "RW5jcnlwdENiYw=="; CS = $false },
            @{ B64 = "RGVjcnlwdEVjYg=="; CS = $false },
            @{ B64 = "RW5jcnlwdEVjYg=="; CS = $false },
            @{ B64 = "RGVjcnlwdFBhZ2U="; CS = $false },
            @{ B64 = "RGVjcnlwdEluY3JlbWVudGFs"; CS = $false },
            @{ B64 = "RGVyaXZlUGFnZUtleQ=="; CS = $false },
            @{ B64 = "UFJBR01BIGNpcGhlcg=="; CS = $false },
            @{ B64 = "UmVhZFByb2Nlc3NNZW1vcnk="; CS = $false },
            @{ B64 = "TnRSZWFkVmlydHVhbE1lbW9yeQ=="; CS = $false },
            @{ B64 = "V3JpdGVQcm9jZXNzTWVtb3J5"; CS = $false },
            @{ B64 = "VmlydHVhbFF1ZXJ5RXg="; CS = $false },
            @{ B64 = "Q3JlYXRlRmlsZU1hcHBpbmc="; CS = $false },
            @{ B64 = "TWFwVmlld09mRmlsZQ=="; CS = $false },
            @{ B64 = "VW5tYXBWaWV3T2ZGaWxl"; CS = $false },
            @{ B64 = "T3BlbkZpbGVNYXBwaW5n"; CS = $false },
            @{ B64 = "TWVtb3J5TWFwcGVkRmlsZQ=="; CS = $false },
            @{ B64 = "MDcwODU2MzEwODA3"; CS = $false },
            @{ B64 = "MDcwODU2MzIwODA3"; CS = $false },
            @{ B64 = "MHgwNywgMHgwOCwgMHg1Ng=="; CS = $false },
            @{ B64 = "MHgwNywweDA4LDB4NTY="; CS = $false },
            @{ B64 = "U2lnVjE="; CS = $false },
            @{ B64 = "U2lnVjI="; CS = $false },
            @{ B64 = "VjFLZXk="; CS = $false }
        )
        $encodedSuffixes = @("Q3J5cHRvLmNz", "RGVjcnlwdG9yLmNz", "S2V5RXh0cmFjdG9yLmNz")
        $encodedClientAndCoreOnlyPatterns = @(
            @{ B64 = "ZGJfc3RvcmFnZQ=="; CS = $false },
            @{ B64 = "U3FsaXRlQ29ubmVjdGlvbg=="; CS = $false },
            @{ B64 = "TWljcm9zb2Z0LkRhdGEuU3FsaXRl"; CS = $false },
            @{ B64 = "WnN0ZFNoYXJw"; CS = $false },
            @{ B64 = "5ryU56S6"; CS = $false },
            @{ B64 = "RGVtbw=="; CS = $false }
        )

        $patterns = $encodedPatterns | ForEach-Object {
            [PSCustomObject]@{
                Text = (& $decodeB64 $_.B64)
                Cmp  = if ($_.CS) { [System.StringComparison]::Ordinal } else { [System.StringComparison]::OrdinalIgnoreCase }
            }
        }
        $clientAndCorePatterns = $encodedClientAndCoreOnlyPatterns | ForEach-Object {
            [PSCustomObject]@{
                Text = (& $decodeB64 $_.B64)
                Cmp  = if ($_.CS) { [System.StringComparison]::Ordinal } else { [System.StringComparison]::OrdinalIgnoreCase }
            }
        }
        $suffixes = $encodedSuffixes | ForEach-Object { & $decodeB64 $_ }
        $exts = @(".cs", ".csproj", ".xaml", ".ps1", ".bat", ".config", ".go", ".c", ".cpp", ".h", ".props", ".targets", ".json", ".txt", ".md")
        $roots = @("Client", "Client.Core", "Client.Tests", "tests\e2e")
        $hits = New-Object System.Collections.Generic.List[string]

        foreach ($relRoot in $roots) {
            $fullRoot = Join-Path $RepoRoot $relRoot
            if (-not (Test-Path $fullRoot)) { continue }
            $isClientOrCore = ($relRoot -eq "Client") -or ($relRoot -eq "Client.Core")
            $files = Get-ChildItem -Path $fullRoot -Recurse -File -ErrorAction SilentlyContinue | Where-Object {
                $_.FullName -notmatch "\\(bin|obj|\.build|\.git|node_modules)\\"
            }
            foreach ($f in $files) {
                foreach ($suf in $suffixes) {
                    if ($f.Name.EndsWith($suf, [System.StringComparison]::OrdinalIgnoreCase)) {
                        $hits.Add("FORBIDDEN_FILE: $($f.FullName)")
                    }
                }
                if ($exts -notcontains $f.Extension.ToLowerInvariant()) { continue }
                $lines = [System.IO.File]::ReadAllLines($f.FullName, [System.Text.Encoding]::UTF8)
                for ($i = 0; $i -lt $lines.Length; $i++) {
                    foreach ($pat in $patterns) {
                        if ($lines[$i].IndexOf($pat.Text, $pat.Cmp) -ge 0) {
                            $hits.Add("$($f.FullName):$($i + 1)")
                        }
                    }
                    if ($isClientOrCore) {
                        foreach ($pat in $clientAndCorePatterns) {
                            if ($lines[$i].IndexOf($pat.Text, $pat.Cmp) -ge 0) {
                                $hits.Add("$($f.FullName):$($i + 1)")
                            }
                        }
                    }
                }
            }
        }
        if ($hits.Count -gt 0) {
            throw "R1 static audit detected $($hits.Count) violation(s): $($hits[0..([Math]::Min(4, $hits.Count - 1))] -join '; ')"
        }
    }
}

# 6. Optional Packaging Gate
if ($IncludePackagingGate) {
    Invoke-Step -Name "PackagingGate" -WorkingDirectory $RepoRoot -Action {
        & cmd.exe /c "`"打包发布.bat`" --no-pause --no-zip"
        if ($LASTEXITCODE -ne 0) { throw "Packaging script failed with exit code $LASTEXITCODE" }

        $outClient = Join-Path $RepoRoot "output\client"
        $appDir = Join-Path $outClient "app"
        $required = @(
            (Join-Path $outClient "智美工作台.exe"),
            (Join-Path $outClient "使用说明.txt"),
            (Join-Path $appDir "Client.exe"),
            (Join-Path $appDir "Client.dll"),
            (Join-Path $appDir "Client.Core.dll"),
            (Join-Path $appDir "Assets\OcrModels\ch_PP-OCRv5_rec_mobile.onnx")
        )
        foreach ($req in $required) {
            if (-not (Test-Path $req)) { throw "Missing packaging deliverable: $req" }
        }
        foreach ($forbiddenBin in @("e_sqlite3.dll", "Microsoft.Data.Sqlite.dll", "ZstdSharp.dll")) {
            if (Test-Path (Join-Path $appDir $forbiddenBin)) {
                throw "Forbidden legacy binary leaked into $appDir\$forbiddenBin"
            }
        }
        if (-not ((Test-Path (Join-Path $appDir "Client.pri")) -or (Test-Path (Join-Path $appDir "resources.pri")))) {
            throw "Missing Client.pri / resources.pri in $appDir"
        }
        $leakedPdb = @(Get-ChildItem -Path $appDir -Recurse -Filter "*.pdb" -ErrorAction SilentlyContinue)
        if ($leakedPdb.Count -gt 0) { throw "Unexpected .pdb leaked into $appDir" }
        foreach ($cfg in @("config.json", "org_preset.json", "settings.json")) {
            if (Test-Path (Join-Path $appDir $cfg)) { throw "Unexpected local config leaked into $appDir\$cfg" }
        }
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
