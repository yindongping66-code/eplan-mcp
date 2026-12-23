using System;
using Newtonsoft.Json.Linq;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 方法分发。handshake/capabilities/macro_search 不要求 EPLAN Init 成功；
    /// 其余业务方法经 EplanSession 懒初始化。每个方法调用前先过 Policy
    /// （只读/删除硬拒绝），路径校验在各 handler 内再做一遍。
    /// 本类不直接引用 EPLAN 类型，handler 调用在独立方法中，
    /// 保证 handshake 不触发 EPLAN 程序集加载。
    /// </summary>
    public sealed class WorkerHost
    {
        public const string Product = "eplan-mcp";
        public const string Version = "0.7.0";
        public const int ProtocolVersion = 1;

        /// <summary>业务方法清单（共 40 个；worker_restart 为 Server 侧工具不转发）。</summary>
        public static readonly string[] MethodNames =
        {
            "capabilities",
            "project_create", "project_open_info", "project_list_pages",
            "page_create",
            "macro_search", "macro_insert_window", "macro_insert_page",
            "placeholder_set",
            "symbol_search", "function_place", "function_set_properties",
            "part_assign", "part_search", "part_create", "part_import",
            "terminal_create", "plc_box_create", "cable_create",
            "connection_generate", "connection_line_place", "connection_symbol_place", "renumber", "check_run",
            "report_update",
            "export_pdf", "export_bom",
            "action_execute",
            "symbol_catalog", "drawing_validate", "circuit_start_stop",
            "circuit_forward_reverse", "circuit_star_delta", "circuit_vfd", "circuit_plc_io", "circuit_power", "function_find",
            "page_remove", "function_remove", "function_move",
            "page_rename", "connection_designate"
        };

        private readonly Policy _policy;
        private readonly EplanSession _session;

        public WorkerHost(Policy policy)
        {
            _policy = policy;
            _session = new EplanSession();
        }

        public Policy Policy { get { return _policy; } }

        public JObject Handshake()
        {
            var tools = new JArray();
            foreach (var m in MethodNames) tools.Add(m);
            var eplanVersion = _session.VersionIfInitialized()
                               ?? EplanPaths.DllVersionHint();
            return new JObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["mode"] = "real",
                ["mock"] = false,
                ["product"] = Product,
                ["version"] = Version,
                ["eplanVersion"] = eplanVersion,
                ["tools"] = tools,
                ["policy"] = _policy.ToJson()
            };
        }

        public void Shutdown()
        {
            _session.Shutdown();
        }

        /// <summary>分发一次业务调用。未知方法抛 NOT_IMPLEMENTED/VALIDATION。</summary>
        public JObject Dispatch(string method, JObject paramsObj)
        {
            var p = new Params(paramsObj);
            // 删除类硬拒绝 + 只读检查（capabilities 等只读方法放行）。
            _policy.CheckWritable(method);
            switch (method)
            {
                case "capabilities": return Capabilities(p);
                case "macro_search": return MacroHandlers.MacroSearch(_policy, p);
                case "project_create": return ProjectHandlers.ProjectCreate(_session, _policy, p);
                case "project_open_info": return ProjectHandlers.ProjectOpenInfo(_session, _policy, p);
                case "project_list_pages": return ProjectHandlers.ProjectListPages(_session, _policy, p);
                case "page_create": return ProjectHandlers.PageCreate(_session, _policy, p);
                case "macro_insert_window": return MacroHandlers.MacroInsertWindow(_session, _policy, p);
                case "macro_insert_page": return MacroHandlers.MacroInsertPage(_session, _policy, p);
                case "placeholder_set": return MacroHandlers.PlaceholderSet(_session, _policy, p);
                case "symbol_search": return FunctionHandlers.SymbolSearch(_session, _policy, p);
                case "function_place": return FunctionHandlers.FunctionPlace(_session, _policy, p);
                case "function_set_properties": return FunctionHandlers.FunctionSetProperties(_session, _policy, p);
                case "part_assign": return FunctionHandlers.PartAssign(_session, _policy, p);
                case "part_search": return PartsHandlers.PartSearch(_session, _policy, p);
                case "part_create": return PartsHandlers.PartCreate(_session, _policy, p);
                case "part_import": return PartsHandlers.PartImport(_session, _policy, p);
                case "terminal_create": return SpecialHandlers.TerminalCreate(_session, _policy, p);
                case "plc_box_create": return SpecialHandlers.PlcBoxCreate(_session, _policy, p);
                case "cable_create": return SpecialHandlers.CableCreate(_session, _policy, p);
                case "connection_generate": return GenerateHandlers.ConnectionGenerate(_session, _policy, p);
                case "connection_line_place": return GenerateHandlers.ConnectionLinePlace(_session, _policy, p);
                case "connection_symbol_place": return GenerateHandlers.ConnectionSymbolPlace(_session, _policy, p);
                case "renumber": return GenerateHandlers.Renumber(_session, _policy, p);
                case "check_run": return GenerateHandlers.CheckRun(_session, _policy, p);
                case "report_update": return GenerateHandlers.ReportUpdate(_session, _policy, p);
                case "export_pdf": return GenerateHandlers.ExportPdf(_session, _policy, p);
                case "export_bom": return GenerateHandlers.ExportBom(_session, _policy, p);
                case "action_execute": return GenerateHandlers.ActionExecute(_session, _policy, p);
                case "symbol_catalog": return ValidateHandlers.SymbolCatalogTool(p);
                case "drawing_validate": return ValidateHandlers.DrawingValidate(_session, _policy, p);
                case "circuit_start_stop": return ValidateHandlers.CircuitStartStop(_session, _policy, p);
                case "circuit_forward_reverse": return ValidateHandlers.CircuitForwardReverse(_session, _policy, p);
                case "circuit_star_delta": return ValidateHandlers.CircuitStarDelta(_session, _policy, p);
                case "circuit_vfd": return ValidateHandlers.CircuitVfd(_session, _policy, p);
                case "circuit_plc_io": return ValidateHandlers.CircuitPlcIo(_session, _policy, p);
                case "circuit_power": return ValidateHandlers.CircuitPower(_session, _policy, p);
                case "function_find": return FunctionHandlers.FunctionFind(_session, _policy, p);
                case "page_remove": return EditHandlers.PageRemove(_session, _policy, p);
                case "function_remove": return EditHandlers.FunctionRemove(_session, _policy, p);
                case "function_move": return EditHandlers.FunctionMove(_session, _policy, p);
                case "page_rename": return EditHandlers.PageRename(_session, _policy, p);
                case "connection_designate": return EditHandlers.ConnectionDesignate(_session, _policy, p);
                default:
                    throw WorkerException.NotImplemented(
                        "未知方法：" + method + "。可用方法见 handshake.tools。",
                        new JObject { ["method"] = method });
            }
        }

        /// <summary>
        /// capabilities：安装探测 + Init 状态。默认尝试 Init
        /// （skip_init=true 或 probe_init=false 时跳过）；
        /// Init 失败也返回部分信息并报告失败原因，不抛错。
        /// </summary>
        private JObject Capabilities(Params p)
        {
            var warnings = new JArray();
            var skipInit = p.GetBool(false, "skip_init", "skipInit")
                           || !p.GetBool(true, "probe_init", "probeInit");

            string initError = null;
            if (!skipInit && !_session.Initialized)
            {
                try
                {
                    _session.EnsureInit();
                }
                catch (WorkerException ex)
                {
                    initError = ex.Message;
                }
                catch (Exception ex)
                {
                    initError = ex.Message;
                }
            }
            else if (_session.InitError != null)
            {
                initError = _session.InitError;
            }

            var tools = new JArray();
            foreach (var m in MethodNames)
            {
                tools.Add(new JObject
                {
                    ["method"] = m,
                    ["readOnly"] = _policy.IsReadOnlyMethod(m)
                });
            }

            var r = ResultUtil.NewResult(warnings);
            r["product"] = Product;
            r["version"] = Version;
            r["mode"] = "real";
            r["mock"] = false;
            r["protocolVersion"] = ProtocolVersion;
            r["policy"] = _policy.ToJson();
            r["install"] = EplanPaths.ProbeInstall();
            r["init"] = new JObject
            {
                ["attempted"] = _session.InitAttempted,
                ["initialized"] = _session.Initialized,
                ["exited"] = _session.Exited,
                ["skipped"] = skipInit && !_session.Initialized,
                ["error"] = initError
            };
            var appInfo = _session.AppInfoJson();
            r["eplan"] = appInfo;
            r["eplanVersion"] = _session.VersionIfInitialized()
                                ?? EplanPaths.DllVersionHint();
            // 授权模块清单：AFu License.GetLicenseModules 官方 API
            // （2022 DLL 签名实测，推翻此前"无枚举 API"结论）。
            r["licenseModules"] = LicenseModulesJson(warnings);
            r["licenseModulesGap"] = null;
            if (_session.Initialized)
                r["licenseNote"] = "EPLAN Init 成功，API 授权可用"
                    + "（Variant/License 见 eplan 字段）。";
            else if (skipInit)
                ResultUtil.Warn(warnings,
                    "已跳过 Init 探测（skip_init），授权状态未知。");
            else
                ResultUtil.Warn(warnings,
                    "EPLAN Init 未成功，业务方法将返回 EPLAN_UNAVAILABLE；"
                    + "原因见 init.error。");
            r["tools"] = tools;
            r["knownGaps"] = new JArray
            {
                "部件未绑定真实部件号时 BOM 不可采购（需用户部件库）",
                "只真机验证 EPLAN 2022.0.3 + GB_symbol/SPECIAL，其他版本未验证",
                "page_create 非 Circuit 页面类型枚举已查证但未真机建页验证",
                "页宏覆盖 bool 语义未完全查证",
                "SL3 三极一体主触点未放置验证",
                "renumber scheme 为空是否等同默认方案官方未明文",
                "报表已有页沿用既有 form，换 form 须先删报表页；部件未绑定时部件汇总为空"
            };
            return r;
        }

        /// <summary>已授权模块名清单（License.GetLicenseModules，只回可用项）。</summary>
        private JArray LicenseModulesJson(JArray warnings)
        {
            var arr = new JArray();
            if (!_session.Initialized) return arr;
            try
            {
                var licenseType = ReflectUtil.FindTypeByName("License", "AFu");
                if (licenseType == null)
                {
                    ResultUtil.Warn(warnings, "License 类型反射未找到，授权模块未枚举。");
                    return arr;
                }
                var license = System.Activator.CreateInstance(licenseType);
                var dictType = typeof(System.Collections.Generic.Dictionary<,>)
                    .MakeGenericType(
                        ReflectUtil.FindTypeByName("LicenseOptions", "AFu"),
                        typeof(bool));
                var dict = System.Activator.CreateInstance(dictType);
                var method = licenseType.GetMethod("GetLicenseModules");
                var args = new object[] { dict };
                method.Invoke(license, args);
                var filled = (System.Collections.IDictionary)args[0];
                foreach (System.Collections.DictionaryEntry entry in filled)
                {
                    if (entry.Value is bool && (bool)entry.Value)
                        arr.Add(entry.Key.ToString());
                }
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is System.Reflection.TargetInvocationException
                       && inner.InnerException != null)
                    inner = inner.InnerException;
                ResultUtil.Warn(warnings, "枚举授权模块失败：" + inner.Message);
            }
            return arr;
        }
    }
}
