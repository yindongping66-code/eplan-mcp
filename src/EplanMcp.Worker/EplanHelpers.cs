using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.DataModel.MasterData;

namespace EplanMcp.Worker
{
    /// <summary>反射小工具：未查证签名一律反射调用，失败如实报告，不编造。</summary>
    public static class ReflectUtil
    {
        /// <summary>
        /// 精确找非索引属性。EPLAN PropertyList 的每个属性都有
        /// 无索引 + [Int32] 索引两个重载，直接 GetProperty(name)
        /// 会抛 AmbiguousMatchException（真机 page_create/function_place
        /// 已踩中），必须按索引参数个数过滤，并取最派生声明。
        /// </summary>
        public static PropertyInfo FindProperty(Type type, string name, bool indexed)
        {
            PropertyInfo best = null;
            foreach (var p in type.GetProperties(
                BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.Name != name) continue;
                var isIndexed = p.GetIndexParameters().Length > 0;
                if (isIndexed != indexed) continue;
                if (best == null
                    || best.DeclaringType.IsAssignableFrom(p.DeclaringType))
                    best = p;
            }
            return best;
        }

        public static object GetProp(object target, string name)
        {
            if (target == null) return null;
            var p = FindProperty(target.GetType(), name, indexed: false);
            if (p == null || !p.CanRead) return null;
            return p.GetValue(target, null);
        }

        public static string GetPropString(object target, string name)
        {
            try
            {
                var v = GetProp(target, name);
                return v == null ? null : v.ToString();
            }
            catch
            {
                return null;
            }
        }

        public static bool TrySetProp(object target, string name, object value, out string error)
        {
            error = null;
            try
            {
                var p = FindProperty(target.GetType(), name, indexed: false);
                if (p == null) { error = "属性不存在：" + name; return false; }
                // PropertyList 属性返回 PropertyValue（只读属性本身）：
                // 取出后用 PropertyValue.Set(...) 写值，不能直接赋 string。
                if (typeof(PropertyValue).IsAssignableFrom(p.PropertyType))
                {
                    var pv = p.GetValue(target, null) as PropertyValue;
                    if (pv == null) { error = "PropertyValue 为 null：" + name; return false; }
                    SetPropertyValue(pv, value);
                    return true;
                }
                if (!p.CanWrite) { error = "属性只读：" + name; return false; }
                object converted = value;
                if (value != null && !p.PropertyType.IsInstanceOfType(value))
                {
                    if (p.PropertyType.IsEnum)
                        converted = Enum.Parse(p.PropertyType, value.ToString(), true);
                    else
                        converted = Convert.ChangeType(value, p.PropertyType,
                            System.Globalization.CultureInfo.InvariantCulture);
                }
                p.SetValue(target, converted, null);
                return true;
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is TargetInvocationException && inner.InnerException != null)
                    inner = inner.InnerException;
                error = inner.Message;
                return false;
            }
        }

        /// <summary>按值类型调用 PropertyValue.Set 重载。</summary>
        public static void SetPropertyValue(PropertyValue pv, object value)
        {
            if (value == null) { pv.Set(string.Empty); return; }
            if (value is bool) pv.Set((bool)value);
            else if (value is int) pv.Set((int)value);
            else if (value is double) pv.Set((double)value);
            else if (value is float) pv.Set((double)(float)value);
            else if (value is long) pv.Set((int)(long)value);
            else pv.Set(value.ToString());
        }

        /// <summary>在已加载程序集中按简单名找类型（优先 Eplan.* 程序集）。</summary>
        public static Type FindTypeByName(string simpleName, string assemblyNameContains)
        {
            Type fallback = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }
                foreach (var t in types)
                {
                    if (t == null || t.Name != simpleName) continue;
                    if (assemblyNameContains != null
                        && asm.GetName().Name.IndexOf(assemblyNameContains,
                            StringComparison.OrdinalIgnoreCase) >= 0)
                        return t;
                    if (fallback == null) fallback = t;
                }
            }
            return fallback;
        }

        /// <summary>
        /// 反射调用实例方法：按名+参数个数+实参类型可赋值匹配。
        /// EPLAN 很多方法有 (String,...)/(Project,...) 双重载，
        /// 只按个数匹配会选错（真机 export_pdf 已踩中同类问题）。
        /// </summary>
        public static object Invoke(object target, string methodName, params object[] args)
        {
            var type = target.GetType();
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != methodName) continue;
                var ps = m.GetParameters();
                if (ps.Length != args.Length) continue;
                var match = true;
                for (var i = 0; i < ps.Length; i++)
                {
                    if (args[i] == null) continue;
                    if (!ps[i].ParameterType.IsInstanceOfType(args[i]))
                    { match = false; break; }
                }
                if (!match) continue;
                return m.Invoke(target, args);
            }
            throw new MissingMethodException(type.FullName, methodName);
        }

        public static List<object> ToObjectList(object enumerable)
        {
            var list = new List<object>();
            var en = enumerable as IEnumerable;
            if (en == null) return list;
            foreach (var item in en) list.Add(item);
            return list;
        }
    }

    /// <summary>EPLAN 对象查找/描述辅助（只在 LockingStep 内调用）。</summary>
    public static class EplanHelpers
    {
        public static JObject ProjectInfoJson(Project project)
        {
            var info = new JObject();
            info["projectName"] = Safe(() => project.ProjectName);
            info["projectDirectoryPath"] = Safe(() => project.ProjectDirectoryPath);
            info["projectFullName"] = Safe(() => project.ProjectFullName);
            info["projectLinkFilePath"] = Safe(() => project.ProjectLinkFilePath);
            try { info["isOpen"] = project.IsOpen; } catch { }
            try { info["isReadOnly"] = project.IsReadOnly; } catch { }
            try { info["isExclusive"] = project.IsExclusive; } catch { }
            try
            {
                var pages = project.Pages;
                info["pageCount"] = pages == null ? 0 : pages.Length;
            }
            catch (Exception ex) { info["pageCountError"] = ex.Message; }
            return info;
        }

        private static string Safe(Func<string> getter)
        {
            try { return getter(); }
            catch (Exception ex) { return "(读取失败: " + ex.Message + ")"; }
        }

        public static JObject PageInfoJson(Page page)
        {
            var info = new JObject();
            info["name"] = Safe(() => page.Name);
            info["identifyingName"] = Safe(() => page.IdentifyingName);
            try { info["pageType"] = page.PageType.ToString(); }
            catch (Exception ex) { info["pageTypeError"] = ex.Message; }
            try
            {
                var fns = page.Functions;
                info["functionCount"] = fns == null ? 0 : fns.Length;
            }
            catch { }
            // 页描述等属性反射读（属性名以官方拼写为准，容错）。
            var props = ReflectUtil.GetProp(page, "Properties");
            if (props != null)
            {
                info["description"] = ReflectUtil.GetPropString(props, "PAGE_NOMINATIOMN");
                info["designationLocation"] = ReflectUtil.GetPropString(props, "DESIGNATION_LOCATION");
                info["designationFunctionalAssignment"] =
                    ReflectUtil.GetPropString(props, "DESIGNATION_FUNCTIONALASSIGNMENT");
            }
            return info;
        }

        /// <summary>
        /// 按名找页：遍历 project.Pages 比对 Name/IdentifyingName
        /// （去空白、大小写不敏感；也容忍带/不带前导 "/"）。
        /// 找不到抛 NOT_FOUND 并列出现有页名（最多 50 个）。
        /// </summary>
        public static Page FindPage(Project project, string pageName)
        {
            var wanted = NormalizePageName(pageName);
            var existing = new JArray();
            var pages = project.Pages ?? new Page[0];
            foreach (var page in pages)
            {
                string name = null, identifying = null;
                try { name = page.Name; } catch { }
                try { identifying = page.IdentifyingName; } catch { }
                if (existing.Count < 50)
                    existing.Add(identifying ?? name ?? "(未知页名)");
                if (NormalizePageName(name) == wanted
                    || NormalizePageName(identifying) == wanted)
                    return page;
            }
            throw WorkerException.NotFound(
                "工程中找不到页：" + pageName,
                new JObject
                {
                    ["pageName"] = pageName,
                    ["existingPages"] = existing,
                    ["pageCount"] = pages.Length
                });
        }

        public static string NormalizePageName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            var s = name.Trim().Replace(" ", "").Replace("\t", "");
            if (s.StartsWith("/", StringComparison.Ordinal)) s = s.Substring(1);
            return s.ToUpperInvariant();
        }

        /// <summary>
        /// 按设备标识找功能：遍历所有页的 Functions，比对
        /// FUNC_FULLDEVICETAG / FUNC_IDENTDEVICETAG（反射读，容错；
        /// 容忍带/不带前导 "-"、大小写不敏感）。
        /// </summary>
        public static Function FindFunction(Project project, string deviceTag)
        {
            var wanted = NormalizeTag(deviceTag);
            var pages = project.Pages ?? new Page[0];
            foreach (var page in pages)
            {
                Function[] fns;
                try { fns = page.Functions; } catch { continue; }
                if (fns == null) continue;
                foreach (var fn in fns)
                {
                    if (NormalizeTag(FunctionTag(fn, "FUNC_FULLDEVICETAG")) == wanted
                        || NormalizeTag(FunctionTag(fn, "FUNC_IDENTDEVICETAG")) == wanted)
                        return fn;
                }
            }
            throw WorkerException.NotFound(
                "工程中找不到设备标识为 " + deviceTag + " 的功能。",
                new JObject { ["deviceTag"] = deviceTag });
        }

        public static string FunctionTag(Function fn, string propertyName)
        {
            try
            {
                var props = ReflectUtil.GetProp(fn, "Properties");
                return ReflectUtil.GetPropString(props, propertyName);
            }
            catch
            {
                return null;
            }
        }

        public static string NormalizeTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "";
            var s = tag.Trim().Replace(" ", "");
            if (s.StartsWith("-", StringComparison.Ordinal)) s = s.Substring(1);
            return s.ToUpperInvariant();
        }

        public static JObject FunctionInfoJson(Function fn)
        {
            var info = new JObject();
            info["fullDeviceTag"] = FunctionTag(fn, "FUNC_FULLDEVICETAG");
            info["identDeviceTag"] = FunctionTag(fn, "FUNC_IDENTDEVICETAG");
            info["code"] = FunctionTag(fn, "FUNC_CODE");
            try
            {
                var loc = fn.Location;
                info["location"] = new JObject { ["x"] = loc.X, ["y"] = loc.Y };
            }
            catch { }
            try
            {
                var page = ReflectUtil.GetProp(fn, "Page") as Page;
                if (page != null) info["page"] = Safe(() => page.IdentifyingName);
            }
            catch { }
            return info;
        }

        /// <summary>页上 placements 数量（反射 AllPlacements，容错返回 -1）。</summary>
        public static int PlacementCount(Page page)
        {
            try
            {
                var all = ReflectUtil.GetProp(page, "AllPlacements");
                return ReflectUtil.ToObjectList(all).Count;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 解析符号并构造 SymbolVariant。
        /// library 给定则只查该库；未给则枚举工程符号库逐个找。
        /// 工程符号库枚举方式未查证：反射试 Project 的符号库相关成员，
        /// 失败时要求调用方传 library。找不到抛 NOT_FOUND 并说明。
        /// </summary>
        public static SymbolVariant ResolveSymbolVariant(
            Project project, string library, string symbolName, int variantIndex,
            JArray warnings)
        {
            Symbol symbol = null;
            string usedLibrary = null;
            if (!string.IsNullOrWhiteSpace(library))
            {
                symbol = TryGetSymbol(project, library, symbolName);
                usedLibrary = library;
            }
            else
            {
                foreach (var libName in EnumerateProjectSymbolLibraries(project, warnings))
                {
                    symbol = TryGetSymbol(project, libName, symbolName);
                    if (symbol != null) { usedLibrary = libName; break; }
                }
            }
            if (symbol == null)
            {
                throw WorkerException.NotFound(
                    "找不到符号 " + symbolName
                    + (string.IsNullOrWhiteSpace(library)
                        ? "（未指定 library 且工程符号库枚举未命中；请传 library 参数，"
                          + "或先用 symbol_search 查看可用符号）。"
                        : "（库 " + library + "）。"),
                    new JObject
                    {
                        ["symbolName"] = symbolName,
                        ["library"] = library
                    });
            }
            if (usedLibrary != null && warnings != null)
                warnings.Add("符号取自库：" + usedLibrary);
            var variant = new SymbolVariant();
            variant.Initialize(symbol, variantIndex);
            return variant;
        }

        private static Symbol TryGetSymbol(Project project, string library, string symbolName)
        {
            try
            {
                var lib = new SymbolLibrary(project, library);
                try
                {
                    var sym = lib[symbolName];
                    if (sym != null) return sym;
                }
                catch { /* 索引器找不到可能抛错，继续遍历 */ }
                var symbols = lib.Symbols;
                if (symbols != null)
                {
                    foreach (var sym in symbols)
                    {
                        var name = ReflectUtil.GetPropString(sym, "Name");
                        if (string.Equals(name, symbolName, StringComparison.OrdinalIgnoreCase))
                            return sym;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[eplan-mcp-worker] symbol library '"
                    + library + "' open failed: " + ex.Message);
            }
            return null;
        }

        /// <summary>
        /// 枚举工程符号库名。官方枚举方式未查证：反射试
        /// Project.SymbolLibraries / GetSymbolLibraries 等成员；
        /// 都不行返回空并在 warnings 说明（调用方应传 library）。
        /// </summary>
        public static List<string> EnumerateProjectSymbolLibraries(Project project, JArray warnings)
        {
            var names = new List<string>();
            try
            {
                object libs = ReflectUtil.GetProp(project, "SymbolLibraries");
                if (libs == null)
                {
                    var m = project.GetType().GetMethod("GetSymbolLibraries",
                        BindingFlags.Public | BindingFlags.Instance, null,
                        Type.EmptyTypes, null);
                    if (m != null) libs = m.Invoke(project, null);
                }
                foreach (var lib in ReflectUtil.ToObjectList(libs))
                {
                    if (lib == null) continue;
                    if (lib is string) { names.Add((string)lib); continue; }
                    var name = ReflectUtil.GetPropString(lib, "Name")
                               ?? ReflectUtil.GetPropString(lib, "LibraryName");
                    if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
                }
            }
            catch (Exception ex)
            {
                if (warnings != null)
                    warnings.Add("枚举工程符号库失败（未查证 API）：" + ex.Message);
            }
            if (names.Count == 0 && warnings != null)
                warnings.Add("未能枚举工程符号库（官方枚举方式未查证）；"
                    + "如需指定符号请传 library 参数。");
            return names;
        }

        /// <summary>列出某符号库的符号名（过滤+限量）。库打不开返回 null。</summary>
        public static List<string> ListLibrarySymbols(
            Project project, string library, string query, int limit, out string error)
        {
            error = null;
            var result = new List<string>();
            try
            {
                var lib = new SymbolLibrary(project, library);
                var symbols = lib.Symbols;
                if (symbols == null) return result;
                foreach (var sym in symbols)
                {
                    var name = ReflectUtil.GetPropString(sym, "Name");
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!string.IsNullOrEmpty(query)
                        && name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    result.Add(name);
                    if (result.Count >= limit) break;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
            return result;
        }

        public static PointD Point(double x, double y)
        {
            return new PointD(x, y);
        }

        /// <summary>
        /// 写设备标识：官方 API 中 FUNC_IDENTDEVICETAG(#20005)/
        /// FUNC_IDENTNAME(#20000) 均为只读（真机 S063113 已证），
        /// 正确写入口是 FunctionBase.Name {get;set;}
        /// （eplan.help 2022 FunctionBase.Name）。同设备多功能
        /// 逐个设同一 Name 即共用标识符。写后回读校验。
        /// </summary>
        public static bool TrySetDeviceTag(Function fn, string deviceTag, JArray warnings)
        {
            if (string.IsNullOrWhiteSpace(deviceTag)) return false;
            var tag = deviceTag.Trim();
            // 纯标识（如 QF1）补前导 "-"；带结构标识（= / +）原样传。
            var name = (tag.StartsWith("-", StringComparison.Ordinal)
                        || tag.StartsWith("=", StringComparison.Ordinal)
                        || tag.StartsWith("+", StringComparison.Ordinal))
                ? tag : "-" + tag;
            try
            {
                fn.Name = name;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "写入 Function.Name=" + name + " 失败：" + ex.Message);
                return false;
            }
            var readback = FunctionTag(fn, "FUNC_IDENTDEVICETAG");
            if (NormalizeTag(readback) != NormalizeTag(tag))
                ResultUtil.Warn(warnings,
                    "Function.Name=" + name + " 已写，但回读 FUNC_IDENTDEVICETAG="
                    + (readback ?? "(null)") + " 与目标不一致，请核对结构标识。");
            return true;
        }

        /// <summary>按页名+坐标找最近功能（无标识元件的定位方式）。</summary>
        public static Function FindFunctionAt(
            Project project, string pageName, double x, double y, double tolerance)
        {
            var page = FindPage(project, pageName);
            Function best = null;
            var bestDist = double.MaxValue;
            foreach (var fn in page.Functions ?? new Function[0])
            {
                try
                {
                    var loc = fn.Location;
                    var d = Math.Sqrt((loc.X - x) * (loc.X - x)
                                      + (loc.Y - y) * (loc.Y - y));
                    if (d < bestDist) { bestDist = d; best = fn; }
                }
                catch { }
            }
            if (best == null || bestDist > tolerance)
                throw WorkerException.NotFound(
                    "页 " + pageName + " 坐标 (" + x + "," + y + ") 附近 "
                    + tolerance + "mm 内无功能（最近距离 "
                    + (best == null ? "无" : bestDist.ToString("0.##")) + "）。",
                    new JObject { ["pageName"] = pageName, ["x"] = x, ["y"] = y });
            return best;
        }
    }
}
