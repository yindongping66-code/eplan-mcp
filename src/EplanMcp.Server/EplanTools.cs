using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace EplanMcp.Server;

/// <summary>
/// MCP 工具集 v0.1（23 个）。所有工具返回结构化 JSON 信封字符串
/// {ok, operationId, mode, mock, risk, warnings, backupPath, result|error}。
/// Server 先校验参数与路径白名单、只读模式拒绝写、写前自动备份（适用时），
/// 再转发 Worker 同名方法（工具名去 eplan_ 前缀）；校验/策略/Worker 错误都以
/// ok=false + error{code,message,retryable,outcomeUnknown,details} 信封返回，
/// 不抛给宿主。mock 结果全程标注 mock=true。
/// 风险：R0 只读；R1 可逆写（转发前自动备份工程目录）；R2 结构写。
/// 删除仅 page_remove/function_remove 受控开放，其余硬拒绝。
/// </summary>
[McpServerToolType]
public sealed class EplanTools
{
    private readonly WorkerClient _worker;
    private ServerPolicy Policy => _worker.Policy;

    public EplanTools(WorkerClient worker) => _worker = worker;

    /// <summary>
    /// 统一执行管线：build 做参数/路径/策略校验并组装 params；
    /// 带 project_path 的写工具自动把该路径作为备份目标（project_create 新建不备份，
    /// 只读工具不备份）；校验失败记审计并返回错误信封，不转发 Worker。
    /// </summary>
    private async Task<string> RunAsync(
        string tool, string method, string risk, bool readOnly,
        Func<JsonObject> build, CancellationToken ct)
    {
        var operationId = EplanContract.NewOperationId();
        var stopwatch = Stopwatch.StartNew();
        JsonObject parameters;
        try
        {
            parameters = build();
        }
        catch (EplanErrorException ex)
        {
            stopwatch.Stop();
            _worker.RecordAudit(tool, risk, operationId, ok: false,
                stopwatch.ElapsedMilliseconds, ex.Code);
            return _worker.ErrorEnvelope(risk, operationId, ex);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _worker.RecordAudit(tool, risk, operationId, ok: false,
                stopwatch.ElapsedMilliseconds, "INTERNAL_ERROR");
            return _worker.ErrorEnvelope(risk, operationId,
                new EplanErrorException("INTERNAL_ERROR", "Server 内部错误：" + ex.Message));
        }

        string? backupProjectPath = null;
        if (!readOnly && method != "project_create")
            backupProjectPath = JsonRead.GetString(parameters, "project_path");

        return await _worker.ExecuteAsync(
            new WorkerCall(method, parameters, risk, readOnly, operationId, tool, backupProjectPath), ct);
    }

    private JsonObject ProjectParams(string projectPath) =>
        new() { ["project_path"] = Policy.CheckPath(projectPath, "project_path") };

    /// <summary>端子/PLC盒/电缆的可选符号参数转发（Worker ResolveSpecialSymbol 读取）。</summary>
    private void AddSpecialSymbol(JsonObject p, string? symbolName, string? library, int variant)
    {
        if (!string.IsNullOrWhiteSpace(symbolName))
            p["symbol_name"] = Validate.SymbolName(symbolName, "symbol_name");
        if (!string.IsNullOrWhiteSpace(library))
            p["library"] = ServerPolicy.DetectKind(library.Trim()) is not null
                ? Policy.CheckPath(library, "library")
                : Validate.Text(library, "library", 128);
        p["variant"] = Validate.Variant(variant);
    }

    // ================= 能力与工程 =================

    [McpServerTool(Name = "eplan_capabilities", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false),
     Description("【R0 只读】返回 Server/Worker 能力与策略：mode（real/mock）、协议版本、EPLAN 版本、工具清单、路径白名单/只读/备份/删除硬拒绝策略。任何操作前先调用确认 mode；mock 结果只是模拟。Worker 不可用时 ok=false 但仍返回 Server 侧文档。")]
    public Task<string> Capabilities(CancellationToken ct)
        => _worker.CapabilitiesAsync(EplanContract.NewOperationId(), ct);

    [McpServerTool(Name = "eplan_project_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】新建 EPLAN 工程（在 directory 下创建 name.elk 工程目录）。directory 必须在 EPLAN_MCP_ALLOWED_ROOTS 白名单内；template_path 可选（.zw9/.ept/.zw1 模板，白名单或 EPLAN 公共主数据目录内，只读）。新建工程不做写前备份。只读模式下拒绝。")]
    public Task<string> ProjectCreate(
        [Description("工程名，例如 Line3_Demo（不含路径分隔符）")] string name,
        [Description("工程父目录绝对路径，例如 C:\\EPLAN_Projects")] string directory,
        [Description("可选：模板文件绝对路径（.zw9/.ept/.zw1，白名单或 EPLAN 公共主数据目录内）")] string? template_path = null,
        CancellationToken ct = default)
        => RunAsync("eplan_project_create", "project_create", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_project_create", "R1");
            var p = new JsonObject
            {
                ["name"] = Validate.ProjectName(name, "name"),
                ["directory"] = Policy.CheckPath(directory, "directory")
            };
            if (!string.IsNullOrWhiteSpace(template_path))
            {
                var template = Policy.CheckTemplatePath(template_path, "template_path");
                Validate.Extension(template, "template_path", ".zw9", ".ept", ".zw1");
                p["template_path"] = template;
            }
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_project_open_info", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】打开/探查已有工程并返回基本信息（名称、路径、EPLAN 版本、页数等），不修改工程。project_path 必须是白名单内的绝对路径（.elk 工程目录）。")]
    public Task<string> ProjectOpenInfo(
        [Description("工程绝对路径，例如 C:\\EPLAN_Projects\\Line3_Demo.elk")] string project_path,
        CancellationToken ct = default)
        => RunAsync("eplan_project_open_info", "project_open_info", "R0", true,
            () => ProjectParams(project_path), ct);

    [McpServerTool(Name = "eplan_project_list_pages", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】列出工程页（页名、描述、文档类型等），支持 offset/limit 分页（limit=0 表示全部，受载荷上限约束）。建页/插宏前先看已有页名避免重名。")]
    public Task<string> ProjectListPages(
        [Description("工程绝对路径")] string project_path,
        [Description("分页偏移，默认 0")] int offset = 0,
        [Description("分页大小，默认 0=全部")] int limit = 0,
        CancellationToken ct = default)
        => RunAsync("eplan_project_list_pages", "project_list_pages", "R0", true, () =>
        {
            var p = ProjectParams(project_path);
            var (o, l) = Validate.Pagination(offset, limit);
            p["offset"] = o;
            p["limit"] = l;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_page_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】在工程中新建一页。page_name 为 EPLAN 页名（含结构标识时如 =Plant+Cabinet/1）。转发前自动备份工程目录，备份路径见信封 backupPath。只读模式下拒绝。")]
    public Task<string> PageCreate(
        [Description("工程绝对路径")] string project_path,
        [Description("页名，例如 1 或 =Plant+Cabinet/1")] string page_name,
        [Description("可选：页描述")] string? description = null,
        [Description("可选：文档类型，例如 schematic（原理图）/ title（标题页），不填用 Worker 默认")] string? document_type = null,
        CancellationToken ct = default)
        => RunAsync("eplan_page_create", "page_create", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_page_create", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            if (Validate.OptionalText(description, "description", 512) is { } desc) p["description"] = desc;
            if (Validate.OptionalText(document_type, "document_type", 64) is { } docType) p["document_type"] = docType;
            return p;
        }, ct);

    // ================= 宏 =================

    [McpServerTool(Name = "eplan_macro_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】搜索可用宏（窗口宏 .ema / 页宏 .emp / 符号宏 .ems）。directory 不填时用 Worker 配置的白名单内宏目录；填写时必须是白名单或宏目录内绝对路径。query 按名称关键词过滤。")]
    public Task<string> MacroSearch(
        [Description("可选：名称关键词，例如 motor")] string? query = null,
        [Description("可选：宏目录绝对路径（白名单或宏目录内）")] string? directory = null,
        [Description("返回上限，默认 200")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("eplan_macro_search", "macro_search", "R0", true, () =>
        {
            var p = new JsonObject();
            if (Validate.OptionalText(query, "query", 128) is { } q) p["query"] = q;
            if (!string.IsNullOrWhiteSpace(directory))
                p["directory"] = Policy.CheckMacroPath(directory, "directory");
            p["limit"] = Validate.Limit(limit);
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_macro_insert_window", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】把窗口宏（.ema/.ems）插入指定页的 (x,y) 位置，variant 为宏变量（默认 0），coordinate_mode=relative（默认）/absolute。macro_path 必须在白名单或宏目录内。返回插入前后 placements 与新增功能标识回读。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> MacroInsertWindow(
        [Description("工程绝对路径")] string project_path,
        [Description("目标页名")] string page_name,
        [Description("窗口宏文件绝对路径（.ema/.ems，白名单或宏目录内）")] string macro_path,
        [Description("插入点 X 坐标（mm），默认 0")] double x = 0,
        [Description("插入点 Y 坐标（mm），默认 0")] double y = 0,
        [Description("宏变量编号，默认 0")] int variant = 0,
        [Description("坐标模式 relative/absolute，默认 relative")] string coordinate_mode = "relative",
        CancellationToken ct = default)
        => RunAsync("eplan_macro_insert_window", "macro_insert_window", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_macro_insert_window", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            var macro = Policy.CheckMacroPath(macro_path, "macro_path");
            Validate.Extension(macro, "macro_path", ".ema", ".ems");
            p["macro_path"] = macro;
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            p["variant"] = Validate.Variant(variant);
            var mode = (coordinate_mode ?? "relative").Trim().ToLowerInvariant();
            if (mode is not ("relative" or "absolute"))
                throw EplanErrorException.Validation(
                    "coordinate_mode 只支持 relative/absolute：" + coordinate_mode);
            p["coordinate_mode"] = mode;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_macro_insert_page", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】把页宏（.emp）插入工程，page_name 为目标页（必填，Worker 需要目标页），variant 为宏变量（默认 0）。macro_path 必须在白名单或宏目录内。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> MacroInsertPage(
        [Description("工程绝对路径")] string project_path,
        [Description("页宏文件绝对路径（.emp，白名单或宏目录内）")] string macro_path,
        [Description("目标页名")] string page_name,
        [Description("宏变量编号，默认 0")] int variant = 0,
        CancellationToken ct = default)
        => RunAsync("eplan_macro_insert_page", "macro_insert_page", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_macro_insert_page", "R1");
            var p = ProjectParams(project_path);
            var macro = Policy.CheckMacroPath(macro_path, "macro_path");
            Validate.Extension(macro, "macro_path", ".emp");
            p["macro_path"] = macro;
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["variant"] = Validate.Variant(variant);
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_placeholder_set", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R1 可逆写】给指定页的占位符对象赋值（宏插入后的变量替换）。values_json 为 JSON 对象字符串 {变量名: 值}；placeholder_name 不填时由 Worker 应用到页上全部/首个占位符。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> PlaceholderSet(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("JSON 对象字符串，例如 {\"MotorPower\":\"7.5kW\",\"Voltage\":\"400V\"}")] string values_json,
        [Description("可选：占位符对象名")] string? placeholder_name = null,
        [Description("可选：值集/记录名（value_set），与 values_json 二选一或配合")] string? value_set = null,
        CancellationToken ct = default)
        => RunAsync("eplan_placeholder_set", "placeholder_set", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_placeholder_set", "R1");
            Policy.CheckInputSize(values_json, "values_json");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            if (Validate.OptionalText(placeholder_name, "placeholder_name", 128) is { } ph)
                p["placeholder_name"] = ph;
            var values = Validate.JsonObjectParam(values_json, "values_json", required: true);
            if (values.Count == 0)
                throw EplanErrorException.Validation("values_json 至少要有一个变量赋值。",
                    new JsonObject { ["field"] = "values_json" });
            if (Validate.OptionalText(value_set, "value_set", 128) is { } vs) p["value_set"] = vs;
            p["values"] = values.DeepClone();
            p["values_json"] = values_json;
            return p;
        }, ct);

    // ================= 符号与功能 =================

    [McpServerTool(Name = "eplan_symbol_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】按关键词搜索符号库中的符号（返回符号名、库、描述）。枚举工程已引用符号库必须传 project_path（白名单内工程路径），否则只能按 library 名查、无工程上下文时返回空。library 可填库名或白名单内符号库路径。放置功能前先查，不要猜符号名。")]
    public Task<string> SymbolSearch(
        [Description("检索词，例如 contactor / motor / terminal")] string query,
        [Description("可选：符号库名，或白名单内符号库绝对路径")] string? library = null,
        [Description("可选：工程绝对路径（白名单内）；枚举该工程引用的符号库时必填")] string? project_path = null,
        [Description("返回上限，默认 200")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("eplan_symbol_search", "symbol_search", "R0", true, () =>
        {
            var p = new JsonObject { ["query"] = Validate.Text(query, "query", 128) };
            if (!string.IsNullOrWhiteSpace(library))
                p["library"] = ServerPolicy.DetectKind(library.Trim()) is not null
                    ? Policy.CheckPath(library, "library")
                    : Validate.Text(library, "library", 128);
            if (!string.IsNullOrWhiteSpace(project_path))
                p["project_path"] = Policy.CheckPath(project_path, "project_path");
            p["limit"] = Validate.Limit(limit);
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_function_place", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】在指定页 (x,y) 放置一个符号功能。symbol_name 先用 eplan_symbol_search 查证；device_tag 可选（不填由 EPLAN 自动编号）；variant 为符号变量（默认 0）。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> FunctionPlace(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("符号名，例如 IEC_contactor")] string symbol_name,
        [Description("可选：符号库名或白名单内路径")] string? library = null,
        [Description("放置点 X 坐标（mm），默认 0")] double x = 0,
        [Description("放置点 Y 坐标（mm），默认 0")] double y = 0,
        [Description("可选：设备标识，例如 -K1")] string? device_tag = null,
        [Description("符号变量编号，默认 0")] int variant = 0,
        CancellationToken ct = default)
        => RunAsync("eplan_function_place", "function_place", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_function_place", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["symbol_name"] = Validate.SymbolName(symbol_name, "symbol_name");
            if (!string.IsNullOrWhiteSpace(library))
                p["library"] = ServerPolicy.DetectKind(library.Trim()) is not null
                    ? Policy.CheckPath(library, "library")
                    : Validate.Text(library, "library", 128);
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            if (!string.IsNullOrWhiteSpace(device_tag))
                p["device_tag"] = Validate.DeviceTag(device_tag, "device_tag");
            p["variant"] = Validate.Variant(variant);
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_function_set_properties", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R1 可逆写】设置页上功能属性。定位二选一：device_tag，或 page_name+x+y 坐标（无标识元件用后者）。properties_json 为 JSON 对象字符串 {属性名: 值}；特殊键 device_tag 写设备标识符（同时补显示名与标识属性放置）；visible_name 直写显示名；ensure_display=true 只确保标识图面显示；contact_image=none|in_path|on_component 控制触点映像（none 防页底堆叠）。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> FunctionSetProperties(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("可选：设备标识，例如 -K1（与 x/y 坐标定位二选一）")] string? device_tag = null,
        [Description("JSON 对象字符串，例如 {\"device_tag\":\"-KM1\"}")] string properties_json = "{}",
        [Description("可选：定位坐标 X（mm），与 y 一起用")] double? x = null,
        [Description("可选：定位坐标 Y（mm），与 x 一起用")] double? y = null,
        CancellationToken ct = default)
        => RunAsync("eplan_function_set_properties", "function_set_properties", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_function_set_properties", "R1");
            Policy.CheckInputSize(properties_json, "properties_json");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            if (!string.IsNullOrWhiteSpace(device_tag))
                p["device_tag"] = Validate.DeviceTag(device_tag, "device_tag");
            if (x is { } lx) p["x"] = Validate.Coordinate(lx, "x");
            if (y is { } ly) p["y"] = Validate.Coordinate(ly, "y");
            var properties = Validate.JsonObjectParam(properties_json, "properties_json", required: true);
            if (properties.Count == 0)
                throw EplanErrorException.Validation("properties_json 至少要有一个属性。",
                    new JsonObject { ["field"] = "properties_json" });
            p["properties"] = properties.DeepClone();
            p["properties_json"] = properties_json;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_part_assign", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R1 可逆写】给指定设备分配部件（part_number 为部件库中的部件编号）。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> PartAssign(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("设备标识，例如 -K1")] string device_tag,
        [Description("部件编号，例如 Siemens.3RT2026-1BB40")] string part_number,
        [Description("可选：部件变量名")] string? variant = null,
        [Description("数量，默认 1")] int count = 1,
        [Description("可选：部件所在库路径（白名单内沙盒库），绑定时临时切换选中库")] string? database_path = null,
        CancellationToken ct = default)
        => RunAsync("eplan_part_assign", "part_assign", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_part_assign", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["device_tag"] = Validate.DeviceTag(device_tag, "device_tag");
            p["part_number"] = Validate.Text(part_number, "part_number", 128);
            if (Validate.OptionalText(variant, "variant", 64) is { } pv) p["variant"] = pv;
            if (count is < 1 or > 10000)
                throw EplanErrorException.Validation($"count 必须在 1..10000 之间：{count}",
                    new JsonObject { ["field"] = "count", ["value"] = count });
            p["count"] = count;
            if (Validate.OptionalText(database_path, "database_path", 1024) is { } d) p["database_path"] = d;
            return p;
        }, ct);


    [McpServerTool(Name = "eplan_part_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】搜索当前部件库（或 database_path 指定库）：返回部件号/变量/描述/制造商/型号/订货号。绑部件前先用它确认部件号存在；不存在的部件号 part_assign 回读为空、不算绑定。示例库 ESS_part001 只有示例部件。")]
    public Task<string> PartSearch(
        [Description("可选：关键词（部件号/描述/制造商）")] string? query = null,
        [Description("可选：部件库路径（白名单内），不填用当前选中库")] string? database_path = null,
        [Description("返回上限，默认 100")] int limit = 100,
        CancellationToken ct = default)
        => RunAsync("eplan_part_search", "part_search", "R0", true, () =>
        {
            var p = new JsonObject();
            if (Validate.OptionalText(query, "query", 256) is { } q) p["query"] = q;
            if (Validate.OptionalText(database_path, "database_path", 1024) is { } d) p["database_path"] = d;
            p["limit"] = Validate.Limit(limit);
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_part_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R1 写部件库】批量建/更新部件（用户 CSV/表格转 JSON）：parts_json=[{part_number,variant?,description?,manufacturer?,type_number?,order_number?}]。写当前选中库须 confirm_selected_db=true，或传 database_path 写白名单内库（不存在自动新建）。型号由用户提供，不编造选型。")]
    public Task<string> PartCreate(
        [Description("部件 JSON 数组字符串")] string parts_json,
        [Description("可选：部件库路径（白名单内）")] string? database_path = null,
        [Description("写当前选中库时须 true")] bool confirm_selected_db = false,
        CancellationToken ct = default)
        => RunAsync("eplan_part_create", "part_create", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_part_create", "R1");
            var p = new JsonObject
            {
                ["parts_json"] = Validate.Text(parts_json, "parts_json", 65536),
                ["confirm_selected_db"] = confirm_selected_db
            };
            if (Validate.OptionalText(database_path, "database_path", 1024) is { } d) p["database_path"] = d;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_part_import", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 写部件库】导入厂家部件包 .edz/.xml（白名单内 file_path）到部件库，mode=append/update/update_append。传 database_path 导入白名单内库（不存在自动新建，临时切换选中库）；写当前选中库须 confirm_selected_db=true。CSV 请转 JSON 用 eplan_part_create。")]
    public Task<string> PartImport(
        [Description("部件包绝对路径（.edz/.xml，白名单内）")] string file_path,
        [Description("导入模式 append/update/update_append，默认 append")] string mode = "append",
        [Description("可选：部件库路径（白名单内）")] string? database_path = null,
        [Description("写当前选中库时须 true")] bool confirm_selected_db = false,
        CancellationToken ct = default)
        => RunAsync("eplan_part_import", "part_import", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_part_import", "R1");
            var p = new JsonObject
            {
                ["file_path"] = Validate.Text(file_path, "file_path", 1024),
                ["mode"] = Validate.Text(mode, "mode", 32),
                ["confirm_selected_db"] = confirm_selected_db
            };
            if (Validate.OptionalText(database_path, "database_path", 1024) is { } d) p["database_path"] = d;
            return p;
        }, ct);

    // ================= 端子 / PLC 盒 / 电缆 =================

    [McpServerTool(Name = "eplan_terminal_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】在指定页 (x,y) 创建端子：strip_tag 为端子排标识（如 -X1），terminal_number 为端子号（如 1 / PE）。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> TerminalCreate(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("端子排标识，例如 -X1")] string strip_tag,
        [Description("端子号，例如 1 或 PE")] string terminal_number,
        [Description("放置点 X 坐标（mm）")] double x,
        [Description("放置点 Y 坐标（mm）")] double y,
        [Description("可选：端子符号名（不填由 Worker 按 Terminal 关键词自动选并在 warnings 注明）")] string? symbol_name = null,
        [Description("可选：符号库名或白名单内路径")] string? library = null,
        [Description("符号变量编号，默认 0")] int variant = 0,
        CancellationToken ct = default)
        => RunAsync("eplan_terminal_create", "terminal_create", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_terminal_create", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            // Worker 读取 strip_name（无 strip_tag 别名），两个键都发。
            p["strip_tag"] = p["strip_name"] = Validate.DeviceTag(strip_tag, "strip_tag");
            AddSpecialSymbol(p, symbol_name, library, variant);
            p["terminal_number"] = Validate.Text(terminal_number, "terminal_number", 32);
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_plc_box_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】在指定页 (x,y) 创建 PLC 盒（device_tag 如 -A1）。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> PlcBoxCreate(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("设备标识，例如 -A1")] string device_tag,
        [Description("放置点 X 坐标（mm）")] double x,
        [Description("放置点 Y 坐标（mm）")] double y,
        [Description("可选：PLC 盒符号名（不填由 Worker 按 PLC 关键词自动选）")] string? symbol_name = null,
        [Description("可选：符号库名或白名单内路径")] string? library = null,
        [Description("符号变量编号，默认 0")] int variant = 0,
        CancellationToken ct = default)
        => RunAsync("eplan_plc_box_create", "plc_box_create", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_plc_box_create", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["device_tag"] = Validate.DeviceTag(device_tag, "device_tag");
            AddSpecialSymbol(p, symbol_name, library, variant);
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_cable_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】在指定页 (x,y) 创建电缆定义（device_tag 如 -W1）。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> CableCreate(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("设备标识，例如 -W1")] string device_tag,
        [Description("起点 X 坐标（mm）")] double x,
        [Description("起点 Y 坐标（mm）")] double y,
        [Description("可选：终点 X 坐标（mm），不填为 x+100")] double? x2 = null,
        [Description("可选：终点 Y 坐标（mm），不填为 y")] double? y2 = null,
        [Description("可选：电缆符号名（不填由 Worker 按 Cable 关键词自动选）")] string? symbol_name = null,
        [Description("可选：符号库名或白名单内路径")] string? library = null,
        [Description("符号变量编号，默认 0")] int variant = 0,
        CancellationToken ct = default)
        => RunAsync("eplan_cable_create", "cable_create", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_cable_create", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["device_tag"] = Validate.DeviceTag(device_tag, "device_tag");
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            if (x2 is { } ex) p["x2"] = Validate.Coordinate(ex, "x2");
            if (y2 is { } ey) p["y2"] = Validate.Coordinate(ey, "y2");
            AddSpecialSymbol(p, symbol_name, library, variant);
            return p;
        }, ct);

    // ================= 连接 / 编号 / 检查 / 报表 / 导出 =================

    [McpServerTool(Name = "eplan_connection_generate", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R1 可逆写】生成/更新工程连接（自动连线结果落盘）。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> ConnectionGenerate(
        [Description("工程绝对路径")] string project_path,
        [Description("是否全量重建连接，默认 true")] bool rebuild_all = true,
        CancellationToken ct = default)
        => RunAsync("eplan_connection_generate", "connection_generate", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_connection_generate", "R1");
            var p = ProjectParams(project_path);
            p["rebuild_all"] = rebuild_all;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_connection_line_place", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】在页上画连接线折线段（如自锁并联支路）。points_json 为 [[x,y],...] 至少 2 点；layer 可选图层名。端点须与元件连接点对齐，画后跑 eplan_connection_generate。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> ConnectionLinePlace(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("折线点 JSON 数组，例如 [[100,120],[108,120],[108,96]]")] string points_json,
        [Description("可选：图层名")] string? layer = null,
        CancellationToken ct = default)
        => RunAsync("eplan_connection_line_place", "connection_line_place", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_connection_line_place", "R1");
            Policy.CheckInputSize(points_json, "points_json");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            var points = System.Text.Json.Nodes.JsonNode.Parse(points_json) as System.Text.Json.Nodes.JsonArray
                ?? throw EplanErrorException.Validation("points_json 须为 [[x,y],...] 数组。",
                    new JsonObject { ["field"] = "points_json" });
            if (points.Count < 2)
                throw EplanErrorException.Validation("points_json 至少 2 个点。",
                    new JsonObject { ["field"] = "points_json" });
            p["points"] = points.DeepClone();
            if (Validate.OptionalText(layer, "layer", 128) is { } l) p["layer"] = l;
            return p;
        }, ct);


    [McpServerTool(Name = "eplan_connection_symbol_place", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】放置连接符号（SPECIAL 库 T 节点/转角，如 TLRU/TOUR）做真逻辑分支，经 SymbolReference.Create 放置（连接符号不是 Function，function_place 会报 S063085）。放后跑 eplan_connection_generate 并核对红线。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> ConnectionSymbolPlace(
        [Description("工程绝对路径")] string project_path,
        [Description("页名")] string page_name,
        [Description("连接符号名，例如 TLRU / TOUR（先用 eplan_symbol_search 查 SPECIAL 库）")] string symbol_name,
        [Description("放置点 X 坐标（mm），须与相邻连接点对齐")] double x,
        [Description("放置点 Y 坐标（mm），须与相邻连接点对齐")] double y,
        [Description("可选：符号库名，默认 SPECIAL")] string? library = null,
        [Description("符号变量编号，默认 0")] int variant = 0,
        CancellationToken ct = default)
        => RunAsync("eplan_connection_symbol_place", "connection_symbol_place", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_connection_symbol_place", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["symbol_name"] = Validate.OptionalText(symbol_name, "symbol_name", 128)
                ?? throw EplanErrorException.Validation("symbol_name 不能为空。",
                    new JsonObject { ["field"] = "symbol_name" });
            if (Validate.OptionalText(library, "library", 128) is { } l) p["library"] = l;
            p["variant"] = variant;
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_renumber", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("【R2 结构写】对工程重新编号（scope：devices/pages/terminals，默认 devices；terminals 用 Renumber.Terminals Project 版）。scheme 为编号方案名（空是否等同默认官方未明文，抛 InvalidScheme 时传方案名）；start/increment 起始值/步长。会改动已有标识，转发前自动备份。只读模式下拒绝。")]
    public Task<string> Renumber(
        [Description("工程绝对路径")] string project_path,
        [Description("可选：编号范围 devices / pages / terminals，默认 devices")] string? scope = null,
        [Description("可选：编号方案名")] string? scheme = null,
        [Description("起始值，默认 1")] int start = 1,
        [Description("步长，默认 1")] int increment = 1,
        CancellationToken ct = default)
        => RunAsync("eplan_renumber", "renumber", "R2", false, () =>
        {
            Policy.CheckWritable("eplan_renumber", "R2");
            var p = ProjectParams(project_path);
            if (Validate.OptionalText(scope, "scope", 64) is { } s) p["scope"] = s;
            if (Validate.OptionalText(scheme, "scheme", 128) is { } sc) p["scheme"] = sc;
            p["start"] = start;
            p["increment"] = increment;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_check_run", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】运行工程检查（scheme 为检查方案名，可选），VerifyProject 后回读 PrjMessagesCollection 消息清单（category/group/id/text 计数与明细）。检查不改工程，不做写前备份。")]
    public Task<string> CheckRun(
        [Description("工程绝对路径")] string project_path,
        [Description("可选：检查方案名")] string? scheme = null,
        CancellationToken ct = default)
        => RunAsync("eplan_check_run", "check_run", "R0", true, () =>
        {
            var p = ProjectParams(project_path);
            if (Validate.OptionalText(scheme, "scheme", 128) is { } s) p["scheme"] = s;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_report_update", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R1 可逆写】报表闭环：mode=generate（默认，自动生成目录+部件汇总报表页：系统 form 入工程主数据池+CreateReport 直接建页，已有同类报表页时原地 Update 不重复建页）/from_templates（按 document_types 建报表页，同样直接建页）/update_page（更新指定报表页）。forms 可显式指定 form 文件名（与 document_types 对应），ensure_templates=false 改走工程既有报表模板生成。回读 reportPagesBefore/After 与计数。转发前自动备份。只读模式下拒绝。")]
    public Task<string> ReportUpdate(
        [Description("工程绝对路径")] string project_path,
        [Description("可选：generate / from_templates / update_page，默认 generate")] string? mode = null,
        [Description("可选：from_templates 时逗号分隔枚举名，如 TableOfContents,PartsSumList")] string? document_types = null,
        [Description("可选：update_page 时报表页名")] string? page_name = null,
        [Description("可选：form 文件名逗号分隔，与 document_types 一一对应，如 F06_001.f06,F02_001.f02")] string? forms = null,
        [Description("缺报表模板时自动补（form 入池+建模板），默认 true")] bool ensure_templates = true,
        CancellationToken ct = default)
        => RunAsync("eplan_report_update", "report_update", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_report_update", "R1");
            var p = ProjectParams(project_path);
            if (Validate.OptionalText(mode, "mode", 32) is { } m) p["mode"] = m;
            if (Validate.OptionalText(document_types, "document_types", 512) is { } d) p["document_types"] = d;
            if (Validate.OptionalText(page_name, "page_name", 256) is { } pg) p["page_name"] = pg;
            if (Validate.OptionalText(forms, "forms", 512) is { } f) p["forms"] = f;
            p["ensure_templates"] = ensure_templates;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_export_pdf", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R1 可逆写】导出工程 PDF 到 output_path（.pdf，白名单内绝对路径）。带 project_path 的写工具，转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> ExportPdf(
        [Description("工程绝对路径")] string project_path,
        [Description("输出 PDF 绝对路径（.pdf，白名单内）")] string output_path,
        [Description("可选：导出方案名（schema），不填用默认")] string? schema = null,
        [Description("可选：导出语言，例如 zh_CN / en_US，默认 zh_CN")] string? language = null,
        CancellationToken ct = default)
        => RunAsync("eplan_export_pdf", "export_pdf", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_export_pdf", "R1");
            var p = ProjectParams(project_path);
            var output = Policy.CheckPath(output_path, "output_path");
            Validate.Extension(output, "output_path", ".pdf");
            p["output_path"] = output;
            if (Validate.OptionalText(schema, "schema", 128) is { } sc) p["schema"] = sc;
            if (Validate.OptionalText(language, "language", 32) is { } lang) p["language"] = lang;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_export_bom", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R1 可逆写】导出部件清单（BOM）到 output_path（.csv/.xml，PartsService.Format 仅此两种，白名单内绝对路径）。转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> ExportBom(
        [Description("工程绝对路径")] string project_path,
        [Description("输出文件绝对路径（白名单内）")] string output_path,
        CancellationToken ct = default)
        => RunAsync("eplan_export_bom", "export_bom", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_export_bom", "R1");
            var p = ProjectParams(project_path);
            var output = Policy.CheckPath(output_path, "output_path");
            Validate.Extension(output, "output_path", ".csv", ".xml");
            p["output_path"] = output;
            return p;
        }, ct);

    // ================= 符号语义 / 图纸校验 / 电路模板 =================

    [McpServerTool(Name = "eplan_symbol_catalog", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】常用器件符号语义目录：断路器 FA3、接触器主触点 SL、线圈 K、按钮 SSD/SOD、热继 FT3、电机 M3、进电端子/电位点、T 节点等正确符号/库/极数/避坑。画图选符号前先查，不要按符号名猜（S 是辅助触点不是主触点，SSN 是凸轮开关不是按钮）。query 可选过滤。")]
    public Task<string> SymbolCatalog(
        [Description("可选：关键词过滤，例如 接触器 / KM / button")] string? query = null,
        CancellationToken ct = default)
        => RunAsync("eplan_symbol_catalog", "symbol_catalog", "R0", true, () =>
        {
            var p = new JsonObject();
            if (Validate.OptionalText(query, "query", 128) is { } q) p["query"] = q;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_drawing_validate", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】图纸校验：查进电缺失（认BP箭头中断点命名L1/L2/L3/L/N）、自锁并联范围（只并SB2不跨SB1）、星三角三接触器/电机端子/KT延时触点/星角互锁、熔断器符号、同名标识同符号跨页重复、标识未显示/+-前缀、错选符号（S当主触点/SSN当按钮/FTR当热继/Q3当断路器）、触点映像页底堆叠、未连接引脚（逻辑连接为准）、页底异常堆叠、同坐标重叠/负坐标，返回结构化问题清单和 partBinding 部件绑定汇总。画完图先跑 connection_generate 再校验。page_name 可选只查一页；require_parts=true 时未绑定部件的主功能逐个报 UNBOUND_PART。")]
    public Task<string> DrawingValidate(
        [Description("工程绝对路径")] string project_path,
        [Description("可选：只校验指定页")] string? page_name = null,
        [Description("可选：true 时未绑定部件报 warning，默认 false 只汇总")] bool require_parts = false,
        CancellationToken ct = default)
        => RunAsync("eplan_drawing_validate", "drawing_validate", "R0", true, () =>
        {
            var p = ProjectParams(project_path);
            if (Validate.OptionalText(page_name, "page_name", 256) is { } pg) p["page_name"] = pg;
            if (require_parts) p["require_parts"] = true;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_circuit_start_stop", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】一键生成干净起保停页：进电/出点红色箭头中断点BP(L1/L2/L3进、U/V/W出、控制L/N)、QF(FA3)→KM主触点(3×SL同标识)→FR(FT3)→M(M3)、SB1停止(SOD)→SB2启动(SSD)矩形支路并联KM自锁(S)→FR辅助(O)→KM线圈(K)，线圈回路无保险，标识干净显示，触点映像关闭，生成连接。页不存在自动建，已有功能拒绝叠画。转发前自动备份。")]
    public Task<string> CircuitStartStop(
        [Description("工程绝对路径")] string project_path,
        [Description("页名，默认 +EAA/2")] string page_name = "+EAA/2",
        [Description("原点偏移 X，默认 0")] double x = 0,
        [Description("原点偏移 Y，默认 0")] double y = 0,
        [Description("可选：自动绑部件 JSON 对象 {\"-QF1\":\"部件号\"}，部件号须已存在于当前部件库")] string? parts_json = null,
        [Description("可选：部件所在库路径（白名单内沙盒库）")] string? parts_database_path = null,
        CancellationToken ct = default)
        => RunAsync("eplan_circuit_start_stop", "circuit_start_stop", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_circuit_start_stop", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            if (Validate.OptionalText(parts_json, "parts_json", 8192) is { } pj) p["parts_json"] = pj;
            if (Validate.OptionalText(parts_database_path, "parts_database_path", 1024) is { } pd) p["parts_database_path"] = pd;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_circuit_forward_reverse", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】一键生成正反转页（双重互锁）：红色箭头进电/出点BP(L1/L2/L3进、U/V/W出、控制L/N)、QF(FA3)→KM1正转/KM2反转主触点(各3×SL，KM2极序反排L3/L2/L1换相，上下母线汇流)→FR(FT3)→M(M3)+PE接地；控制SB1停止(SOD)分正/反两支，各SB NO(SSD)+自锁(S)矩形并联→对方按钮NC(SOD按钮互锁)→对方KM NC辅助(O电气互锁)→线圈(K)，汇流经FR辅助(O)→N，线圈回路无保险，触点映像关闭，生成连接。页不存在自动建，已有功能拒绝叠画。转发前自动备份。")]
    public Task<string> CircuitForwardReverse(
        [Description("工程绝对路径")] string project_path,
        [Description("页名，默认 +EAA/2")] string page_name = "+EAA/2",
        [Description("原点偏移 X，默认 0")] double x = 0,
        [Description("原点偏移 Y，默认 0")] double y = 0,
        [Description("可选：自动绑部件 JSON 对象 {\"-QF1\":\"部件号\"}，部件号须已存在于当前部件库")] string? parts_json = null,
        [Description("可选：部件所在库路径（白名单内沙盒库）")] string? parts_database_path = null,
        CancellationToken ct = default)
        => RunAsync("eplan_circuit_forward_reverse", "circuit_forward_reverse", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_circuit_forward_reverse", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            if (Validate.OptionalText(parts_json, "parts_json", 8192) is { } pj) p["parts_json"] = pj;
            if (Validate.OptionalText(parts_database_path, "parts_database_path", 1024) is { } pd) p["parts_database_path"] = pd;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_circuit_star_delta", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】一键生成星三角(Y-Δ)降压启动页：红色箭头进电BP(L1/L2/L3进、控制L/N)、QF(FA3)→KM1主/KM2角(L1→W2/L2→U2/L3→V2)/KM3星短接U2/V2/W2(各3×SL)→FR(FT3)→六端子电机M2YD(U1/V1/W1/U2/V2/W2)+PE接地；控制SB1停止(SOD)→SB2启动(SSD)+KM1自锁(S)，KT时间继电器线圈(KA2)与KM1并联，星支OSV延时断开+KM2 NC互锁→KM3线圈，角支SOV延时闭合+KM3 NC互锁→KM2线圈，汇流经FR辅助(O)→N，线圈回路无保险，触点映像关闭，生成连接。页不存在自动建，已有功能拒绝叠画。转发前自动备份。")]
    public Task<string> CircuitStarDelta(
        [Description("工程绝对路径")] string project_path,
        [Description("页名，默认 +EAA/2")] string page_name = "+EAA/2",
        [Description("原点偏移 X，默认 0")] double x = 0,
        [Description("原点偏移 Y，默认 0")] double y = 0,
        [Description("可选：自动绑部件 JSON 对象 {\"-QF1\":\"部件号\"}，部件号须已存在于当前部件库")] string? parts_json = null,
        [Description("可选：部件所在库路径（白名单内沙盒库）")] string? parts_database_path = null,
        CancellationToken ct = default)
        => RunAsync("eplan_circuit_star_delta", "circuit_star_delta", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_circuit_star_delta", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            if (Validate.OptionalText(parts_json, "parts_json", 8192) is { } pj) p["parts_json"] = pj;
            if (Validate.OptionalText(parts_database_path, "parts_database_path", 1024) is { } pd) p["parts_database_path"] = pd;
            return p;
        }, ct);


    [McpServerTool(Name = "eplan_circuit_vfd", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】一键生成变频器页：红色箭头进电BP(L1/L2/L3进、U/V/W出、控制L/N)、QF(FA3)→变频器DC设备盒(SPECIAL/DC)+DCP端子R/S/T入/U/V/W出→M(M3)+PE接地；控制SB1停止(SOD)→SB2启动(SSD)→DI1运行命令、COM→N。页不存在自动建，已有功能拒绝叠画。转发前自动备份。2026-12-23 真机验证 validate/check_run 0 error、PDF 整页目检通过。")]
    public Task<string> CircuitVfd(
        [Description("工程绝对路径")] string project_path,
        [Description("页名，默认 +EAA/2")] string page_name = "+EAA/2",
        [Description("原点偏移 X，默认 0")] double x = 0,
        [Description("原点偏移 Y，默认 0")] double y = 0,
        [Description("可选：自动绑部件 JSON 对象 {\"-U1\":\"部件号\"}")] string? parts_json = null,
        [Description("可选：部件所在库路径")] string? parts_database_path = null,
        CancellationToken ct = default)
        => RunAsync("eplan_circuit_vfd", "circuit_vfd", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_circuit_vfd", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            if (Validate.OptionalText(parts_json, "parts_json", 8192) is { } pj) p["parts_json"] = pj;
            if (Validate.OptionalText(parts_database_path, "parts_database_path", 1024) is { } pd) p["parts_database_path"] = pd;
            return p;
        }, ct);


    [McpServerTool(Name = "eplan_circuit_plc_io", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】一键生成 PLC IO 页：红色箭头进电BP(P24/M 24V)、PLC盒PLCC(SPECIAL)+PLCCPP连接点(左L+/M/I0.0~I0.3、右Q0.0~Q0.3)，DI支路P24母线→SB1/SB2按钮(SSD)/SQ1/SQ2限位(SSM)→DI点，DO支路DO点→H1/H2灯/KM1/KM2线圈→M母线。页不存在自动建，已有功能拒绝叠画。转发前自动备份。2026-12-23 真机验证 validate/check_run 0 error、PDF 目检通过。")]
    public Task<string> CircuitPlcIo(
        [Description("工程绝对路径")] string project_path,
        [Description("页名，默认 +EAA/2")] string page_name = "+EAA/2",
        [Description("原点偏移 X，默认 0")] double x = 0,
        [Description("原点偏移 Y，默认 0")] double y = 0,
        [Description("可选：自动绑部件 JSON 对象 {\"-A1\":\"部件号\"}")] string? parts_json = null,
        [Description("可选：部件所在库路径")] string? parts_database_path = null,
        CancellationToken ct = default)
        => RunAsync("eplan_circuit_plc_io", "circuit_plc_io", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_circuit_plc_io", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            if (Validate.OptionalText(parts_json, "parts_json", 8192) is { } pj) p["parts_json"] = pj;
            if (Validate.OptionalText(parts_database_path, "parts_database_path", 1024) is { } pd) p["parts_database_path"] = pd;
            return p;
        }, ct);


    [McpServerTool(Name = "eplan_circuit_power", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】一键生成 24V 开关电源页：红色箭头进电BP(L/N/PE)、QF1(FA2二极)→电源DC设备盒(SPECIAL/DC)+DCP端子L/N/PE入/+24V/0V/PE2出，+24V经QF2(FA1)输出保护→BP P24出线、0V→BP M、PE→BP PE+ERDE接地。页不存在自动建，已有功能拒绝叠画。转发前自动备份。2026-12-23 真机验证 validate/check_run 0 error、PDF 目检通过。")]
    public Task<string> CircuitPower(
        [Description("工程绝对路径")] string project_path,
        [Description("页名，默认 +EAA/2")] string page_name = "+EAA/2",
        [Description("原点偏移 X，默认 0")] double x = 0,
        [Description("原点偏移 Y，默认 0")] double y = 0,
        [Description("可选：自动绑部件 JSON 对象 {\"-G1\":\"部件号\"}")] string? parts_json = null,
        [Description("可选：部件所在库路径")] string? parts_database_path = null,
        CancellationToken ct = default)
        => RunAsync("eplan_circuit_power", "circuit_power", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_circuit_power", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["x"] = Validate.Coordinate(x, "x");
            p["y"] = Validate.Coordinate(y, "y");
            if (Validate.OptionalText(parts_json, "parts_json", 8192) is { } pj) p["parts_json"] = pj;
            if (Validate.OptionalText(parts_database_path, "parts_database_path", 1024) is { } pd) p["parts_database_path"] = pd;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_function_find", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("【R0 只读】在既有工程里按设备标识/符号名定位功能：返回页、坐标、符号、主功能标记、部件引用。query 为空列全部（limit 截断），page_name 可选限定页。编辑既有工程前先用它确认对象。")]
    public Task<string> FunctionFind(
        [Description("工程绝对路径")] string project_path,
        [Description("可选：设备标识或符号名关键词，如 KM1 / FA3")] string? query = null,
        [Description("可选：只查指定页")] string? page_name = null,
        [Description("返回上限，默认 200")] int limit = 200,
        CancellationToken ct = default)
        => RunAsync("eplan_function_find", "function_find", "R0", true, () =>
        {
            var p = ProjectParams(project_path);
            if (Validate.OptionalText(query, "query", 256) is { } q) p["query"] = q;
            if (Validate.OptionalText(page_name, "page_name", 256) is { } pg) p["page_name"] = pg;
            p["limit"] = Validate.Limit(limit);
            return p;
        }, ct);


    // ================= 受控编辑 / 线号 / 重启（v0.4.0） =================

    [McpServerTool(Name = "eplan_page_remove", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("【R2 受控删除】删除一页（解决试画页污染交叉引用）。默认 dry-run 只回清单不删；confirm=true 才真删，转发前自动备份工程，拒绝删最后一页。只读模式下拒绝。")]
    public Task<string> PageRemove(
        [Description("工程绝对路径")] string project_path,
        [Description("要删除的页名")] string page_name,
        [Description("true 才真删，默认 false=dry-run")] bool confirm = false,
        CancellationToken ct = default)
        => RunAsync("eplan_page_remove", "page_remove", "R2", false, () =>
        {
            Policy.CheckWritable("eplan_page_remove", "R2");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["confirm"] = confirm;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_function_remove", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("【R2 受控删除】删除一个功能。默认 dry-run；confirm=true 才真删并重建连接，转发前自动备份。同名多候选须 page_name+x/y 或 index 消歧，歧义拒绝并回候选。只读模式下拒绝。")]
    public Task<string> FunctionRemove(
        [Description("工程绝对路径")] string project_path,
        [Description("设备标识，如 -KM1")] string device_tag,
        [Description("可选：限定页")] string? page_name = null,
        [Description("可选：消歧坐标 x（与 y 同给）")] double? x = null,
        [Description("可选：消歧坐标 y")] double? y = null,
        [Description("可选：候选下标消歧")] int? index = null,
        [Description("true 才真删，默认 false=dry-run")] bool confirm = false,
        CancellationToken ct = default)
        => RunAsync("eplan_function_remove", "function_remove", "R2", false, () =>
        {
            Policy.CheckWritable("eplan_function_remove", "R2");
            var p = ProjectParams(project_path);
            p["device_tag"] = Validate.Text(device_tag, "device_tag", 128);
            if (Validate.OptionalText(page_name, "page_name", 256) is { } pg) p["page_name"] = pg;
            if (x is { } xv) p["x"] = Validate.Coordinate(xv, "x");
            if (y is { } yv) p["y"] = Validate.Coordinate(yv, "y");
            if (index is { } iv) p["index"] = iv;
            p["confirm"] = confirm;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_function_move", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】移动功能：同页 new_x/new_y 绝对或 dx/dy 增量；传 target_page 跨页移动（Placement.Page setter，同步名称并重建连接，回读页名/引脚连接）。x/y+page_name/index 消歧同 function_remove。转发前自动备份。")]
    public Task<string> FunctionMove(
        [Description("工程绝对路径")] string project_path,
        [Description("设备标识")] string device_tag,
        [Description("可选：新坐标 x")] double? new_x = null,
        [Description("可选：新坐标 y")] double? new_y = null,
        [Description("可选：增量 dx")] double? dx = null,
        [Description("可选：增量 dy")] double? dy = null,
        [Description("可选：限定页（消歧）")] string? page_name = null,
        [Description("可选：消歧坐标 x")] double? x = null,
        [Description("可选：消歧坐标 y")] double? y = null,
        [Description("可选：候选下标")] int? index = null,
        [Description("可选：目标页（跨页移动）")] string? target_page = null,
        CancellationToken ct = default)
        => RunAsync("eplan_function_move", "function_move", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_function_move", "R1");
            var p = ProjectParams(project_path);
            p["device_tag"] = Validate.Text(device_tag, "device_tag", 128);
            if (new_x is { } a) p["new_x"] = Validate.Coordinate(a, "new_x");
            if (new_y is { } b) p["new_y"] = Validate.Coordinate(b, "new_y");
            if (dx is { } c) p["dx"] = c;
            if (dy is { } d) p["dy"] = d;
            if (Validate.OptionalText(page_name, "page_name", 256) is { } pg) p["page_name"] = pg;
            if (x is { } xv) p["x"] = Validate.Coordinate(xv, "x");
            if (y is { } yv) p["y"] = Validate.Coordinate(yv, "y");
            if (index is { } iv) p["index"] = iv;
            if (Validate.OptionalText(target_page, "target_page", 256) is { } tp) p["target_page"] = tp;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_page_rename", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("【R1 可逆写】页重命名并同步放置名称（SetName+NameService）。目标名冲突拒绝。转发前自动备份。")]
    public Task<string> PageRename(
        [Description("工程绝对路径")] string project_path,
        [Description("原页名")] string page_name,
        [Description("新页名，如 +EAA/3")] string new_page_name,
        CancellationToken ct = default)
        => RunAsync("eplan_page_rename", "page_rename", "R1", false, () =>
        {
            Policy.CheckWritable("eplan_page_rename", "R1");
            var p = ProjectParams(project_path);
            p["page_name"] = Validate.PageName(page_name, "page_name");
            p["new_page_name"] = Validate.PageName(new_page_name, "new_page_name");
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_connection_designate", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("【R2 结构写】线号编号：放连接定义点+DesignateConnections，回读已编号/空号/重号计数。scheme 空=GUI 上次/默认方案（真机验证编号正常），overwrite=all/except_manuals/none。转发前自动备份。")]
    public Task<string> ConnectionDesignate(
        [Description("工程绝对路径")] string project_path,
        [Description("可选：线号方案名")] string? scheme = null,
        [Description("可选：all / except_manuals / none，默认 except_manuals")] string? overwrite = null,
        [Description("先放连接定义点，默认 true")] bool place_cdp = true,
        [Description("标记为手动，默认 false")] bool mark_manual = false,
        CancellationToken ct = default)
        => RunAsync("eplan_connection_designate", "connection_designate", "R2", false, () =>
        {
            Policy.CheckWritable("eplan_connection_designate", "R2");
            var p = ProjectParams(project_path);
            if (Validate.OptionalText(scheme, "scheme", 128) is { } s) p["scheme"] = s;
            if (Validate.OptionalText(overwrite, "overwrite", 32) is { } o) p["overwrite"] = o;
            p["place_cdp"] = place_cdp;
            p["mark_manual"] = mark_manual;
            return p;
        }, ct);

    [McpServerTool(Name = "eplan_worker_restart", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false),
     Description("【R2】重启 Worker 进程并重新握手（毒化/挂死恢复）。confirm=true 才执行；毒化写结果仍未知、绝不自动重试，请核对工程与备份。")]
    public Task<string> WorkerRestart(
        [Description("true 才重启")] bool confirm = false,
        CancellationToken ct = default)
    {
        if (!confirm)
        {
            var ex = EplanErrorException.Validation("eplan_worker_restart 须 confirm=true。");
            return Task.FromResult(_worker.ErrorEnvelope("R2", EplanContract.NewOperationId(), ex));
        }
        Policy.CheckWritable("eplan_worker_restart", "R2");
        return _worker.RestartWorkerAsync(EplanContract.NewOperationId(), ct);
    }

    // ================= Action（白名单） =================

    [McpServerTool(Name = "eplan_action_execute", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("【R2 结构写】执行白名单内的 EPLAN Action（只读/生成类）。允许表（前缀，大小写不敏感，空格/下划线/连字符忽略）：export、print、check、renumber、generateconnections、updatereports、compressproject、backupproject；例如 exportpdf、printproject 可用。含 delete/remove/erase/destroy/purge 的删除类一律硬拒绝，其余不在表内的一律 POLICY_DENIED。parameters_json 为 JSON 对象字符串，路径类参数值必须是白名单内绝对路径。带 project_path 时转发前自动备份工程。只读模式下拒绝。")]
    public Task<string> ActionExecute(
        [Description("Action 名，例如 export / print / check / renumber / generateconnections")] string action_name,
        [Description("可选：工程绝对路径（白名单内）；提供时转发前自动备份")] string? project_path = null,
        [Description("可选：Action 参数，JSON 对象字符串，例如 {\"type\":\"PDF\"}")] string? parameters_json = null,
        CancellationToken ct = default)
        => RunAsync("eplan_action_execute", "action_execute", "R2", false, () =>
        {
            Policy.CheckWritable("eplan_action_execute", "R2");
            var normalizedAction = Policy.CheckActionAllowed(action_name);
            Policy.CheckInputSize(parameters_json, "parameters_json");
            var p = new JsonObject
            {
                ["action_name"] = action_name.Trim(),
                ["action_normalized"] = normalizedAction
            };
            if (!string.IsNullOrWhiteSpace(project_path))
                p["project_path"] = Policy.CheckPath(project_path, "project_path");
            if (!string.IsNullOrWhiteSpace(parameters_json))
            {
                var parameters = Validate.JsonObjectParam(parameters_json, "parameters_json", required: false);
                ScreenParameterPaths(parameters);
                p["parameters"] = parameters.DeepClone();
                p["parameters_json"] = parameters_json;
            }
            return p;
        }, ct);

    /// <summary>Action 参数里路径类键的绝对路径值必须在白名单内（防借 Action 写到白名单外）。</summary>
    private void ScreenParameterPaths(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, val) in obj)
                {
                    var k = key.ToLowerInvariant();
                    var isPathKey = k.Contains("path") || k.Contains("file") || k.Contains("dir")
                                    || k.Contains("output") || k.Contains("export");
                    if (isPathKey && val is JsonValue v && v.TryGetValue<string>(out var s)
                        && ServerPolicy.DetectKind(s.Trim()) is not null)
                        Policy.CheckPath(s, $"parameters.{key}");
                    ScreenParameterPaths(val);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr) ScreenParameterPaths(item);
                break;
        }
    }
}

/// <summary>Server 侧输入校验小工具。失败抛 EplanErrorException，由工具层转成结构化信封。</summary>
internal static class Validate
{
    public static string Text(string? value, string field, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw EplanErrorException.Validation($"{field} 不能为空。",
                new JsonObject { ["field"] = field });
        var v = value.Trim();
        if (v.Length > maxLength)
            throw EplanErrorException.Validation($"{field} 过长（>{maxLength} 字符）。",
                new JsonObject { ["field"] = field, ["length"] = v.Length });
        if (v.Any(char.IsControl))
            throw EplanErrorException.Validation($"{field} 包含控制字符。",
                new JsonObject { ["field"] = field });
        return v;
    }

    public static string? OptionalText(string? value, string field, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : Text(value, field, maxLength);

    /// <summary>工程名：文件名语义，拒绝路径分隔符与 Windows 非法字符。</summary>
    public static string ProjectName(string? value, string field)
    {
        var v = Text(value, field, 128);
        if (v.Contains("..", StringComparison.Ordinal) || v is "." or ".."
            || v.EndsWith('.') || v.EndsWith(' '))
            throw EplanErrorException.Validation($"{field} 不是合法工程名：{v}",
                new JsonObject { ["field"] = field });
        foreach (var c in v)
        {
            if (c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                throw EplanErrorException.Validation($"{field} 包含非法字符 '{c}'：{v}",
                    new JsonObject { ["field"] = field });
        }
        return v;
    }

    /// <summary>页名：允许结构标识 =Plant+Cabinet/1 一类写法，拒绝穿越与非法字符。</summary>
    public static string PageName(string? value, string field)
    {
        var v = Text(value, field, 256);
        if (v.Contains("..", StringComparison.Ordinal) || v.StartsWith('/') || v.EndsWith('/'))
            throw EplanErrorException.Validation($"{field} 不是合法页名：{v}",
                new JsonObject { ["field"] = field });
        foreach (var c in v)
        {
            if (c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                throw EplanErrorException.Validation($"{field} 包含非法字符 '{c}'：{v}",
                    new JsonObject { ["field"] = field });
        }
        return v;
    }

    /// <summary>设备标识：-K1、=Plant+Cabinet-K1、-X1 一类写法，不含空格。</summary>
    public static string DeviceTag(string? value, string field)
    {
        var v = Text(value, field, 128);
        foreach (var c in v)
        {
            if (char.IsWhiteSpace(c) || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                throw EplanErrorException.Validation($"{field} 不是合法设备标识：{v}",
                    new JsonObject { ["field"] = field });
        }
        if (v.Contains("..", StringComparison.Ordinal))
            throw EplanErrorException.Validation($"{field} 不是合法设备标识：{v}",
                new JsonObject { ["field"] = field });
        return v;
    }

    public static string SymbolName(string? value, string field)
    {
        var v = Text(value, field, 256);
        foreach (var c in v)
        {
            if (char.IsWhiteSpace(c) || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                throw EplanErrorException.Validation($"{field} 不是合法符号名：{v}",
                    new JsonObject { ["field"] = field });
        }
        return v;
    }

    public static double Coordinate(double value, string field)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > 100_000)
            throw EplanErrorException.Validation($"{field} 坐标无效（必须是有限数值，|值|<=100000）：{value}",
                new JsonObject { ["field"] = field });
        return value;
    }

    public static int Variant(int variant)
    {
        if (variant is < 0 or > 100)
            throw EplanErrorException.Validation($"variant 必须在 0..100 之间：{variant}",
                new JsonObject { ["field"] = "variant", ["value"] = variant });
        return variant;
    }

    public static int Limit(int limit)
    {
        if (limit is < 1 or > 5000)
            throw EplanErrorException.Validation($"limit 必须在 1..5000 之间：{limit}",
                new JsonObject { ["field"] = "limit", ["value"] = limit });
        return limit;
    }

    public static (int Offset, int Limit) Pagination(int offset, int limit)
    {
        if (offset is < 0 or > 1_000_000)
            throw EplanErrorException.Validation("offset 必须在 0..1000000 之间。",
                new JsonObject { ["field"] = "offset", ["value"] = offset });
        if (limit is < 0 or > 1000)
            throw EplanErrorException.Validation("limit 必须在 0..1000 之间（0 表示全部，受载荷上限约束）。",
                new JsonObject { ["field"] = "limit", ["value"] = limit });
        return (offset, limit);
    }

    public static void Extension(string path, string field, params string[] allowed)
    {
        var lower = path.ToLowerInvariant();
        if (!allowed.Any(ext => lower.EndsWith(ext, StringComparison.Ordinal)))
            throw EplanErrorException.Validation(
                $"{field} 扩展名必须是 {string.Join(" / ", allowed)}：{path}",
                new JsonObject { ["field"] = field });
    }

    /// <summary>解析 JSON 对象字符串参数（values_json / properties_json / parameters_json）。</summary>
    public static JsonObject JsonObjectParam(string? json, string field, bool required)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            if (required)
                throw EplanErrorException.Validation($"{field} 不能为空，必须是 JSON 对象字符串。",
                    new JsonObject { ["field"] = field });
            return new JsonObject();
        }
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException ex)
        {
            throw EplanErrorException.Validation($"{field} 不是合法 JSON：{ex.Message}",
                new JsonObject { ["field"] = field });
        }
        return node as JsonObject
               ?? throw EplanErrorException.Validation($"{field} 必须是 JSON 对象。",
                   new JsonObject { ["field"] = field });
    }
}
