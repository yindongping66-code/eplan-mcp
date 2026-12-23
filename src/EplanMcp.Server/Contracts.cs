using System.Text.Json.Nodes;

namespace EplanMcp.Server;

/// <summary>
/// EPLAN MCP v0.1 共享契约常量。
///
/// 内部协议（Server ↔ Worker/MockWorker，逐行 JSON-RPC 2.0 over stdin/stdout）：
/// - 握手方法 "handshake" 返回 {protocolVersion:1, mode:"real"|"mock", mock:bool,
///   product:"eplan-mcp", version:"0.7.0", eplanVersion:string|null,
///   tools:[方法名...], policy:{...}}。
/// - 业务方法名 = 工具名去掉 eplan_ 前缀（如 capabilities、project_create、page_create），
///   params 为 JSON 对象，result 为 JSON 对象；错误用 JSON-RPC error，
///   error.data = {code,message,retryable,outcomeUnknown,details}。
/// - "shutdown" 方法：Worker 优雅退出。
///
/// 工具返回结构化 JSON 信封：
/// {ok, operationId, mode, mock, risk, warnings, backupPath, result|error{...}}。
/// 风险：R0 只读；R1 可逆写（转发前自动备份工程目录）；R2 结构写（重编号/Action）。
/// 删除仅 page_remove/function_remove 受控开放，其余硬拒绝。
/// </summary>
public static class EplanContract
{
    public const string ProductVersion = "0.7.0";
    public const int ProtocolVersion = 1;
    public const string ServerName = "eplan-mcp";
    public const string Product = "eplan-mcp";

    /// <summary>MCP 工具名清单（43 个，v0.7.0 含六电路模板/受控编辑/线号/报表/重启/部件库）。Worker 方法名 = 去掉 eplan_ 前缀。</summary>
    public static readonly string[] ToolNames =
    {
        "eplan_capabilities",
        "eplan_project_create", "eplan_project_open_info", "eplan_project_list_pages",
        "eplan_page_create",
        "eplan_macro_search", "eplan_macro_insert_window", "eplan_macro_insert_page",
        "eplan_placeholder_set",
        "eplan_symbol_search", "eplan_function_place", "eplan_function_set_properties",
        "eplan_part_assign", "eplan_part_search", "eplan_part_create", "eplan_part_import",
        "eplan_terminal_create", "eplan_plc_box_create", "eplan_cable_create",
        "eplan_connection_generate", "eplan_connection_line_place", "eplan_connection_symbol_place", "eplan_renumber", "eplan_check_run",
        "eplan_report_update",
        "eplan_export_pdf", "eplan_export_bom",
        "eplan_action_execute",
        "eplan_symbol_catalog", "eplan_drawing_validate", "eplan_circuit_start_stop",
        "eplan_circuit_forward_reverse", "eplan_circuit_star_delta", "eplan_circuit_vfd", "eplan_circuit_plc_io", "eplan_circuit_power",
        "eplan_function_find",
        "eplan_page_remove", "eplan_function_remove", "eplan_function_move",
        "eplan_page_rename", "eplan_connection_designate", "eplan_worker_restart"
    };

    /// <summary>Worker 业务方法名清单（工具名去 eplan_ 前缀）。</summary>
    public static readonly string[] MethodNames =
        ToolNames.Select(t => t["eplan_".Length..]).ToArray();

    /// <summary>
    /// eplan_action_execute 允许的 Action 前缀表（只读/生成类）。
    /// 匹配规则：action_name 去掉空格/下划线/连字符后转小写，
    /// 等于或以表内任一前缀开头即允许（例如 export、exportpdf、printproject、
    /// check、renumber、generateconnections、updatereports、compressproject、
    /// backupproject）；含 delete/remove/erase/destroy/purge 的一律拒绝；
    /// 其余全部 POLICY_DENIED。不要往表里加删除/关闭/覆盖类 Action。
    /// </summary>
    public static readonly string[] AllowedActionPrefixes =
    {
        "export", "print", "check", "renumber",
        "generateconnections", "updatereports", "compressproject", "backupproject"
    };

    /// <summary>风险等级数值：R0 只读，R1 可逆写，R2 结构写。</summary>
    public static int RiskLevel(string? risk) =>
        risk is { Length: 2 } && risk[0] == 'R' && char.IsDigit(risk[1]) ? risk[1] - '0' : 0;

    public static string NewOperationId() => "op_" + Guid.NewGuid().ToString("N");
}

/// <summary>结构化错误：与内部协议 error.data 形状一致。</summary>
public sealed class EplanErrorException : Exception
{
    public string Code { get; }
    public bool Retryable { get; }
    public bool OutcomeUnknown { get; }
    public JsonObject Details { get; }
    /// <summary>失败时仍可返回的部分结果（例如 capabilities 文档），可为 null。</summary>
    public JsonNode? PartialResult { get; set; }
    /// <summary>转发前已完成的工程备份路径（写操作失败时也如实报告），可为 null。</summary>
    public string? BackupPath { get; set; }

    public EplanErrorException(string code, string message, bool retryable = false,
        bool outcomeUnknown = false, JsonObject? details = null) : base(message)
    {
        Code = code;
        Retryable = retryable;
        OutcomeUnknown = outcomeUnknown;
        Details = details ?? new JsonObject();
    }

    public JsonObject ToJson() => new()
    {
        ["code"] = Code,
        ["message"] = Message,
        ["retryable"] = Retryable,
        ["outcomeUnknown"] = OutcomeUnknown,
        ["details"] = Details.DeepClone()
    };

    public static EplanErrorException Validation(string message, JsonObject? details = null) =>
        new("VALIDATION_ERROR", message, details: details);

    public static EplanErrorException PolicyDenied(string message, JsonObject? details = null) =>
        new("POLICY_DENIED", message, details: details);

    public static EplanErrorException BackupFailed(string message, JsonObject? details = null) =>
        new("BACKUP_FAILED", message, retryable: true, details: details);

    public static EplanErrorException WorkerUnavailable(string message, bool retryable = true,
        bool outcomeUnknown = false, JsonObject? details = null) =>
        new("WORKER_UNAVAILABLE", message, retryable, outcomeUnknown, details);
}

/// <summary>
/// 一次转发给 Worker 的调用。ReadOnly 表示不修改工程；
/// BackupProjectPath 非空时，Server 在转发前先备份该工程目录（写操作自动备份），
/// 备份失败则中止且不转发。
/// </summary>
public sealed record WorkerCall(
    string Method,
    JsonObject Params,
    string Risk,
    bool ReadOnly,
    string OperationId,
    string ToolName,
    string? BackupProjectPath = null);

/// <summary>JsonNode 读取小工具（容忍 int/long/double/string 等不同数值表示）。</summary>
public static class JsonRead
{
    public static string? GetString(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool? GetBool(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static long? GetLong(JsonNode? node, string key)
    {
        if (node is not JsonObject obj || obj[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var p)) return p;
        return null;
    }

    public static JsonArray Strings(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return arr;
    }
}
