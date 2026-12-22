# 卸载 EPLAN MCP HTTP 常驻服务。
# 默认保留 api-key.txt / service-config.json / logs（重装可复用密钥）；
# -RemoveAll 连同密钥与日志一并删除。兼容 Windows PowerShell 5.1。
param(
    [string]$InstallDir = 'C:\Tools\eplan-mcp-http',
    [switch]$RemoveAll,
    [switch]$Force
)
$ErrorActionPreference = 'Stop'

if (-not $Force) {
    $answer = Read-Host "确认卸载 EPLAN MCP 常驻服务（$InstallDir）？输入 y 继续"
    if ($answer -ne 'y') { Write-Host '已取消。'; exit 0 }
}

# 停服务
$stop = Join-Path $InstallDir 'Stop-EplanMcp.ps1'
if (Test-Path $stop) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $stop
    if ($LASTEXITCODE -ne 0) { Write-Warning '停止服务返回非零（继续卸载）。' }
}

# 撤销 Tailscale serve 8443（不动 TIA 的 443；失败只警告）
if (Test-Path (Join-Path $PSScriptRoot '_Common.ps1')) { . (Join-Path $PSScriptRoot '_Common.ps1') }
if (-not (Get-Command Get-TailscaleExe -ErrorAction SilentlyContinue)) {
    function Get-TailscaleExe {
        $cmd = Get-Command tailscale.exe -ErrorAction SilentlyContinue
        if ($cmd) { return $cmd.Source }
        if (Test-Path 'C:\Program Files\Tailscale\tailscale.exe') { return 'C:\Program Files\Tailscale\tailscale.exe' }
        return $null
    }
}
$tailscale = Get-TailscaleExe
if ($tailscale) {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & $tailscale serve --https=8443 off 2>&1 | Out-Null
    $code = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    if ($code -eq 0) { Write-Host 'Tailscale serve 8443 已撤销。' }
    else { Write-Warning 'Tailscale serve 8443 撤销失败，可手动运行：tailscale serve --https=8443 off' }
}

# 删快捷方式
$desktop = [Environment]::GetFolderPath('Desktop')
$startup = [Environment]::GetFolderPath('Startup')
foreach ($p in @((Join-Path $desktop '启动 EPLAN MCP.lnk'),
                 (Join-Path $desktop '停止 EPLAN MCP.lnk'),
                 (Join-Path $startup 'EPLAN MCP 自启.lnk'))) {
    if (Test-Path $p) { Remove-Item -LiteralPath $p -Force }
}
Write-Host '快捷方式已删除。'

if ($RemoveAll) {
    if (Test-Path $InstallDir) { Remove-Item -LiteralPath $InstallDir -Recurse -Force }
    Write-Host "已删除整个安装目录（含密钥与日志）：$InstallDir"
} else {
    foreach ($rel in @('server', 'bin', 'Install-Once.ps1', 'Start-EplanMcp.ps1',
                       'Stop-EplanMcp.ps1', 'Restart-EplanMcp.ps1', 'Health-EplanMcp.ps1',
                       'Uninstall-EplanMcp.ps1', '_Common.ps1', '安装说明.md', 'server.pid')) {
        $p = Join-Path $InstallDir $rel
        if (Test-Path $p) { Remove-Item -LiteralPath $p -Recurse -Force }
    }
    Write-Host "程序已卸载；保留 api-key.txt / service-config.json / logs 于 $InstallDir（重装复用，彻底删除加 -RemoveAll）。"
}
Write-Host '注意：C:\EPLAN_Projects 下的工程未动。'
