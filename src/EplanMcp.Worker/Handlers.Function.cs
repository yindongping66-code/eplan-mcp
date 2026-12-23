using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 符号/功能/部件：symbol_search / function_place /
    /// function_set_properties / part_assign。
    /// </summary>
    public static class FunctionHandlers
    {
        // ---------- symbol_search ----------

        /// <summary>
        /// 两种来源：
        /// 1) 传 project_path：打开工程枚举符号库（或指定 library）列符号；
        /// 2) 未传工程：扫描主数据目录 .slk 文件名（只报库文件，不编库内符号）。
        /// 两者都做不到时返回带 gap 说明的结果（不假装）。
        /// </summary>
        public static JObject SymbolSearch(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var query = p.GetString("query", "keyword", "name") ?? "";
            var library = p.GetString("library", "symbol_library", "library_name", "libraryName");
            var limit = p.GetInt(200, "limit");
            if (limit <= 0) limit = 200;
            var projectRaw = p.GetString("project_path", "projectPath", "project");

            if (string.IsNullOrWhiteSpace(projectRaw))
            {
                // 无工程：扫描主数据目录 .slk 文件名。
                var libraries = ScanSymbolLibraryFiles(query, limit, warnings);
                var r0 = ResultUtil.NewResult(warnings);
                r0["query"] = query;
                r0["source"] = "filesystem-slk-scan";
                r0["libraries"] = libraries;
                r0["symbols"] = new JArray();
                ResultUtil.Warn(warnings,
                    "未传 project_path：只能扫描主数据目录的 .slk 库文件名，"
                    + "列不出库内符号。传 project_path（可选 library）可枚举符号。");
                return r0;
            }

            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            return session.WithProject(linkPath, project =>
            {
                var symbols = new JArray();
                var librariesTried = new JArray();
                var libraries = new List<string>();
                if (!string.IsNullOrWhiteSpace(library))
                    libraries.Add(library.Trim());
                else
                    libraries.AddRange(
                        EplanHelpers.EnumerateProjectSymbolLibraries(project, warnings));

                foreach (var libName in libraries)
                {
                    if (symbols.Count >= limit) break;
                    string error;
                    var names = EplanHelpers.ListLibrarySymbols(
                        project, libName, query, limit - symbols.Count, out error);
                    librariesTried.Add(new JObject
                    {
                        ["library"] = libName,
                        ["ok"] = names != null,
                        ["error"] = error,
                        ["symbolCount"] = names == null ? 0 : names.Count
                    });
                    if (names == null) continue;
                    foreach (var name in names)
                    {
                        symbols.Add(new JObject
                        {
                            ["symbolName"] = name,
                            ["library"] = libName
                        });
                    }
                }

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["query"] = query;
                r["source"] = "project-symbol-libraries";
                r["librariesTried"] = librariesTried;
                r["count"] = symbols.Count;
                r["symbols"] = symbols;
                if (libraries.Count == 0)
                    ResultUtil.Warn(warnings,
                        "工程符号库枚举未查证且反射未命中：请传 library 参数指定符号库名。");
                return r;
            }, "symbol_search");
        }

        private static JArray ScanSymbolLibraryFiles(string query, int limit, JArray warnings)
        {
            var result = new JArray();
            var roots = new[]
            {
                @"C:\Users\Public\EPLAN\Data",
                @"C:\Users\Public\EPLAN"
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    var files = Directory.GetFiles(root, "*.slk", SearchOption.AllDirectories);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (var file in files)
                    {
                        if (!seen.Add(file)) continue;
                        var name = Path.GetFileNameWithoutExtension(file);
                        if (query.Length > 0
                            && name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        if (result.Count >= limit) return result;
                        result.Add(new JObject
                        {
                            ["library"] = name,
                            ["path"] = file
                        });
                    }
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "扫描符号库文件失败（" + root + "）：" + ex.Message);
                }
            }
            return result;
        }

        // ---------- function_place ----------

        public static JObject FunctionPlace(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var symbolName = p.RequireString("symbol_name",
                "symbol_name", "symbolName", "symbol");
            var library = p.GetString("library", "symbol_library", "library_name", "libraryName");
            var variantIndex = p.GetInt(0, "variant", "variant_index", "variantIndex");
            var x = p.GetDouble(0, "x", "position_x", "positionX");
            var y = p.GetDouble(0, "y", "position_y", "positionY");
            var deviceTag = p.GetString("device_tag", "deviceTag", "tag", "name");
            // 未实测符号警告：目录外符号语义未经实测，按名猜选正是
            // 历史错选（S/SSN/FTR/Q3）的根源；不拦截放置，但明确警告。
            var catalogVerified = SymbolCatalog.VerifiedFor(library, symbolName);
            if (catalogVerified == null)
                ResultUtil.Warn(warnings,
                    "符号 " + (library ?? "(未指定库)") + "/" + symbolName
                    + " 不在已实测符号目录（eplan_symbol_catalog）内，语义未经实测；"
                    + "请先查目录或在沙盒工程验证后再用于交付图。");
            else if (catalogVerified == "inferred")
                ResultUtil.Warn(warnings,
                    "符号 " + symbolName + " 在目录中为 inferred（推测，未放置验证），"
                    + "请先在沙盒工程验证连接点与语义。");

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                var variant = EplanHelpers.ResolveSymbolVariant(
                    project, library, symbolName, variantIndex, warnings);
                // 中断点箭头 BP 经 SymbolReference.Create 派发
                // InterruptionPoint 子类，普通 Function 创建报
                // S063085（2026-12-23 沙盒实测）。device_tag 即
                // 中断点名（电位名，如 L1/L/N）；命名后补
                // VisibleName+属性放置否则图面不显示名称。
                if (symbolName.Trim().ToUpperInvariant().StartsWith("BP"))
                {
                    InterruptionPoint ip = null;
                    try
                    {
                        ip = SymbolReference.Create(variant, page)
                            as InterruptionPoint;
                    }
                    catch (Exception ex)
                    {
                        ResultUtil.Warn(warnings,
                            "SymbolReference.Create 中断点失败，"
                            + "回退 InterruptionPoint.Create：" + ex.Message);
                    }
                    if (ip == null)
                    {
                        ip = new InterruptionPoint();
                        ip.Create(page, variant);
                    }
                    ip.Location = new PointD(x, y);
                    JObject display = null;
                    if (!string.IsNullOrWhiteSpace(deviceTag))
                    {
                        try { ip.Name = deviceTag.Trim(); }
                        catch (Exception ex)
                        {
                            ResultUtil.Warn(warnings,
                                "中断点命名失败：" + ex.Message);
                        }
                        display = EplanHelpers
                            .EnsureInterruptionPointDisplay(
                                ip, deviceTag.Trim(), warnings);
                    }
                    var ir = ResultUtil.NewResult(warnings);
                    ir["projectPath"] = linkPath;
                    ir["page"] = EplanHelpers.PageInfoJson(page);
                    ir["symbolName"] = symbolName;
                    ir["library"] = library;
                    ir["variant"] = variantIndex;
                    ir["location"] = new JObject { ["x"] = x, ["y"] = y };
                    ir["interruptionPoint"] = new JObject
                    {
                        ["name"] = SafeIpName(ip),
                        ["normalizedName"] = EplanHelpers.NormalizeTag(
                            SafeIpName(ip)),
                        ["visibleName"] = SafeIpVisible(ip),
                        ["display"] = display,
                        ["graphicalConnections"] =
                            EplanHelpers.GraphicalConnectionsJson(ip)
                    };
                    return ir;
                }
                var fn = new Function();
                fn.Create(page, variant);
                fn.Location = new PointD(x, y);
                try { fn.ManualPlacementType = page.PageType; }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "设置 ManualPlacementType 失败：" + ex.Message);
                }
                var tagWritten = EplanHelpers.TrySetDeviceTag(fn, deviceTag, warnings);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["symbolName"] = symbolName;
                r["library"] = library;
                r["variant"] = variantIndex;
                r["location"] = new JObject { ["x"] = x, ["y"] = y };
                r["deviceTagWritten"] = tagWritten;
                r["function"] = EplanHelpers.FunctionInfoJson(fn);
                return r;
            }, "function_place");
        }

        private static string SafeIpName(InterruptionPoint ip)
        {
            try { return ip.Name; } catch { return null; }
        }

        private static string SafeIpVisible(InterruptionPoint ip)
        {
            try { return ip.VisibleName; } catch { return null; }
        }

        // ---------- function_set_properties ----------

        public static JObject FunctionSetProperties(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var deviceTag = p.GetString("device_tag", "deviceTag", "tag");
            var pageName = p.GetString("page_name", "pageName", "page");
            var hasXY = p.Has("x") && p.Has("y");
            var locX = p.GetDouble(0, "x");
            var locY = p.GetDouble(0, "y");
            if (string.IsNullOrWhiteSpace(deviceTag)
                && (string.IsNullOrWhiteSpace(pageName) || !hasXY))
                throw WorkerException.Validation(
                    "定位功能需 device_tag，或 page_name + x + y 坐标定位（二选一）。",
                    new JObject { ["field"] = "device_tag" });
            var properties = p.RequireObject("properties_json",
                "properties_json", "propertiesJson", "properties");
            if (properties.Count == 0)
                throw WorkerException.Validation(
                    "properties_json 不能为空对象。",
                    new JObject { ["field"] = "properties_json" });

            return session.WithProject(linkPath, project =>
            {
                var fn = !string.IsNullOrWhiteSpace(deviceTag)
                    ? EplanHelpers.FindFunction(project, deviceTag)
                    : EplanHelpers.FindFunctionAt(project, pageName, locX, locY, 2.0);
                var props = ReflectUtil.GetProp(fn, "Properties");
                if (props == null)
                    throw WorkerException.NotImplemented(
                        "Function.Properties 反射读取失败，无法设置属性。",
                        new JObject { ["deviceTag"] = deviceTag });

                var applied = new JObject();
                var failed = new JObject();
                foreach (var prop in properties.Properties())
                {
                    // 连接点标识 FUNC_CONNECTIONDESIGNATION[1] 这类索引属性：
                    // 值传数组时逐项按 1 起索引写。
                    if (prop.Value.Type == JTokenType.Array)
                    {
                        var arr = (JArray)prop.Value;
                        var okCount = 0;
                        string lastError = null;
                        for (var i = 0; i < arr.Count; i++)
                        {
                            string error;
                            if (TrySetIndexedProp(props, prop.Name, i + 1,
                                    TokenToString(arr[i]), out error))
                                okCount++;
                            else
                                lastError = error;
                        }
                        if (okCount == arr.Count) applied[prop.Name] = prop.Value.DeepClone();
                        else failed[prop.Name] = lastError ?? "索引属性写入失败";
                        continue;
                    }
                    string err;
                    var value = TokenToString(prop.Value);
                    // 设备标识走 Function.Name（IDENTDEVICETAG 只读），
                    // TrySetDeviceTag 同时补 VisibleName + DT 属性放置。
                    if (prop.Name == "device_tag" || prop.Name == "FUNC_IDENTDEVICETAG"
                        || prop.Name == "FUNC_IDENTNAME")
                    {
                        if (EplanHelpers.TrySetDeviceTag(fn, value, warnings))
                            applied[prop.Name] = value;
                        else
                            failed[prop.Name] = "Function.Name 写入失败，见 warnings";
                        continue;
                    }
                    // 显示名直写（存量元件补显示，不改识别名）。
                    if (prop.Name == "visible_name" || prop.Name == "FUNC_VISIBLENAME"
                        || prop.Name == "FUNC_VISIBLEDEVICETAG")
                    {
                        try
                        {
                            fn.VisibleName = value;
                            EplanHelpers.EnsureDeviceTagDisplay(fn, warnings);
                            applied[prop.Name] = value;
                        }
                        catch (Exception ex) { failed[prop.Name] = ex.Message; }
                        continue;
                    }
                    // 触点映像：contact_image=none|in_path|on_component
                    // （none 删除页底堆叠的映像对象）。
                    if (prop.Name == "contact_image" || prop.Name == "FUNC_CONTACTIMAGE")
                    {
                        if (EplanHelpers.TrySetContactImage(fn, value, warnings))
                            applied[prop.Name] = value;
                        else
                            failed[prop.Name] = "ContactImageType 设置失败，见 warnings";
                        continue;
                    }
                    // 主功能标记：is_main_function=true/false
                    // （单功能设备如接地符号 -PE 无主功能时
                    // check_run 报「设备无主功能」error）。
                    if (prop.Name == "is_main_function"
                        || prop.Name == "FUNC_MAINFUNCTION")
                    {
                        try
                        {
                            fn.IsMainFunction =
                                value == "true" || value == "1";
                            applied[prop.Name] = value;
                        }
                        catch (Exception ex) { failed[prop.Name] = ex.Message; }
                        continue;
                    }
                    // 不改名只确保标识显示：ensure_display=true。
                    if (prop.Name == "ensure_display" || prop.Name == "show_device_tag")
                    {
                        if (value == "true" || value == "1")
                        {
                            EplanHelpers.EnsureDeviceTagDisplay(fn, warnings);
                            applied[prop.Name] = value;
                        }
                        else failed[prop.Name] = "ensure_display 须为 true";
                        continue;
                    }
                    if (ReflectUtil.TrySetProp(props, prop.Name, value, out err))
                        applied[prop.Name] = value;
                    else
                        failed[prop.Name] = err;
                }

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["deviceTag"] = deviceTag;
                r["appliedProperties"] = applied;
                r["failedProperties"] = failed;
                r["function"] = EplanHelpers.FunctionInfoJson(fn);
                if (failed.Count > 0)
                    ResultUtil.Warn(warnings,
                        "部分属性设置失败（不存在/只读/类型不符），详见 failedProperties；"
                        + "属性名须为 FunctionBasePropertyList 成员名（如 FUNC_IDENTDEVICETAG）。");
                return r;
            }, "function_set_properties");
        }

        private static string TokenToString(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type == JTokenType.String) return token.Value<string>();
            if (token.Type == JTokenType.Boolean) return token.Value<bool>() ? "true" : "false";
            return token.ToString();
        }

        private static bool TrySetIndexedProp(
            object props, string name, int index, string value, out string error)
        {
            error = null;
            try
            {
                // PropertyList 属性有无索引/[Int32] 双重载，必须精确匹配
                // 索引重载，否则 AmbiguousMatchException。
                var prop = ReflectUtil.FindProperty(props.GetType(), name, indexed: true);
                if (prop != null)
                {
                    var pv = prop.GetValue(props, new object[] { index })
                        as Eplan.EplApi.DataModel.PropertyValue;
                    if (pv == null) { error = "PropertyValue 为 null：" + name; return false; }
                    ReflectUtil.SetPropertyValue(pv, value);
                    return true;
                }
                prop = ReflectUtil.FindProperty(props.GetType(), name, indexed: false);
                if (prop == null) { error = "属性不存在：" + name; return false; }
                // 非索引但返回集合/数组：尝试取集合后按索引写。
                var collection = prop.GetValue(props, null);
                if (collection == null) { error = "属性值为 null：" + name; return false; }
                var itemProp = ReflectUtil.FindProperty(
                    collection.GetType(), "Item", indexed: true);
                if (itemProp != null && itemProp.CanWrite)
                {
                    itemProp.SetValue(collection, value, new object[] { index });
                    return true;
                }
                error = "属性 " + name + " 不是可写索引属性（签名未查证）";
                return false;
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is System.Reflection.TargetInvocationException
                       && inner.InnerException != null)
                    inner = inner.InnerException;
                error = inner.Message;
                return false;
            }
        }

        // ---------- function_find（既有工程定位，只读） ----------

        /// <summary>
        /// 按设备标识/符号名/页定位既有功能，返回页、坐标、符号、
        /// 主功能标记、部件引用。query 为空时列全部（受 limit 截断）。
        /// 编辑既有工程前先用它确认对象存在与位置。
        /// </summary>
        public static JObject FunctionFind(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var query = p.GetString("query", "device_tag", "deviceTag", "tag", "symbol_name");
            var pageFilter = p.GetString("page_name", "pageName", "page");
            var limit = p.GetInt(200, "limit");
            if (limit <= 0) limit = 200;

            return session.WithProject(linkPath, project =>
            {
                var found = new JArray();
                var total = 0;
                foreach (var page in project.Pages ?? new Page[0])
                {
                    string pageName = null;
                    try { pageName = page.IdentifyingName ?? page.Name; } catch { }
                    if (!string.IsNullOrWhiteSpace(pageFilter)
                        && EplanHelpers.NormalizePageName(pageName)
                           != EplanHelpers.NormalizePageName(pageFilter))
                        continue;
                    Function[] fns;
                    try { fns = page.Functions ?? new Function[0]; }
                    catch { continue; }
                    foreach (var fn in fns)
                    {
                        var ident = EplanHelpers.FunctionTag(
                            fn, "FUNC_IDENTDEVICETAG");
                        var info = EplanHelpers.FunctionInfoJson(fn);
                        if (!string.IsNullOrWhiteSpace(query))
                        {
                            var q = query.Trim();
                            var hay = (ident ?? "") + " "
                                + EplanHelpers.NormalizeTag(ident) + " "
                                + ((string)info["symbolName"] ?? "") + " "
                                + (pageName ?? "");
                            if (hay.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0
                                && EplanHelpers.NormalizeTag(ident)
                                   != EplanHelpers.NormalizeTag(q))
                                continue;
                        }
                        total++;
                        if (found.Count >= limit) continue;
                        info["page"] = pageName;
                        found.Add(info);
                    }
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["query"] = query;
                r["totalMatched"] = total;
                r["count"] = found.Count;
                r["truncated"] = total > found.Count;
                r["functions"] = found;
                return r;
            }, "function_find");
        }

        // ---------- part_assign ----------

        public static JObject PartAssign(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var deviceTag = p.RequireString("device_tag", "device_tag", "deviceTag", "tag");
            var partNumber = p.RequireString("part_number",
                "part_number", "partNumber", "article_number", "articleNumber", "part");
            var variant = p.GetString("variant", "part_variant", "partVariant") ?? "";
            // 空变量会留下变量未存储的引用（check_run 提示，实测）；缺省变量 1。
            if (string.IsNullOrWhiteSpace(variant)) variant = "1";
            var count = p.GetInt(1, "count", "quantity");
            if (count <= 0)
                throw WorkerException.Validation("count 必须为正整数。",
                    new JObject { ["field"] = "count" });

            if (string.IsNullOrWhiteSpace(partNumber))
                throw WorkerException.Validation("part_number 不能为空。",
                    new JObject { ["field"] = "part_number" });
            partNumber = partNumber.Trim();

            var dbPath = p.GetString("database_path", "databasePath");
            return session.WithProject(linkPath, project =>
            {
                var fn = EplanHelpers.FindMainFunction(project, deviceTag);
                // AddArticleReference 只认当前选中库；部件在沙盒库时
                // 传 database_path 临时切换选中库，事后恢复。
                PartsHandlers.WithSelectedDb<object>(policy, dbPath,
                    warnings, () =>
                    {
                        fn.AddArticleReference(partNumber, variant,
                            (uint)count, false);
                        return null;
                    });
                var refs = EplanHelpers.ArticleReferencesJson(fn);
                var verified = false;
                foreach (JObject o in refs)
                {
                    var part = (string)o["partNumber"];
                    if (string.Equals(part, partNumber,
                            StringComparison.OrdinalIgnoreCase))
                        verified = true;
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["deviceTag"] = deviceTag;
                r["partNumber"] = partNumber;
                r["variant"] = variant;
                r["count"] = count;
                r["partVerified"] = verified;
                if (!string.IsNullOrWhiteSpace(dbPath))
                    r["database"] = dbPath;
                r["articleReferences"] = refs;
                r["function"] = EplanHelpers.FunctionInfoJson(fn);
                if (!verified)
                    ResultUtil.Warn(warnings,
                        "部件引用写入后回读未找到 " + partNumber
                        + "：部件号可能不存在于当前部件库，或回读 API 未返回引用。"
                        + "请核对部件库（示例库 ESS_part001 不是真实部件库），"
                        + "不要把未验证的部件号当作可采购部件。");
                else
                    ResultUtil.Warn(warnings,
                        "部件引用已回读确认；部件号是否真实可采购取决于用户部件库，"
                        + "本工具不编造也不校验供应商数据。");
                return r;
            }, "part_assign");
        }
    }
}
