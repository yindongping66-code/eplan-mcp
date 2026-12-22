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

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                var variant = EplanHelpers.ResolveSymbolVariant(
                    project, library, symbolName, variantIndex, warnings);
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
                    // 设备标识走 Function.Name（IDENTDEVICETAG 只读）。
                    if (prop.Name == "device_tag" || prop.Name == "FUNC_IDENTDEVICETAG"
                        || prop.Name == "FUNC_IDENTNAME")
                    {
                        if (EplanHelpers.TrySetDeviceTag(fn, value, warnings))
                            applied[prop.Name] = value;
                        else
                            failed[prop.Name] = "Function.Name 写入失败，见 warnings";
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

        // ---------- part_assign ----------

        public static JObject PartAssign(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var deviceTag = p.RequireString("device_tag", "device_tag", "deviceTag", "tag");
            var partNumber = p.RequireString("part_number",
                "part_number", "partNumber", "article_number", "articleNumber", "part");
            var variant = p.GetString("variant", "part_variant", "partVariant") ?? "";
            var count = p.GetInt(1, "count", "quantity");
            if (count <= 0)
                throw WorkerException.Validation("count 必须为正整数。",
                    new JObject { ["field"] = "count" });

            return session.WithProject(linkPath, project =>
            {
                var fn = EplanHelpers.FindFunction(project, deviceTag);
                // AddArticleReference(String, String, UInt32, Boolean)；
                // 返回值未查证，不依赖。
                fn.AddArticleReference(partNumber, variant, (uint)count, false);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["deviceTag"] = deviceTag;
                r["partNumber"] = partNumber;
                r["variant"] = variant;
                r["count"] = count;
                r["function"] = EplanHelpers.FunctionInfoJson(fn);
                ResultUtil.Warn(warnings,
                    "AddArticleReference 的 bool 参数语义未查证，v0.1 传 false；"
                    + "部件是否存在于部件库未预校验，以 EPLAN 实际结果为准。");
                return r;
            }, "part_assign");
        }
    }
}
