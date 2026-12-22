# 启动 EPLAN MCP HTTP 常驻服务（127.0.0.1:8766 + Bearer，只绑回环）
# 已在运行且健康则直接返回。兼容 Windows PowerShell 5.1。
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_Common.ps1')

$installDir = Get-EplanMcpInstallDir
$config = Read-EplanMcpConfig -InstallDir $installDir
$apiKey = Read-EplanMcpApiKey -InstallDir $installDir
$port = [int]$config.port

if (Test-EplanMcpHealth -Port $port -ApiKey $apiKey) {
    Write-Host "EPLAN MCP 已在运行：http://127.0.0.1:$port/mcp"
    exit 0
}

$serverExe = Join-Path $installDir 'server\EplanMcp.Server.exe'
if (-not (Test-Path $serverExe)) { throw "找不到 Server：$serverExe" }
$workerExe = Join-Path $installDir 'bin\EplanMcp.Worker.exe'
if (-not (Test-Path $workerExe)) { throw "找不到 Worker：$workerExe" }

$logDir = Join-Path $installDir 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$outLog = Join-Path $logDir 'server.out.log'
$errLog = Join-Path $logDir 'server.err.log'
foreach ($f in @($outLog, $errLog)) {
    if (Test-Path $f) { Move-Item -LiteralPath $f -Destination "$f.prev" -Force }
}

# 环境变量只在本进程内设置并被子进程继承，不写注册表、不打印密钥。
$env:EPLAN_MCP_TRANSPORT = 'http'
$env:EPLAN_MCP_HTTP_PORT = "$port"
$env:EPLAN_MCP_API_KEY = $apiKey
$env:EPLAN_MCP_WORKER = $workerExe
$env:EPLAN_MCP_ALLOW_MOCK = '0'
$env:EPLAN_MCP_READ_ONLY = '0'
$env:EPLAN_MCP_ALLOWED_ROOTS = ($config.allowedRoots -join ';')
if ($config.macroDirs -and $config.macroDirs.Count -gt 0) {
    $env:EPLAN_MCP_MACRO_DIRS = ($config.macroDirs -join ';')
}
$env:EPLAN_MCP_AUDIT_LOG = Join-Path $logDir 'audit.log'
$env:EPLAN_MCP_TIMEOUT_SEC = '600'
$env:EPLAN_MCP_MAX_QUEUE = '8'
if ($config.allowedHosts -and $config.allowedHosts.Count -gt 0) {
    $env:EPLAN_MCP_ALLOWED_HOSTS = ($config.allowedHosts -join ',')
}

$proc = Start-Process -FilePath $serverExe -ArgumentList '--http' `
    -WorkingDirectory $installDir -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput $outLog -RedirectStandardError $errLog
Set-Content -LiteralPath (Join-Path $installDir 'server.pid') -Value $proc.Id -Encoding ASCII

for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep -Seconds 1
    if ($proc.HasExited) {
        throw "Server 启动后退出（代码 $($proc.ExitCode)），请看日志：$errLog"
    }
    if (Test-EplanMcpHealth -Port $port -ApiKey $apiKey -TimeoutSec 3) {
        Write-Host "EPLAN MCP 已启动：http://127.0.0.1:$port/mcp（PID $($proc.Id)）"
        exit 0
    }
}
throw "Server 已启动但 30 秒内健康检查未通过，请看日志：$errLog"
