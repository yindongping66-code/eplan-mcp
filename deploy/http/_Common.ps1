# EPLAN MCP HTTP 常驻服务 - 公共函数（被 Start/Stop/Restart/Health/Uninstall 引用）
# 兼容 Windows PowerShell 5.1。密钥只从 api-key.txt 读取，绝不打印。

function Get-EplanMcpInstallDir {
    # 脚本位于安装目录时用脚本目录；否则回退默认安装目录。
    if ($PSScriptRoot -and (Test-Path (Join-Path $PSScriptRoot 'service-config.json'))) {
        return $PSScriptRoot
    }
    return 'C:\Tools\eplan-mcp-http'
}

function Read-EplanMcpConfig {
    param([string]$InstallDir)
    $path = Join-Path $InstallDir 'service-config.json'
    if (-not (Test-Path $path)) { throw "找不到配置文件：$path（请先运行 Install-Once.ps1）" }
    return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Read-EplanMcpApiKey {
    param([string]$InstallDir)
    $path = Join-Path $InstallDir 'api-key.txt'
    if (-not (Test-Path $path)) { throw "找不到密钥文件：$path（请先运行 Install-Once.ps1）" }
    $key = (Get-Content -LiteralPath $path -Raw).Trim()
    if ($key.Length -lt 16) { throw 'api-key.txt 中的密钥过短（至少 16 字符）。' }
    return $key
}

function Test-EplanMcpHealth {
    param([int]$Port, [string]$ApiKey, [int]$TimeoutSec = 5)
    try {
        $headers = @{ Authorization = "Bearer $ApiKey" }
        $resp = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/healthz" -Headers $headers -TimeoutSec $TimeoutSec
        return [bool]$resp.ok
    } catch {
        return $false
    }
}

function Get-TailscaleExe {
    $cmd = Get-Command tailscale.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($p in @('C:\Program Files\Tailscale\tailscale.exe',
                     'C:\Program Files (x86)\Tailscale\tailscale.exe')) {
        if (Test-Path $p) { return $p }
    }
    return $null
}

function Get-TailscaleDnsName {
    $exe = Get-TailscaleExe
    if (-not $exe) { return $null }
    try {
        $json = & $exe status --json 2>$null | Out-String
        if (-not $json) { return $null }
        $status = $json | ConvertFrom-Json
        $dns = $status.Self.DNSName
        if ($dns) { return $dns.TrimEnd('.') }
    } catch { }
    return $null
}
