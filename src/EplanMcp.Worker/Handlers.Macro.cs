using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.HEServices;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 宏：macro_search（纯文件系统，不需要 EPLAN Init）/
    /// macro_insert_window / macro_insert_page / placeholder_set。
    /// </summary>
    public static class MacroHandlers
    {
        // ---------- macro_search（文件系统扫描） ----------

        public static JObject MacroSearch(Policy policy, Params p)
        {
            var warnings = new JArray();
            var query = p.GetString("query", "keyword", "name") ?? "";
            var limit = p.GetInt(200, "limit");
            if (limit <= 0) limit = 200;

            var roots = new List<string>();
            var dirRaw = p.GetString("directory", "dir", "search_directory", "searchDirectory");
            if (!string.IsNullOrWhiteSpace(dirRaw))
            {
                // 指定目录必须是白名单根或宏目录内。
                roots.Add(policy.CheckMacroPath(dirRaw, "directory"));
            }
            else
            {
                roots.AddRange(policy.AllowedRoots);
                roots.AddRange(policy.MacroDirs);
            }

            var macros = new JArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var truncated = false;
            foreach (var root in roots)
            {
                if (!Directory.Exists(root))
                {
                    ResultUtil.Warn(warnings, "宏搜索目录不存在，已跳过：" + root);
                    continue;
                }
                foreach (var pattern in new[] { "*.ema", "*.emp" })
                {
                    string[] files;
                    try
                    {
                        files = Directory.GetFiles(root, pattern, SearchOption.AllDirectories);
                    }
                    catch (Exception ex)
                    {
                        ResultUtil.Warn(warnings,
                            "扫描宏目录失败（" + root + "）：" + ex.Message);
                        continue;
                    }
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (var file in files)
                    {
                        if (!seen.Add(file)) continue;
                        var fileName = Path.GetFileName(file);
                        if (query.Length > 0
                            && fileName.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (macros.Count >= limit) { truncated = true; break; }
                        long size = -1;
                        try { size = new FileInfo(file).Length; } catch { }
                        macros.Add(new JObject
                        {
                            ["path"] = file,
                            ["fileName"] = fileName,
                            ["type"] = file.EndsWith(".ema", StringComparison.OrdinalIgnoreCase)
                                ? "window" : "page",
                            ["sizeBytes"] = size
                        });
                    }
                    if (truncated) break;
                }
                if (truncated) break;
            }
            if (truncated)
                ResultUtil.Warn(warnings, "宏结果超过 limit=" + limit + "，已截断。");
            ResultUtil.Warn(warnings,
                "macro_search 为文件系统扫描（白名单根 + EPLAN_MCP_MACRO_DIRS），"
                + "不解析 EPLAN 主数据路径变量（如 $(MD_MACROS)，未查证）。");

            var r = ResultUtil.NewResult(warnings);
            r["query"] = query;
            r["searchedRoots"] = ResultUtil.Strings(roots);
            r["count"] = macros.Count;
            r["macros"] = macros;
            return r;
        }

        // ---------- macro_insert_window ----------

        public static JObject MacroInsertWindow(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var macroPath = RequireMacroFile(policy, p, ".ema");
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var variant = p.GetInt(0, "variant", "variant_index", "variantIndex");
            var x = p.GetDouble(0, "x", "position_x", "positionX");
            var y = p.GetDouble(0, "y", "position_y", "positionY");

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                var before = EplanHelpers.PlacementCount(page);
                var insert = new Insert();
                // WindowMacro(ema文件, 变体, 页, 插入点, MoveKind.Relative)。
                // MoveKind.Absolute 成员名未查证，只用 Relative；
                // 返回值确切类型未查证，不依赖，插入后数 placements 变化。
                insert.WindowMacro(macroPath, variant, page,
                    new PointD(x, y), Insert.MoveKind.Relative);
                var after = EplanHelpers.PlacementCount(page);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["macroPath"] = macroPath;
                r["variant"] = variant;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placementsBefore"] = before;
                r["placementsAfter"] = after;
                if (before >= 0 && after >= 0)
                    r["placementsAdded"] = after - before;
                ResultUtil.Warn(warnings,
                    "插入坐标为相对坐标（MoveKind.Relative；Absolute 成员名未查证），"
                    + "x/y 语义请在实机核对。");
                if (before >= 0 && after == before)
                    ResultUtil.Warn(warnings,
                        "插入后页 placements 数量未变化，请核对宏变体/内容是否为空。");
                return r;
            }, "macro_insert_window");
        }

        // ---------- macro_insert_page ----------

        public static JObject MacroInsertPage(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var macroPath = RequireMacroFile(policy, p, ".emp");
            var pageName = p.GetString("page_name", "page_name", "pageName", "page");

            return session.WithProject(linkPath, project =>
            {
                var pagesBefore = (project.Pages ?? new Page[0]).Length;
                Page targetPage = null;
                if (!string.IsNullOrWhiteSpace(pageName))
                    targetPage = EplanHelpers.FindPage(project, pageName);
                var insert = new Insert();
                // PageMacro(String, Page, Project, Boolean) 重载存在，
                // bool 语义未逐一查证：传 false 并在 warnings 注明。
                // 无目标页时 Page 传 null 是否合法未查证——此时要求传 page_name
                // 更诚实，避免编造调用方式。
                if (targetPage == null)
                    throw WorkerException.Validation(
                        "macro_insert_page 需要 page_name 指定目标页"
                        + "（PageMacro 无目标页的调用方式未查证，v0.1 不编造）。",
                        new JObject { ["field"] = "page_name" });
                insert.PageMacro(macroPath, targetPage, project, false);
                var pagesAfter = (project.Pages ?? new Page[0]).Length;
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["macroPath"] = macroPath;
                r["page"] = EplanHelpers.PageInfoJson(targetPage);
                r["pagesBefore"] = pagesBefore;
                r["pagesAfter"] = pagesAfter;
                ResultUtil.Warn(warnings,
                    "PageMacro 的 bool 参数语义（覆盖/新建）未查证，v0.1 传 false，"
                    + "请在实机确认插入结果（覆盖目标页还是新建页）。");
                return r;
            }, "macro_insert_page");
        }

        private static string RequireMacroFile(Policy policy, Params p, string expectedExt)
        {
            var raw = p.RequireString("macro_path",
                "macro_path", "macroPath", "macro_file", "macroFile", "path");
            var macroPath = policy.CheckMacroPath(raw, "macro_path");
            if (!File.Exists(macroPath))
                throw WorkerException.NotFound(
                    "宏文件不存在：" + macroPath
                    + "（可先用 macro_search 查找）。",
                    new JObject { ["macroPath"] = macroPath });
            if (!macroPath.EndsWith(expectedExt, StringComparison.OrdinalIgnoreCase))
                throw WorkerException.Validation(
                    "宏文件扩展名应为 " + expectedExt + "：" + macroPath,
                    new JObject { ["field"] = "macro_path", ["macroPath"] = macroPath });
            return macroPath;
        }

        // ---------- placeholder_set ----------

        public static JObject PlaceholderSet(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var placeholderName = p.GetString(
                "placeholder_name", "placeholderName", "name");
            var values = p.GetObject("values_json", "valuesJson", "values");
            var valueSet = p.GetString("value_set", "valueSet", "record", "valueset");
            if (values != null)
            {
                // values_json 里也可能带 valueSet 键。
                if (string.IsNullOrWhiteSpace(valueSet))
                {
                    var vs = values["valueSet"] ?? values["value_set"];
                    if (vs != null && vs.Type == JTokenType.String)
                        valueSet = vs.Value<string>();
                }
            }
            if (values == null && string.IsNullOrWhiteSpace(valueSet))
                throw WorkerException.Validation(
                    "values_json 不能为空（{变量:值} 或 {valueSet:\"Set 1\"}）。",
                    new JObject { ["field"] = "values_json" });

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                // PlaceHolder 类命名空间 2022 未查证（2024 为
                // Eplan.EplApi.DataModel.Graphics.PlaceHolder）：
                // 反射在 DataModel 程序集找名为 PlaceHolder 的类型。
                var placeholderType = ReflectUtil.FindTypeByName("PlaceHolder", "DataModel");
                if (placeholderType == null)
                    throw WorkerException.NotImplemented(
                        "在已加载的 EPLAN 程序集中找不到 PlaceHolder 类型"
                        + "（2022 命名空间未查证），placeholder_set 暂不可用。",
                        new JObject { ["gap"] = "PlaceHolder type not found via reflection" });

                var placements = ReflectUtil.ToObjectList(
                    ReflectUtil.GetProp(page, "AllPlacements"));
                var placeholders = new List<object>();
                foreach (var placement in placements)
                {
                    if (placement != null && placeholderType.IsInstanceOfType(placement))
                        placeholders.Add(placement);
                }
                if (placeholders.Count == 0)
                    throw WorkerException.NotFound(
                        "页 " + pageName + " 上没有占位符对象（PlaceHolder）。",
                        new JObject
                        {
                            ["pageName"] = pageName,
                            ["placeholderCount"] = 0,
                            ["placementCount"] = placements.Count
                        });

                object target = null;
                var names = new JArray();
                foreach (var ph in placeholders)
                {
                    var name = ReflectUtil.GetPropString(ph, "Name");
                    names.Add(name);
                    if (!string.IsNullOrWhiteSpace(placeholderName)
                        && string.Equals(name, placeholderName.Trim(),
                            StringComparison.OrdinalIgnoreCase))
                        target = ph;
                }
                if (target == null)
                {
                    if (!string.IsNullOrWhiteSpace(placeholderName))
                        throw WorkerException.NotFound(
                            "页上找不到占位符：" + placeholderName,
                            new JObject
                            {
                                ["placeholderName"] = placeholderName,
                                ["placeholderCount"] = placeholders.Count,
                                ["placeholderNames"] = names
                            });
                    if (placeholders.Count > 1)
                        throw WorkerException.Validation(
                            "页上有 " + placeholders.Count
                            + " 个占位符，请传 placeholder_name 指定。",
                            new JObject { ["placeholderNames"] = names });
                    target = placeholders[0];
                }

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placeholderName"] = ReflectUtil.GetPropString(target, "Name");
                r["placeholderCount"] = placeholders.Count;

                if (!string.IsNullOrWhiteSpace(valueSet))
                {
                    // ApplyRecord(String)：应用值集（2024 成员，2022 反射确认）。
                    try
                    {
                        ReflectUtil.Invoke(target, "ApplyRecord", valueSet.Trim());
                    }
                    catch (MissingMethodException)
                    {
                        throw WorkerException.NotImplemented(
                            "PlaceHolder.ApplyRecord 方法反射未找到"
                            + "（2022 签名未查证），valueSet 应用暂不可用。",
                            new JObject { ["gap"] = "ApplyRecord not found" });
                    }
                    r["appliedValueSet"] = valueSet.Trim();
                    return r;
                }

                // 变量逐个赋值：赋值路径（Variables/Values 字段结构）未查证。
                // 先试 SetPropertyEntry 等明确方法名，反射找不到就 NOT_IMPLEMENTED，
                // 不猜字段结构乱写。
                var applied = new JObject();
                var failed = new JObject();
                foreach (var prop in values.Properties())
                {
                    if (prop.Name == "valueSet" || prop.Name == "value_set") continue;
                    var value = prop.Value.Type == JTokenType.String
                        ? prop.Value.Value<string>()
                        : prop.Value.ToString();
                    string error = null;
                    var ok = TrySetPlaceholderVariable(target, prop.Name, value, out error);
                    if (ok) applied[prop.Name] = value;
                    else failed[prop.Name] = error;
                }
                r["appliedVariables"] = applied;
                r["failedVariables"] = failed;
                if (applied.Count == 0 && failed.Count > 0)
                    throw WorkerException.NotImplemented(
                        "占位符变量赋值路径未查证且反射未找到明确方法"
                        + "（试过 SetPropertyEntry/SetVariable 等），"
                        + "变量赋值暂不可用；可用 valueSet 走 ApplyRecord。",
                        new JObject
                        {
                            ["gap"] = "placeholder variable assignment unverified",
                            ["failedVariables"] = failed
                        });
                if (failed.Count > 0)
                    ResultUtil.Warn(warnings,
                        "部分占位符变量赋值失败，详见 failedVariables。");
                return r;
            }, "placeholder_set");
        }

        private static bool TrySetPlaceholderVariable(
            object placeholder, string variable, string value, out string error)
        {
            error = null;
            // 候选方法名（2024 文档提及 SetPropertyEntry，签名未查证）：
            // 逐个反射试 (String, String) 形态，找不到明确方法就失败。
            foreach (var methodName in new[] { "SetPropertyEntry", "SetVariable", "SetValue" })
            {
                try
                {
                    ReflectUtil.Invoke(placeholder, methodName, variable, value);
                    return true;
                }
                catch (MissingMethodException)
                {
                    continue;
                }
                catch (Exception ex)
                {
                    var inner = ex;
                    while (inner is System.Reflection.TargetInvocationException
                           && inner.InnerException != null)
                        inner = inner.InnerException;
                    error = methodName + " 调用失败：" + inner.Message;
                    return false;
                }
            }
            error = "反射未找到变量赋值方法（SetPropertyEntry/SetVariable/SetValue 均无 (String,String) 重载）";
            return false;
        }
    }
}
