<#
.SYNOPSIS
  EPLAN MCP Worker PC 端冒烟：编译（如需）→ 启动 Worker → 逐行 JSON-RPC 全链路。
.DESCRIPTION
  步骤：handshake → capabilities → project_create
  （<ProjectRoot>\EplanMcpSmoke_<时间戳>）→ page_create →
  symbol_search（带 project_path，query 空列前 20）→
  function_place（用 symbol_search 第一个符号，无符号跳过并记录）→
  connection_generate → export_pdf（工程目录 smoke.pdf）→ shutdown。
  每步结果（方法、ok、错误、耗时）写 logs\smoke-result.json（结构化）
  与 logs\smoke.log（人读，含 Worker stderr）。
  任一步失败继续后续可执行步骤，最终退出码非零并在 json 标 failedStep。
  每步超时默认 300s。用 Process + StreamWriter/Reader 异步读行防死锁，
  UTF-8 无 BOM。
.PARAMETER Rebuild
  强制重新编译 Worker。
.PARAMETER EplanBinDir
  透传给 build-worker-pc.ps1。
.PARAMETER ProjectRoot
  冒烟工程根目录（同时作为 Worker 白名单根），默认 C:\EPLAN_Projects。
.PARAMETER StepTimeoutSec
  每步超时秒数，默认 300。
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\smoke-worker-pc.ps1 -Rebuild
#>
[CmdletBinding()]
param(
    [switch]$Rebuild,
    [string]$EplanBinDir = "",
    [string]$ProjectRoot = "C:\EPLAN_Projects",
    [int]$StepTimeoutSec = 300
)

$ErrorActionPreference = "Stop"

$scriptDir = $PSScriptRoot
if ([string]::IsNullOrEmpty($scriptDir)) { $scriptDir = (Get-Location).Path }
$rootDir = Split-Path -Parent $scriptDir
$binDir = Join-Path $rootDir "bin"
$logsDir = Join-Path $rootDir "logs"
$workerExe = Join-Path $binDir "EplanMcp.Worker.exe"
$resultJsonFile = Join-Path $logsDir "smoke-result.json"
$logFile = Join-Path $logsDir "smoke.log"

foreach ($d in @($binDir, $logsDir, $ProjectRoot)) {
    if (-not (Test-Path -LiteralPath $d)) {
        New-Item -ItemType Directory -Path $d -Force | Out-Null
    }
}

$startedAt = Get-Date
$logLines = New-Object System.Collections.Generic.List[string]
function Write-Log([string]$message) {
    $line = "[{0}] {1}" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), $message
    Write-Host $line
    $logLines.Add($line)
}

$steps = New-Object System.Collections.Generic.List[object]
$failedStep = $null
$projectName = "EplanMcpSmoke_" + $startedAt.ToString("yyyyMMddHHmmss")
$projectDir = Join-Path $ProjectRoot $projectName
$projectPath = Join-Path $projectDir ($projectName + ".elk")
$pdfPath = Join-Path $projectDir "smoke.pdf"

function Add-StepResult([string]$method, [bool]$ok, [bool]$skipped,
                        [long]$durationMs, $errorInfo, $result) {
    $script:steps.Add([ordered]@{
        method     = $method
        ok         = $ok
        skipped    = $skipped
        durationMs = $durationMs
        error      = $errorInfo
        result     = $result
    })
    if (-not $ok -and -not $skipped -and $null -eq $script:failedStep) {
        $script:failedStep = $method
    }
    $status = if ($skipped) { "SKIP" } elseif ($ok) { "OK" } else { "FAIL" }
    Write-Log ("step {0}: {1} ({2} ms)" -f $method, $status, $durationMs)
    if (-not $ok -and $null -ne $errorInfo) {
        Write-Log ("  error: " + ($errorInfo | ConvertTo-Json -Compress -Depth 10))
    }
}

# ---------- 编译（如需） ----------
if ($Rebuild -or -not (Test-Path -LiteralPath $workerExe)) {
    Write-Log "Building worker..."
    $buildScript = Join-Path $scriptDir "build-worker-pc.ps1"
    $buildArgs = @()
    if (-not [string]::IsNullOrWhiteSpace($EplanBinDir)) {
        $buildArgs += @("-EplanBinDir", $EplanBinDir)
    }
    & powershell -NoProfile -ExecutionPolicy Bypass -File $buildScript @buildArgs
    if ($LASTEXITCODE -ne 0) {
        Write-Log "ERROR: build failed (exit $LASTEXITCODE). See logs\build-worker.log"
        Add-StepResult "build" $false $false 0 `
            ([ordered]@{ code = "BUILD_FAILED"; message = "build-worker-pc.ps1 exit $LASTEXITCODE" }) $null
        $summary = [ordered]@{
            startedAt   = $startedAt.ToString("o")
            finishedAt  = (Get-Date).ToString("o")
            ok          = $false
            failedStep  = "build"
            projectPath = $projectPath
            steps       = $steps
        }
        $summary | ConvertTo-Json -Depth 20 | Out-File -LiteralPath $resultJsonFile -Encoding utf8
        $logLines | Out-File -LiteralPath $logFile -Encoding utf8
        exit 1
    }
} else {
    Write-Log "Worker exe exists, skipping build (use -Rebuild to force): $workerExe"
}

# ---------- 启动 Worker ----------
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $workerExe
$psi.WorkingDirectory = $rootDir
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.StandardOutputEncoding = $utf8NoBom
$psi.StandardErrorEncoding = $utf8NoBom
# 白名单根 = 冒烟工程根，保证 project_create 等路径校验通过。
$psi.EnvironmentVariables["EPLAN_MCP_ALLOWED_ROOTS"] = $ProjectRoot
if (-not [string]::IsNullOrWhiteSpace($EplanBinDir)) {
    $psi.EnvironmentVariables["EPLAN_BIN_DIR"] = $EplanBinDir
}

$proc = New-Object System.Diagnostics.Process
$proc.StartInfo = $psi
[void]$proc.Start()
Write-Log "Worker started (pid $($proc.Id)): $workerExe"
# stderr 异步全量读取，避免管道填满死锁；结束时写入 smoke.log。
$stderrTask = $proc.StandardError.ReadToEndAsync()

$script:nextId = 0
function Invoke-WorkerStep([string]$method, $params) {
    $script:nextId += 1
    $id = $script:nextId
    $request = [ordered]@{ jsonrpc = "2.0"; id = $id; method = $method }
    if ($null -ne $params) { $request["params"] = $params }
    $json = $request | ConvertTo-Json -Compress -Depth 10
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $bytes = $utf8NoBom.GetBytes($json + "`n")
        $proc.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
        $proc.StandardInput.BaseStream.Flush()
        $readTask = $proc.StandardOutput.ReadLineAsync()
        $completed = $readTask.Wait($StepTimeoutSec * 1000)
        $sw.Stop()
        if (-not $completed) {
            $err = [ordered]@{
                code    = "TIMEOUT"
                message = "step $method timed out after $StepTimeoutSec s"
            }
            Add-StepResult $method $false $false $sw.ElapsedMilliseconds $err $null
            return $null
        }
        $line = $readTask.Result
        if ($null -eq $line) {
            $err = [ordered]@{
                code    = "WORKER_EXITED"
                message = "worker closed stdout during $method (exit code: $(if ($proc.HasExited) { $proc.ExitCode } else { 'still running' }))"
            }
            Add-StepResult $method $false $false $sw.ElapsedMilliseconds $err $null
            return $null
        }
        $response = $line | ConvertFrom-Json
        if ($null -ne $response.error) {
            Add-StepResult $method $false $false $sw.ElapsedMilliseconds $response.error $null
            return $null
        }
        Add-StepResult $method $true $false $sw.ElapsedMilliseconds $null $response.result
        return $response.result
    } catch {
        $sw.Stop()
        $err = [ordered]@{ code = "SMOKE_ERROR"; message = $_.Exception.Message }
        Add-StepResult $method $false $false $sw.ElapsedMilliseconds $err $null
        return $null
    }
}

try {
    # handshake
    $handshake = Invoke-WorkerStep "handshake" $null
    if ($null -ne $handshake) {
        Write-Log ("handshake: mode={0} mock={1} version={2} eplanVersion={3} tools={4}" -f `
            $handshake.mode, $handshake.mock, $handshake.version, `
            $handshake.eplanVersion, @($handshake.tools).Count)
    }

    # capabilities（触发 Init 探测）
    $capabilities = Invoke-WorkerStep "capabilities" ([ordered]@{})
    if ($null -ne $capabilities -and $null -ne $capabilities.init) {
        Write-Log ("capabilities: init.initialized={0} init.error={1}" -f `
            $capabilities.init.initialized, $capabilities.init.error)
    }

    # project_create
    $created = Invoke-WorkerStep "project_create" ([ordered]@{
        name      = $projectName
        directory = $ProjectRoot
    })
    $projectOk = ($null -ne $created)
    if ($projectOk -and -not [string]::IsNullOrWhiteSpace($created.projectPath)) {
        $projectPath = $created.projectPath
        $projectDir = Split-Path -Parent $projectPath
        $pdfPath = Join-Path $projectDir "smoke.pdf"
    }
    Write-Log "projectPath: $projectPath"

    if ($projectOk) {
        # page_create
        [void](Invoke-WorkerStep "page_create" ([ordered]@{
            project_path = $projectPath
            page_name    = "1"
            description  = "EPLAN MCP smoke"
        }))

        # symbol_search（query 空列前 20）
        $symbolResult = Invoke-WorkerStep "symbol_search" ([ordered]@{
            project_path = $projectPath
            query        = ""
            limit        = 20
        })

        # function_place（第一个符号；无符号跳过）
        $firstSymbol = $null
        if ($null -ne $symbolResult -and $null -ne $symbolResult.symbols `
                -and @($symbolResult.symbols).Count -gt 0) {
            $firstSymbol = @($symbolResult.symbols)[0]
        }
        if ($null -ne $firstSymbol) {
            Write-Log ("function_place with symbol {0} / {1}" -f `
                $firstSymbol.library, $firstSymbol.symbolName)
            [void](Invoke-WorkerStep "function_place" ([ordered]@{
                project_path = $projectPath
                page_name    = "1"
                symbol_name  = $firstSymbol.symbolName
                library      = $firstSymbol.library
                x            = 100
                y            = 100
                device_tag   = "-SMOKE1"
            }))
        } else {
            Add-StepResult "function_place" $false $true 0 `
                ([ordered]@{ code = "SKIPPED"; message = "symbol_search returned no symbols" }) $null
        }

        # connection_generate
        [void](Invoke-WorkerStep "connection_generate" ([ordered]@{
            project_path = $projectPath
        }))

        # export_pdf
        $pdfResult = Invoke-WorkerStep "export_pdf" ([ordered]@{
            project_path = $projectPath
            output_path  = $pdfPath
        })
        if ($null -ne $pdfResult) {
            Write-Log ("export_pdf: outputExists={0} outputSizeBytes={1} path={2}" -f `
                $pdfResult.outputExists, $pdfResult.outputSizeBytes, $pdfPath)
        }
    } else {
        foreach ($m in @("page_create", "symbol_search", "function_place",
                         "connection_generate", "export_pdf")) {
            Add-StepResult $m $false $true 0 `
                ([ordered]@{ code = "SKIPPED"; message = "project_create failed" }) $null
        }
    }
} finally {
    # shutdown（始终尝试）
    try {
        [void](Invoke-WorkerStep "shutdown" $null)
    } catch {
        Write-Log "shutdown step error: $($_.Exception.Message)"
    }
    if (-not $proc.WaitForExit(30000)) {
        Write-Log "Worker did not exit within 30 s after shutdown; killing."
        try { $proc.Kill() } catch { }
        [void]$proc.WaitForExit(10000)
    }
    Write-Log "Worker exit code: $($proc.ExitCode)"
    try {
        if ($stderrTask.Wait(5000)) {
            $stderrText = $stderrTask.Result
            if (-not [string]::IsNullOrWhiteSpace($stderrText)) {
                Write-Log "----- worker stderr -----"
                foreach ($l in ($stderrText -split "`r?`n")) {
                    if ($l.Length -gt 0) { $logLines.Add($l) }
                }
                Write-Log "----- end worker stderr -----"
            }
        }
    } catch {
        Write-Log "reading worker stderr failed: $($_.Exception.Message)"
    }
}

$ok = ($null -eq $failedStep)
$summary = [ordered]@{
    startedAt   = $startedAt.ToString("o")
    finishedAt  = (Get-Date).ToString("o")
    ok          = $ok
    failedStep  = $failedStep
    projectPath = $projectPath
    pdfPath     = $pdfPath
    workerExe   = $workerExe
    steps       = $steps
}
$summary | ConvertTo-Json -Depth 20 | Out-File -LiteralPath $resultJsonFile -Encoding utf8
$logLines | Out-File -LiteralPath $logFile -Encoding utf8

Write-Log ("Smoke {0}. failedStep={1}" -f $(if ($ok) { "PASSED" } else { "FAILED" }), $failedStep)
Write-Log "Result JSON: $resultJsonFile"
Write-Log "Log: $logFile"
if ($ok) { exit 0 } else { exit 1 }
