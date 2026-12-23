using System.Text;
using System.Text.Json.Nodes;

namespace EplanMcp.Server;

/// <summary>
/// Server 侧策略（环境变量）。Server 是第一道门：只读、路径白名单、Action 白名单、
/// 删除硬拒绝都在转发 Worker 之前执行；Worker 仍应做自己的校验（纵深防御）。
///
/// 环境变量：
/// - EPLAN_MCP_ALLOWED_ROOTS：分号分隔的允许根，默认 C:\EPLAN_Projects。
///   所有工程/宏/模板/输出路径规范化后必须位于某个根内。
/// - EPLAN_MCP_READ_ONLY=1：只读模式，拒绝一切写工具（R1/R2）。
/// - EPLAN_MCP_ALLOW_MOCK=1：允许 MockWorker（默认绝不静默回退 mock）。
/// - EPLAN_MCP_WORKER：显式 Worker 可执行文件路径。
/// - EPLAN_MCP_TIMEOUT_SEC：单次调用超时，默认 600。
/// - EPLAN_MCP_MAX_QUEUE：串行门等待队列上限，默认 8。
/// - EPLAN_MCP_AUDIT_LOG：审计日志路径，默认 logs/audit.log。
/// - EPLAN_MCP_MAX_INPUT_KB：JSON 字符串参数上限，默认 1024。
///
/// 删除仅 eplan_page_remove/eplan_function_remove 受控开放
/// （dry-run 默认、confirm=true、写前备份）；其余删除类一律硬拒绝，
/// Action 白名单不含删除类，不受任何环境变量放行。
/// </summary>
public sealed class ServerPolicy
{
    public bool AllowMock { get; private init; }
    public bool ReadOnly { get; private init; }
    public IReadOnlyList<string> AllowedRoots { get; private init; } = Array.Empty<string>();
    /// <summary>只读宏目录（EPLAN_MCP_MACRO_DIRS，未设时默认 EPLAN 自带宏目录）。</summary>
    public IReadOnlyList<string> MacroDirs { get; private init; } = Array.Empty<string>();
    public string? ExplicitWorkerPath { get; private init; }
    public int TimeoutSec { get; private init; }
    public int MaxQueue { get; private init; }
    public string AuditLogPath { get; private init; } = Path.Combine("logs", "audit.log");
    public int MaxInputKb { get; private init; }
    /// <summary>每工程保留的写前备份份数（EPLAN_MCP_BACKUP_KEEP，默认 20，0=不限）。</summary>
    public int BackupKeep { get; private init; }
    /// <summary>毒化自动重启阈值秒（EPLAN_MCP_POISON_RESTART_SEC，默认=TimeoutSec，0=禁用）。</summary>
    public int PoisonRestartSec { get; private init; }

    public long MaxInputBytes => (long)MaxInputKb * 1024;
    /// <summary>单条 Worker 请求行上限：文本输入上限 + 元数据余量。</summary>
    public long MaxRequestBytes => MaxInputBytes + 256 * 1024;
    /// <summary>单条 Worker 响应行上限（16 MB），超出丢弃并报 PAYLOAD_TOO_LARGE。</summary>
    public long MaxResponseBytes => 16L * 1024 * 1024;

    public const string DefaultAllowedRoot = @"C:\EPLAN_Projects";
    public const string DefaultMacroDir = @"C:\Users\Public\EPLAN\Data\宏";

    public static ServerPolicy FromEnvironment()
    {
        var audit = Environment.GetEnvironmentVariable("EPLAN_MCP_AUDIT_LOG")?.Trim();
        var worker = Environment.GetEnvironmentVariable("EPLAN_MCP_WORKER")?.Trim();
        return new ServerPolicy
        {
            AllowMock = EnvBool("EPLAN_MCP_ALLOW_MOCK"),
            ReadOnly = EnvBool("EPLAN_MCP_READ_ONLY"),
            AllowedRoots = ParseRoots(Environment.GetEnvironmentVariable("EPLAN_MCP_ALLOWED_ROOTS")),
            MacroDirs = ParseMacroDirs(),
            ExplicitWorkerPath = string.IsNullOrEmpty(worker) ? null : worker,
            TimeoutSec = EnvInt("EPLAN_MCP_TIMEOUT_SEC", 600, 1, 86_400),
            MaxQueue = EnvInt("EPLAN_MCP_MAX_QUEUE", 8, 0, 1024),
            AuditLogPath = string.IsNullOrEmpty(audit) ? Path.Combine("logs", "audit.log") : audit,
            MaxInputKb = EnvInt("EPLAN_MCP_MAX_INPUT_KB", 1024, 1, 65_536),
            BackupKeep = EnvInt("EPLAN_MCP_BACKUP_KEEP", 20, 0, 10_000),
            PoisonRestartSec = EnvInt("EPLAN_MCP_POISON_RESTART_SEC", -1, -1, 86_400)
        };
    }

    private static bool EnvBool(string name)
    {
        var v = Environment.GetEnvironmentVariable(name)?.Trim();
        return v is "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static int EnvInt(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (!int.TryParse(raw, out var v)) return fallback;
        return Math.Clamp(v, min, max);
    }

    private static IReadOnlyList<string> ParseRoots(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new[] { NormalizePath(DefaultAllowedRoot, "EPLAN_MCP_ALLOWED_ROOTS") };
        var roots = new List<string>();
        foreach (var part in raw.Split(';'))
        {
            var p = part.Trim();
            if (p.Length == 0) continue;
            // 配置错误直接暴露：根必须是绝对路径，无法规范化就抛错让启动失败，
            // 绝不静默丢弃某个根后按更宽松/更严格的策略运行。
            roots.Add(NormalizePath(p, "EPLAN_MCP_ALLOWED_ROOTS"));
        }
        if (roots.Count == 0)
            return new[] { NormalizePath(DefaultAllowedRoot, "EPLAN_MCP_ALLOWED_ROOTS") };
        return roots;
    }

    private static IReadOnlyList<string> ParseMacroDirs()
    {
        var raw = Environment.GetEnvironmentVariable("EPLAN_MCP_MACRO_DIRS");
        if (string.IsNullOrWhiteSpace(raw))
        {
            // 默认指向 EPLAN 自带宏目录（只读使用）；同步写回环境变量，
            // 使 Worker 子进程继承同一配置，两侧校验一致。
            Environment.SetEnvironmentVariable("EPLAN_MCP_MACRO_DIRS", DefaultMacroDir);
            return new[] { NormalizePath(DefaultMacroDir, "EPLAN_MCP_MACRO_DIRS") };
        }
        var dirs = new List<string>();
        foreach (var part in raw.Split(';'))
        {
            var d = part.Trim();
            if (d.Length == 0) continue;
            dirs.Add(NormalizePath(d, "EPLAN_MCP_MACRO_DIRS"));
        }
        return dirs;
    }

    public JsonObject ToJson() => new()
    {
        ["allowMock"] = AllowMock,
        ["readOnly"] = ReadOnly,
        ["allowedRoots"] = JsonRead.Strings(AllowedRoots),
        ["macroDirs"] = JsonRead.Strings(MacroDirs),
        ["timeoutSec"] = TimeoutSec,
        ["maxQueue"] = MaxQueue,
        ["maxInputKb"] = MaxInputKb,
        ["auditLogPath"] = AuditLogPath,
        ["backupKeep"] = BackupKeep,
        ["transport"] = "stdio",
        ["deletePolicy"] = "controlled: eplan_page_remove/eplan_function_remove only (dry-run default, confirm=true, backup first); other delete hard-denied",
        ["backupPolicy"] = "write tools with project_path copy the project directory to <project>.backup-<yyyyMMddHHmmss> before forwarding; backup failure aborts",
        ["allowedActionPrefixes"] = JsonRead.Strings(EplanContract.AllowedActionPrefixes)
    };

    // ---------- 强制检查 ----------

    /// <summary>只读模式拒绝写操作（R1/R2）。删除类操作先走硬拒绝。</summary>
    public void CheckWritable(string operation, string risk)
    {
        CheckDeleteDenied(operation);
        if (ReadOnly && EplanContract.RiskLevel(risk) > 0)
            throw EplanErrorException.PolicyDenied(
                $"只读模式（EPLAN_MCP_READ_ONLY=1）拒绝写操作 {operation}（风险 {risk}）。",
                new JsonObject { ["operation"] = operation, ["risk"] = risk, ["readOnly"] = true });
    }

    /// <summary>
    /// 删除硬拒绝：本版无删除工具；任何操作名/Action 名含删除语义一律拒绝，
    /// 不受只读开关、Action 白名单或任何环境变量放行。
    /// </summary>
    /// <summary>受控删除精确白名单（工具名与方法名两种形态）。</summary>
    private static readonly HashSet<string> ControlledRemoveOps = new(StringComparer.Ordinal)
    {
        "page_remove", "function_remove", "eplan_page_remove", "eplan_function_remove"
    };

    public static void CheckDeleteDenied(string operation)
    {
        if (ControlledRemoveOps.Contains(operation)) return;
        var normalized = NormalizeActionName(operation);
        foreach (var token in new[] { "delete", "remove", "erase", "destroy", "purge", "dropproject" })
        {
            if (normalized.Contains(token, StringComparison.Ordinal))
                throw EplanErrorException.PolicyDenied(
                    $"删除类操作一律硬拒绝（命中：{operation}）。本版 EPLAN MCP 不提供删除能力，请走人工 EPLAN 流程。",
                    new JsonObject { ["operation"] = operation, ["deletePolicy"] = "hard-denied" });
        }
    }

    public void CheckInputSize(string? text, string field)
    {
        if (text is null) return;
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > MaxInputBytes)
            throw EplanErrorException.Validation(
                $"{field} 输入 {bytes} 字节超过上限 {MaxInputBytes} 字节（EPLAN_MCP_MAX_INPUT_KB={MaxInputKb}）。",
                new JsonObject { ["field"] = field, ["bytes"] = bytes, ["maxBytes"] = MaxInputBytes });
    }

    /// <summary>
    /// 路径必须是绝对路径，规范化（词法解析 . 与 ..）后位于某个允许根内。
    /// 返回规范化路径。Windows 路径按 Windows 语义处理（大小写不敏感、反斜杠），
    /// 即使 Server 跑在 Linux 上也一样——不依赖本机 Path 语义把 C:\ 当相对路径。
    /// POSIX 绝对路径（/ 开头）同样支持，供 Linux 联调/冒烟使用。
    /// </summary>
    public string CheckPath(string path, string field)
    {
        var normalized = NormalizePath(path, field);
        if (!AllowedRoots.Any(r => IsUnderRoot(normalized, r)))
            throw EplanErrorException.PolicyDenied(
                $"{field} 不在允许的根内（EPLAN_MCP_ALLOWED_ROOTS）：{normalized}",
                new JsonObject
                {
                    ["field"] = field,
                    ["path"] = normalized,
                    ["allowedRoots"] = JsonRead.Strings(AllowedRoots)
                });
        return normalized;
    }

    /// <summary>宏文件/目录路径：白名单根或只读宏目录内（与 Worker CheckMacroPath 一致）。</summary>
    public string CheckMacroPath(string path, string field)
    {
        var normalized = NormalizePath(path, field);
        if (!AllowedRoots.Concat(MacroDirs).Any(r => IsUnderRoot(normalized, r)))
            throw EplanErrorException.PolicyDenied(
                $"{field} 不在允许的根/宏目录内（EPLAN_MCP_ALLOWED_ROOTS / EPLAN_MCP_MACRO_DIRS）：{normalized}",
                new JsonObject { ["field"] = field, ["path"] = normalized });
        return normalized;
    }

    /// <summary>工程模板路径：白名单根内，或 EPLAN 公共主数据目录内（只读，与 Worker 一致）。</summary>
    public string CheckTemplatePath(string path, string field)
    {
        var normalized = NormalizePath(path, field);
        var roots = AllowedRoots.Concat(new[]
        {
            NormalizePath(@"C:\Users\Public\EPLAN", field),
            NormalizePath(@"C:\Program Files\EPLAN", field),
            NormalizePath(@"C:\ProgramData\EPLAN", field)
        });
        if (!roots.Any(r => IsUnderRoot(normalized, r)))
            throw EplanErrorException.PolicyDenied(
                $"{field} 不在允许的根或 EPLAN 公共数据目录内：{normalized}",
                new JsonObject { ["field"] = field, ["path"] = normalized });
        return normalized;
    }

    /// <summary>备份目标等派生路径的白名单判定（不抛错，调用方决定错误码）。</summary>
    public bool IsPathAllowed(string path)
    {
        try
        {
            var normalized = NormalizePath(path, "path");
            return AllowedRoots.Any(r => IsUnderRoot(normalized, r));
        }
        catch (EplanErrorException)
        {
            return false;
        }
    }

    // ---------- 路径规范化（Windows 语义优先，纯字符串处理） ----------

    public enum PathKind { WindowsDrive, WindowsUnc, Posix }

    public static PathKind? DetectKind(string path)
    {
        if (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':'
            && (path[2] == '\\' || path[2] == '/'))
            return PathKind.WindowsDrive;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return PathKind.WindowsUnc;
        if (path.StartsWith("/", StringComparison.Ordinal))
            return PathKind.Posix;
        return null;
    }

    /// <summary>
    /// 纯字符串规范化：统一分隔符、词法解析 . / ..（.. 在根处钳制，与 Windows 一致）、
    /// 去尾部分隔符。相对路径、盘符相对路径（C:foo）、无盘符根路径（\foo）一律拒绝。
    /// </summary>
    public static string NormalizePath(string path, string field)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw EplanErrorException.Validation($"{field} 不能为空。",
                new JsonObject { ["field"] = field });
        var raw = path.Trim();
        if (raw.Any(char.IsControl))
            throw EplanErrorException.Validation($"{field} 包含控制字符。",
                new JsonObject { ["field"] = field });
        if (raw.Length > 1024)
            throw EplanErrorException.Validation($"{field} 路径过长（>1024 字符）。",
                new JsonObject { ["field"] = field });

        var kind = DetectKind(raw)
                   ?? throw EplanErrorException.Validation(
                       $"{field} 必须是绝对路径（例如 C:\\EPLAN_Projects\\Demo.elk）：{raw}",
                       new JsonObject { ["field"] = field });

        string rootPrefix;
        string rest;
        char sep;
        switch (kind)
        {
            case PathKind.WindowsDrive:
                sep = '\\';
                rootPrefix = char.ToUpperInvariant(raw[0]) + ":\\";
                rest = raw[3..];
                break;
            case PathKind.WindowsUnc:
                sep = '\\';
                var uncParts = raw.TrimStart('\\', '/')
                    .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (uncParts.Length < 2)
                    throw EplanErrorException.Validation(
                        $"{field} UNC 路径必须含服务器与共享名：{raw}",
                        new JsonObject { ["field"] = field });
                rootPrefix = @"\\" + uncParts[0] + "\\" + uncParts[1] + "\\";
                rest = string.Join("\\", uncParts.Skip(2));
                break;
            default: // Posix
                sep = '/';
                rootPrefix = "/";
                rest = raw.TrimStart('/');
                break;
        }

        var segments = new List<string>();
        foreach (var seg in rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                // 词法上跳一层；已在根处则钳制（C:\..\Windows → C:\Windows），
                // 随后由白名单根检查拒绝穿越结果。
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            if (kind != PathKind.Posix)
                ValidateWindowsSegment(seg, field);
            segments.Add(seg);
        }

        if (segments.Count == 0)
            return rootPrefix.TrimEnd(sep) is { Length: > 0 } trimmedRoot
                ? (kind == PathKind.Posix ? "/" : trimmedRoot + sep)
                : rootPrefix;
        return rootPrefix + string.Join(sep, segments);
    }

    private static void ValidateWindowsSegment(string segment, string field)
    {
        foreach (var c in segment)
        {
            if (c is '<' or '>' or '"' or '|' or '?' or '*' or ':')
                throw EplanErrorException.Validation(
                    $"{field} 路径段含 Windows 非法字符 '{c}'：{segment}",
                    new JsonObject { ["field"] = field, ["segment"] = segment });
        }
        if (segment.EndsWith('.') || segment.EndsWith(' '))
            throw EplanErrorException.Validation(
                $"{field} 路径段不得以点或空格结尾（Windows 语义）：{segment}",
                new JsonObject { ["field"] = field, ["segment"] = segment });
    }

    /// <summary>规范化路径是否位于根内（等于根也算）。Windows 大小写不敏感，POSIX 大小写敏感。</summary>
    public static bool IsUnderRoot(string normalizedPath, string normalizedRoot)
    {
        var pathKind = DetectKind(normalizedPath);
        var rootKind = DetectKind(normalizedRoot);
        if (pathKind is null || rootKind is null) return false;
        var pathIsWindows = pathKind != PathKind.Posix;
        var rootIsWindows = rootKind != PathKind.Posix;
        if (pathIsWindows != rootIsWindows) return false;

        var cmp = pathIsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(normalizedPath, normalizedRoot, cmp)) return true;
        var sep = pathIsWindows ? '\\' : '/';
        var prefix = normalizedRoot.EndsWith(sep) ? normalizedRoot : normalizedRoot + sep;
        return normalizedPath.StartsWith(prefix, cmp);
    }

    // ---------- Action 白名单 ----------

    /// <summary>Action 名规范化：小写、去掉空格/下划线/连字符（"Generate Connections" → "generateconnections"）。</summary>
    public static string NormalizeActionName(string action) =>
        new(action.Where(c => !char.IsWhiteSpace(c) && c is not ('_' or '-'))
            .Select(char.ToLowerInvariant).ToArray());

    /// <summary>
    /// eplan_action_execute 的 Server 侧白名单校验。
    /// 允许表（前缀，大小写不敏感）：export / print / check / renumber /
    /// generateconnections / updatereports / compressproject / backupproject，
    /// 只含只读/生成类；删除类先硬拒绝；其余 POLICY_DENIED。
    /// 返回规范化后的 Action 名。
    /// </summary>
    public string CheckActionAllowed(string actionName)
    {
        if (string.IsNullOrWhiteSpace(actionName))
            throw EplanErrorException.Validation("action_name 不能为空。",
                new JsonObject { ["field"] = "action_name" });
        CheckDeleteDenied(actionName);
        var normalized = NormalizeActionName(actionName.Trim());
        if (normalized.Length == 0 || normalized.Any(c => !char.IsLetterOrDigit(c)))
            throw EplanErrorException.Validation($"action_name 格式无效：{actionName}",
                new JsonObject { ["field"] = "action_name" });
        foreach (var prefix in EplanContract.AllowedActionPrefixes)
        {
            if (normalized == prefix || normalized.StartsWith(prefix, StringComparison.Ordinal))
                return normalized;
        }
        throw EplanErrorException.PolicyDenied(
            $"Action 不在白名单内：{actionName}。只允许只读/生成类（前缀：{string.Join("、", EplanContract.AllowedActionPrefixes)}）。",
            new JsonObject
            {
                ["action"] = actionName,
                ["allowedActionPrefixes"] = JsonRead.Strings(EplanContract.AllowedActionPrefixes)
            });
    }
}
