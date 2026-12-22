# EPLAN MCP HTTP 常驻服务 - 一次性安装
# 装到 C:\Tools\eplan-mcp-http，本机生成 API 密钥（不打印），
# 服务只绑 127.0.0.1:8766 + Bearer，对外靠 tailscale serve https 8443 转发
# （TIA MCP 占 https 443 -> 8765，本服务用 8443 -> 8766，互不影响）。
# 兼容 Windows PowerShell 5.1；可重复运行（已有密钥/配置会保留）。
param(
    [string]$InstallDir = 'C:\Tools\eplan-mcp-http',
    [int]$Port = 8766,
    [string]$AllowedRoot = 'C:\EPLAN_Projects'
)
$ErrorActionPreference = 'Stop'
$srcDir = $PSScriptRoot

Write-Host '== EPLAN MCP 常驻服务安装 =='
Write-Host "安装目录：$InstallDir"
Write-Host "监听：127.0.0.1:$Port（只绑回环，Bearer 鉴权）"
Write-Host "工程白名单：$AllowedRoot"

# 校验包完整性
foreach ($rel in @('server\EplanMcp.Server.exe', 'bin\EplanMcp.Worker.exe',
                   'bin\EplanMcp.Worker.exe.config', 'bin\Newtonsoft.Json.dll',
                   'Start-EplanMcp.ps1', 'Stop-EplanMcp.ps1', '_Common.ps1')) {
    if (-not (Test-Path (Join-Path $srcDir $rel))) {
        throw "安装包不完整，缺少：$rel（请确认用 tar 完整解压）"
    }
}

# 若旧服务在运行，先停（避免文件被占用）。只停本安装目录的进程。
$oldStop = Join-Path $InstallDir 'Stop-EplanMcp.ps1'
if (Test-Path $oldStop) {
    Write-Host '检测到已有安装，先停止旧服务...'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $oldStop
    if ($LASTEXITCODE -ne 0) { Write-Warning '停止旧服务返回非零（继续安装）。' }
}

# 建目录并复制文件（不覆盖 api-key.txt / service-config.json / logs）
foreach ($d in @($InstallDir, (Join-Path $InstallDir 'server'),
                 (Join-Path $InstallDir 'bin'), (Join-Path $InstallDir 'logs'),
                 $AllowedRoot)) {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}
Copy-Item -Path (Join-Path $srcDir 'server\*') -Destination (Join-Path $InstallDir 'server') -Recurse -Force
Copy-Item -Path (Join-Path $srcDir 'bin\*') -Destination (Join-Path $InstallDir 'bin') -Recurse -Force
foreach ($f in @('Install-Once.ps1', 'Start-EplanMcp.ps1', 'Stop-EplanMcp.ps1',
                 'Restart-EplanMcp.ps1', 'Health-EplanMcp.ps1', 'Uninstall-EplanMcp.ps1',
                 '_Common.ps1', '安装说明.md')) {
    $p = Join-Path $srcDir $f
    if (Test-Path $p) { Copy-Item -LiteralPath $p -Destination $InstallDir -Force }
}
Write-Host '文件已复制。'

# API 密钥：已有且合格则保留（重复安装不换密钥，连接器不用重注册）
$keyPath = Join-Path $InstallDir 'api-key.txt'
$keepKey = $false
if (Test-Path $keyPath) {
    $existing = (Get-Content -LiteralPath $keyPath -Raw).Trim()
    if ($existing.Length -ge 16) { $keepKey = $true }
}
if ($keepKey) {
    Write-Host '保留已有 api-key.txt（不打印内容）。'
} else {
    $bytes = New-Object byte[] 36
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $key = [Convert]::ToBase64String($bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')
    Set-Content -LiteralPath $keyPath -Value $key -Encoding ASCII -NoNewline
    Write-Host '已在本机生成 API 密钥并写入 api-key.txt（不打印内容）。'
}
# 收紧密钥文件权限为当前用户（失败只警告）
try {
    & icacls.exe $keyPath /inheritance:r /grant:r "${env:USERNAME}:(F)" | Out-Null
} catch { Write-Warning 'api-key.txt 权限收紧失败，请手动确认该文件只有你能读。' }

# 配置：端口/白名单按本次参数写；allowedHosts 合并已有值与本机 Tailscale 域名
. (Join-Path $InstallDir '_Common.ps1')
$allowedHosts = @('127.0.0.1', 'localhost')
$dns = Get-TailscaleDnsName
if ($dns) { $allowedHosts += $dns }
$configPath = Join-Path $InstallDir 'service-config.json'
if (Test-Path $configPath) {
    try {
        $old = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($old.allowedHosts) { $allowedHosts += @($old.allowedHosts) }
    } catch { }
}
$allowedHosts = @($allowedHosts | Select-Object -Unique)
$config = [ordered]@{
    port         = $Port
    allowedRoots = @($AllowedRoot)
    macroDirs    = @('C:\Users\Public\EPLAN\Data\宏')
    allowedHosts = $allowedHosts
    workerPath   = (Join-Path $InstallDir 'bin\EplanMcp.Worker.exe')
    tailscaleHttpsPort = 8443
}
# PS5.1 的 Set-Content -Encoding UTF8 带 BOM，.NET JSON 解析可接受；这里写无 BOM 更稳妥
$json = $config | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($configPath, $json, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "配置已写入：$configPath"

# 快捷方式：桌面启动 + 登录自启（当前用户会话，与 TIA MCP 同模式）
$shell = New-Object -ComObject WScript.Shell
function New-EplanShortcut {
    param([string]$Path, [string]$Script, [string]$Description)
    $lnk = $shell.CreateShortcut($Path)
    $lnk.TargetPath = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $lnk.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$Script`""
    $lnk.WorkingDirectory = $InstallDir
    $lnk.Description = $Description
    $lnk.Save()
}
$desktop = [Environment]::GetFolderPath('Desktop')
$startup = [Environment]::GetFolderPath('Startup')
New-EplanShortcut -Path (Join-Path $desktop '启动 EPLAN MCP.lnk') `
    -Script (Join-Path $InstallDir 'Start-EplanMcp.ps1') -Description '启动 EPLAN MCP HTTP 常驻服务'
New-EplanShortcut -Path (Join-Path $desktop '停止 EPLAN MCP.lnk') `
    -Script (Join-Path $InstallDir 'Stop-EplanMcp.ps1') -Description '停止 EPLAN MCP HTTP 常驻服务'
New-EplanShortcut -Path (Join-Path $startup 'EPLAN MCP 自启.lnk') `
    -Script (Join-Path $InstallDir 'Start-EplanMcp.ps1') -Description '登录时自启 EPLAN MCP HTTP 常驻服务'
Write-Host '桌面快捷方式与登录自启已创建。'

# 启动服务并健康检查
Write-Host '启动服务...'
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $InstallDir 'Start-EplanMcp.ps1')
if ($LASTEXITCODE -ne 0) { throw '服务启动失败，请看 logs\server.err.log' }

# Tailscale serve：https 8443 -> 127.0.0.1:8766（新版 CLI 语法；失败只警告）
$tailscale = Get-TailscaleExe
if ($tailscale) {
    Write-Host '配置 Tailscale serve（https 8443 -> 127.0.0.1:8766）...'
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $out = & $tailscale serve --bg --https=8443 "http://127.0.0.1:$Port" 2>&1 | Out-String
    $code = $LASTEXITCODE
    $ErrorActionPreference = $prevEap
    if ($code -eq 0) {
        Write-Host 'Tailscale serve 已配置。'
        if ($out.Trim()) { Write-Host $out.Trim() }
    } else {
        Write-Warning "Tailscale serve 配置失败（不影响本机服务）。请手动运行：tailscale serve --bg --https=8443 http://127.0.0.1:$Port"
        if ($out.Trim()) { Write-Host $out.Trim() }
    }
} else {
    Write-Warning "未找到 tailscale.exe，本机服务已可用；装好 Tailscale 后手动运行：tailscale serve --bg --https=8443 http://127.0.0.1:$Port"
}

Write-Host ''
Write-Host '== 安装完成 =='
Write-Host "本机地址：http://127.0.0.1:$Port/mcp"
if ($dns) {
    Write-Host "远程地址：https://${dns}:8443/mcp（仅 tailnet 内可达）"
} else {
    Write-Host '远程地址：https://<本机 MagicDNS 名>:8443/mcp（仅 tailnet 内可达）'
}
Write-Host "密钥文件：$keyPath（注册连接器时用安全卡填入，不要发到聊天里）"
Write-Host "工程白名单：$AllowedRoot（写操作自动备份，删除硬拒绝）"
Write-Host '日常：桌面「启动/停止 EPLAN MCP」；登录自动启动；Health-EplanMcp.ps1 查健康。'
