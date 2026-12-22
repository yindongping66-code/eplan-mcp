# 停止 EPLAN MCP HTTP 常驻服务（Server + 其 Worker 子进程）
# 兼容 Windows PowerShell 5.1。
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_Common.ps1')

$installDir = Get-EplanMcpInstallDir
$pidFile = Join-Path $installDir 'server.pid'
$serverExe = Join-Path $installDir 'server\EplanMcp.Server.exe'

$pids = @()
if (Test-Path $pidFile) {
    $raw = (Get-Content -LiteralPath $pidFile -Raw).Trim()
    $parsed = 0
    if ([int]::TryParse($raw, [ref]$parsed)) { $pids += $parsed }
}
# 兜底：按可执行文件路径找本安装目录的 Server（不误杀其他程序）
Get-CimInstance Win32_Process -Filter "Name = 'EplanMcp.Server.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.ExecutablePath -eq $serverExe } |
    ForEach-Object { if ($pids -notcontains $_.ProcessId) { $pids += $_.ProcessId } }

if ($pids.Count -eq 0) {
    Write-Host 'EPLAN MCP 未在运行。'
} else {
    foreach ($serverPid in $pids) {
        # 先停 Worker 子进程，再停 Server
        Get-CimInstance Win32_Process -Filter "ParentProcessId = $serverPid" -ErrorAction SilentlyContinue |
            ForEach-Object {
                Write-Host "停止子进程 $($_.Name)（PID $($_.ProcessId)）"
                Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
            }
        Write-Host "停止 Server（PID $serverPid）"
        Stop-Process -Id $serverPid -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Seconds 1
    Write-Host 'EPLAN MCP 已停止。'
}
if (Test-Path $pidFile) { Remove-Item -LiteralPath $pidFile -Force }
