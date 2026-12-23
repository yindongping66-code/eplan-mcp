using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EplanMcp.Server;

/// <summary>
/// 管理 Worker 子进程（真实 EPLAN Worker，net48 独立进程；或 MockWorker），
/// 逐行 JSON-RPC 2.0 over stdin/stdout 通信（内部协议见 Contracts.cs）。
///
/// 语义：
/// - 发现顺序：EPLAN_MCP_WORKER 显式路径 &gt; 同目录 EplanMcp.Worker.exe（及无扩展名
///   apphost）&gt; MockWorker（仅 EPLAN_MCP_ALLOW_MOCK=1，或显式指向 mock 命名的
///   可执行文件时）。绝不静默回退 mock。
/// - 启动握手校验 protocolVersion=1、mode=real|mock、mock 许可；不符拒绝使用该
///   Worker 并返回结构化错误，Server 不崩溃。
/// - 串行 + 有界队列：同一时间一个在途调用，等待者上限 EPLAN_MCP_MAX_QUEUE，
///   超出立即返回可重试的 QUEUE_FULL。
/// - 发送后超时/取消：写操作标 outcomeUnknown 并毒化后续写，直到迟到响应到达
///   或 Worker 重启；只读操作不毒化。绝不把未知结果伪装成已回滚。
/// - Worker 崩溃：后续调用自动重启并重新握手，信封 warnings 明示代数。
/// - 写操作自动备份：带 project_path 的写工具在转发前把工程目录复制到
///   &lt;工程目录&gt;.backup-&lt;yyyyMMddHHmmss&gt;（同在白名单内）；备份失败返回
///   BACKUP_FAILED 并中止，不转发。project_create（新建）与只读工具不备份。
///   备份路径放信封顶层 backupPath（可为 null）。
/// - 审计日志：每次工具调用一行 JSON（时间/operationId/工具/风险/ok/耗时/mode/mock/
///   错误码）到 EPLAN_MCP_AUDIT_LOG 或 logs/audit.log；不记参数内容与密钥。
/// - 所有工具结果都是结构化 JSON 信封字符串。
/// </summary>
public sealed class WorkerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string[] RealNames = { "EplanMcp.Worker.exe", "EplanMcp.Worker" };
    private static readonly string[] MockNames = { "EplanMcp.MockWorker.exe", "EplanMcp.MockWorker" };

    public ServerPolicy Policy { get; }
    private readonly AuditLog _audit;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _inSystem;
    private long _nextId;
    private bool _disposed;

    private readonly object _stateLock = new();
    private Process? _proc;
    private StreamWriter? _stdin;
    private int _generation;
    private bool _workerDead = true;
    private string _mode = "unknown"; // real | mock | unknown
    private bool _mock;
    private JsonObject? _handshake;
    private string? _workerPath;
    private bool _explicitWorker;
    private string? _lastWorkerError;

    private readonly ConcurrentDictionary<long, Pending> _pending = new();
    private long? _poisonedId;
    private string? _poisonedMethod;
    private string? _poisonedOperationId;
    private DateTimeOffset? _poisonedAt;
    private string? _poisonedBackupPath;
    private string? _lastBackupPath;

    private sealed class Pending
    {
        public required TaskCompletionSource<JsonNode?> Tcs { get; init; }
        public required string Method { get; init; }
        public required bool ReadOnly { get; init; }
        public required string OperationId { get; init; }
    }

    private sealed record CoreResult(JsonNode? Result, List<string> Warnings, string? BackupPath);

    public WorkerClient()
    {
        // 构造不启动 Worker、不抛业务错：发现/握手失败以结构化信封呈现，Server 保持可用。
        // 策略配置本身非法（例如允许根不是绝对路径）会在此抛错让启动失败，避免带病运行。
        Policy = ServerPolicy.FromEnvironment();
        _audit = new AuditLog(Policy.AuditLogPath);
    }

    // ---------- 对外执行入口 ----------

    /// <summary>执行一次 Worker 调用，永远返回 JSON 信封字符串（不抛业务异常）。含审计。</summary>
    public async Task<string> ExecuteAsync(WorkerCall call, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var core = await ExecuteCoreAsync(call, ct);
            stopwatch.Stop();
            RecordAudit(call.ToolName, call.Risk, call.OperationId, ok: true,
                stopwatch.ElapsedMilliseconds, errorCode: null);
            return SuccessEnvelope(call.Risk, call.OperationId, core.Result, core.Warnings, core.BackupPath);
        }
        catch (EplanErrorException ex)
        {
            stopwatch.Stop();
            RecordAudit(call.ToolName, call.Risk, call.OperationId, ok: false,
                stopwatch.ElapsedMilliseconds, ex.Code);
            return ErrorEnvelope(call.Risk, call.OperationId, ex);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            RecordAudit(call.ToolName, call.Risk, call.OperationId, ok: false,
                stopwatch.ElapsedMilliseconds, "INTERNAL_ERROR");
            return ErrorEnvelope(call.Risk, call.OperationId,
                new EplanErrorException("INTERNAL_ERROR", "Server 内部错误：" + ex.Message));
        }
    }

    /// <summary>
    /// eplan_capabilities：转发 Worker capabilities 并合并 Server/策略文档。
    /// Worker 不可用时 ok=false，但仍返回 Server 侧文档（result 为部分结果）。
    /// </summary>
    public async Task<string> CapabilitiesAsync(string operationId, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var call = new WorkerCall("capabilities", new JsonObject(), "R0", true,
            operationId, "eplan_capabilities");
        try
        {
            var core = await ExecuteCoreAsync(call, ct);
            var document = BuildCapabilitiesDocument(core.Result, null);
            stopwatch.Stop();
            RecordAudit(call.ToolName, call.Risk, operationId, true,
                stopwatch.ElapsedMilliseconds, null);
            return SuccessEnvelope("R0", operationId, document, core.Warnings, backupPath: null);
        }
        catch (EplanErrorException ex)
        {
            var document = BuildCapabilitiesDocument(null, ex);
            ex.PartialResult = document;
            stopwatch.Stop();
            RecordAudit(call.ToolName, call.Risk, operationId, false,
                stopwatch.ElapsedMilliseconds, ex.Code);
            return ErrorEnvelope("R0", operationId, ex);
        }
        catch (Exception ex)
        {
            var err = new EplanErrorException("INTERNAL_ERROR", "Server 内部错误：" + ex.Message);
            err.PartialResult = BuildCapabilitiesDocument(null, err);
            stopwatch.Stop();
            RecordAudit(call.ToolName, call.Risk, operationId, false,
                stopwatch.ElapsedMilliseconds, err.Code);
            return ErrorEnvelope("R0", operationId, err);
        }
    }

    /// <summary>
    /// 工具层在转发前校验失败时记审计（转发后的调用由 ExecuteAsync 记，避免重复）。
    /// 只记元数据，绝不记参数内容与密钥。
    /// </summary>
    public void RecordAudit(string tool, string risk, string operationId, bool ok,
        long durationMs, string? errorCode)
    {
        var (mode, mock, generation, _) = Snapshot();
        _audit.Write(new JsonObject
        {
            ["ts"] = DateTimeOffset.UtcNow.ToString("o"),
            ["kind"] = "tool",
            ["operationId"] = operationId,
            ["tool"] = tool,
            ["risk"] = risk,
            ["ok"] = ok,
            ["errorCode"] = errorCode,
            ["mode"] = mode,
            ["mock"] = mock,
            ["workerGeneration"] = generation,
            ["durationMs"] = durationMs
        });
    }

    public (string Mode, bool Mock, int Generation, bool Running) Snapshot()
    {
        lock (_stateLock)
            return (_mode, _mock, _generation, _proc is { HasExited: false } && !_workerDead);
    }

    // ---------- 核心：队列、截止、毒化、备份、重启 ----------

    private async Task<CoreResult> ExecuteCoreAsync(WorkerCall call, CancellationToken ct)
    {
        if (_disposed)
            throw EplanErrorException.WorkerUnavailable("Server 正在关闭，Worker 不可用。", retryable: false);

        var timeout = TimeSpan.FromSeconds(Policy.TimeoutSec);
        var deadline = DateTimeOffset.UtcNow + timeout;
        var warnings = new List<string>();

        // 有界队列：1 个在途 + MaxQueue 个等待者，超出立即返回可重试错误。
        if (Interlocked.Increment(ref _inSystem) > 1 + Policy.MaxQueue)
        {
            Interlocked.Decrement(ref _inSystem);
            throw new EplanErrorException("QUEUE_FULL",
                $"Worker 调用队列已满（在途 1 + 等待上限 {Policy.MaxQueue}），请稍后重试。",
                retryable: true,
                details: new JsonObject { ["maxQueue"] = Policy.MaxQueue });
        }

        var gateAcquired = false;
        string? backupPath = null;
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(timeout);
            try
            {
                await _gate.WaitAsync(waitCts.Token);
                gateAcquired = true;
            }
            catch (OperationCanceledException)
            {
                // 发送前取消/排队超时：请求从未发出，确定未执行。
                if (ct.IsCancellationRequested)
                    throw new EplanErrorException("CANCELLED",
                        "调用在发送给 Worker 前被取消，未执行。", retryable: true);
                throw new EplanErrorException("QUEUE_TIMEOUT",
                    $"排队等待超过 {Policy.TimeoutSec} 秒，未发送、未执行。",
                    retryable: true,
                    details: new JsonObject { ["timeoutSec"] = Policy.TimeoutSec });
            }

            if (ct.IsCancellationRequested)
                throw new EplanErrorException("CANCELLED", "调用在发送给 Worker 前被取消，未执行。",
                    retryable: true);
            if (DateTimeOffset.UtcNow >= deadline)
                throw new EplanErrorException("DEADLINE_EXCEEDED",
                    "截止时间已过，未发送、未执行。", retryable: true);

            // 只读/删除策略纵深防御（工具层已按语义检查；此处兜底）。
            if (!call.ReadOnly)
                Policy.CheckWritable(call.ToolName, call.Risk);
            else
                ServerPolicy.CheckDeleteDenied(call.ToolName);

            warnings.AddRange(await EnsureWorkerAsync(deadline, ct));

            // 毒化检查 + TTL 自动恢复：毒化年龄超阈值则杀 Worker 重启
            // （绝不自动重试原写；信封 warnings 明示未知结果与备份路径）。
            string? poisonRestartWarning = null;
            lock (_stateLock)
            {
                if (_poisonedId is not null)
                {
                    var threshold = Policy.PoisonRestartSec < 0
                        ? Policy.TimeoutSec : Policy.PoisonRestartSec;
                    var age = _poisonedAt is { } at
                        ? (DateTimeOffset.UtcNow - at).TotalSeconds : 0;
                    if (threshold > 0 && age >= threshold)
                    {
                        poisonRestartWarning =
                            $"上一次调用 {_poisonedMethod}（{_poisonedOperationId}）超时后毒化已 {age:0} 秒" +
                            $"（阈值 {threshold} 秒），已自动重启 Worker；原写结果仍未知，未自动重试，" +
                            $"写前备份：{_poisonedBackupPath ?? "无"}。请核对工程状态后再继续。";
                        _poisonedId = null; _poisonedMethod = null;
                        _poisonedOperationId = null; _poisonedAt = null;
                        _poisonedBackupPath = null;
                    }
                    else if (!call.ReadOnly)
                        throw EplanErrorException.WorkerUnavailable(
                            $"上一次调用 {_poisonedMethod}（{_poisonedOperationId}）发送后超时/取消，结果未知；" +
                            "在迟到响应到达、毒化 TTL 自动重启或 eplan_worker_restart 前拒绝后续写操作。",
                            retryable: true, outcomeUnknown: true,
                            details: new JsonObject
                            {
                                ["poisonedMethod"] = _poisonedMethod,
                                ["poisonedOperationId"] = _poisonedOperationId,
                                ["poisonedAt"] = _poisonedAt?.ToString("o"),
                                ["poisonedBackupPath"] = _poisonedBackupPath,
                                ["poisonAgeSec"] = age,
                                ["poisonRestartSec"] = threshold
                            });
                }
            }
            if (poisonRestartWarning is not null)
            {
                CleanupProcess();
                warnings.Add(poisonRestartWarning);
                warnings.AddRange(await EnsureWorkerAsync(deadline, ct));
            }

            // 写操作自动备份（串行门内、转发前）：失败即中止，不转发。
            if (!call.ReadOnly && call.BackupProjectPath is not null)
            {
                var (path, backupWarnings) = BackupProjectDirectory(call.BackupProjectPath);
                backupPath = path;
                lock (_stateLock) _lastBackupPath = path;
                warnings.AddRange(backupWarnings);
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new EplanErrorException("DEADLINE_EXCEEDED",
                    "截止时间已过，未发送、未执行。", retryable: true);

            var result = await SendAndWaitAsync(call, deadline, remaining, ct);
            return new CoreResult(result, warnings, backupPath);
        }
        catch (EplanErrorException ex)
        {
            // 备份已完成但后续失败时，把 backupPath 如实带回信封。
            ex.BackupPath ??= backupPath;
            throw;
        }
        finally
        {
            if (gateAcquired) _gate.Release();
            Interlocked.Decrement(ref _inSystem);
        }
    }

    // ---------- 写前自动备份 ----------

    /// <summary>
    /// 把工程目录复制到 &lt;工程目录&gt;.backup-&lt;yyyyMMddHHmmss&gt;。
    /// project_path 可以是工程目录（.elk 目录）或工程内文件（取其所在目录）。
    /// 任何失败都抛 BACKUP_FAILED，调用方不得继续转发。
    /// </summary>
    private (string BackupPath, List<string> Warnings) BackupProjectDirectory(string projectPath)
    {
        var warnings = new List<string>();
        string sourceDir;
        if (Directory.Exists(projectPath))
        {
            sourceDir = projectPath;
        }
        else if (File.Exists(projectPath))
        {
            sourceDir = Path.GetDirectoryName(Path.GetFullPath(projectPath))
                        ?? throw EplanErrorException.BackupFailed(
                            $"无法确定工程目录（project_path={projectPath}），已中止写操作，未转发。",
                            new JsonObject { ["projectPath"] = projectPath });
        }
        else
        {
            throw EplanErrorException.BackupFailed(
                $"工程目录不存在，无法在写前备份，已中止写操作，未转发：{projectPath}",
                new JsonObject { ["projectPath"] = projectPath });
        }

        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        var backupPath = sourceDir.TrimEnd('\\', '/') + ".backup-" + stamp;
        for (var i = 2; Directory.Exists(backupPath) || File.Exists(backupPath); i++)
            backupPath = sourceDir.TrimEnd('\\', '/') + ".backup-" + stamp + "-" + i;

        if (!Policy.IsPathAllowed(backupPath))
            throw EplanErrorException.BackupFailed(
                $"备份目标不在白名单根内，已中止写操作，未转发：{backupPath}",
                new JsonObject
                {
                    ["projectPath"] = projectPath,
                    ["backupPath"] = backupPath,
                    ["allowedRoots"] = JsonRead.Strings(Policy.AllowedRoots)
                });

        try
        {
            var skippedLinks = CopyDirectory(sourceDir, backupPath);
            if (skippedLinks > 0)
                warnings.Add($"备份时跳过 {skippedLinks} 个符号链接/重解析点（不跟随，避免循环与越界复制）。");
            warnings.Add($"写前已备份工程目录到 {backupPath}。");
            PruneOldBackups(sourceDir, warnings);
            return (backupPath, warnings);
        }
        catch (Exception ex)
        {
            // 清理本次创建的残缺备份目录，避免误当完整备份；清理失败只警告。
            try
            {
                if (Directory.Exists(backupPath))
                    Directory.Delete(backupPath, recursive: true);
            }
            catch (Exception cleanupEx)
            {
                warnings.Add($"残缺备份目录清理失败，请人工检查：{backupPath}（{cleanupEx.Message}）");
            }
            throw EplanErrorException.BackupFailed(
                $"工程备份失败，已中止写操作，未转发：{ex.Message}",
                new JsonObject
                {
                    ["projectPath"] = projectPath,
                    ["backupPath"] = backupPath
                });
        }
    }

    /// <summary>
    /// 备份保留策略：同工程 .backup-* 目录只保留最近 BackupKeep 份
    /// （按名称时间戳排序），更旧的删除并在 warnings 列明；
    /// BackupKeep=0 不清理。只删本工具生成的备份目录，不碰工程本身。
    /// </summary>
    private void PruneOldBackups(string sourceDir, List<string> warnings)
    {
        if (Policy.BackupKeep <= 0) return;
        try
        {
            var trimmed = sourceDir.TrimEnd('\\', '/');
            var parent = Path.GetDirectoryName(trimmed);
            var name = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name))
                return;
            var backups = Directory.GetDirectories(parent, name + ".backup-*")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var old in backups.Skip(Policy.BackupKeep))
            {
                try
                {
                    Directory.Delete(old, recursive: true);
                    warnings.Add($"已按保留策略删除旧备份（保留最近 {Policy.BackupKeep} 份）：{old}");
                }
                catch (Exception ex)
                {
                    warnings.Add($"旧备份清理失败，请人工检查：{old}（{ex.Message}）");
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"备份保留清理失败（不影响本次写操作）：{ex.Message}");
        }
    }

    private static int CopyDirectory(string sourceDir, string destDir)
    {
        var skippedLinks = 0;
        var stack = new Stack<(string Source, string Dest)>();
        stack.Push((sourceDir, destDir));
        while (stack.Count > 0)
        {
            var (source, dest) = stack.Pop();
            Directory.CreateDirectory(dest);
            foreach (var file in Directory.GetFiles(source))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    skippedLinks++;
                    continue;
                }
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: false);
            }
            foreach (var sub in Directory.GetDirectories(source))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                {
                    skippedLinks++;
                    continue;
                }
                stack.Push((sub, Path.Combine(dest, Path.GetFileName(sub))));
            }
        }
        return skippedLinks;
    }

    // ---------- 发送与等待 ----------

    private async Task<JsonNode?> SendAndWaitAsync(
        WorkerCall call, DateTimeOffset deadline, TimeSpan remaining, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var pending = new Pending
        {
            Tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously),
            Method = call.Method,
            ReadOnly = call.ReadOnly,
            OperationId = call.OperationId
        };

        var parameters = (JsonObject)call.Params.DeepClone();
        AddCamelCaseAliases(parameters);
        parameters["_meta"] = new JsonObject
        {
            ["operationId"] = call.OperationId,
            ["deadlineUnixMs"] = deadline.ToUnixTimeMilliseconds(),
            ["risk"] = call.Risk,
            ["readOnly"] = call.ReadOnly,
            ["tool"] = call.ToolName,
            ["clientVersion"] = EplanContract.ProductVersion,
            ["workerGeneration"] = Snapshot().Generation
        };

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = call.Method,
            ["params"] = parameters
        };
        var line = request.ToJsonString();
        var bytes = Encoding.UTF8.GetByteCount(line);
        if (bytes > Policy.MaxRequestBytes)
            throw new EplanErrorException("PAYLOAD_TOO_LARGE",
                $"请求载荷 {bytes} 字节超过上限 {Policy.MaxRequestBytes} 字节，未发送。",
                details: new JsonObject { ["bytes"] = bytes, ["maxBytes"] = Policy.MaxRequestBytes });

        _pending[id] = pending;
        StreamWriter stdin;
        lock (_stateLock)
        {
            if (_stdin is null || _workerDead)
            {
                _pending.TryRemove(id, out _);
                throw EplanErrorException.WorkerUnavailable("Worker 不可用（未启动或已退出），未发送。");
            }
            stdin = _stdin;
        }

        try
        {
            await stdin.WriteLineAsync(line.AsMemory(), ct);
            await stdin.FlushAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // 写出阶段被取消：无法确定 Worker 是否已收到整行，按发送后未知处理（写操作）。
            if (!call.ReadOnly) Poison(id, call);
            else _pending.TryRemove(id, out _);
            throw new EplanErrorException("CANCELLED",
                call.ReadOnly
                    ? "调用在发送过程中被取消（只读操作，无工程修改）。"
                    : "调用在发送过程中被取消，Worker 是否已执行未知；后续写已被毒化直至迟到响应或重启。",
                retryable: false, outcomeUnknown: !call.ReadOnly);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            MarkWorkerDead();
            throw EplanErrorException.WorkerUnavailable(
                "向 Worker 发送请求失败，Worker 可能已崩溃；下一次调用将尝试重启。原因：" + ex.Message,
                outcomeUnknown: !call.ReadOnly);
        }

        try
        {
            var result = await pending.Tcs.Task.WaitAsync(remaining, ct);
            return UnwrapResult(call, result);
        }
        catch (TimeoutException)
        {
            // 写操作保留 pending：迟到响应到达时清毒。结果未知，绝不伪装失败已回滚。
            if (!call.ReadOnly) Poison(id, call);
            else _pending.TryRemove(id, out _);
            throw new EplanErrorException(
                call.ReadOnly ? "TIMEOUT" : "TIMEOUT_UNKNOWN",
                call.ReadOnly
                    ? $"{call.Method} 在 {Policy.TimeoutSec} 秒内未返回（只读操作，无工程修改）。"
                    : $"{call.Method} 在 {Policy.TimeoutSec} 秒内未返回，是否已执行未知；" +
                      "后续写已被毒化直至迟到响应或 Worker 重启。可调大 EPLAN_MCP_TIMEOUT_SEC。",
                retryable: false, outcomeUnknown: !call.ReadOnly,
                details: new JsonObject { ["method"] = call.Method, ["timeoutSec"] = Policy.TimeoutSec });
        }
        catch (OperationCanceledException)
        {
            if (!call.ReadOnly) Poison(id, call);
            else _pending.TryRemove(id, out _);
            throw new EplanErrorException("CANCELLED",
                call.ReadOnly
                    ? "调用发送后被取消（只读操作，无工程修改）。"
                    : "调用发送后被取消，Worker 是否已执行未知；后续写已被毒化直至迟到响应或重启。",
                retryable: false, outcomeUnknown: !call.ReadOnly);
        }
    }

    /// <summary>
    /// params 顶层 snake_case 键同时提供 camelCase 别名（project_path → projectPath），
    /// 让 Worker 侧两种命名都能读；原键保留不删。
    /// </summary>
    private static void AddCamelCaseAliases(JsonObject parameters)
    {
        foreach (var key in parameters.Select(kv => kv.Key).ToList())
        {
            if (!key.Contains('_')) continue;
            var parts = key.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var camel = parts[0] + string.Concat(parts.Skip(1)
                .Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
            if (!parameters.ContainsKey(camel))
                parameters[camel] = parameters[key]?.DeepClone();
        }
    }

    /// <summary>容忍 Worker 以 result.ok=false + result.error 报告失败（协议正道是 JSON-RPC error）。</summary>
    private static JsonNode? UnwrapResult(WorkerCall call, JsonNode? result)
    {
        if (result is JsonObject obj
            && JsonRead.GetBool(obj, "ok") == false
            && obj["error"] is JsonObject err)
        {
            var ex = ParseStructuredError(err, call.ReadOnly);
            ex.PartialResult = result.DeepClone();
            throw ex;
        }
        return result;
    }

    private static EplanErrorException ParseStructuredError(JsonObject err, bool readOnly)
    {
        var code = JsonRead.GetString(err, "code") ?? "INTERNAL_ERROR";
        var message = JsonRead.GetString(err, "message") ?? "Worker 返回错误";
        var retryable = JsonRead.GetBool(err, "retryable") ?? false;
        var outcomeUnknown = JsonRead.GetBool(err, "outcomeUnknown") ?? false;
        var details = err["details"] as JsonObject ?? new JsonObject();
        return new EplanErrorException(code, message, retryable,
            outcomeUnknown && !readOnly, (JsonObject)details.DeepClone());
    }

    private void Poison(long id, WorkerCall call)
    {
        lock (_stateLock)
        {
            _poisonedId = id;
            _poisonedMethod = call.Method;
            _poisonedOperationId = call.OperationId;
            _poisonedAt = DateTimeOffset.UtcNow;
            _poisonedBackupPath = _lastBackupPath;
        }
    }

    // ---------- Worker 发现、启动、握手、重启 ----------

    private (string Path, bool Explicit, bool MockNamed) DiscoverWorker()
    {
        if (Policy.ExplicitWorkerPath is { } explicitPath)
        {
            if (!File.Exists(explicitPath))
                throw EplanErrorException.WorkerUnavailable(
                    $"EPLAN_MCP_WORKER 指向的文件不存在：{explicitPath}", retryable: false);
            var full = Path.GetFullPath(explicitPath);
            var mockNamed = Path.GetFileName(full).Contains("mock", StringComparison.OrdinalIgnoreCase);
            return (full, true, mockNamed);
        }

        var baseDir = AppContext.BaseDirectory;
        foreach (var name in RealNames)
        {
            var candidate = Path.Combine(baseDir, name);
            if (File.Exists(candidate)) return (candidate, false, false);
        }

        var mockFound = MockNames
            .Select(n => Path.Combine(baseDir, n))
            .FirstOrDefault(File.Exists);
        if (mockFound is not null)
        {
            if (Policy.AllowMock) return (mockFound, false, true);
            throw EplanErrorException.PolicyDenied(
                "同目录只有 MockWorker，Server 不会静默回退到 Mock。" +
                "如需 mock 联调，请设置 EPLAN_MCP_ALLOW_MOCK=1，或用 EPLAN_MCP_WORKER 显式指向 MockWorker；" +
                "真实运行请放置 EplanMcp.Worker(.exe) 或用 EPLAN_MCP_WORKER 指向真实 Worker。",
                new JsonObject { ["mockWorkerFound"] = mockFound, ["allowMock"] = false });
        }

        throw EplanErrorException.WorkerUnavailable(
            $"找不到 Worker 可执行文件（在 {baseDir} 查找 {string.Join("、", RealNames)}）。" +
            "请用 EPLAN_MCP_WORKER 指向真实 Worker，或在允许 mock 时指向 MockWorker。",
            retryable: false,
            details: new JsonObject { ["searchedDirectory"] = baseDir });
    }

    /// <summary>确保 Worker 运行且握手通过；崩溃后自动重启。调用方持有 _gate。</summary>
    private async Task<List<string>> EnsureWorkerAsync(DateTimeOffset deadline, CancellationToken ct)
    {
        var warnings = new List<string>();
        lock (_stateLock)
        {
            if (_proc is { HasExited: false } && !_workerDead && _handshake is not null)
                return warnings;
        }

        lock (_stateLock)
        {
            // Worker 重启后毒化状态随旧进程消亡；旧写结果仍未知，已在当时信封中报告。
            _poisonedId = null;
            _poisonedMethod = null;
            _poisonedOperationId = null;
            _poisonedAt = null;
            _poisonedBackupPath = null;
        }
        CleanupProcess();

        var (path, explicitWorker, mockNamed) = DiscoverWorker();
        var mockAllowed = Policy.AllowMock || (explicitWorker && mockNamed);

        Process proc;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory
            };
            proc = Process.Start(psi)
                   ?? throw new InvalidOperationException("Process.Start 返回空");
        }
        catch (Exception ex)
        {
            lock (_stateLock) { _lastWorkerError = ex.Message; _mode = "unknown"; _mock = false; }
            throw EplanErrorException.WorkerUnavailable($"无法启动 Worker（{path}）：{ex.Message}");
        }

        int generation;
        lock (_stateLock)
        {
            _proc = proc;
            _stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false));
            _workerDead = false;
            _handshake = null;
            _workerPath = path;
            _explicitWorker = explicitWorker;
            generation = ++_generation;
        }
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null) Console.Error.WriteLine("[worker] " + e.Data);
        };
        proc.BeginErrorReadLine();
        _ = Task.Run(() => PumpAsync(proc, generation));

        try
        {
            var handshake = await HandshakeAsync(deadline, ct);
            var mode = JsonRead.GetString(handshake, "mode")?.ToLowerInvariant();
            var mockFlag = JsonRead.GetBool(handshake, "mock") ?? false;
            var protocol = JsonRead.GetLong(handshake, "protocolVersion");
            var product = JsonRead.GetString(handshake, "product");
            if (protocol != EplanContract.ProtocolVersion)
                throw new EplanErrorException("UNSUPPORTED",
                    $"Worker 协议版本不匹配：期望 {EplanContract.ProtocolVersion}，实际 {(protocol?.ToString() ?? "缺失")}。拒绝使用该 Worker。",
                    details: new JsonObject
                    {
                        ["expectedProtocolVersion"] = EplanContract.ProtocolVersion,
                        ["actualProtocolVersion"] = protocol
                    });
            if (product is not null && product != EplanContract.Product)
                throw new EplanErrorException("UNSUPPORTED",
                    $"Worker 握手 product 不匹配：期望 {EplanContract.Product}，实际 {product}。拒绝使用该 Worker。");
            if (mode is not ("real" or "mock"))
                throw new EplanErrorException("UNSUPPORTED",
                    $"Worker 握手 mode 无效（只能是 real/mock）：{mode ?? "缺失"}。拒绝使用该 Worker。");
            var isMock = mode == "mock" || mockFlag;
            if (isMock && !mockAllowed)
                throw EplanErrorException.PolicyDenied(
                    "Worker 报告 mode=mock，但 mock 未获允许（需 EPLAN_MCP_ALLOW_MOCK=1，" +
                    "或用 EPLAN_MCP_WORKER 显式指向 mock 命名的可执行文件）。拒绝静默使用 Mock。",
                    new JsonObject { ["workerPath"] = path, ["mode"] = mode });

            lock (_stateLock)
            {
                _handshake = handshake;
                _mode = isMock ? "mock" : "real";
                _mock = isMock;
                _lastWorkerError = null;
            }
            if (generation > 1)
                warnings.Add($"Worker 已重启（第 {generation} 代）；重启前的 Worker 内存状态已丢失，不做连续性伪造。");
            if (isMock)
                warnings.Add("MOCK Worker：所有结果均为模拟，不接触真实 EPLAN 工程。");
            return warnings;
        }
        catch (Exception ex)
        {
            CleanupProcess();
            lock (_stateLock)
            {
                _mode = "unknown";
                _mock = false;
                _handshake = null;
                _lastWorkerError = ex.Message;
            }
            if (ex is EplanErrorException) throw;
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                throw new EplanErrorException("CANCELLED", "Worker 启动/握手期间被取消，未执行任何操作。",
                    retryable: true);
            throw EplanErrorException.WorkerUnavailable("Worker 启动/握手失败：" + ex.Message);
        }
    }

    private async Task<JsonObject> HandshakeAsync(DateTimeOffset deadline, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var pending = new Pending
        {
            Tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously),
            Method = "handshake",
            ReadOnly = true,
            OperationId = EplanContract.NewOperationId()
        };
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "handshake",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = EplanContract.ProtocolVersion,
                ["client"] = new JsonObject
                {
                    ["name"] = EplanContract.ServerName,
                    ["version"] = EplanContract.ProductVersion
                },
                ["policy"] = Policy.ToJson(),
                ["_meta"] = new JsonObject
                {
                    ["operationId"] = pending.OperationId,
                    ["deadlineUnixMs"] = deadline.ToUnixTimeMilliseconds(),
                    ["risk"] = "R0",
                    ["readOnly"] = true
                }
            }
        };

        _pending[id] = pending;
        StreamWriter stdin;
        lock (_stateLock) stdin = _stdin ?? throw EplanErrorException.WorkerUnavailable("Worker stdin 不可用。");
        await stdin.WriteLineAsync(request.ToJsonString().AsMemory(), ct);
        await stdin.FlushAsync(ct);

        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) remaining = TimeSpan.FromSeconds(1);
        JsonNode? result;
        try
        {
            result = await pending.Tcs.Task.WaitAsync(remaining, ct);
        }
        catch (TimeoutException)
        {
            _pending.TryRemove(id, out _);
            throw EplanErrorException.WorkerUnavailable(
                $"Worker 握手在 {Policy.TimeoutSec} 秒内未返回。");
        }
        if (result is not JsonObject obj)
            throw EplanErrorException.WorkerUnavailable("Worker 握手返回不是 JSON 对象。");
        return obj;
    }

    private void CleanupProcess()
    {
        Process? proc;
        lock (_stateLock)
        {
            proc = _proc;
            _proc = null;
            _stdin = null;
            _workerDead = true;
        }
        if (proc is null) return;
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
        try { proc.Dispose(); } catch { /* 忽略 */ }
    }

    private void MarkWorkerDead()
    {
        lock (_stateLock) _workerDead = true;
    }

    // ---------- Worker stdout 泵：有界行长、迟到响应清毒、崩溃传播 ----------

    private async Task PumpAsync(Process proc, int generation)
    {
        var reader = proc.StandardOutput;
        var sb = new StringBuilder();
        var oversized = false;
        var buffer = new char[8192];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var c = buffer[i];
                    if (c == '\n')
                    {
                        HandleWorkerLine(sb.ToString(), oversized);
                        sb.Clear();
                        oversized = false;
                    }
                    else if (c != '\r')
                    {
                        if (sb.Length < Policy.MaxResponseBytes) sb.Append(c);
                        else oversized = true; // 继续排空该行，保持流同步
                    }
                }
            }
            if (sb.Length > 0) HandleWorkerLine(sb.ToString(), oversized);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[worker-client] pump error: " + ex.Message);
        }
        finally
        {
            bool isCurrent;
            lock (_stateLock)
            {
                isCurrent = generation == _generation;
                if (isCurrent) _workerDead = true;
            }
            if (isCurrent)
            {
                foreach (var kv in _pending)
                {
                    if (_pending.TryRemove(kv.Key, out var p))
                        p.Tcs.TrySetException(EplanErrorException.WorkerUnavailable(
                            "Worker 进程已退出或 stdout 已关闭；下一次调用将尝试重启。",
                            outcomeUnknown: !p.ReadOnly));
                }
            }
        }
    }

    private void HandleWorkerLine(string line, bool oversized)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        JsonNode? msg;
        try { msg = JsonNode.Parse(line); }
        catch
        {
            Console.Error.WriteLine("[worker-client] 忽略非 JSON Worker 输出行（长度 " + line.Length + "）");
            return;
        }
        if (msg is not JsonObject obj) return;
        var id = JsonRead.GetLong(obj, "id") ?? 0;
        if (id == 0) return;

        // 迟到响应到达：清毒（即使原调用已超时返回）。
        lock (_stateLock)
        {
            if (_poisonedId == id)
            {
                _poisonedId = null;
                _poisonedMethod = null;
                _poisonedOperationId = null;
                _poisonedAt = null;
                _poisonedBackupPath = null;
            }
        }

        if (!_pending.TryRemove(id, out var pending)) return;

        if (oversized)
        {
            pending.Tcs.TrySetException(new EplanErrorException("PAYLOAD_TOO_LARGE",
                $"Worker 响应超过上限 {Policy.MaxResponseBytes / 1024 / 1024} MB，结果已丢弃；请分页或缩小范围。",
                outcomeUnknown: !pending.ReadOnly,
                details: new JsonObject { ["maxResponseBytes"] = Policy.MaxResponseBytes }));
            return;
        }

        if (obj["error"] is JsonObject err)
        {
            if (err["data"] is JsonObject data && JsonRead.GetString(data, "code") is not null)
            {
                pending.Tcs.TrySetException(ParseStructuredError(data, pending.ReadOnly));
            }
            else
            {
                var numeric = JsonRead.GetLong(err, "code") ?? -1;
                var message = JsonRead.GetString(err, "message") ?? "worker error";
                var code = numeric switch
                {
                    -32602 => "VALIDATION_ERROR",
                    -32601 => "NOT_IMPLEMENTED",
                    -32700 or -32600 => "VALIDATION_ERROR",
                    _ => "INTERNAL_ERROR"
                };
                pending.Tcs.TrySetException(new EplanErrorException(code, message,
                    outcomeUnknown: false,
                    details: new JsonObject { ["workerErrorCode"] = numeric }));
            }
        }
        else
        {
            pending.Tcs.TrySetResult(obj["result"]?.DeepClone());
        }
    }

    // ---------- 信封与能力文档 ----------

    public string SuccessEnvelope(string risk, string operationId, JsonNode? result,
        IEnumerable<string>? warnings = null, string? backupPath = null)
    {
        var (mode, mock, generation, _) = Snapshot();
        var warn = CollectWarnings(result, warnings, mock);
        if (JsonRead.GetBool(result, "mock") == true && !mock)
        {
            mock = true;
            mode = "mock";
            warn.Add("Worker 结果标注 mock=true，已按 Mock 呈现。");
        }
        var envelope = new JsonObject
        {
            ["ok"] = true,
            ["operationId"] = operationId,
            ["mode"] = mode,
            ["mock"] = mock,
            ["risk"] = risk,
            ["warnings"] = JsonRead.Strings(warn),
            ["backupPath"] = backupPath,
            ["serverVersion"] = EplanContract.ProductVersion,
            ["protocolVersion"] = EplanContract.ProtocolVersion,
            ["workerGeneration"] = generation,
            ["result"] = result?.DeepClone()
        };
        return envelope.ToJsonString(Pretty);
    }

    public string ErrorEnvelope(string risk, string operationId, EplanErrorException error,
        IEnumerable<string>? warnings = null)
    {
        var (mode, mock, generation, _) = Snapshot();
        var warn = CollectWarnings(error.PartialResult, warnings, mock);
        if (mode == "unknown")
            warn.Add("Worker mode 未知（未启动或握手失败）；不得把本结果当作真实 EPLAN 结果。");
        var envelope = new JsonObject
        {
            ["ok"] = false,
            ["operationId"] = operationId,
            ["mode"] = mode,
            ["mock"] = mock,
            ["risk"] = risk,
            ["warnings"] = JsonRead.Strings(warn),
            ["backupPath"] = error.BackupPath,
            ["serverVersion"] = EplanContract.ProductVersion,
            ["protocolVersion"] = EplanContract.ProtocolVersion,
            ["workerGeneration"] = generation,
            ["error"] = error.ToJson(),
            ["result"] = error.PartialResult?.DeepClone()
        };
        return envelope.ToJsonString(Pretty);
    }

    private static List<string> CollectWarnings(JsonNode? result, IEnumerable<string>? warnings, bool mock)
    {
        var warn = new List<string>();
        if (warnings != null) warn.AddRange(warnings);
        if (result is JsonObject obj && obj["warnings"] is JsonArray arr)
        {
            foreach (var w in arr)
                if (w is JsonValue v && v.TryGetValue<string>(out var s)) warn.Add(s);
        }
        if (mock && !warn.Any(w => w.Contains("MOCK", StringComparison.OrdinalIgnoreCase)))
            warn.Add("MOCK Worker：所有结果均为模拟，不接触真实 EPLAN 工程。");
        return warn.Distinct().ToList();
    }

    public JsonObject PoisonJson()
    {
        lock (_stateLock)
        {
            if (_poisonedId is null) return new JsonObject { ["poisoned"] = false };
            return new JsonObject
            {
                ["poisoned"] = true,
                ["method"] = _poisonedMethod,
                ["operationId"] = _poisonedOperationId,
                ["poisonedAt"] = _poisonedAt?.ToString("o"),
                ["backupPath"] = _poisonedBackupPath,
                ["ageSec"] = _poisonedAt is { } at
                    ? (DateTimeOffset.UtcNow - at).TotalSeconds : 0
            };
        }
    }

    /// <summary>eplan_worker_restart：杀 Worker 并重新握手（confirm 由工具层校验）。</summary>
    public async Task<string> RestartWorkerAsync(string operationId, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Policy.TimeoutSec);
        await _gate.WaitAsync(ct);
        try
        {
            var poison = PoisonJson();
            CleanupProcess();
            lock (_stateLock)
            {
                _poisonedId = null; _poisonedMethod = null;
                _poisonedOperationId = null; _poisonedAt = null;
                _poisonedBackupPath = null;
            }
            var warnings = await EnsureWorkerAsync(deadline, ct);
            warnings.Add("Worker 已重启；若此前有毒化写，其结果仍未知，未自动重试，请核对工程与备份。");
            var result = new JsonObject
            {
                ["restarted"] = true,
                ["previousPoison"] = poison,
                ["workerGeneration"] = Snapshot().Generation
            };
            stopwatch.Stop();
            RecordAudit("eplan_worker_restart", "R2", operationId, true,
                stopwatch.ElapsedMilliseconds, null);
            return SuccessEnvelope("R2", operationId, result, warnings, backupPath: null);
        }
        catch (EplanErrorException ex)
        {
            stopwatch.Stop();
            RecordAudit("eplan_worker_restart", "R2", operationId, false,
                stopwatch.ElapsedMilliseconds, ex.Code);
            return ErrorEnvelope("R2", operationId, ex);
        }
        finally { _gate.Release(); }
    }

    public JsonObject BuildCapabilitiesDocument(JsonNode? workerCapabilities, EplanErrorException? error)
    {
        string? workerPath;
        bool explicitWorker;
        string? lastError;
        JsonObject? handshake;
        lock (_stateLock)
        {
            workerPath = _workerPath;
            explicitWorker = _explicitWorker;
            lastError = _lastWorkerError;
            handshake = _handshake is null ? null : (JsonObject)_handshake.DeepClone();
        }
        var (mode, mock, generation, running) = Snapshot();

        var doc = new JsonObject
        {
            ["ok"] = error is null,
            ["mode"] = mode,
            ["mock"] = mock,
            ["server"] = new JsonObject
            {
                ["name"] = EplanContract.ServerName,
                ["version"] = EplanContract.ProductVersion,
                ["protocolVersion"] = EplanContract.ProtocolVersion,
                ["tools"] = JsonRead.Strings(EplanContract.ToolNames),
                ["methods"] = JsonRead.Strings(EplanContract.MethodNames)
            },
            ["worker"] = new JsonObject
            {
                ["path"] = workerPath,
                ["explicit"] = explicitWorker,
                ["generation"] = generation,
                ["running"] = running,
                ["handshake"] = handshake,
                ["eplanVersion"] = JsonRead.GetString(handshake, "eplanVersion"),
                ["workerVersion"] = JsonRead.GetString(handshake, "version"),
                ["tools"] = handshake?["tools"]?.DeepClone(),
                ["capabilities"] = workerCapabilities?.DeepClone(),
                ["lastError"] = lastError
            },
            ["policy"] = Policy.ToJson(),
            ["effectiveConfig"] = new JsonObject
            {
                ["transport"] = "stdio",
                ["allowedRoots"] = JsonRead.Strings(Policy.AllowedRoots),
                ["macroDirs"] = JsonRead.Strings(Policy.MacroDirs),
                ["readOnly"] = Policy.ReadOnly,
                ["allowMock"] = Policy.AllowMock,
                ["workerPath"] = workerPath,
                ["workerExplicit"] = explicitWorker,
                ["timeoutSec"] = Policy.TimeoutSec,
                ["maxQueue"] = Policy.MaxQueue,
                ["maxInputKb"] = Policy.MaxInputKb,
                ["auditLogPath"] = Policy.AuditLogPath,
                ["envVars"] = new JsonObject
                {
                    ["EPLAN_MCP_ALLOWED_ROOTS"] = "工程白名单根（分号分隔）",
                    ["EPLAN_MCP_MACRO_DIRS"] = "只读宏目录（分号分隔）",
                    ["EPLAN_MCP_WORKER"] = "Worker 可执行文件路径",
                    ["EPLAN_MCP_READ_ONLY"] = "1=只读，拒绝全部写工具",
                    ["EPLAN_MCP_ALLOW_MOCK"] = "1=允许 MockWorker",
                    ["EPLAN_MCP_TIMEOUT_SEC"] = "单次调用超时秒",
                    ["EPLAN_MCP_MAX_QUEUE"] = "串行队列等待上限",
                    ["EPLAN_MCP_AUDIT_LOG"] = "审计日志路径",
                    ["EPLAN_MCP_POISON_RESTART_SEC"] = "毒化自动重启阈值秒（默认=超时，0=禁用）"
                }
            },
            ["support"] = BuildSupportMatrix(handshake, mock),
            ["deletePolicy"] = "受控删除：仅 eplan_page_remove/eplan_function_remove（dry-run 默认、confirm=true、写前备份）；其余删除硬拒绝",
            ["poison"] = PoisonJson(),
            ["backupPolicy"] = "带 project_path 的写工具转发前自动备份工程目录，备份失败中止",
            ["mockPolicy"] = "不静默回退 Mock：需 EPLAN_MCP_ALLOW_MOCK=1 或显式指向 mock 命名的 Worker；mock 全程标注"
        };
        if (error is not null) doc["error"] = error.ToJson();
        return doc;
    }

    /// <summary>
    /// 版本支持矩阵：只有 EPLAN Electric P8 2022.0.3 经真机验证；
    /// 其他版本明确标未验证，Worker 报告的版本与已验证版本不一致时给出警告，
    /// 不假装兼容。
    /// </summary>
    private static JsonObject BuildSupportMatrix(JsonObject? handshake, bool mock)
    {
        var eplanVersion = JsonRead.GetString(handshake, "eplanVersion");
        var verified = eplanVersion is not null
                       && eplanVersion.StartsWith("2022.0.3", StringComparison.Ordinal);
        var matrix = new JsonObject
        {
            ["verifiedEplanVersions"] = JsonRead.Strings(new[] { "2022.0.3" }),
            ["verifiedSymbolLibraries"] = JsonRead.Strings(new[] { "GB_symbol", "SPECIAL" }),
            ["requiredLicense"] = "EPLAN API Extension",
            ["workerRuntime"] = ".NET Framework 4.8 x64（独立进程，引用本机 EPLAN 程序集）",
            ["serverRuntime"] = ".NET 10（stdio）",
            ["detectedEplanVersion"] = eplanVersion,
            ["detectedVersionVerified"] = mock ? null : (JsonNode)JsonValue.Create(verified)
        };
        if (!mock && eplanVersion is not null && !verified)
            matrix["versionWarning"] =
                $"检测到 EPLAN 版本 {eplanVersion}，未经真机验证（已验证：2022.0.3）。"
                + "符号库语义、API 签名和主数据格式可能不同，请先在沙盒工程验证再用于交付图。";
        if (!mock && eplanVersion is null)
            matrix["versionWarning"] =
                "Worker 未报告 EPLAN 版本（可能尚未 Init 或 Worker 不可用）；已验证版本为 2022.0.3。";
        return matrix;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        Process? proc;
        StreamWriter? stdin;
        lock (_stateLock)
        {
            proc = _proc;
            stdin = _stdin;
        }
        try
        {
            if (proc is { HasExited: false } && stdin is not null)
            {
                var id = Interlocked.Increment(ref _nextId);
                var req = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = "shutdown",
                    ["params"] = new JsonObject
                    {
                        ["_meta"] = new JsonObject
                        {
                            ["operationId"] = EplanContract.NewOperationId(),
                            ["risk"] = "R1",
                            ["readOnly"] = false
                        }
                    }
                };
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await stdin.WriteLineAsync(req.ToJsonString().AsMemory(), cts.Token);
                await stdin.FlushAsync(cts.Token);
                await Task.Delay(200, CancellationToken.None);
            }
        }
        catch { /* 关闭阶段忽略 */ }
        finally
        {
            CleanupProcess();
            _gate.Dispose();
        }
    }
}
