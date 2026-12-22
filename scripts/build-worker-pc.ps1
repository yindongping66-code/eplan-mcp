<#
.SYNOPSIS
  在用户 PC 上编译 EPLAN MCP 真实 Worker（net48 x64）。
.DESCRIPTION
  优先用 .NET Framework 自带 csc.exe 直接编译 src\EplanMcp.Worker\*.cs，
  不依赖 Visual Studio / MSBuild / NuGet 还原。
  引用 Platform Bin 的 Eplan.EplApi.*u.dll（只引用不复制）+
  Newtonsoft.Json.dll（随包附带，放在仓库根 / bin / Worker 目录，
  或 NuGet 缓存 newtonsoft.json 13.0.3 net45）。
  输出 bin\EplanMcp.Worker.exe，并复制 Newtonsoft.Json.dll 到 bin。
  失败时 csc 输出写入 logs\build-worker.log 并以非零码退出。
.PARAMETER EplanBinDir
  EPLAN Platform Bin 目录。默认：环境变量 EPLAN_BIN_DIR，
  否则自动探测 C:\Program Files\EPLAN\Platform\*\Bin 取最高版本。
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\build-worker-pc.ps1
#>
[CmdletBinding()]
param(
    [string]$EplanBinDir = ""
)

$ErrorActionPreference = "Stop"

$scriptDir = $PSScriptRoot
if ([string]::IsNullOrEmpty($scriptDir)) { $scriptDir = (Get-Location).Path }
$rootDir = Split-Path -Parent $scriptDir
$workerSrcDir = Join-Path $rootDir "src\EplanMcp.Worker"
$binDir = Join-Path $rootDir "bin"
$logsDir = Join-Path $rootDir "logs"
$logFile = Join-Path $logsDir "build-worker.log"

foreach ($d in @($binDir, $logsDir)) {
    if (-not (Test-Path -LiteralPath $d)) {
        New-Item -ItemType Directory -Path $d -Force | Out-Null
    }
}

$logLines = New-Object System.Collections.Generic.List[string]
function Write-Log([string]$message) {
    $line = "[{0}] {1}" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), $message
    Write-Host $line
    $logLines.Add($line)
}
function Save-LogAndExit([int]$code) {
    $logLines | Out-File -LiteralPath $logFile -Encoding utf8
    exit $code
}

Write-Log "EPLAN MCP Worker build started. Root: $rootDir"

# ---------- 定位 EPLAN Platform Bin ----------
if ([string]::IsNullOrWhiteSpace($EplanBinDir)) {
    if (-not [string]::IsNullOrWhiteSpace($env:EPLAN_BIN_DIR)) {
        $EplanBinDir = $env:EPLAN_BIN_DIR
    }
}
if ([string]::IsNullOrWhiteSpace($EplanBinDir)) {
    $platformRoot = "C:\Program Files\EPLAN\Platform"
    $candidates = @()
    if (Test-Path -LiteralPath $platformRoot) {
        foreach ($versionDir in (Get-ChildItem -LiteralPath $platformRoot -Directory)) {
            $bin = Join-Path $versionDir.FullName "Bin"
            if (Test-Path -LiteralPath (Join-Path $bin "Eplan.EplApi.DataModelu.dll")) {
                $candidates += [pscustomobject]@{ Version = $versionDir.Name; Bin = $bin }
            }
        }
    }
    if ($candidates.Count -gt 0) {
        # 版本目录名形如 2022.0.3，按 [version] 排序取最高；解析失败按字符串排。
        $sorted = $candidates | Sort-Object -Property @{
            Expression = {
                try { [version]$_.Version } catch { [version]"0.0" }
            }
        } -Descending
        $EplanBinDir = $sorted[0].Bin
    } else {
        $EplanBinDir = "C:\Program Files\EPLAN\Platform\2022.0.3\Bin"
    }
}
Write-Log "EplanBinDir: $EplanBinDir"

$eplanDlls = @(
    "Eplan.EplApi.Systemu.dll",
    "Eplan.EplApi.AFu.dll",
    "Eplan.EplApi.Baseu.dll",
    "Eplan.EplApi.DataModelu.dll",
    "Eplan.EplApi.HEServicesu.dll",
    "Eplan.EplApi.EServicesu.dll",
    "Eplan.EplApi.MasterDatau.dll",
    "Eplan.EplApi.Starteru.dll"
)
$missing = @()
foreach ($dll in $eplanDlls) {
    $full = Join-Path $EplanBinDir $dll
    if (-not (Test-Path -LiteralPath $full)) { $missing += $full }
}
if ($missing.Count -gt 0) {
    Write-Log "ERROR: missing EPLAN API assemblies:"
    foreach ($m in $missing) { Write-Log "  $m" }
    Write-Log "Check EPLAN installation or pass -EplanBinDir."
    Save-LogAndExit 1
}

# ---------- 定位 Newtonsoft.Json.dll ----------
$newtonsoftCandidates = @(
    (Join-Path $rootDir "Newtonsoft.Json.dll"),
    (Join-Path $binDir "Newtonsoft.Json.dll"),
    (Join-Path $workerSrcDir "Newtonsoft.Json.dll"),
    (Join-Path $scriptDir "Newtonsoft.Json.dll"),
    (Join-Path $env:USERPROFILE ".nuget\packages\newtonsoft.json\13.0.3\lib\net45\Newtonsoft.Json.dll")
)
$newtonsoftDll = $null
foreach ($candidate in $newtonsoftCandidates) {
    if (Test-Path -LiteralPath $candidate) { $newtonsoftDll = $candidate; break }
}
if ($null -eq $newtonsoftDll) {
    Write-Log "ERROR: Newtonsoft.Json.dll not found. Searched:"
    foreach ($c in $newtonsoftCandidates) { Write-Log "  $c" }
    Write-Log "Place Newtonsoft.Json.dll (13.0.3, net45) in the package root and retry."
    Save-LogAndExit 1
}
Write-Log "Newtonsoft.Json.dll: $newtonsoftDll"

# ---------- 定位 csc.exe ----------
$cscCandidates = @(
    "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)
$csc = $null
foreach ($candidate in $cscCandidates) {
    if (Test-Path -LiteralPath $candidate) { $csc = $candidate; break }
}
if ($null -eq $csc) {
    Write-Log "ERROR: csc.exe not found (.NET Framework 4.x required)."
    Save-LogAndExit 1
}
$frameworkDir = Split-Path -Parent $csc
Write-Log "csc.exe: $csc"

# ---------- 编译 ----------
$sources = @(Get-ChildItem -LiteralPath $workerSrcDir -Filter "*.cs" -File |
    Sort-Object Name | ForEach-Object { $_.FullName })
if ($sources.Count -eq 0) {
    Write-Log "ERROR: no .cs sources in $workerSrcDir"
    Save-LogAndExit 1
}
Write-Log ("Sources ({0}): {1}" -f $sources.Count, (($sources | ForEach-Object { Split-Path -Leaf $_ }) -join ", "))

$outputExe = Join-Path $binDir "EplanMcp.Worker.exe"
$cscArgs = @(
    "/nologo",
    "/target:exe",
    "/platform:x64",
    "/langversion:7.3",
    "/codepage:65001",
    "/optimize+",
    "/out:$outputExe",
    "/reference:$(Join-Path $frameworkDir 'System.Core.dll')",
    "/reference:$newtonsoftDll"
)
foreach ($dll in $eplanDlls) {
    $cscArgs += "/reference:$(Join-Path $EplanBinDir $dll)"
}
$cscArgs += $sources

Write-Log "Running csc..."
$previousEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
$cscOutput = & $csc @cscArgs 2>&1
$cscExit = $LASTEXITCODE
$ErrorActionPreference = $previousEap
foreach ($line in @($cscOutput)) {
    Write-Log ("csc: " + $line.ToString())
}

if ($cscExit -ne 0 -or -not (Test-Path -LiteralPath $outputExe)) {
    Write-Log "ERROR: csc failed with exit code $cscExit. See $logFile"
    Save-LogAndExit 1
}

Copy-Item -LiteralPath $newtonsoftDll -Destination (Join-Path $binDir "Newtonsoft.Json.dll") -Force
Write-Log "Build succeeded: $outputExe"
Write-Log "Newtonsoft.Json.dll copied to $binDir"
Save-LogAndExit 0
