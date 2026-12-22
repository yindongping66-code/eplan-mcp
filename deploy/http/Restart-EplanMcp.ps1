# 重启 EPLAN MCP HTTP 常驻服务。兼容 Windows PowerShell 5.1。
$ErrorActionPreference = 'Stop'
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Stop-EplanMcp.ps1')
Start-Sleep -Seconds 1
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Start-EplanMcp.ps1')
exit $LASTEXITCODE
