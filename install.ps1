<#
.SYNOPSIS
  eplan-mcp 一键安装（本地 stdio MCP，供 Claude Code / Codex 等本地 agent 使用）

.DESCRIPTION
  一条命令安装：
    irm https://raw.githubusercontent.com/yindongping66-code/eplan-mcp/main/install.ps1 | iex

  脚本做的事（全部在本机，不需要管理员权限，幂等可重复运行）：
    1. 优先从 GitHub Release 下载预编译包 eplan-mcp-v0.4.0-win-x64.zip
       （Server 自包含发布 + 预编译 Worker，不含任何 EPLAN 程序集）；
       若 Release 资产尚不可用，自动改为下载源码在本机构建
       （需要 .NET SDK，缺失时尝试用 winget 安装；Worker 引用本机 EPLAN 程序集构建）。
    2. 解压/安装到 %LOCALAPPDATA%\eplan-mcp（可用环境变量 EPLAN_MCP_INSTALL_DIR 覆盖）。
    3. 检测本机 EPLAN Electric P8 安装（找不到会明确提示，但继续安装）。
    4. 生成 MCP 配置片段 mcp-config.json，并尽量自动注册：
       检测到 claude CLI 则执行 claude mcp add；检测到 Codex 配置则写入 config.toml；
       否则打印可粘贴的 mcpServers JSON。
    5. 打印验证方法。

  前提：Windows x64，已安装 EPLAN Electric P8 2022.0.3 且授权含 EPLAN API Extension
  （没有 API 授权时 Worker 初始化会失败，capabilities 会如实报错）。
  脚本开源，建议先打开上面的链接查看内容再执行。

  卸载：删除 %LOCALAPPDATA%\eplan-mcp 目录，并从 agent 配置中删除 eplan 一节
  （Claude Code: claude mcp remove eplan -s user；Codex: 删除 config.toml 中 [mcp_servers.eplan] 段）。
#>
[CmdletBinding()]
param(
    [string]$InstallDir = $(if ($env:EPLAN_MCP_INSTALL_DIR) { $env:EPLAN_MCP_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'eplan-mcp' }),
    [string]$Version = 'v0.4.0',
    [switch]$SkipRegister
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Repo = 'yindongping66-code/eplan-mcp'
$AssetName = "eplan-mcp-$Version-win-x64.zip"
$AssetUrl = "https://github.com/$Repo/releases/download/$Version/$AssetName"
$SourceUrl = "https://codeload.github.com/$Repo/zip/refs/heads/main"
# v0.4.0 预编译包 SHA256（下载后校验，不一致立即中止，不解压不安装）
$ExpectedSha256 = 'eabc18d183dabf560a31d12ae1e5e9d2577ca08bb40900d5209548f63cc1e924'
$AllowedRoots = 'C:\EPLAN_Projects'
$MacroDirs = 'C:\Users\Public\EPLAN\Data\宏'

function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }
function Write-Warn2([string]$Message) { Write-Host "警告: $Message" -ForegroundColor Yellow }

function Find-EplanBin {
    $roots = @('C:\Program Files\EPLAN\Platform', 'C:\Program Files (x86)\EPLAN\Platform')
    foreach ($root in $roots) {
        if (Test-Path $root) {
            $hit = Get-ChildItem -Path $root -Directory -ErrorAction SilentlyContinue |
                Sort-Object Name -Descending |
                ForEach-Object { Join-Path $_.FullName 'Bin\Eplan.EplApi.Systemu.dll' } |
                Where-Object { Test-Path $_ } |
                Select-Object -First 1
            if ($hit) { return (Split-Path $hit -Parent) }
        }
    }
    return $null
}

function Install-FromRelease([string]$DestDir) {
    $tmp = Join-Path $env:TEMP ("eplan-mcp-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp -Force | Out-Null
    try {
        $zip = Join-Path $tmp $AssetName
        Write-Step "下载预编译包 $AssetUrl"
        try { Invoke-WebRequest -Uri $AssetUrl -OutFile $zip -UseBasicParsing }
        catch { throw "[下载失败] 无法下载 $AssetUrl ：$($_.Exception.Message)。请检查网络/代理后重跑。" }
        if ($Version -eq 'v0.4.0') {
            $actual = (Get-FileHash -Path $zip -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actual -ne $ExpectedSha256) {
                throw "[校验失败] 预编译包 SHA256 不一致。期望 $ExpectedSha256，实际 $actual。已中止，未解压未安装；请删除缓存后重跑，仍不一致请勿使用该包。"
            }
            Write-Step "SHA256 校验通过: $actual"
        }
        Write-Step "解压到 $DestDir"
        Expand-Archive -Path $zip -DestinationPath $tmp -Force
        $src = Join-Path $tmp 'eplan-mcp'
        if (-not (Test-Path (Join-Path $src 'EplanMcp.Server.exe'))) { $src = $tmp }
        New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
        Copy-Item -Path (Join-Path $src '*') -Destination $DestDir -Recurse -Force
        return $true
    }
    catch {
        if ($_.Exception.Message -like '[校验失败]*') { throw }
        Write-Warn2 "[下载失败] Release 预编译包不可用（$($_.Exception.Message)），改为源码构建。"
        return $false
    }
    finally {
        Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Ensure-DotnetSdk {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($dotnet) {
        $sdks = & dotnet --list-sdks 2>$null
        if ($sdks) { return $true }
    }
    $winget = Get-Command winget -ErrorAction SilentlyContinue
    if ($winget) {
        Write-Step '未检测到 .NET SDK，尝试用 winget 安装 Microsoft.DotNet.SDK.10（可能需要几分钟）'
        & winget install --id Microsoft.DotNet.SDK.10 --exact --accept-source-agreements --accept-package-agreements
        $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
        if (Get-Command dotnet -ErrorAction SilentlyContinue) {
            $sdks = & dotnet --list-sdks 2>$null
            if ($sdks) { return $true }
        }
    }
    return $false
}

function Install-FromSource([string]$DestDir, [string]$EplanBin) {
    if (-not (Ensure-DotnetSdk)) {
        throw '源码构建需要 .NET SDK，且自动安装失败。请到 https://dotnet.microsoft.com/download 安装 .NET 10 SDK 后重跑本脚本。'
    }
    if (-not $EplanBin) {
        throw '[无EPLAN] 源码构建 Worker 需要本机 EPLAN 程序集，但未检测到 EPLAN Electric P8 安装。请先安装 EPLAN（含 API Extension 授权）后重跑。'
    }
    $tmp = Join-Path $env:TEMP ("eplan-mcp-src-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp -Force | Out-Null
    try {
        $zip = Join-Path $tmp 'source.zip'
        Write-Step "下载源码 $SourceUrl"
        Invoke-WebRequest -Uri $SourceUrl -OutFile $zip -UseBasicParsing
        Expand-Archive -Path $zip -DestinationPath $tmp -Force
        $srcRoot = Get-ChildItem -Path $tmp -Directory | Select-Object -First 1
        if (-not $srcRoot) { throw '源码包解压后未找到目录。' }
        $srcRoot = $srcRoot.FullName

        Write-Step '构建 Server（win-x64 自包含，免装运行时）'
        New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
        & dotnet publish (Join-Path $srcRoot 'src\EplanMcp.Server') -c Release -r win-x64 --self-contained -o $DestDir
        if ($LASTEXITCODE -ne 0) { throw 'Server 构建失败，见上方 dotnet 输出。' }

        Write-Step "构建 Worker（引用本机 EPLAN 程序集: $EplanBin）"
        $env:EPLAN_BIN_DIR = $EplanBin
        & dotnet build (Join-Path $srcRoot 'src\EplanMcp.Worker') -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Worker 构建失败，见上方 dotnet 输出。' }
        $workerOut = Join-Path $srcRoot 'src\EplanMcp.Worker\bin\Release\net48'
        Copy-Item (Join-Path $workerOut 'EplanMcp.Worker.exe') $DestDir -Force
        Copy-Item (Join-Path $workerOut 'EplanMcp.Worker.exe.config') $DestDir -Force -ErrorAction SilentlyContinue
        Copy-Item (Join-Path $workerOut 'Newtonsoft.Json.dll') $DestDir -Force
    }
    finally {
        Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ---- 主流程 ----
Write-Step "安装目录: $InstallDir"
$eplanBin = Find-EplanBin
if ($eplanBin) {
    Write-Step "检测到 EPLAN 程序集目录: $eplanBin"
} else {
    Write-Warn2 '[无EPLAN] 未检测到 EPLAN Electric P8 安装。安装会继续，但运行需要 EPLAN 2022.0.3 + API Extension 授权；装好 EPLAN 后无需重装本包。若已装 EPLAN 仍报此项，检查 Platform 目录。'
}

$ok = Install-FromRelease $InstallDir
if (-not $ok) { Install-FromSource $InstallDir $eplanBin }

$serverExe = Join-Path $InstallDir 'EplanMcp.Server.exe'
$workerExe = Join-Path $InstallDir 'EplanMcp.Worker.exe'
if (-not (Test-Path $serverExe)) { throw "安装后未找到 $serverExe，安装失败。" }
if (-not (Test-Path $workerExe)) { throw "安装后未找到 $workerExe，安装失败。" }

New-Item -ItemType Directory -Path (Join-Path $InstallDir 'logs') -Force | Out-Null
try { New-Item -ItemType Directory -Path $AllowedRoots -Force | Out-Null }
catch { Write-Warn2 "无法创建工程白名单目录 $AllowedRoots（$($_.Exception.Message)），请手动创建或改配置 EPLAN_MCP_ALLOWED_ROOTS。" }

$auditLog = Join-Path $InstallDir 'logs\audit.log'
$configObj = [ordered]@{
    mcpServers = [ordered]@{
        eplan = [ordered]@{
            command = $serverExe
            args = @()
            env = [ordered]@{
                EPLAN_MCP_WORKER = $workerExe
                EPLAN_MCP_ALLOWED_ROOTS = $AllowedRoots
                EPLAN_MCP_MACRO_DIRS = $MacroDirs
                EPLAN_MCP_ALLOW_MOCK = '0'
                EPLAN_MCP_READ_ONLY = '0'
                EPLAN_MCP_TIMEOUT_SEC = '600'
                EPLAN_MCP_AUDIT_LOG = $auditLog
            }
        }
    }
}
$configJson = $configObj | ConvertTo-Json -Depth 6
$configPath = Join-Path $InstallDir 'mcp-config.json'
Set-Content -Path $configPath -Value $configJson -Encoding UTF8
Write-Step "MCP 配置片段已写入 $configPath"

$registered = $false
if (-not $SkipRegister) {
    $claude = Get-Command claude -ErrorAction SilentlyContinue
    if ($claude) {
        Write-Step '检测到 Claude Code，注册 MCP server（user scope）'
        & claude mcp remove eplan -s user 2>$null | Out-Null
        & claude mcp add eplan -s user `
            -e "EPLAN_MCP_WORKER=$workerExe" `
            -e "EPLAN_MCP_ALLOWED_ROOTS=$AllowedRoots" `
            -e "EPLAN_MCP_MACRO_DIRS=$MacroDirs" `
            -e 'EPLAN_MCP_ALLOW_MOCK=0' `
            -e "EPLAN_MCP_AUDIT_LOG=$auditLog" `
            -- $serverExe
        if ($LASTEXITCODE -eq 0) { $registered = $true }
        else { Write-Warn2 '[注册失败] claude mcp add 失败，请按下方 JSON 手动配置（安装本身已完成）。' }
    }
    $codexConfig = Join-Path $env:USERPROFILE '.codex\config.toml'
    if (Test-Path $codexConfig) {
        $toml = Get-Content $codexConfig -Raw
        if ($toml -notmatch '\[mcp_servers\.eplan\]') {
            Write-Step '检测到 Codex 配置，写入 [mcp_servers.eplan]'
            $esc = { param($s) $s -replace '\\', '\\' }
            $section = @"

[mcp_servers.eplan]
command = "$(& $esc $serverExe)"
args = []

[mcp_servers.eplan.env]
EPLAN_MCP_WORKER = "$(& $esc $workerExe)"
EPLAN_MCP_ALLOWED_ROOTS = "$(& $esc $AllowedRoots)"
EPLAN_MCP_MACRO_DIRS = "$(& $esc $MacroDirs)"
EPLAN_MCP_ALLOW_MOCK = "0"
EPLAN_MCP_AUDIT_LOG = "$(& $esc $auditLog)"
"@
            Add-Content -Path $codexConfig -Value $section -Encoding UTF8
            $registered = $true
        } else {
            Write-Warn2 'Codex config.toml 已有 [mcp_servers.eplan]，未覆盖；如需更新请手动核对。'
        }
    }
}

Write-Host ''
Write-Host '安装完成。' -ForegroundColor Green
Write-Host "  Server : $serverExe"
Write-Host "  Worker : $workerExe"
Write-Host "  白名单 : $AllowedRoots（工程只能建/改在此目录内，可改 EPLAN_MCP_ALLOWED_ROOTS）"
if (-not $registered) {
    Write-Host ''
    Write-Host '未自动注册到 agent，请把下面 JSON 合并到你的 MCP 配置（Claude Code .mcp.json 等）：'
    Write-Host $configJson
}
Write-Host ''
Write-Host '验证：重启本地 agent，让它调用 eplan_capabilities，'
Write-Host '应返回 mode=real、EPLAN 版本与白名单；若报授权/Init 错误，属 [无API授权]，检查 EPLAN API Extension 授权。'
Write-Host "卸载：删除 $InstallDir 目录，并从 agent 配置删除 eplan 一节。"
