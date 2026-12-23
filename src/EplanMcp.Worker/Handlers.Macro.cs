using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.HEServices;
using Eplan.EplApi.DataModel.Graphics;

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
            var coordMode = (p.GetString("coordinate_mode", "coordinateMode")
                             ?? "relative").Trim().ToLowerInvariant();
            if (coordMode != "relative" && coordMode != "absolute")
                throw WorkerException.Validation(
                    "coordinate_mode 只支持 relative/absolute：" + coordMode,
                    new JObject { ["field"] = "coordinate_mode" });

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                var before = EplanHelpers.PlacementCount(page);
                var tagsBefore = PageFunctionTags(page);
                var insert = new Insert();
                // WindowMacro(ema文件, 变体, 页, 插入点, MoveKind)。
                // Absolute/Relative 两成员均在 2022 HEServices 程序集中
                // 实测存在；默认 relative 保持既有行为，absolute 为
                // 图面绝对坐标（真机语义待部署后沙盒确认）。
                insert.WindowMacro(macroPath, variant, page,
                    new PointD(x, y),
                    coordMode == "absolute"
                        ? Insert.MoveKind.Absolute
                        : Insert.MoveKind.Relative);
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
                r["coordinateMode"] = coordMode;
                var tagsAfter = PageFunctionTags(page);
                r["functionTagsAfter"] = tagsAfter;
                var addedTags = new JArray();
                foreach (var t in tagsAfter)
                    if (!tagsBefore.ToString().Contains(t.ToString()))
                        addedTags.Add(t);
                r["addedFunctionTags"] = addedTags;
                if (coordMode == "relative")
                    ResultUtil.Warn(warnings,
                        "插入坐标为相对坐标（MoveKind.Relative）；"
                        + "需要图面绝对坐标时传 coordinate_mode=absolute。");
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
                        + "（PageMacro 无目标页的调用方式未查证，本版不编造）。",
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
                    "PageMacro 的 bool 参数语义（覆盖/新建）未查证，本版传 false，"
                    + "请在实机确认插入结果（覆盖目标页还是新建页）。");
                return r;
            }, "macro_insert_page");
        }

        private static JArray PageFunctionTags(Page page)
        {
            var tags = new JArray();
            try
            {
                foreach (var fn in page.Functions ?? new Function[0])
                {
                    var tag = EplanHelpers.FunctionTag(
                        fn, "FUNC_IDENTDEVICETAG");
                    if (!string.IsNullOrWhiteSpace(tag)) tags.Add(tag);
                }
            }
            catch { }
            return tags;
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

                // 变量逐个赋值（强类型，2022 签名实测）：
                // PlaceHolder.Value[record, var] 索引器 + ApplyRecord(record)。
                // record 缺省取第一个已有值集，无则建 "Set 1"。
                var holder = target as PlaceHolder;
                if (holder == null)
                    throw WorkerException.NotImplemented(
                        "占位符对象不是 Graphics.PlaceHolder 强类型，无法赋值。",
                        new JObject { ["gap"] = "PlaceHolder cast failed" });
                var record = p.GetString("record", "record_name", "recordName");
                if (string.IsNullOrWhiteSpace(record))
                {
                    try
                    {
                        var names2 = holder.GetRecordNames();
                        if (names2 != null && names2.Count > 0) record = names2[0];
                    }
                    catch { }
                }
                if (string.IsNullOrWhiteSpace(record)) record = "Set 1";
                try
                {
                    var existing = holder.GetRecordNames();
                    var found = false;
                    if (existing != null)
                        foreach (var n in existing)
                            if (string.Equals(n, record, StringComparison.OrdinalIgnoreCase))
                                found = true;
                    if (!found) holder.ValueSets.Add(record);
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "确保占位符值集失败：" + ex.Message);
                }
                var applied = new JObject();
                var failed = new JObject();
                foreach (var prop in values.Properties())
                {
                    if (prop.Name == "valueSet" || prop.Name == "value_set") continue;
                    var value = prop.Value.Type == JTokenType.String
                        ? prop.Value.Value<string>()
                        : prop.Value.ToString();
                    try
                    {
                        if (!holder.IsVariableValid(prop.Name))
                        {
                            try { holder.Variables.Add(prop.Name); } catch { }
                        }
                        var mls = new MultiLangString();
                        mls.SetAsString(value);
                        holder.SetValue(record, prop.Name, mls);
                        applied[prop.Name] = value;
                    }
                    catch (Exception ex)
                    {
                        failed[prop.Name] = ex.Message;
                    }
                }
                if (applied.Count > 0)
                {
                    try { holder.ApplyRecord(record); }
                    catch (Exception ex)
                    {
                        ResultUtil.Warn(warnings,
                            "ApplyRecord(" + record + ") 失败，值已写入值集但未推到对象："
                            + ex.Message);
                    }
                }
                r["record"] = record;
                r["appliedVariables"] = applied;
                // 回读验证：GetValue(record, var) 反射调用，容错。
                var readback = new JObject();
                foreach (var prop in applied.Properties())
                {
                    try
                    {
                        var v = ReflectUtil.Invoke(holder, "GetValue",
                            record, prop.Name);
                        readback[prop.Name] = v == null ? null : v.ToString();
                    }
                    catch (Exception ex)
                    {
                        readback[prop.Name] = null;
                        ResultUtil.Warn(warnings,
                            "占位符变量 " + prop.Name + " 回读失败：" + ex.Message);
                    }
                }
                r["readbackVariables"] = readback;
                r["failedVariables"] = failed;
                if (applied.Count == 0 && failed.Count > 0)
                    throw WorkerException.EplanUnavailable(
                        "占位符变量赋值全部失败，详见 details.failedVariables。",
                        new JObject { ["failedVariables"] = failed });
                if (failed.Count > 0)
                    ResultUtil.Warn(warnings,
                        "部分占位符变量赋值失败，详见 failedVariables。");
                return r;
            }, "placeholder_set");
        }

    }
}
