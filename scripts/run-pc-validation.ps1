<#
.SYNOPSIS
  EPLAN MCP v0.1 PC 一键验证：编译 Worker -> 沙盒冒烟 -> 打包日志。
.DESCRIPTION
  一条命令跑完：
    powershell -ExecutionPolicy Bypass -File scripts\run-pc-validation.ps1
  步骤：bin\EplanMcp.Worker.exe 预编译版存在则直接冒烟；否则调用
  smoke-worker-pc.ps1 -Rebuild（内含 build-worker-pc.ps1 编译），
  然后 handshake/capabilities/建沙盒工程/建页/搜符号/放符号/生成连接/
  导出 PDF/shutdown），最后把 logs 目录打包为 logs\eplan-mcp-pc-logs.zip，
  回传这个 zip 即可。冒烟失败时仍打包日志，退出码非零。
  不修改 EPLAN 安装与已有工程；沙盒工程建在 ProjectRoot 下新目录。
.PARAMETER ProjectRoot
  沙盒工程根目录（白名单根），默认 C:\EPLAN_Projects。
.PARAMETER EplanBinDir
  EPLAN Platform Bin 目录，默认自动探测最高版本。
#>
[CmdletBinding()]
param(
    [string]$ProjectRoot = "C:\EPLAN_Projects",
    [string]$EplanBinDir = ""
)

$ErrorActionPreference = "Continue"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir = Split-Path -Parent $scriptDir
$logsDir = Join-Path $rootDir "logs"
if (-not (Test-Path -LiteralPath $logsDir)) {
    New-Item -ItemType Directory -Path $logsDir -Force | Out-Null
}

Write-Host "=== EPLAN MCP PC 一键验证 ==="
Write-Host "包根目录: $rootDir"
Write-Host "沙盒工程根: $ProjectRoot"

$prebuiltExe = Join-Path $rootDir "bin\EplanMcp.Worker.exe"
if (Test-Path -LiteralPath $prebuiltExe) {
    Write-Host "预编译 Worker 已存在，跳过 csc 编译: $prebuiltExe"
    $smokeArgs = @("-ProjectRoot", $ProjectRoot)
} else {
    $smokeArgs = @("-Rebuild", "-ProjectRoot", $ProjectRoot)
}
if ($EplanBinDir) { $smokeArgs += @("-EplanBinDir", $EplanBinDir) }

& powershell -ExecutionPolicy Bypass -File (Join-Path $scriptDir "smoke-worker-pc.ps1") @smokeArgs
$smokeExit = $LASTEXITCODE

# 打包日志（排除旧的日志 zip 本身）
$zipPath = Join-Path $logsDir "eplan-mcp-pc-logs.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
$logFiles = Get-ChildItem -LiteralPath $logsDir -File |
    Where-Object { $_.Name -ne "eplan-mcp-pc-logs.zip" } |
    ForEach-Object { $_.FullName }
if ($logFiles) {
    Compress-Archive -LiteralPath $logFiles -DestinationPath $zipPath -Force
    Write-Host "日志已打包: $zipPath"
} else {
    Write-Host "WARNING: logs 目录为空，没有可打包的日志。"
}

if ($smokeExit -eq 0) {
    Write-Host "验证通过。请回传 logs\eplan-mcp-pc-logs.zip。"
} else {
    Write-Host "验证未通过（退出码 $smokeExit）。请回传 logs\eplan-mcp-pc-logs.zip 定位问题。"
}
exit $smokeExit
