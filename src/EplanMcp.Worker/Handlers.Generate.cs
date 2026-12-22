using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.DataModel.Graphics;
using Eplan.EplApi.HEServices;
using Eplan.EplApi.ApplicationFramework;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 生成/编号/检查/报表/导出/Action：
    /// connection_generate / renumber / check_run / report_update /
    /// export_pdf / export_bom / action_execute。
    /// 未查证签名（Renumber 枚举、Export 颜色枚举、PartsService、
    /// CommandLineInterpreter.Execute 返回值）一律反射调用。
    /// </summary>
    public static class GenerateHandlers
    {
        // ---------- connection_generate ----------

        public static JObject ConnectionGenerate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var rebuildAll = p.GetBool(true, "rebuild_all", "rebuildAll", "all");
            return session.WithProject(linkPath, project =>
            {
                // Generate().Connections(project, bool=全部重建)
                new Generate().Connections(project, rebuildAll);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["rebuildAll"] = rebuildAll;
                r["project"] = EplanHelpers.ProjectInfoJson(project);
                return r;
            }, "connection_generate");
        }


        // ---------- connection_line_place ----------

        /// <summary>
        /// 在页上画连接线折线段（Graphics.Line 逐段 Create）。
        /// points_json: [[x,y],...] 至少 2 点；或 x1/y1/x2/y2 单段。
        /// layer 可选：图层名（自动连接线图层由工程图层表决定，
        /// 不传用默认图层并在结果里列出工程图层名供核对）。
        /// 逻辑连接仍需端点与连接点对齐 + connection_generate。
        /// </summary>
        public static JObject ConnectionLinePlace(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var layerName = p.GetString("layer", "layer_name", "layerName");
            var points = new List<PointD>();
            var rawPoints = p.Raw["points"] as JArray;
            if (rawPoints != null)
            {
                foreach (var item in rawPoints)
                {
                    var arr = item as JArray;
                    if (arr == null || arr.Count < 2)
                        throw WorkerException.Validation(
                            "points 每项须为 [x, y]。", new JObject { ["field"] = "points" });
                    points.Add(new PointD(arr[0].Value<double>(), arr[1].Value<double>()));
                }
            }
            else if (p.Has("x1") && p.Has("y1") && p.Has("x2") && p.Has("y2"))
            {
                points.Add(new PointD(p.GetDouble(0, "x1"), p.GetDouble(0, "y1")));
                points.Add(new PointD(p.GetDouble(0, "x2"), p.GetDouble(0, "y2")));
            }
            if (points.Count < 2)
                throw WorkerException.Validation(
                    "需 points（至少 2 点）或 x1/y1/x2/y2。",
                    new JObject { ["field"] = "points" });

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                GraphicalLayer layer = null;
                var layerNames = new JArray();
                try
                {
                    var table = project.LayerTable;
                    foreach (var l in table.Layers)
                    {
                        layerNames.Add(l.Name);
                        if (!string.IsNullOrWhiteSpace(layerName)
                            && string.Equals(l.Name, layerName.Trim(),
                                StringComparison.OrdinalIgnoreCase))
                            layer = l;
                    }
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "枚举工程图层失败：" + ex.Message);
                }
                if (!string.IsNullOrWhiteSpace(layerName) && layer == null)
                    ResultUtil.Warn(warnings,
                        "图层 " + layerName + " 在工程图层表中不存在，用默认图层。");

                var segments = new JArray();
                for (var i = 0; i + 1 < points.Count; i++)
                {
                    var line = new Line();
                    line.Create(page, points[i], points[i + 1]);
                    if (layer != null)
                    {
                        try { line.Layer = layer; }
                        catch (Exception ex)
                        {
                            ResultUtil.Warn(warnings, "设置线图层失败：" + ex.Message);
                        }
                    }
                    segments.Add(new JObject
                    {
                        ["x1"] = points[i].X, ["y1"] = points[i].Y,
                        ["x2"] = points[i + 1].X, ["y2"] = points[i + 1].Y
                    });
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["segmentCount"] = segments.Count;
                r["segments"] = segments;
                r["layer"] = layerName;
                r["projectLayers"] = layerNames;
                ResultUtil.Warn(warnings,
                    "连接线为图形线段：逻辑连接需端点与元件连接点水平/垂直对齐，"
                    + "且图层应为工程的自动连接线图层；画后请跑 connection_generate 并核对。");
                return r;
            }, "connection_line_place");
        }

        // ---------- report_update ----------

        public static JObject ReportUpdate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            return session.WithProject(linkPath, project =>
            {
                var pagesBefore = (project.Pages ?? new Page[0]).Length;
                new Reports().GenerateProject(project);
                var pagesAfter = (project.Pages ?? new Page[0]).Length;
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["pagesBefore"] = pagesBefore;
                r["pagesAfter"] = pagesAfter;
                ResultUtil.Warn(warnings,
                    "报表按工程现有报表模板生成；未配置报表模板时可能无新页产生。");
                return r;
            }, "report_update");
        }

        // ---------- check_run ----------

        public static JObject CheckRun(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var scheme = p.GetString("scheme", "scheme_name", "schemeName", "check_scheme");
            return session.WithProject(linkPath, project =>
            {
                var check = new Check();
                object ret;
                try
                {
                    // VerifyProject(project) 或 (project, scheme)：反射选重载。
                    if (!string.IsNullOrWhiteSpace(scheme))
                        ret = ReflectUtil.Invoke(check, "VerifyProject", project, scheme.Trim());
                    else
                        ret = ReflectUtil.Invoke(check, "VerifyProject", project);
                }
                catch (MissingMethodException)
                {
                    throw WorkerException.NotImplemented(
                        "Check.VerifyProject 重载反射未找到（签名未查证），check_run 暂不可用。",
                        new JObject { ["gap"] = "VerifyProject overload not found" });
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["scheme"] = scheme;
                r["verifyReturn"] = ret == null ? null : ret.ToString();
                ResultUtil.Warn(warnings,
                    "检查消息写入 EPLAN 消息管理，v0.1 未回读消息清单（回读 API 未查证）；"
                    + "请在 EPLAN 中查看检查结果。");
                return r;
            }, "check_run");
        }

        // ---------- renumber ----------

        public static JObject Renumber(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var scope = (p.GetString("scope") ?? "devices").Trim().ToLowerInvariant();
            if (scope != "devices" && scope != "pages" && scope != "terminals")
                throw WorkerException.Validation(
                    "scope 必须是 devices / pages / terminals：" + scope,
                    new JObject { ["field"] = "scope" });

            return session.WithProject(linkPath, project =>
            {
                var renumberType = typeof(Generate).Assembly.GetType(
                    "Eplan.EplApi.HEServices.Renumber")
                    ?? ReflectUtil.FindTypeByName("Renumber", "HEServices");
                if (renumberType == null)
                    throw WorkerException.NotImplemented(
                        "反射找不到 Renumber 类型，renumber 暂不可用；"
                        + "可用 action_execute 的 renumber Action 代替（离线可用性待实机验证）。",
                        new JObject { ["gap"] = "Renumber type not found" });
                var renumber = Activator.CreateInstance(renumberType);

                if (scope == "devices")
                    return RenumberDevices(project, renumberType, renumber, linkPath, warnings);
                if (scope == "pages")
                    return RenumberPages(project, renumberType, renumber, linkPath, warnings);
                return RenumberTerminals(project, renumberType, renumber, linkPath, warnings);
            }, "renumber");
        }

        private static JObject RenumberDevices(
            Project project, Type renumberType, object renumber,
            string linkPath, JArray warnings)
        {
            var functions = new List<Function>();
            foreach (var page in project.Pages ?? new Page[0])
            {
                try
                {
                    var fns = page.Functions;
                    if (fns != null) functions.AddRange(fns);
                }
                catch { /* 单页读取失败跳过 */ }
            }
            if (functions.Count == 0)
                throw WorkerException.NotFound(
                    "工程中没有功能可重编号。",
                    new JObject { ["projectPath"] = linkPath });

            // DeviceTags(Function[], Int32, String, Int32, Int32)：
            // 枚举 int 含义未查证。反射找方法并按参数类型填：
            // 枚举参数取 Renumber.Enums.DeviceTags 第一个值（或参数枚举的第一个值），
            // 字符串传 ""，整数传 0，全部在 warnings 注明。
            var method = FindMethod(renumberType, "DeviceTags", 5, typeof(Function[]));
            if (method == null)
                throw WorkerException.NotImplemented(
                    "Renumber.DeviceTags(5 参) 反射未找到，devices 重编号暂不可用；"
                    + "可用 action_execute 的 renumber Action 代替。",
                    new JObject { ["gap"] = "DeviceTags method not found" });
            var args = BuildRenumberArgs(method, functions.ToArray(), warnings);
            InvokeRenumber(renumber, method, args, "Renumber.DeviceTags");
            var r = ResultUtil.NewResult(warnings);
            r["projectPath"] = linkPath;
            r["scope"] = "devices";
            r["functionCount"] = functions.Count;
            ResultUtil.Warn(warnings,
                "DeviceTags 枚举/整数参数含义未查证：枚举取第一个值、字符串传空、整数传 0，"
                + "重编号规则（起始值/步长/保留手动标识等）请实机核对。");
            return r;
        }

        private static JObject RenumberPages(
            Project project, Type renumberType, object renumber,
            string linkPath, JArray warnings)
        {
            // Renumber.Pages 签名集合类型未查证：反射找方法，
            // 参数形态能明确匹配（页数组/集合在首参）才调用，否则 NOT_IMPLEMENTED。
            MethodInfo method = null;
            foreach (var m in renumberType.GetMethods(
                BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name == "Pages") { method = m; break; }
            }
            if (method == null)
                throw WorkerException.NotImplemented(
                    "Renumber.Pages 方法反射未找到，pages 重编号暂不可用；"
                    + "可用 action_execute 的 renumber Action 代替。",
                    new JObject { ["gap"] = "Renumber.Pages not found" });
            var pages = project.Pages ?? new Page[0];
            var ps = method.GetParameters();
            if (ps.Length == 0 || !ps[0].ParameterType.IsInstanceOfType(pages))
                throw WorkerException.NotImplemented(
                    "Renumber.Pages 签名未查证且首参不是 Page[]（实际："
                    + DescribeSignature(method) + "），pages 重编号暂不可用，"
                    + "不猜测调用。可用 action_execute 的 renumber Action 代替。",
                    new JObject
                    {
                        ["gap"] = "Renumber.Pages signature unverified",
                        ["signature"] = DescribeSignature(method)
                    });
            var args = BuildRenumberArgs(method, pages, warnings);
            InvokeRenumber(renumber, method, args, "Renumber.Pages");
            var r = ResultUtil.NewResult(warnings);
            r["projectPath"] = linkPath;
            r["scope"] = "pages";
            r["pageCount"] = pages.Length;
            ResultUtil.Warn(warnings,
                "Renumber.Pages 其余参数含义未查证，按枚举首值/空串/0 填充，请实机核对。");
            return r;
        }

        private static JObject RenumberTerminals(
            Project project, Type renumberType, object renumber,
            string linkPath, JArray warnings)
        {
            MethodInfo method = null;
            foreach (var m in renumberType.GetMethods(
                BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name.IndexOf("Terminal", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    method = m;
                    break;
                }
            }
            if (method == null)
                throw WorkerException.NotImplemented(
                    "Renumber 中未找到端子相关方法（反射），terminals 重编号暂不可用；"
                    + "可用 action_execute 的 renumber Action 代替。",
                    new JObject { ["gap"] = "Renumber terminals method not found" });
            throw WorkerException.NotImplemented(
                "找到疑似端子重编号方法 " + DescribeSignature(method)
                + "，但参数语义未查证，v0.1 不猜测调用；"
                + "可用 action_execute 的 renumber Action 代替。",
                new JObject
                {
                    ["gap"] = "Renumber terminals signature unverified",
                    ["signature"] = DescribeSignature(method)
                });
        }

        private static MethodInfo FindMethod(Type type, string name, int argCount,
            Type firstArgType = null)
        {
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != name) continue;
                var ps = m.GetParameters();
                if (ps.Length != argCount) continue;
                // (String,...)/(Project,...) 双重载必须按首参类型区分，
                // 否则会把 Project 传给 String 参数（真机 export_pdf 已踩中）。
                if (firstArgType != null && ps.Length > 0
                    && !ps[0].ParameterType.IsAssignableFrom(firstArgType))
                    continue;
                return m;
            }
            return null;
        }

        private static string DescribeSignature(MethodInfo m)
        {
            var parts = new List<string>();
            foreach (var ps in m.GetParameters())
                parts.Add(ps.ParameterType.Name + " " + ps.Name);
            return m.DeclaringType.Name + "." + m.Name
                + "(" + string.Join(", ", parts.ToArray()) + ")";
        }

        /// <summary>按参数类型填重编号参数：首参给集合，其余枚举首值/空串/0/false。</summary>
        private static object[] BuildRenumberArgs(
            MethodInfo method, object firstArg, JArray warnings)
        {
            var ps = method.GetParameters();
            var args = new object[ps.Length];
            for (var i = 0; i < ps.Length; i++)
            {
                var t = ps[i].ParameterType;
                if (i == 0) { args[i] = firstArg; continue; }
                if (t.IsEnum)
                {
                    var values = Enum.GetValues(t);
                    args[i] = values.Length > 0 ? values.GetValue(0) : Activator.CreateInstance(t);
                    ResultUtil.Warn(warnings,
                        "参数 " + ps[i].Name + "（" + t.Name + "）取枚举第一个值 "
                        + args[i] + "（含义未查证）。");
                }
                else if (t == typeof(string)) args[i] = "";
                else if (t == typeof(bool)) args[i] = false;
                else if (t.IsValueType) args[i] = Activator.CreateInstance(t);
                else args[i] = null;
            }
            return args;
        }

        private static void InvokeRenumber(
            object renumber, MethodInfo method, object[] args, string context)
        {
            try
            {
                method.Invoke(renumber, args);
            }
            catch (TargetInvocationException ex)
            {
                throw WorkerException.Wrap(ex, context, outcomeUnknown: true);
            }
        }

        // ---------- export_pdf ----------

        public static JObject ExportPdf(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var outputRaw = p.RequireString("output_path",
                "output_path", "outputPath", "output", "file_path", "filePath");
            var outputPath = policy.CheckPath(outputRaw, "output_path");
            if (!outputPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                throw WorkerException.Validation(
                    "output_path 应为 .pdf 文件：" + outputPath,
                    new JObject { ["field"] = "output_path" });
            var schema = p.GetString("schema", "scheme", "scheme_name") ?? "";
            var language = p.GetString("language", "lang") ?? "zh_CN";

            Policy.EnsureDirectory(Path.GetDirectoryName(outputPath));
            return session.WithProject(linkPath, project =>
            {
                // 强类型调用（签名已用真实 DLL 核对）：PdfProject 有
                // (String,...)/(Project,...) 双重载，反射按参数个数选
                // 会选错，真机已报 Project 无法转 String。
                var export = new Export();
                try
                {
                    export.PdfProject(project, schema, outputPath,
                        Export.DegreeOfColor.Color, false, language, false);
                }
                catch (Exception ex)
                {
                    throw WorkerException.Wrap(ex, "Export.PdfProject", outcomeUnknown: true);
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["outputPath"] = outputPath;
                r["schema"] = schema;
                r["language"] = language;
                AddOutputFileInfo(r, outputPath, warnings);
                return r;
            }, "export_pdf");
        }


        private static void AddOutputFileInfo(JObject r, string outputPath, JArray warnings)
        {
            if (File.Exists(outputPath))
            {
                r["outputExists"] = true;
                r["outputSizeBytes"] = new FileInfo(outputPath).Length;
            }
            else
            {
                r["outputExists"] = false;
                r["outputSizeBytes"] = 0;
                ResultUtil.Warn(warnings,
                    "导出调用已返回但输出文件不存在：" + outputPath
                    + "，请核对导出方案/语言设置。");
            }
        }

        // ---------- export_bom ----------

        public static JObject ExportBom(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var outputRaw = p.RequireString("output_path",
                "output_path", "outputPath", "output", "file_path", "filePath");
            var outputPath = policy.CheckPath(outputRaw, "output_path");
            Policy.EnsureDirectory(Path.GetDirectoryName(outputPath));

            return session.WithProject(linkPath, project =>
            {
                // 首选 HEServices.PartsService.ExportPartsList(Project,String,String)，
                // 参数语义未查证：反射试 (project, outputPath, "")。
                string partsError = null;
                var partsType = typeof(Generate).Assembly.GetType(
                    "Eplan.EplApi.HEServices.PartsService")
                    ?? ReflectUtil.FindTypeByName("PartsService", "HEServices");
                if (partsType != null)
                {
                    var method = FindMethod(partsType, "ExportPartsList", 3, typeof(Project));
                    if (method != null)
                    {
                        try
                        {
                            var instance = Activator.CreateInstance(partsType);
                            method.Invoke(instance,
                                new object[] { project, outputPath, "" });
                        }
                        catch (Exception ex)
                        {
                            var inner = ex;
                            while (inner is TargetInvocationException
                                   && inner.InnerException != null)
                                inner = inner.InnerException;
                            partsError = inner.Message;
                        }
                    }
                    else
                    {
                        partsError = "ExportPartsList(3 参) 反射未找到";
                    }
                }
                else
                {
                    partsError = "PartsService 类型反射未找到";
                }

                if (partsError == null && File.Exists(outputPath))
                {
                    var r = ResultUtil.NewResult(warnings);
                    r["projectPath"] = linkPath;
                    r["outputPath"] = outputPath;
                    r["method"] = "PartsService.ExportPartsList";
                    AddOutputFileInfo(r, outputPath, warnings);
                    ResultUtil.Warn(warnings,
                        "ExportPartsList 参数语义未查证（传 project/outputPath/空串），"
                        + "导出格式/内容请实机核对。");
                    return r;
                }

                // Fallback：Action partslist（参数名未查证，如实注明）。
                ResultUtil.Warn(warnings,
                    "PartsService 路径未成功（" + (partsError ?? "输出文件未生成")
                    + "），fallback 到 Action partslist（参数名未查证）。");
                string actionError = null;
                try
                {
                    var command = "partslist /PROJECTNAME:" + QuoteActionValue(linkPath)
                        + " /OUTPUTFILE:" + QuoteActionValue(outputPath);
                    ExecuteActionCommand(command, warnings);
                }
                catch (Exception ex)
                {
                    actionError = ex.Message;
                }
                if (File.Exists(outputPath))
                {
                    var r = ResultUtil.NewResult(warnings);
                    r["projectPath"] = linkPath;
                    r["outputPath"] = outputPath;
                    r["method"] = "Action partslist (fallback)";
                    AddOutputFileInfo(r, outputPath, warnings);
                    return r;
                }
                throw WorkerException.NotImplemented(
                    "export_bom 两条路径均未生成输出文件：PartsService（"
                    + (partsError ?? "无输出") + "）；Action partslist（"
                    + (actionError ?? "无输出") + "）。参数语义未查证，需实机确认后补齐。",
                    new JObject
                    {
                        ["gap"] = "ExportPartsList/partslist parameters unverified",
                        ["outputPath"] = outputPath
                    });
            }, "export_bom");
        }

        // ---------- action_execute ----------

        public static JObject ActionExecute(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var actionName = p.RequireString("action_name", "action_name", "actionName", "action");
            // 白名单校验（与 Server 同表；删除类硬拒绝）。
            var normalized = policy.CheckActionAllowed(actionName);
            var parameters = p.GetObject("parameters_json", "parametersJson", "parameters")
                             ?? new JObject();
            var projectRaw = p.GetString("project_path", "projectPath", "project");

            var command = BuildActionCommand(actionName.Trim(), parameters, warnings);

            if (string.IsNullOrWhiteSpace(projectRaw))
            {
                return session.WithLockingStep(() =>
                {
                    var ret = ExecuteActionCommand(command, warnings);
                    var r = ResultUtil.NewResult(warnings);
                    r["action"] = actionName.Trim();
                    r["normalizedAction"] = normalized;
                    r["command"] = command;
                    r["executeReturn"] = ret == null ? null : ret.ToString();
                    AddOfflineActionWarning(warnings);
                    return r;
                }, "action_execute");
            }

            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            // 调用方未给 PROJECTNAME 时注入工程链接文件路径。
            var hasProjectParam = false;
            foreach (var prop in parameters.Properties())
            {
                if (string.Equals(prop.Name, "PROJECTNAME", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "PROJECT", StringComparison.OrdinalIgnoreCase))
                    hasProjectParam = true;
            }
            if (!hasProjectParam)
                command += " /PROJECTNAME:" + QuoteActionValue(linkPath);

            return session.WithProject(linkPath, project =>
            {
                var ret = ExecuteActionCommand(command, warnings);
                var r = ResultUtil.NewResult(warnings);
                r["action"] = actionName.Trim();
                r["normalizedAction"] = normalized;
                r["command"] = command;
                r["projectPath"] = linkPath;
                r["executeReturn"] = ret == null ? null : ret.ToString();
                AddOfflineActionWarning(warnings);
                return r;
            }, "action_execute");
        }

        private static void AddOfflineActionWarning(JArray warnings)
        {
            ResultUtil.Warn(warnings,
                "离线模式下 Action 可用性官方未明文确认，执行结果待实机验证；"
                + "返回 true 不必然代表 Action 完整成功。");
        }

        /// <summary>
        /// parameters_json 转 /KEY:value 串。键名只允许字母数字下划线；
        /// 值禁止引号注入，含空格时加引号。
        /// </summary>
        public static string BuildActionCommand(
            string actionName, JObject parameters, JArray warnings)
        {
            foreach (var c in actionName)
            {
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != ' ')
                    throw WorkerException.Validation(
                        "action_name 含非法字符 '" + c + "'：" + actionName,
                        new JObject { ["field"] = "action_name" });
            }
            var command = actionName;
            foreach (var prop in parameters.Properties())
            {
                var key = prop.Name;
                if (key.Length == 0)
                    throw WorkerException.Validation(
                        "parameters_json 键名不能为空。",
                        new JObject { ["field"] = "parameters_json" });
                foreach (var c in key)
                {
                    if (!char.IsLetterOrDigit(c) && c != '_')
                        throw WorkerException.Validation(
                            "parameters_json 键名只允许字母数字下划线：" + key,
                            new JObject { ["field"] = "parameters_json", ["key"] = key });
                }
                var value = prop.Value.Type == JTokenType.String
                    ? prop.Value.Value<string>()
                    : prop.Value.Type == JTokenType.Boolean
                        ? (prop.Value.Value<bool>() ? "1" : "0")
                        : prop.Value.ToString();
                command += " /" + key + ":" + QuoteActionValue(value ?? "");
            }
            return command;
        }

        public static string QuoteActionValue(string value)
        {
            if (value.IndexOf('"') >= 0 || value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0)
                throw WorkerException.Validation(
                    "Action 参数值含引号/换行，拒绝拼接（防注入）：" + value,
                    new JObject { ["field"] = "parameters_json" });
            if (value.Length == 0) return "\"\"";
            if (value.IndexOf(' ') >= 0 || value.IndexOf('\t') >= 0)
                return "\"" + value + "\"";
            return value;
        }

        /// <summary>
        /// CommandLineInterpreter(bool throwExceptions, bool collectMessages)
        /// .Execute(String, ActionCallingContext)，返回 bool（推断，反射读）。
        /// SysMessages 反射读并记入 warnings（截断）。
        /// </summary>
        private static object ExecuteActionCommand(string command, JArray warnings)
        {
            var interpreter = new CommandLineInterpreter(true, true);
            var context = new ActionCallingContext();
            object ret;
            try
            {
                ret = ReflectUtil.Invoke(interpreter, "Execute", command, context);
            }
            catch (MissingMethodException)
            {
                throw WorkerException.NotImplemented(
                    "CommandLineInterpreter.Execute(String, ActionCallingContext) "
                    + "反射未找到（签名未查证），action_execute 暂不可用。",
                    new JObject { ["gap"] = "Execute method not found" });
            }
            try
            {
                var messages = ReflectUtil.GetProp(context, "SysMessages");
                var list = ReflectUtil.ToObjectList(messages);
                if (list.Count > 0)
                {
                    var shown = new List<string>();
                    foreach (var m in list)
                    {
                        if (shown.Count >= 10) break;
                        shown.Add(m == null ? "" : m.ToString());
                    }
                    ResultUtil.Warn(warnings,
                        "Action 系统消息（" + list.Count + " 条，显示前 "
                        + shown.Count + "）：" + string.Join(" | ", shown.ToArray()));
                }
            }
            catch { /* SysMessages 读不到不影响主结果 */ }
            return ret;
        }
    }
}
