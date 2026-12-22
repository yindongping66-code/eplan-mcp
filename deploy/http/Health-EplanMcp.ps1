# 检查 EPLAN MCP HTTP 常驻服务健康状态（不打印密钥）。
# 兼容 Windows PowerShell 5.1。
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_Common.ps1')

$installDir = Get-EplanMcpInstallDir
$config = Read-EplanMcpConfig -InstallDir $installDir
$apiKey = Read-EplanMcpApiKey -InstallDir $installDir
$port = [int]$config.port

try {
    $headers = @{ Authorization = "Bearer $apiKey" }
    $resp = Invoke-RestMethod -Uri "http://127.0.0.1:$port/healthz" -Headers $headers -TimeoutSec 5
    Write-Host "健康：ok=$($resp.ok) version=$($resp.version) transport=$($resp.transport) 地址 http://127.0.0.1:$port/mcp"
    $dns = Get-TailscaleDnsName
    if ($dns) { Write-Host "远程地址（经 Tailscale serve）：https://${dns}:8443/mcp" }
    exit 0
} catch {
    Write-Host "不健康：http://127.0.0.1:$port/healthz 无响应（$($_.Exception.Message)）"
    Write-Host '可双击桌面「启动 EPLAN MCP」快捷方式，或运行 Start-EplanMcp.ps1。'
    exit 1
}
