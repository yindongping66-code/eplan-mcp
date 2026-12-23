using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// EPLAN MCP MockWorker v0.1：逐行 JSON-RPC 2.0 over stdin/stdout，内部协议与真实
// Worker 完全一致（见 Server Contracts.cs），但所有结果都是模拟并标注 mock:true，
// 不接触真实 EPLAN。维护内存工程状态保持自洽：project_create 后 page_create 建的页
// 能在 project_list_pages 看到，function_place 后可 set_properties / part_assign。
// stdout 只走协议，日志到 stderr。未知方法返回结构化 NOT_IMPLEMENTED 错误。

var worker = new MockWorker();
string? line;
while ((line = Console.ReadLine()) is not null)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    var (response, shutdown) = worker.Handle(line);
    if (response is not null)
    {
        Console.Out.WriteLine(response);
        Console.Out.Flush();
    }
    if (shutdown) break;
}
return 0;

internal sealed class MockError(string code, string message, bool retryable = false) : Exception(message)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
}

internal sealed class MockFunction
{
    public required string DeviceTag { get; set; }
    public required string SymbolName { get; set; }
    public string? Library { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public string? PartNumber { get; set; }
    public JsonObject Properties { get; } = new();
}

internal sealed class MockPage
{
    public required string Name { get; set; }
    public string? Description { get; set; }
    public string DocumentType { get; set; } = "schematic";
    public List<MockFunction> Functions { get; } = new();
    public Dictionary<string, JsonObject> Placeholders { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class MockProject
{
    public required string Name { get; set; }
    public required string ProjectPath { get; set; }
    public List<MockPage> Pages { get; } = new();
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
}

internal sealed class MockWorker
{
    private static readonly string[] Methods =
    {
        "capabilities", "project_create", "project_open_info", "project_list_pages",
        "page_create", "macro_search", "macro_insert_window", "macro_insert_page",
        "placeholder_set", "symbol_search", "function_place", "function_set_properties",
        "part_assign", "part_search", "part_create", "part_import", "terminal_create", "plc_box_create", "cable_create",
        "connection_generate", "connection_line_place", "connection_symbol_place", "renumber", "check_run", "report_update",
        "export_pdf", "export_bom", "action_execute",
        "symbol_catalog", "drawing_validate", "circuit_start_stop",
        "circuit_forward_reverse", "circuit_star_delta", "circuit_vfd", "circuit_plc_io", "circuit_power", "function_find",
        "page_remove", "function_remove", "function_move",
        "page_rename", "connection_designate"
    };

    private static readonly (string Name, string Library, string Description)[] SymbolCatalog =
    {
        ("IEC_contactor", "IEC_symbol", "接触器线圈（mock）"),
        ("IEC_motor_3ph", "IEC_symbol", "三相电机（mock）"),
        ("IEC_terminal", "IEC_symbol", "端子（mock）"),
        ("IEC_plc_box", "IEC_symbol", "PLC 盒（mock）"),
        ("IEC_cable", "IEC_symbol", "电缆定义（mock）"),
        ("IEC_fuse", "IEC_symbol", "熔断器（mock）"),
        ("IEC_pushbutton", "IEC_symbol", "按钮（mock）"),
        ("IEC_lamp", "IEC_symbol", "指示灯（mock）")
    };

    private static readonly (string Name, string Kind, string Description)[] MacroCatalog =
    {
        ("motor_starter.ema", "window", "电机启动回路窗口宏（mock）"),
        ("plc_io.ema", "window", "PLC IO 窗口宏（mock）"),
        ("title_page.emp", "page", "标题页宏（mock）"),
        ("power_distribution.emp", "page", "配电页宏（mock）")
    };

    private readonly Dictionary<string, MockProject> _projects = new(StringComparer.OrdinalIgnoreCase);

    public (string? Response, bool Shutdown) Handle(string line)
    {
        JsonNode? id = null;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject request)
                throw new MockError("VALIDATION_ERROR", "请求不是 JSON 对象。");
            id = request["id"]?.DeepClone();
            var method = GetString(request, "method")
                         ?? throw new MockError("VALIDATION_ERROR", "请求缺少 method。");
            var parameters = request["params"] as JsonObject ?? new JsonObject();

            if (method == "shutdown")
            {
                Console.Error.WriteLine("[mock-worker] shutdown");
                return (Result(id, new JsonObject
                {
                    ["ok"] = true, ["mock"] = true, ["shuttingDown"] = true
                }), true);
            }

            var result = Dispatch(method, parameters);
            return (Result(id, result), false);
        }
        catch (MockError ex)
        {
            return (Error(id, ex.Code, ex.Message, ex.Retryable), false);
        }
        catch (JsonException ex)
        {
            return (Error(id, "VALIDATION_ERROR", "请求不是合法 JSON：" + ex.Message, false), false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[mock-worker] internal error: " + ex);
            return (Error(id, "INTERNAL_ERROR", "MockWorker 内部错误：" + ex.Message, false), false);
        }
    }

    private JsonObject Dispatch(string method, JsonObject p) => method switch
    {
        "handshake" => Handshake(p),
        "capabilities" => Capabilities(),
        "project_create" => ProjectCreate(p),
        "project_open_info" => ProjectOpenInfo(p),
        "project_list_pages" => ProjectListPages(p),
        "page_create" => PageCreate(p),
        "macro_search" => MacroSearch(p),
        "macro_insert_window" => MacroInsertWindow(p),
        "macro_insert_page" => MacroInsertPage(p),
        "placeholder_set" => PlaceholderSet(p),
        "symbol_search" => SymbolSearch(p),
        "function_place" => FunctionPlace(p),
        "function_set_properties" => FunctionSetProperties(p),
        "part_assign" => PartAssign(p),
        "part_search" => PartSearch(p),
        "part_create" => PartCreate(p),
        "part_import" => PartImport(p),
        "terminal_create" => TerminalCreate(p),
        "plc_box_create" => SimpleDeviceCreate(p, "IEC_plc_box", "plcBox"),
        "cable_create" => SimpleDeviceCreate(p, "IEC_cable", "cable"),
        "connection_generate" => ConnectionGenerate(p),
        "connection_line_place" => ConnectionLinePlace(p),
        "connection_symbol_place" => ConnectionSymbolPlace(p),
        "renumber" => Renumber(p),
        "check_run" => CheckRun(p),
        "report_update" => ReportUpdate(p),
        "export_pdf" => Export(p, "pdf"),
        "export_bom" => Export(p, "bom"),
        "action_execute" => ActionExecute(p),
        "symbol_catalog" => SymbolCatalogTool(p),
        "drawing_validate" => DrawingValidate(p),
        "circuit_start_stop" => CircuitStartStop(p),
        "circuit_forward_reverse" => CircuitForwardReverse(p),
        "circuit_star_delta" => CircuitStarDelta(p),
        "circuit_vfd" => CircuitVfd(p),
        "circuit_plc_io" => CircuitPlcIo(p),
        "circuit_power" => CircuitPower(p),
        "function_find" => FunctionFind(p),
        "page_remove" => PageRemove(p),
        "function_remove" => FunctionRemove(p),
        "function_move" => FunctionMove(p),
        "page_rename" => PageRename(p),
        "connection_designate" => ConnectionDesignate(p),
        _ => throw new MockError("NOT_IMPLEMENTED",
            $"MockWorker 未实现方法：{method}。可用方法：{string.Join("、", Methods)}")
    };

    // ---------- 握手与能力 ----------

    private static JsonObject Handshake(JsonObject p) => new()
    {
        ["protocolVersion"] = 1,
        ["mode"] = "mock",
        ["mock"] = true,
        ["product"] = "eplan-mcp",
        ["version"] = "0.7.0",
        ["eplanVersion"] = "2022.0.3 (mock)",
        ["tools"] = Strings(Methods),
        ["policy"] = new JsonObject
        {
            ["mock"] = true,
            ["deletePolicy"] = "controlled: page_remove/function_remove only",
            ["serverPolicy"] = p["policy"]?.DeepClone()
        }
    };

    private static JsonObject Capabilities() => new()
    {
        ["mock"] = true,
        ["mode"] = "mock",
        ["product"] = "eplan-mcp",
        ["version"] = "0.7.0",
        ["protocolVersion"] = 1,
        ["eplanVersion"] = "2022.0.3 (mock)",
        ["tools"] = Strings(Methods),
        ["features"] = Strings(new[]
        {
            "project", "pages", "macros", "placeholders", "symbols", "functions",
            "terminals", "plc-box", "cables", "connections", "renumber",
            "checks", "reports", "export-pdf", "export-bom", "actions"
        }),
        ["limitations"] = Strings(new[]
        {
            "MOCK：所有结果均为内存模拟，不接触真实 EPLAN 工程",
            "删除仅 page_remove/function_remove 受控（dry-run+confirm）"
        }),
        ["warnings"] = Strings(new[] { "MOCK Worker：所有结果均为模拟，不接触真实 EPLAN 工程。" })
    };

    // ---------- 工程与页 ----------

    private JsonObject ProjectCreate(JsonObject p)
    {
        var name = RequireString(p, "name");
        var directory = RequireString(p, "directory");
        var sep = directory.Contains('\\') ? "\\" : "/";
        var projectPath = directory.TrimEnd('\\', '/') + sep + name + ".elk";
        var key = ProjectKey(projectPath);
        if (_projects.ContainsKey(key))
            throw new MockError("PROJECT_EXISTS", $"工程已存在（mock 状态）：{projectPath}");

        var filesystemCreated = false;
        if (IsLocalPath(directory))
        {
            // 本机路径（Linux 冒烟/Windows 联调）真的建目录，让 Server 写前备份有实物可复制。
            Directory.CreateDirectory(projectPath);
            File.WriteAllText(Path.Combine(projectPath, "mock-project.json"),
                new JsonObject
                {
                    ["mock"] = true,
                    ["name"] = name,
                    ["createdAt"] = DateTimeOffset.UtcNow.ToString("o")
                }.ToJsonString(), Encoding.UTF8);
            filesystemCreated = true;
        }

        var project = new MockProject { Name = name, ProjectPath = projectPath };
        project.Pages.Add(new MockPage { Name = "1", Description = "原理图（mock 默认页）" });
        _projects[key] = project;

        return new JsonObject
        {
            ["mock"] = true,
            ["name"] = name,
            ["projectPath"] = projectPath,
            ["project_path"] = projectPath,
            ["directory"] = directory,
            ["templatePath"] = GetString(p, "template_path", "templatePath"),
            ["filesystemCreated"] = filesystemCreated,
            ["pageCount"] = project.Pages.Count,
            ["eplanVersion"] = "2022.0.3 (mock)"
        };
    }

    private JsonObject ProjectOpenInfo(JsonObject p)
    {
        var project = RequireProject(p);
        return new JsonObject
        {
            ["mock"] = true,
            ["name"] = project.Name,
            ["projectPath"] = project.ProjectPath,
            ["project_path"] = project.ProjectPath,
            ["eplanVersion"] = "2022.0.3 (mock)",
            ["pageCount"] = project.Pages.Count,
            ["functionCount"] = project.Pages.Sum(pg => pg.Functions.Count),
            ["createdAt"] = project.CreatedAt.ToString("o")
        };
    }

    private JsonObject ProjectListPages(JsonObject p)
    {
        var project = RequireProject(p);
        var offset = (int)(GetLong(p, "offset") ?? 0);
        var limit = (int)(GetLong(p, "limit") ?? 0);
        var slice = project.Pages.Skip(offset);
        if (limit > 0) slice = slice.Take(limit);
        var pages = new JsonArray();
        foreach (var page in slice)
            pages.Add(PageJson(page));
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["total"] = project.Pages.Count,
            ["offset"] = offset,
            ["limit"] = limit,
            ["pages"] = pages
        };
    }

    private JsonObject PageCreate(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = RequireString(p, "page_name", "pageName");
        if (FindPage(project, pageName) is not null)
            throw new MockError("PAGE_EXISTS", $"页已存在：{pageName}");
        var page = new MockPage
        {
            Name = pageName,
            Description = GetString(p, "description"),
            DocumentType = GetString(p, "document_type", "documentType") ?? "schematic"
        };
        project.Pages.Add(page);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["page"] = PageJson(page),
            ["pageCount"] = project.Pages.Count
        };
    }

    // ---------- 宏与占位符 ----------

    private static JsonObject MacroSearch(JsonObject p)
    {
        var query = GetString(p, "query");
        var macros = new JsonArray();
        foreach (var (name, kind, description) in MacroCatalog)
        {
            if (!string.IsNullOrEmpty(query)
                && !name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !description.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            macros.Add(new JsonObject
            {
                ["name"] = name,
                ["kind"] = kind,
                ["description"] = description,
                ["mock"] = true
            });
        }
        return new JsonObject
        {
            ["mock"] = true,
            ["directory"] = GetString(p, "directory"),
            ["total"] = macros.Count,
            ["macros"] = macros
        };
    }

    private JsonObject MacroInsertWindow(JsonObject p)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        var macroPath = RequireString(p, "macro_path", "macroPath");
        var function = new MockFunction
        {
            DeviceTag = "-M" + (page.Functions.Count + 1),
            SymbolName = "macro:" + FileNameOf(macroPath),
            X = GetDouble(p, "x") ?? 0,
            Y = GetDouble(p, "y") ?? 0
        };
        page.Functions.Add(function);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["pageName"] = page.Name,
            ["macroPath"] = macroPath,
            ["variant"] = GetLong(p, "variant") ?? 0,
            ["insertedCount"] = 1,
            ["function"] = FunctionJson(function)
        };
    }

    private JsonObject MacroInsertPage(JsonObject p)
    {
        var project = RequireProject(p);
        var macroPath = RequireString(p, "macro_path", "macroPath");
        var baseName = Path.GetFileNameWithoutExtension(FileNameOf(macroPath));
        var pageName = baseName;
        for (var i = 2; FindPage(project, pageName) is not null; i++)
            pageName = baseName + "-" + i;
        var page = new MockPage
        {
            Name = pageName,
            Description = "页宏插入（mock）：" + FileNameOf(macroPath)
        };
        project.Pages.Add(page);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["macroPath"] = macroPath,
            ["variant"] = GetLong(p, "variant") ?? 0,
            ["page"] = PageJson(page),
            ["pageCount"] = project.Pages.Count
        };
    }

    private JsonObject PlaceholderSet(JsonObject p)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        var placeholderName = GetString(p, "placeholder_name", "placeholderName") ?? "default";
        var values = GetObjectParam(p, "values", "values_json", "valuesJson")
                     ?? throw new MockError("VALIDATION_ERROR", "缺少 values/values_json。");
        if (!page.Placeholders.TryGetValue(placeholderName, out var stored))
        {
            stored = new JsonObject();
            page.Placeholders[placeholderName] = stored;
        }
        var applied = new JsonArray();
        foreach (var (key, value) in values)
        {
            stored[key] = value?.DeepClone();
            applied.Add(key);
        }
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["pageName"] = page.Name,
            ["placeholderName"] = placeholderName,
            ["appliedKeys"] = applied,
            ["values"] = stored.DeepClone()
        };
    }

    // ---------- 符号与功能 ----------

    private static JsonObject SymbolSearch(JsonObject p)
    {
        var query = RequireString(p, "query");
        var library = GetString(p, "library");
        var symbols = new JsonArray();
        foreach (var (name, lib, description) in SymbolCatalog)
        {
            if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !description.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(library)
                && !lib.Contains(library, StringComparison.OrdinalIgnoreCase))
                continue;
            symbols.Add(new JsonObject
            {
                ["name"] = name,
                ["library"] = lib,
                ["description"] = description,
                ["mock"] = true
            });
        }
        return new JsonObject
        {
            ["mock"] = true,
            ["query"] = query,
            ["total"] = symbols.Count,
            ["symbols"] = symbols
        };
    }

    private JsonObject FunctionPlace(JsonObject p)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        var symbolName = RequireString(p, "symbol_name", "symbolName");
        var deviceTag = GetString(p, "device_tag", "deviceTag")
                        ?? "-F" + (page.Functions.Count + 1);
        if (page.Functions.Any(f => string.Equals(f.DeviceTag, deviceTag, StringComparison.OrdinalIgnoreCase)))
            throw new MockError("DEVICE_EXISTS", $"页 {page.Name} 上设备标识已存在：{deviceTag}");
        var function = new MockFunction
        {
            DeviceTag = deviceTag,
            SymbolName = symbolName,
            Library = GetString(p, "library"),
            X = GetDouble(p, "x") ?? 0,
            Y = GetDouble(p, "y") ?? 0
        };
        page.Functions.Add(function);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["pageName"] = page.Name,
            ["variant"] = GetLong(p, "variant") ?? 0,
            ["function"] = FunctionJson(function)
        };
    }

    private JsonObject FunctionSetProperties(JsonObject p)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        var function = RequireFunction(page, p);
        var properties = GetObjectParam(p, "properties", "properties_json", "propertiesJson")
                         ?? throw new MockError("VALIDATION_ERROR", "缺少 properties/properties_json。");
        foreach (var (key, value) in properties)
            function.Properties[key] = value?.DeepClone();
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["pageName"] = page.Name,
            ["function"] = FunctionJson(function)
        };
    }


    private readonly List<JsonObject> _mockParts = new()
    {
        new JsonObject { ["partNumber"] = "MOCK.QF1-EXAMPLE", ["variant"] = "", ["description"] = "mock breaker example" },
        new JsonObject { ["partNumber"] = "MOCK.KM1-EXAMPLE", ["variant"] = "", ["description"] = "mock contactor example" }
    };

    private JsonObject PartSearch(JsonObject p)
    {
        var q = GetString(p, "query") ?? "";
        var found = new JsonArray();
        foreach (var part in _mockParts)
            if (q.Length == 0 || part.ToJsonString().Contains(q, StringComparison.OrdinalIgnoreCase))
                found.Add(part.DeepClone());
        return new JsonObject
        {
            ["warnings"] = new JsonArray { "mock 部件库，结果为模拟。" },
            ["database"] = "mock", ["query"] = q,
            ["totalParts"] = _mockParts.Count, ["totalMatched"] = found.Count,
            ["count"] = found.Count, ["truncated"] = false, ["parts"] = found
        };
    }

    private JsonObject PartCreate(JsonObject p)
    {
        var raw = RequireString(p, "parts_json", "partsJson");
        var rows = JsonNode.Parse(raw) as JsonArray
            ?? throw new InvalidOperationException("parts_json 不是 JSON 数组。");
        var created = new JsonArray();
        foreach (var row in rows)
        {
            var nr = row?["part_number"]?.GetValue<string>() ?? "";
            if (nr.Length == 0) continue;
            var o = new JsonObject { ["partNumber"] = nr, ["variant"] = "", ["created"] = true };
            _mockParts.Add(o.DeepClone().AsObject());
            created.Add(o);
        }
        return new JsonObject
        {
            ["warnings"] = new JsonArray { "mock 建部件，结果为模拟。" },
            ["database"] = "mock", ["createdOrUpdated"] = created,
            ["skipped"] = new JsonArray()
        };
    }

    private JsonObject PartImport(JsonObject p)
    {
        var file = RequireString(p, "file_path", "filePath");
        return new JsonObject
        {
            ["warnings"] = new JsonArray { "mock 导入，结果为模拟。" },
            ["database"] = "mock", ["filePath"] = file,
            ["converter"] = file.EndsWith(".edz", StringComparison.OrdinalIgnoreCase)
                ? "IXPartsImportExportEdz" : "XPamImportXml",
            ["mode"] = GetString(p, "mode") ?? "append",
            ["partCountBefore"] = _mockParts.Count,
            ["partCountAfter"] = _mockParts.Count
        };
    }

    private JsonObject PartAssign(JsonObject p)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        var function = RequireFunction(page, p);
        function.PartNumber = RequireString(p, "part_number", "partNumber");
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["pageName"] = page.Name,
            ["function"] = FunctionJson(function)
        };
    }

    private JsonObject TerminalCreate(JsonObject p)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        var stripTag = RequireString(p, "strip_tag", "stripTag");
        var terminalNumber = GetString(p, "terminal_number", "terminalNumber")
                             ?? GetLong(p, "terminal_number", "terminalNumber")?.ToString()
                             ?? throw new MockError("VALIDATION_ERROR", "缺少 terminal_number。");
        var function = new MockFunction
        {
            DeviceTag = stripTag + ":" + terminalNumber,
            SymbolName = "IEC_terminal",
            X = GetDouble(p, "x") ?? 0,
            Y = GetDouble(p, "y") ?? 0
        };
        function.Properties["stripTag"] = stripTag;
        function.Properties["terminalNumber"] = terminalNumber;
        page.Functions.Add(function);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["pageName"] = page.Name,
            ["terminal"] = FunctionJson(function)
        };
    }

    private JsonObject SimpleDeviceCreate(JsonObject p, string symbolName, string resultKey)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        var deviceTag = RequireString(p, "device_tag", "deviceTag");
        if (page.Functions.Any(f => string.Equals(f.DeviceTag, deviceTag, StringComparison.OrdinalIgnoreCase)))
            throw new MockError("DEVICE_EXISTS", $"页 {page.Name} 上设备标识已存在：{deviceTag}");
        var function = new MockFunction
        {
            DeviceTag = deviceTag,
            SymbolName = symbolName,
            X = GetDouble(p, "x") ?? 0,
            Y = GetDouble(p, "y") ?? 0
        };
        page.Functions.Add(function);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["pageName"] = page.Name,
            [resultKey] = FunctionJson(function)
        };
    }

    // ---------- 连接 / 编号 / 检查 / 报表 / 导出 / Action ----------

    private JsonObject ConnectionGenerate(JsonObject p)
    {
        var project = RequireProject(p);
        var functionCount = project.Pages.Sum(pg => pg.Functions.Count);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["functionCount"] = functionCount,
            ["generatedConnections"] = Math.Max(0, functionCount - 1)
        };
    }

    private JsonObject ConnectionLinePlace(JsonObject p)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        var points = p["points"] as JsonArray;
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["page"] = page.Name,
            ["segmentCount"] = Math.Max(0, (points?.Count ?? 0) - 1),
            ["layer"] = GetString(p, "layer")
        };
    }


    private JsonObject ConnectionSymbolPlace(JsonObject p)
    {
        var project = RequireProject(p);
        var page = RequirePage(project, p);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["page"] = page.Name,
            ["symbolName"] = GetString(p, "symbol_name", "symbolName"),
            ["library"] = GetString(p, "library") ?? "SPECIAL",
            ["createdVia"] = "SymbolReference.Create(Page,SymbolVariant) (mock)"
        };
    }

    private JsonObject Renumber(JsonObject p)
    {
        var project = RequireProject(p);
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["scope"] = GetString(p, "scope") ?? "project",
            ["renumberedCount"] = project.Pages.Sum(pg => pg.Functions.Count)
        };
    }

    private JsonObject CheckRun(JsonObject p)
    {
        var project = RequireProject(p);
        var messages = new JsonArray();
        if (project.Pages.Count == 0)
            messages.Add(new JsonObject
            {
                ["severity"] = "warning",
                ["code"] = "MOCK_NO_PAGES",
                ["message"] = "工程没有页（mock 检查）。"
            });
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["scheme"] = GetString(p, "scheme"),
            ["errorCount"] = 0,
            ["warningCount"] = messages.Count,
            ["messages"] = messages
        };
    }


    private JsonObject PageRemove(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = RequireString(p, "page_name", "pageName", "page");
        var page = project.Pages.FirstOrDefault(x =>
            string.Equals(x.Name, pageName, StringComparison.OrdinalIgnoreCase))
            ?? throw new MockError("NOT_FOUND", "页不存在：" + pageName);
        if (project.Pages.Count <= 1)
            throw new MockError("VALIDATION_ERROR", "拒绝删除最后一页。");
        var confirm = GetBool(p, "confirm") ?? false;
        if (confirm) project.Pages.Remove(page);
        return new JsonObject
        {
            ["mock"] = true, ["dryRun"] = !confirm, ["removed"] = confirm,
            ["page"] = new JsonObject { ["name"] = page.Name },
            ["placementCount"] = page.Functions.Count,
            ["warnings"] = Strings(new[] { confirm ? "页已删除（mock）" : "dry-run：未删除（mock）" })
        };
    }

    private (MockPage Page, MockFunction Fn) ResolveMockFunction(JsonObject p)
    {
        var project = RequireProject(p);
        var tag = RequireString(p, "device_tag", "deviceTag", "tag");
        var wanted = tag.TrimStart('-').ToUpperInvariant();
        var cands = project.Pages.SelectMany(pg => pg.Functions.Select(fn => (pg, fn)))
            .Where(x => x.fn.DeviceTag.TrimStart('-').ToUpperInvariant() == wanted).ToList();
        var pageName = GetString(p, "page_name", "pageName", "page");
        if (!string.IsNullOrWhiteSpace(pageName))
            cands = cands.Where(x => string.Equals(x.pg.Name, pageName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (cands.Count == 0) throw new MockError("NOT_FOUND", "找不到功能：" + tag);
        var idx = GetInt(p, "index");
        if (idx is { } i)
        {
            if (i < 0 || i >= cands.Count) throw new MockError("VALIDATION_ERROR", "index 超出候选范围");
            return cands[i];
        }
        if (cands.Count > 1) throw new MockError("VALIDATION_ERROR", "同名多候选，须消歧（mock）");
        return cands[0];
    }

    private JsonObject FunctionRemove(JsonObject p)
    {
        var (page, fn) = ResolveMockFunction(p);
        var confirm = GetBool(p, "confirm") ?? false;
        if (confirm) page.Functions.Remove(fn);
        return new JsonObject
        {
            ["mock"] = true, ["dryRun"] = !confirm, ["removed"] = confirm,
            ["function"] = new JsonObject { ["deviceTag"] = fn.DeviceTag, ["page"] = page.Name },
            ["warnings"] = Strings(new[] { confirm ? "功能已删除（mock）" : "dry-run：未删除（mock）" })
        };
    }

    private JsonObject FunctionMove(JsonObject p)
    {
        var project = RequireProject(p);
        var (page, fn) = ResolveMockFunction(p);
        var before = new JsonObject { ["x"] = fn.X, ["y"] = fn.Y, ["page"] = page.Name };
        if (GetDouble(p, "new_x", "newX") is { } nx) fn.X = nx;
        if (GetDouble(p, "new_y", "newY") is { } ny) fn.Y = ny;
        if (GetDouble(p, "dx") is { } dx) fn.X += dx;
        if (GetDouble(p, "dy") is { } dy) fn.Y += dy;
        var crossPage = false;
        var targetName = GetString(p, "target_page", "targetPage", "to_page");
        if (!string.IsNullOrWhiteSpace(targetName)
            && !string.Equals(targetName, page.Name, StringComparison.OrdinalIgnoreCase))
        {
            var target = FindPage(project, targetName)
                ?? throw new MockError("NOT_FOUND", "目标页不存在：" + targetName);
            page.Functions.Remove(fn); target.Functions.Add(fn);
            page = target; crossPage = true;
        }
        return new JsonObject
        {
            ["mock"] = true, ["before"] = before, ["crossPage"] = crossPage,
            ["after"] = new JsonObject { ["x"] = fn.X, ["y"] = fn.Y, ["page"] = page.Name },
            ["page"] = page.Name, ["warnings"] = Strings(new[] { "已移动（mock）" })
        };
    }

    private JsonObject PageRename(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = RequireString(p, "page_name", "pageName", "page");
        var newName = RequireString(p, "new_page_name", "newPageName", "new_name");
        var page = project.Pages.FirstOrDefault(x =>
            string.Equals(x.Name, pageName, StringComparison.OrdinalIgnoreCase))
            ?? throw new MockError("NOT_FOUND", "页不存在：" + pageName);
        if (project.Pages.Any(x => x != page &&
            string.Equals(x.Name, newName, StringComparison.OrdinalIgnoreCase)))
            throw new MockError("VALIDATION_ERROR", "目标页名已存在：" + newName);
        var old = page.Name; page.Name = newName;
        return new JsonObject
        {
            ["mock"] = true, ["oldPageName"] = old,
            ["page"] = new JsonObject { ["name"] = newName },
            ["warnings"] = Strings(new[] { "已重命名（mock）" })
        };
    }

    private JsonObject ConnectionDesignate(JsonObject p)
    {
        var project = RequireProject(p);
        var fnCount = project.Pages.Sum(pg => pg.Functions.Count);
        return new JsonObject
        {
            ["mock"] = true, ["scheme"] = GetString(p, "scheme") ?? "",
            ["connectionCount"] = fnCount, ["emptyDesignationCount"] = 0,
            ["duplicateDesignationCount"] = 0,
            ["warnings"] = Strings(new[] { "线号编号（mock）" })
        };
    }

    private JsonObject ReportUpdate(JsonObject p)
    {
        var project = RequireProject(p);
        var mode = GetString(p, "mode") ?? "generate";
        var types = (GetString(p, "document_types") ?? "TableOfContents,PartsSumList")
            .Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        var created = new JsonArray();
        foreach (var t in types)
            created.Add(new JsonObject
            {
                ["documentType"] = t,
                ["formFile"] = t == "TableOfContents" ? "F06_001.f06" : "F02_001.f02",
                ["formName"] = t == "TableOfContents" ? "F06_001" : "F02_001"
            });
        var pages = new JsonArray
        {
            new JsonObject { ["name"] = "+EAA/3", ["documentType"] = "TableOfContents" },
            new JsonObject { ["name"] = "+EAA/4", ["documentType"] = "PartsSumList" }
        };
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["mode"] = mode,
            ["documentTypes"] = Strings(types),
            ["createdTemplates"] = created,
            ["reportPagesBefore"] = new JsonArray(),
            ["reportPagesAfter"] = pages,
            ["reportPageCountBefore"] = 0,
            ["reportPageCountAfter"] = 2,
            ["pagesBefore"] = 0,
            ["pagesAfter"] = 2,
            ["updatedReports"] = Strings(new[] { "目录（mock）", "部件汇总（mock）" })
        };
    }

    private JsonObject Export(JsonObject p, string kind)
    {
        var project = RequireProject(p);
        var outputPath = RequireString(p, "output_path", "outputPath");
        long bytes = 0;
        var filesystemWritten = false;
        if (IsLocalPath(outputPath))
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var content = kind == "pdf"
                ? "%PDF-1.4\n% EPLAN MCP mock export (not a real PDF)\n"
                : "device_tag,part_number,page\n" + string.Join("\n",
                    project.Pages.SelectMany(pg => pg.Functions.Select(f =>
                        $"{f.DeviceTag},{f.PartNumber ?? ""},{pg.Name}"))) + "\n";
            File.WriteAllText(outputPath, content, Encoding.UTF8);
            bytes = new FileInfo(outputPath).Length;
            filesystemWritten = true;
        }
        return new JsonObject
        {
            ["mock"] = true,
            ["projectPath"] = project.ProjectPath,
            ["kind"] = kind,
            ["outputPath"] = outputPath,
            ["output_path"] = outputPath,
            ["filesystemWritten"] = filesystemWritten,
            ["bytes"] = bytes
        };
    }

    private JsonObject ActionExecute(JsonObject p)
    {
        var actionName = RequireString(p, "action_name", "actionName");
        var normalized = GetString(p, "action_normalized", "actionNormalized")
                         ?? NormalizeAction(actionName);
        // Mock 侧同样执行白名单（纵深防御，与 Server 允许表一致）。
        string[] allowed = { "export", "print", "check", "renumber",
            "generateconnections", "updatereports", "compressproject", "backupproject" };
        if (new[] { "delete", "remove", "erase", "destroy", "purge" }
            .Any(t => normalized.Contains(t, StringComparison.Ordinal))
            || !allowed.Any(prefix => normalized == prefix
                                      || normalized.StartsWith(prefix, StringComparison.Ordinal)))
            throw new MockError("POLICY_DENIED", $"Action 不在白名单内：{actionName}");
        var projectPath = GetString(p, "project_path", "projectPath");
        if (projectPath is not null)
            RequireProject(p); // 带工程时工程必须存在（mock 状态自洽）
        return new JsonObject
        {
            ["mock"] = true,
            ["actionName"] = actionName,
            ["actionNormalized"] = normalized,
            ["projectPath"] = projectPath,
            ["parameters"] = p["parameters"]?.DeepClone(),
            ["executed"] = true
        };
    }

    // ---------- 状态查找 ----------

    private MockProject RequireProject(JsonObject p)
    {
        var projectPath = RequireString(p, "project_path", "projectPath");
        if (_projects.TryGetValue(ProjectKey(projectPath), out var project))
            return project;
        if (IsLocalPath(projectPath) && Directory.Exists(projectPath))
        {
            // 本机已有工程目录（例如 Server 备份/重启后）：登记为 mock 工程继续联调。
            var name = FileNameOf(projectPath.TrimEnd('\\', '/'));
            if (name.EndsWith(".elk", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            project = new MockProject { Name = name, ProjectPath = projectPath };
            _projects[ProjectKey(projectPath)] = project;
            return project;
        }
        throw new MockError("NOT_FOUND",
            $"工程不存在（mock 状态中未创建，磁盘上也未找到）：{projectPath}。先用 project_create 创建。");
    }

    private static MockPage? FindPage(MockProject project, string pageName) =>
        project.Pages.FirstOrDefault(pg =>
            string.Equals(pg.Name, pageName, StringComparison.OrdinalIgnoreCase));

    private static MockPage RequirePage(MockProject project, JsonObject p)
    {
        var pageName = RequireString(p, "page_name", "pageName");
        return FindPage(project, pageName)
               ?? throw new MockError("NOT_FOUND", $"页不存在：{pageName}。先用 page_create 创建。");
    }

    private static MockFunction RequireFunction(MockPage page, JsonObject p)
    {
        var deviceTag = RequireString(p, "device_tag", "deviceTag");
        return page.Functions.FirstOrDefault(f =>
                   string.Equals(f.DeviceTag, deviceTag, StringComparison.OrdinalIgnoreCase))
               ?? throw new MockError("NOT_FOUND", $"页 {page.Name} 上设备不存在：{deviceTag}。先放置功能。");
    }

    private static string ProjectKey(string projectPath) =>
        projectPath.Trim().Replace('\\', '/').TrimEnd('/').ToLowerInvariant();

    /// <summary>本机可直接访问的路径：POSIX 绝对路径，或 Windows 上的盘符/UNC 路径。</summary>
    private static bool IsLocalPath(string path) =>
        path.StartsWith("/", StringComparison.Ordinal)
        || (OperatingSystem.IsWindows()
            && path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':');

    private static string FileNameOf(string path) =>
        path.Split('\\', '/').LastOrDefault(s => s.Length > 0) ?? path;

    private static string NormalizeAction(string action) =>
        new(action.Where(c => !char.IsWhiteSpace(c) && c is not ('_' or '-'))
            .Select(char.ToLowerInvariant).ToArray());

    // ---------- JSON 形状 ----------

    private static JsonObject SymbolCatalogTool(JsonObject p)
    {
        var entries = new JsonArray
        {
            new JsonObject { ["key"]="breaker_3p", ["symbol"]="FA3", ["library"]="GB_symbol", ["mock"]=true },
            new JsonObject { ["key"]="contactor_main_no", ["symbol"]="SL", ["library"]="GB_symbol", ["mock"]=true },
            new JsonObject { ["key"]="coil", ["symbol"]="K", ["library"]="GB_symbol", ["mock"]=true },
            new JsonObject { ["key"]="pushbutton_no", ["symbol"]="SSD", ["library"]="GB_symbol", ["mock"]=true },
            new JsonObject { ["key"]="pushbutton_nc", ["symbol"]="SOD", ["library"]="GB_symbol", ["mock"]=true },
            new JsonObject { ["key"]="thermal_3p", ["symbol"]="FT3", ["library"]="GB_symbol", ["mock"]=true },
            new JsonObject { ["key"]="motor_3ph", ["symbol"]="M3", ["library"]="GB_symbol", ["mock"]=true }
        };
        return new JsonObject { ["mock"]=true, ["entries"]=entries, ["count"]=entries.Count };
    }

    private JsonObject DrawingValidate(JsonObject p)
    {
        var project = RequireProject(p);
        var issues = new JsonArray();
        var hasPower = project.Pages.SelectMany(pg => pg.Functions)
            .Any(f => f.SymbolName == "BP" || f.SymbolName == "X"
                || f.DeviceTag.Contains("L1"));
        if (!hasPower)
            issues.Add(new JsonObject { ["severity"]="error", ["code"]="NO_POWER_INFEED",
                ["message"]="无进电（mock）" });
        var allFns = project.Pages.SelectMany(pg => pg.Functions).ToList();
        var bound = allFns.Count(f => !string.IsNullOrWhiteSpace(f.PartNumber));
        return new JsonObject { ["mock"]=true, ["projectPath"]=project.ProjectPath,
            ["issueCount"]=issues.Count, ["passed"]=issues.Count==0, ["issues"]=issues,
            ["partBinding"]=new JsonObject { ["mainFunctionCount"]=allFns.Count,
                ["boundCount"]=bound, ["unboundCount"]=allFns.Count-bound } };
    }

    private JsonObject FunctionFind(JsonObject p)
    {
        var project = RequireProject(p);
        var query = GetString(p, "query", "device_tag", "tag");
        var found = new JsonArray();
        var total = 0;
        foreach (var page in project.Pages)
            foreach (var f in page.Functions)
            {
                if (!string.IsNullOrWhiteSpace(query)
                    && (f.DeviceTag + " " + f.SymbolName)
                        .IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                total++;
                found.Add(new JsonObject
                {
                    ["page"] = page.Name,
                    ["identDeviceTag"] = f.DeviceTag,
                    ["symbolName"] = f.SymbolName,
                    ["location"] = new JsonObject { ["x"] = f.X, ["y"] = f.Y },
                    ["hasBoundPart"] = !string.IsNullOrWhiteSpace(f.PartNumber)
                });
            }
        return new JsonObject { ["mock"]=true, ["projectPath"]=project.ProjectPath,
            ["query"]=query, ["totalMatched"]=total, ["count"]=found.Count,
            ["truncated"]=false, ["functions"]=found };
    }

    private JsonObject CircuitStartStop(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = GetString(p, "page_name", "pageName") ?? "+EAA/2";
        var page = FindPage(project, pageName);
        if (page is null)
        {
            page = new MockPage { Name = pageName, Description = "起保停电路（mock）" };
            project.Pages.Add(page);
        }
        if (page.Functions.Count > 0)
            throw new MockError("VALIDATION_ERROR", $"页 {pageName} 已有功能，拒绝叠画（mock）。");
        var parts = new[]
        {
            ("L1","BP"),("L2","BP"),("L3","BP"),("-QF1","FA3"),
            ("-KM1","SL"),("-KM1","SL"),("-KM1","SL"),("-FR1","FT3"),
            ("U","BP"),("V","BP"),("W","BP"),("-M1","M3"),("-PE","ERDE"),
            ("L","BP"),("-SB1","SOD"),("-SB2","SSD"),("-KM1","S"),
            ("-FR1","O"),("-KM1","K"),("N","BP")
        };
        foreach (var (tag, sym) in parts)
            page.Functions.Add(new MockFunction { DeviceTag=tag, SymbolName=sym, Library="GB_symbol" });
        return new JsonObject { ["mock"]=true, ["projectPath"]=project.ProjectPath,
            ["page"]=PageJson(page), ["placedCount"]=parts.Length };
    }

    private JsonObject CircuitForwardReverse(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = GetString(p, "page_name", "pageName") ?? "+EAA/2";
        var page = FindPage(project, pageName);
        if (page is null)
        {
            page = new MockPage { Name = pageName, Description = "正反转电路（mock）" };
            project.Pages.Add(page);
        }
        if (page.Functions.Count > 0)
            throw new MockError("VALIDATION_ERROR", $"页 {pageName} 已有功能，拒绝叠画（mock）。");
        var parts = new[]
        {
            ("L1","BP"),("L2","BP"),("L3","BP"),("-QF1","FA3"),
            ("-KM1","SL"),("-KM1","SL"),("-KM1","SL"),
            ("-KM2","SL"),("-KM2","SL"),("-KM2","SL"),("-FR1","FT3"),
            ("U","BP"),("V","BP"),("W","BP"),("-M1","M3"),("-PE","ERDE"),
            ("L","BP"),("-SB1","SOD"),
            ("-SB2","SSD"),("-KM1","S"),("-SB3","SOD"),("-KM2","O"),("-KM1","K"),
            ("-SB3","SSD"),("-KM2","S"),("-SB2","SOD"),("-KM1","O"),("-KM2","K"),
            ("-FR1","O"),("N","BP")
        };
        foreach (var (tag, sym) in parts)
            page.Functions.Add(new MockFunction { DeviceTag=tag, SymbolName=sym, Library="GB_symbol" });
        return new JsonObject { ["mock"]=true, ["projectPath"]=project.ProjectPath,
            ["page"]=PageJson(page), ["placedCount"]=parts.Length };
    }

    private JsonObject CircuitStarDelta(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = GetString(p, "page_name", "pageName") ?? "+EAA/2";
        var page = FindPage(project, pageName);
        if (page is null)
        {
            page = new MockPage { Name = pageName, Description = "星三角电路（mock）" };
            project.Pages.Add(page);
        }
        if (page.Functions.Count > 0)
            throw new MockError("VALIDATION_ERROR", $"页 {pageName} 已有功能，拒绝叠画（mock）。");
        var parts = new[]
        {
            ("L1","BP"),("L2","BP"),("L3","BP"),("-QF1","FA3"),
            ("-KM1","SL"),("-KM1","SL"),("-KM1","SL"),
            ("-KM2","SL"),("-KM2","SL"),("-KM2","SL"),("-FR1","FT3"),
            ("-M1","M2YD"),("-PE","ERDE"),
            ("-KM3","SL"),("-KM3","SL"),("-KM3","SL"),
            ("L","BP"),("-SB1","SOD"),("-SB2","SSD"),("-KM1","S"),
            ("-KM1","K"),("-KT1","KA2"),
            ("-KT1","OSV"),("-KM2","O"),("-KM3","K"),
            ("-KT1","SOV"),("-KM3","O"),("-KM2","K"),
            ("-FR1","O"),("N","BP")
        };
        foreach (var (tag, sym) in parts)
            page.Functions.Add(new MockFunction { DeviceTag=tag, SymbolName=sym, Library="GB_symbol" });
        return new JsonObject { ["mock"]=true, ["projectPath"]=project.ProjectPath,
            ["page"]=PageJson(page), ["placedCount"]=parts.Length };
    }

    private JsonObject CircuitVfd(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = GetString(p, "page_name", "pageName") ?? "+EAA/2";
        var page = FindPage(project, pageName);
        if (page is null)
        {
            page = new MockPage { Name = pageName, Description = "变频器电路（mock）" };
            project.Pages.Add(page);
        }
        if (page.Functions.Count > 0)
            throw new MockError("VALIDATION_ERROR", $"页 {pageName} 已有功能，拒绝叠画（mock）。");
        var parts = new[]
        {
            ("L1","BP"),("L2","BP"),("L3","BP"),("-QF1","FA3"),
            ("-U1","DCP"),("-U1","DCP"),("-U1","DCP"),("-U1","DC"),
            ("-U1","DCP"),("-U1","DCP"),("-U1","DCP"),
            ("U","BP"),("V","BP"),("W","BP"),("-M1","M3"),("-PE","ERDE"),
            ("L","BP"),("-SB1","SOD"),("-SB2","SSD"),
            ("-U1","DCP"),("","CO"),("-U1","DCP"),("","CO"),("N","BP")
        };
        foreach (var (tag, sym) in parts)
            page.Functions.Add(new MockFunction { DeviceTag=tag, SymbolName=sym,
                Library = sym is "DC" or "DCP" or "BP" ? "SPECIAL" : "GB_symbol" });
        return new JsonObject { ["mock"]=true, ["projectPath"]=project.ProjectPath,
            ["page"]=PageJson(page), ["placedCount"]=parts.Length };
    }

    private JsonObject CircuitPlcIo(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = GetString(p, "page_name", "pageName") ?? "+EAA/2";
        var page = FindPage(project, pageName);
        if (page is null)
        {
            page = new MockPage { Name = pageName, Description = "PLC IO 电路（mock）" };
            project.Pages.Add(page);
        }
        if (page.Functions.Count > 0)
            throw new MockError("VALIDATION_ERROR", $"页 {pageName} 已有功能，拒绝叠画（mock）。");
        var parts = new[]
        {
            ("P24","BP"),("P24","BP"),
            ("","TOUR"),("-SB1","SSD"),("-A1","PLCCPP"),
            ("","TOUR"),("-SB2","SSD"),("-A1","PLCCPP"),
            ("","TOUR"),("-SQ1","SSM"),("-A1","PLCCPP"),
            ("","TOUR"),("-SQ2","SSM"),("-A1","PLCCPP"),
            ("-A1","PLCCPP"),("P24","BP"),("-A1","PLCCPP"),("M","BP"),
            ("-A1","PLCC"),("M","BP"),("M","BP"),
            ("-A1","PLCCPP"),("-H1","H"),("","TOUL"),
            ("-A1","PLCCPP"),("-H2","H"),("","TOUL"),
            ("-A1","PLCCPP"),("-KM1","K"),("","TOUL"),
            ("-A1","PLCCPP"),("-KM2","K"),("","TOUL")
        };
        foreach (var (tag, sym) in parts)
            page.Functions.Add(new MockFunction { DeviceTag=tag, SymbolName=sym,
                Library = sym is "PLCC" or "PLCCPP" or "BP" or "TOUR" or "TOUL" ? "SPECIAL" : "GB_symbol" });
        return new JsonObject { ["mock"]=true, ["projectPath"]=project.ProjectPath,
            ["page"]=PageJson(page), ["placedCount"]=parts.Length };
    }


    private JsonObject CircuitPower(JsonObject p)
    {
        var project = RequireProject(p);
        var pageName = GetString(p, "page_name", "pageName") ?? "+EAA/2";
        var page = FindPage(project, pageName);
        if (page is null)
        {
            page = new MockPage { Name = pageName, Description = "24V 开关电源电路（mock）" };
            project.Pages.Add(page);
        }
        if (page.Functions.Count > 0)
            throw new MockError("VALIDATION_ERROR", $"页 {pageName} 已有功能，拒绝叠画（mock）。");
        var parts = new[]
        {
            ("L","BP"),("N","BP"),("PE","BP"),("-QF1","FA2"),
            ("-G1","DCP"),("-G1","DCP"),("-G1","DCP"),("-G1","DC"),
            ("-G1","DCP"),("-G1","DCP"),("-G1","DCP"),
            ("-QF2","FA1"),("P24","BP"),("M","BP"),("PE","BP"),("-PE","ERDE")
        };
        foreach (var (tag, sym) in parts)
            page.Functions.Add(new MockFunction { DeviceTag=tag, SymbolName=sym,
                Library = sym is "DC" or "DCP" or "BP" ? "SPECIAL" : "GB_symbol" });
        return new JsonObject { ["mock"]=true, ["projectPath"]=project.ProjectPath,
            ["page"]=PageJson(page), ["placedCount"]=parts.Length };
    }

    private static JsonObject PageJson(MockPage page) => new()
    {
        ["name"] = page.Name,
        ["description"] = page.Description,
        ["documentType"] = page.DocumentType,
        ["functionCount"] = page.Functions.Count,
        ["mock"] = true
    };

    private static JsonObject FunctionJson(MockFunction function) => new()
    {
        ["deviceTag"] = function.DeviceTag,
        ["symbolName"] = function.SymbolName,
        ["library"] = function.Library,
        ["x"] = function.X,
        ["y"] = function.Y,
        ["partNumber"] = function.PartNumber,
        ["properties"] = function.Properties.DeepClone(),
        ["mock"] = true
    };

    private static JsonArray Strings(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return arr;
    }

    private static string Result(JsonNode? id, JsonObject result) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result
    }.ToJsonString();

    private static string Error(JsonNode? id, string code, string message, bool retryable)
    {
        var numeric = code switch
        {
            "NOT_IMPLEMENTED" => -32601,
            "VALIDATION_ERROR" => -32602,
            _ => -32000
        };
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = numeric,
                ["message"] = message,
                ["data"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = message,
                    ["retryable"] = retryable,
                    ["outcomeUnknown"] = false,
                    ["details"] = new JsonObject { ["mock"] = true }
                }
            }
        }.ToJsonString();
    }

    // ---------- params 读取（snake_case 与 camelCase 都认） ----------

    private static string? GetString(JsonObject p, params string[] keys)
    {
        foreach (var key in keys)
            if (p[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0)
                return s;
        return null;
    }

    private static string RequireString(JsonObject p, params string[] keys) =>
        GetString(p, keys)
        ?? throw new MockError("VALIDATION_ERROR", $"缺少必填参数：{keys[0]}。");

    private static long? GetLong(JsonObject p, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (p[key] is not JsonValue v) continue;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (long)d;
        }
        return null;
    }

    private static double? GetDouble(JsonObject p, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (p[key] is not JsonValue v) continue;
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
        }
        return null;
    }

    private static bool? GetBool(JsonObject p, params string[] keys)
    {
        foreach (var key in keys)
            if (p[key] is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    private static int? GetInt(JsonObject p, params string[] keys) =>
        GetLong(p, keys) is { } l ? (int)l : null;

    private static JsonObject? GetObjectParam(JsonObject p, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (p[key] is JsonObject obj) return obj;
            if (p[key] is JsonValue v && v.TryGetValue<string>(out var s)
                && JsonNode.Parse(s) is JsonObject parsed)
                return parsed;
        }
        return null;
    }
}
