using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.DataModel.Graphics;
using Eplan.EplApi.DataModel.MasterData;
using Eplan.EplApi.HEServices;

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

        /// <summary>
        /// 按标识找主功能（部件绑定用）：同名多功能时优先
        /// IsMainFunction=true（如 KM1 线圈 K，而非 SL 主触点；
        /// 2026-12-23 实测绑 SL 报 S063074 未能添加部件）。
        /// 无主功能标记时退回第一个匹配。
        /// </summary>
        public static Function FindMainFunction(Project project, string deviceTag)
        {
            var wanted = NormalizeTag(deviceTag);
            Function fallback = null;
            foreach (var page in project.Pages ?? new Page[0])
            {
                Function[] fns;
                try { fns = page.Functions; } catch { continue; }
                if (fns == null) continue;
                foreach (var fn in fns)
                {
                    if (NormalizeTag(FunctionTag(fn, "FUNC_FULLDEVICETAG")) != wanted
                        && NormalizeTag(FunctionTag(fn, "FUNC_IDENTDEVICETAG")) != wanted)
                        continue;
                    if (IsMainFunction(fn) == true) return fn;
                    if (fallback == null) fallback = fn;
                }
            }
            if (fallback != null) return fallback;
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

        /// <summary>
        /// 归一化设备标识为叶子名：剥结构标识块（=功能分配 / +位置，
        /// 含空块 "=+-QF1"）与前导 "-"，只留 "QF1"。
        /// 旧版只剥 "-"，Ident "=+-KM1" 归一化后仍带 "=+-"，
        /// 图纸校验的错选符号规则（tag.StartsWith("KM")）永不触发，
        /// FindFunction 用裸名也找不到带结构前缀的功能（2026-12-22 实测）。
        /// 标识本体含 "-"（如 -M-1）时只剥第一个结构分隔符，不取末段。
        /// </summary>
        public static string NormalizeTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "";
            var s = tag.Trim().Replace(" ", "");
            // 逐个剥 =... / +... / >... 结构块（块内容到下一个
            // +、- 或 > 为止）。">" 是嵌套/从属 DT 分隔符：页上有
            // DC 设备盒后 NameService 求值会给其余功能可见名加
            // ">+-" 前缀（2026-12-23 沙盒实测，见 EnsureDeviceTagDisplay）。
            while (s.Length > 0 && (s[0] == '=' || s[0] == '+' || s[0] == '>'))
            {
                var next = s.IndexOfAny(new[] { '+', '-', '>' }, 1);
                if (next < 0) { s = ""; break; }
                s = s.Substring(next);
            }
            if (s.StartsWith("-", StringComparison.Ordinal)) s = s.Substring(1);
            // 端子全名 "-X1:L1" 归一化到端子排叶子 "X1"。
            var colon = s.IndexOf(':');
            if (colon > 0) s = s.Substring(0, colon);
            return s.ToUpperInvariant();
        }

        /// <summary>
        /// 部件引用回读（反射 ArticleReferences，容错）。
        /// 每项尽量读 PartNumber/Variant/Count；读不到的字段省略，
        /// 不编造。空数组 = 未绑定部件（或 API 未返回引用）。
        /// </summary>
        public static JArray ArticleReferencesJson(Function fn)
        {
            var arr = new JArray();
            try
            {
                var refs = ReflectUtil.ToObjectList(
                    ReflectUtil.GetProp(fn, "ArticleReferences"));
                foreach (var r in refs)
                {
                    if (r == null) continue;
                    var o = new JObject();
                    // ArticleReference 官方属性是 PartNr / VariantNr
                    // （2026-12-23 真机实测：读 PartNumber/Variant 永远为空，
                    // 部件其实已存储，check_run 提示可证）。
                    var part = ReflectUtil.GetPropString(r, "PartNr")
                               ?? ReflectUtil.GetPropString(r, "PartNumber")
                               ?? ReflectUtil.GetPropString(r, "ArticleNumber")
                               ?? ReflectUtil.GetPropString(r, "Name");
                    if (!string.IsNullOrWhiteSpace(part))
                        o["partNumber"] = part.Trim();
                    var variant = ReflectUtil.GetPropString(r, "VariantNr")
                                  ?? ReflectUtil.GetPropString(r, "Variant");
                    if (!string.IsNullOrWhiteSpace(variant))
                        o["variant"] = variant.Trim();
                    var count = ReflectUtil.GetPropString(r, "Count")
                                ?? ReflectUtil.GetPropString(r, "Quantity");
                    if (!string.IsNullOrWhiteSpace(count))
                        o["count"] = count.Trim();
                    arr.Add(o);
                }
            }
            catch { }
            return arr;
        }

        /// <summary>功能是否已绑定非空部件号（回读为准）。</summary>
        public static bool HasBoundPart(Function fn)
        {
            foreach (JObject o in ArticleReferencesJson(fn))
            {
                var part = (string)o["partNumber"];
                if (!string.IsNullOrWhiteSpace(part)) return true;
            }
            return false;
        }

        /// <summary>主功能标记回读（反射 IsMainFunction，读不到返回 null）。</summary>
        public static bool? IsMainFunction(Function fn)
        {
            try
            {
                var v = ReflectUtil.GetProp(fn, "IsMainFunction");
                if (v is bool b) return b;
                if (v != null && bool.TryParse(v.ToString(), out var parsed))
                    return parsed;
            }
            catch { }
            return null;
        }

        public static JObject FunctionInfoJson(Function fn)
        {
            var info = new JObject();
            info["fullDeviceTag"] = FunctionTag(fn, "FUNC_FULLDEVICETAG");
            info["identDeviceTag"] = FunctionTag(fn, "FUNC_IDENTDEVICETAG");
            info["visibleDeviceTag"] = FunctionTag(fn, "FUNC_VISIBLEDEVICETAG");
            info["code"] = FunctionTag(fn, "FUNC_CODE");
            try { info["name"] = fn.Name; } catch { }
            try { info["visibleName"] = fn.VisibleName; } catch { }
            try { info["contactImageType"] = fn.ContactImageType.ToString(); } catch { }
            var isMain = IsMainFunction(fn);
            if (isMain.HasValue) info["isMainFunction"] = isMain.Value;
            info["articleReferences"] = ArticleReferencesJson(fn);
            info["hasBoundPart"] = HasBoundPart(fn);
            try
            {
                var ci = fn.ContactImage;
                if (ci != null)
                    info["contactImageLocation"] = new JObject
                    { ["x"] = ci.Location.X, ["y"] = ci.Location.Y };
            }
            catch { }
            // 符号名/库（反射，容错）：图纸校验的错选符号规则靠它。
            try
            {
                var variant = ReflectUtil.GetProp(fn, "SymbolVariant");
                var parent = variant == null ? null : ReflectUtil.GetProp(variant, "Parent");
                if (parent != null)
                {
                    info["symbolName"] = ReflectUtil.GetPropString(parent, "Name");
                    var lib = ReflectUtil.GetProp(parent, "Parent")
                              ?? ReflectUtil.GetProp(parent, "Library");
                    if (lib != null)
                        info["symbolLibrary"] = ReflectUtil.GetPropString(lib, "Name");
                }
            }
            catch { }
            info["propertyPlacements"] = PropertyPlacementsJson(fn);
            // 引脚坐标/方向/连接数回读：自锁支路对齐排查靠它
            // （PinBase.Location 为图面绝对坐标）。
            try
            {
                var pins = new JArray();
                var fnPins = fn.Pins;
                if (fnPins != null)
                    foreach (var pin in fnPins)
                    {
                        if (pin == null) continue;
                        var po = new JObject();
                        try { po["index"] = pin.Index; } catch { }
                        try { po["name"] = pin.Name; } catch { }
                        try
                        {
                            po["x"] = pin.Location.X;
                            po["y"] = pin.Location.Y;
                        }
                        catch { }
                        try { po["direction"] = pin.Direction.ToString(); } catch { }
                        try
                        {
                            var conns = pin.Connections;
                            po["connectionCount"] = conns == null ? 0 : conns.Length;
                        }
                        catch { }
                        pins.Add(po);
                    }
                info["pins"] = pins;
            }
            catch { }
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


        /// <summary>属性放置诊断清单（标识显示排查用，容错）。</summary>
        public static JArray PropertyPlacementsJson(Function fn)
        {
            var arr = new JArray();
            try
            {
                var placements = fn.PropertyPlacements;
                if (placements == null) return arr;
                foreach (var pp in placements)
                {
                    if (pp == null || arr.Count >= 32) continue;
                    var o = new JObject();
                    try { o["displayedPropertyId"] = pp.DisplayedProperty.AsInt; } catch { }
                    try { o["isVisible"] = pp.IsVisible; } catch { }
                    try { o["isSetAsVisible"] = pp.IsSetAsVisible.ToString(); } catch { }
                    try { o["height"] = pp.Height; } catch { }
                    try
                    {
                        var loc = pp.Location;
                        o["location"] = new JObject { ["x"] = loc.X, ["y"] = loc.Y };
                    }
                    catch { }
                    try { o["displayString"] = pp.GetDisplayString(); } catch { }
                    arr.Add(o);
                }
            }
            catch { }
            return arr;
        }

        private static string LeafTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "";
            var s = tag.Trim();
            var idx = s.LastIndexOf('-');
            if (idx >= 0 && idx + 1 < s.Length) s = s.Substring(idx + 1);
            return s;
        }

        /// <summary>
        /// 确保设备标识在图面显示。根因（2026-12-22 查证）：只写
        /// FunctionBase.Name 时 VisibleName 为空，符号默认显示的
        /// FUNC_VISIBLEDEVICETAG(#20010) 渲染为空串（交叉引用非空
        /// 故照常显示）。官方 Function 示例 Name/VisibleName 双写；
        /// 优先 NameService.AdjustVisibleName 按工程设置求值，
        /// 失败/仍空才直写叶子名。随后先查后建 DT 属性放置：
        /// 已有 20005/20006/20010/20215 放置只补可见开关，
        /// 没有才 SwitchLocal 后新建 20010 放置，防双份显示、幂等。
        /// </summary>
        public static JObject EnsureDeviceTagDisplay(Function fn, JArray warnings)
        {
            var info = new JObject();
            // 1) 显示名求值。
            var adjusted = false;
            try
            {
                var page = fn.Page;
                if (page != null)
                {
                    var ns = new NameService(page);
                    // 去掉不必要的工程结构/标识部件，否则可见名保留
                    // 空位置块前导符渲染成 "+-QF1"（2026-12-22 实测）。
                    string nsErr;
                    ReflectUtil.TrySetProp(ns,
                        "RemovalOfUnnecessaryProjectStructuresIsEnabled", true, out nsErr);
                    ReflectUtil.TrySetProp(ns,
                        "RemovalOfUnnecessaryDeviceTagNamePartsIsEnabled", true, out nsErr);
                    adjusted = ns.AdjustVisibleName(fn);
                }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings, "NameService.AdjustVisibleName 失败：" + ex.Message);
            }
            info["adjustVisibleName"] = adjusted;
            try
            {
                var leaf = LeafTag(FunctionTag(fn, "FUNC_IDENTDEVICETAG"));
                var vis = fn.VisibleName;
                // 干净化："+-QF1"/"=+-QF1" 这类空结构块前导符去掉，
                // 统一显示 "-QF1"；已是干净写法则不动。">+-SB1"
                // 同理：页上放过 DC 设备盒后，AdjustVisibleName 给
                // 之后放置/重求值的功能加嵌套分隔符 ">" 前缀
                // （2026-12-23 沙盒复现：DC 前放的 SB1 干净、DC 后
                // 放的 SB2/M1/PE 均为 ">+-X"，ensure_display 重求值
                // 也会把干净的 SB1 弄脏；直写 VisibleName 后本函数
                // 的 Adjust 还会再弄脏，故必须在此统一清洗，
                // 旧条件不认 ">" 是脏标识漏网根因）。
                var visTrim = (vis ?? "").Trim();
                if (leaf.Length > 0
                    && (visTrim.Length == 0
                        || visTrim.StartsWith(">", StringComparison.Ordinal)
                        || visTrim.StartsWith("+-", StringComparison.Ordinal)
                        || visTrim.StartsWith("=+", StringComparison.Ordinal)
                        || visTrim.StartsWith("+", StringComparison.Ordinal)))
                    fn.VisibleName = "-" + leaf;
                info["visibleName"] = fn.VisibleName;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings, "写入 VisibleName 失败：" + ex.Message);
            }
            info["visibleDeviceTag"] = FunctionTag(fn, "FUNC_VISIBLEDEVICETAG");

            // 2) DT 属性放置先查后建。
            try
            {
                var tagIds = new HashSet<int> { 20005, 20006, 20010, 20215 };
                Func<List<PropertyPlacement>> findTagPlacements = () =>
                {
                    var list = new List<PropertyPlacement>();
                    var all = fn.PropertyPlacements;
                    if (all != null)
                        foreach (var pp in all)
                        {
                            if (pp == null) continue;
                            try
                            {
                                if (tagIds.Contains(pp.DisplayedProperty.AsInt))
                                    list.Add(pp);
                            }
                            catch { }
                        }
                    return list;
                };
                var existing = findTagPlacements();
                info["tagPlacementCountBefore"] = existing.Count;
                var anyInvisible = false;
                foreach (var pp in existing)
                {
                    try { if (!pp.IsVisible) anyInvisible = true; } catch { }
                }
                if (existing.Count == 0 || anyInvisible)
                {
                    if (!fn.UseLocalPropertyPlacements)
                        fn.SwitchLocalPropertyPlacements(true);
                    existing = findTagPlacements();
                    if (existing.Count == 0)
                    {
                        var pp = new PropertyPlacement();
                        pp.Create(fn, 20010);
                        pp.IsVisible = true;
                        try { pp.IsSetAsVisible = Placement.Visibility.Visible; } catch { }
                        // 字高抄已有放置，抄不到用 2.5mm；位置用默认
                        // 停靠位置，仅当落在原点才偏移到元件左上。
                        var height = 2.5;
                        var all = fn.PropertyPlacements;
                        if (all != null)
                            foreach (var other in all)
                            {
                                try
                                {
                                    if (other != null && other != pp && other.Height > 0)
                                    { height = other.Height; break; }
                                }
                                catch { }
                            }
                        try { pp.Height = height; } catch { }
                        try
                        {
                            var loc = pp.Location;
                            if (Math.Abs(loc.X) < 0.001 && Math.Abs(loc.Y) < 0.001)
                                pp.Location = new PointD(fn.Location.X - 8, fn.Location.Y + 6);
                        }
                        catch { }
                        info["tagPlacementCreated"] = true;
                    }
                    else
                    {
                        foreach (var pp in existing)
                        {
                            try { pp.IsVisible = true; } catch { }
                            try { pp.IsSetAsVisible = Placement.Visibility.Visible; } catch { }
                        }
                        info["tagPlacementCreated"] = false;
                    }
                }
                else
                {
                    info["tagPlacementCreated"] = false;
                }
                info["tagPlacementCountAfter"] = findTagPlacements().Count;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings, "确保标识属性放置失败：" + ex.Message);
                info["tagPlacementError"] = ex.Message;
            }
            return info;
        }

        /// <summary>
        /// 确保中断点（红色箭头 BP）名称在图面显示。2026-12-23
        /// Arrow 版实测：只写 ip.Name 时回读 Name="=+-L1"、
        /// VisibleName 为空，图面不显示 L1。与 Function 标识同理：
        /// NameService.AdjustVisibleName(FunctionBase) 求值（官方
        /// 签名明确含 Interruption-point），仍空/带空结构前导符
        /// 则直写叶子名（中断点名显示为 L1 本身，不带 - 前缀）；
        /// 再确保 DT 类属性放置可见（已有只补开关，没有才新建
        /// 20010）。返回诊断（visibleName/放置清单）供回读核对。
        /// </summary>
        public static JObject EnsureInterruptionPointDisplay(
            InterruptionPoint ip, string leafName, JArray warnings)
        {
            var info = new JObject();
            var adjusted = false;
            try
            {
                var page = ip.Page;
                if (page != null)
                {
                    var ns = new NameService(page);
                    string nsErr;
                    ReflectUtil.TrySetProp(ns,
                        "RemovalOfUnnecessaryProjectStructuresIsEnabled", true, out nsErr);
                    ReflectUtil.TrySetProp(ns,
                        "RemovalOfUnnecessaryDeviceTagNamePartsIsEnabled", true, out nsErr);
                    adjusted = ns.AdjustVisibleName(ip);
                }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "中断点 AdjustVisibleName 失败：" + ex.Message);
            }
            info["adjustVisibleName"] = adjusted;
            try
            {
                var vis = ip.VisibleName;
                if (!string.IsNullOrWhiteSpace(leafName)
                    && (string.IsNullOrWhiteSpace(vis)
                        || vis.Trim().StartsWith(">", StringComparison.Ordinal)
                        || vis.Trim().StartsWith("+-", StringComparison.Ordinal)
                        || vis.Trim().StartsWith("=+", StringComparison.Ordinal)
                        || vis.Trim().StartsWith("+", StringComparison.Ordinal)
                        || vis.Trim().StartsWith("-", StringComparison.Ordinal)))
                    ip.VisibleName = leafName.Trim();
                info["visibleName"] = ip.VisibleName;
                info["name"] = ip.Name;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "中断点写入 VisibleName 失败：" + ex.Message);
            }
            // DT 属性放置先查后建（与 Function 同规则，防双份）。
            try
            {
                var tagIds = new HashSet<int> { 20005, 20006, 20010, 20215 };
                Func<List<PropertyPlacement>> findTagPlacements = () =>
                {
                    var list = new List<PropertyPlacement>();
                    var all = ip.PropertyPlacements;
                    if (all != null)
                        foreach (var pp in all)
                        {
                            if (pp == null) continue;
                            try
                            {
                                if (tagIds.Contains(pp.DisplayedProperty.AsInt))
                                    list.Add(pp);
                            }
                            catch { }
                        }
                    return list;
                };
                var existing = findTagPlacements();
                info["tagPlacementCountBefore"] = existing.Count;
                var anyInvisible = false;
                foreach (var pp in existing)
                {
                    try { if (!pp.IsVisible) anyInvisible = true; } catch { }
                }
                if (existing.Count == 0 || anyInvisible)
                {
                    if (!ip.UseLocalPropertyPlacements)
                        ip.SwitchLocalPropertyPlacements(true);
                    existing = findTagPlacements();
                    if (existing.Count == 0)
                    {
                        var pp = new PropertyPlacement();
                        pp.Create(ip, 20010);
                        pp.IsVisible = true;
                        try { pp.IsSetAsVisible = Placement.Visibility.Visible; } catch { }
                        try { pp.Height = 2.5; } catch { }
                        try
                        {
                            var loc = pp.Location;
                            if (Math.Abs(loc.X) < 0.001 && Math.Abs(loc.Y) < 0.001)
                                pp.Location = new PointD(ip.Location.X + 2, ip.Location.Y + 2);
                        }
                        catch { }
                        info["tagPlacementCreated"] = true;
                    }
                    else
                    {
                        foreach (var pp in existing)
                        {
                            try { pp.IsVisible = true; } catch { }
                            try { pp.IsSetAsVisible = Placement.Visibility.Visible; } catch { }
                        }
                        info["tagPlacementCreated"] = false;
                    }
                }
                else info["tagPlacementCreated"] = false;
                var placements = new JArray();
                foreach (var pp in findTagPlacements())
                {
                    var po = new JObject();
                    try { po["displayedPropertyId"] = pp.DisplayedProperty.AsInt; } catch { }
                    try { po["isVisible"] = pp.IsVisible; } catch { }
                    try { po["displayString"] = pp.GetDisplayString(); } catch { }
                    try
                    {
                        po["x"] = pp.Location.X;
                        po["y"] = pp.Location.Y;
                    }
                    catch { }
                    placements.Add(po);
                }
                info["tagPlacements"] = placements;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "确保中断点名称属性放置失败：" + ex.Message);
                info["tagPlacementError"] = ex.Message;
            }
            return info;
        }

        /// <summary>
        /// 回读符号的自动连接线段（GraphicalConnections）：中断点
        /// 与相邻引脚的连接不进 Pin.Connections（2026-12-23 沙盒
        /// 实测 BP/BPIN/BPOUT 各变体/间距 pin 连接数恒为 0），
        /// 是否真连通以自动连接线段为准。反射 dump 每段的公开
        /// 属性（端点坐标等），结构未查证不编造字段名。
        /// </summary>
        public static JArray GraphicalConnectionsJson(SymbolReference sr)
        {
            var arr = new JArray();
            try
            {
                var conns = ReflectUtil.GetProp(sr, "GraphicalConnections");
                foreach (var gc in ReflectUtil.ToObjectList(conns))
                {
                    if (gc == null) continue;
                    var o = new JObject();
                    foreach (var prop in gc.GetType().GetProperties(
                        BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (prop.GetIndexParameters().Length > 0 || !prop.CanRead)
                            continue;
                        try
                        {
                            var v = prop.GetValue(gc, null);
                            if (v == null) continue;
                            if (v is PointD)
                            {
                                var pt = (PointD)v;
                                o[prop.Name] = new JObject
                                {
                                    ["x"] = pt.X, ["y"] = pt.Y
                                };
                            }
                            else if (v is string || v is bool
                                || v is int || v is double || v is float
                                || v.GetType().IsEnum)
                                o[prop.Name] = v.ToString();
                            else
                            {
                                // 嵌套对象（如线段端点）：只取 X/Y。
                                var x = ReflectUtil.GetProp(v, "X");
                                var y = ReflectUtil.GetProp(v, "Y");
                                if (x != null && y != null)
                                    o[prop.Name] = new JObject
                                    {
                                        ["x"] = Convert.ToDouble(x),
                                        ["y"] = Convert.ToDouble(y)
                                    };
                            }
                        }
                        catch { }
                    }
                    arr.Add(o);
                }
            }
            catch { }
            return arr;
        }

        /// <summary>
        /// 隐藏设备标识图面显示（不改标识本身）：同设备多功能
        /// （如 KM1 三极 3×SL）只让一个显示 -KM1，其余隐藏，
        /// 避免三个标签挤在一起（2026-12-22 用户投诉）。
        /// 把 DT 类属性放置（20005/20006/20010/20215）设为不可见。
        /// </summary>
        public static int HideDeviceTagDisplay(Function fn, JArray warnings)
        {
            var hidden = 0;
            try
            {
                if (!fn.UseLocalPropertyPlacements)
                    fn.SwitchLocalPropertyPlacements(true);
                var tagIds = new HashSet<int> { 20005, 20006, 20010, 20215 };
                var all = fn.PropertyPlacements;
                if (all != null)
                    foreach (var pp in all)
                    {
                        if (pp == null) continue;
                        try
                        {
                            if (!tagIds.Contains(pp.DisplayedProperty.AsInt)) continue;
                            pp.IsVisible = false;
                            try { pp.IsSetAsVisible = Placement.Visibility.Invisible; }
                            catch { }
                            hidden++;
                        }
                        catch { }
                    }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings, "隐藏标识显示失败：" + ex.Message);
            }
            return hidden;
        }

        /// <summary>
        /// 给端子排定义赋有效功能定义：TerminalStrip.Create(Page)
        /// 建出的定义类别为 TerminalDefText(102) 但 group/id=-1，
        /// check_run 报"无有效功能定义 102/-1/-1"。从工程功能
        /// 定义库枚举同类别定义并赋给 strip.FunctionDefinition。
        /// 返回诊断（category/group/id/name），失败 warning 不假装。
        /// </summary>
        public static JObject AssignTerminalStripDefinition(
            Project project, Function strip, JArray warnings)
        {
            var diag = new JObject();
            try
            {
                var before = strip.FunctionDefinition;
                if (before != null)
                {
                    diag["beforeCategory"] = before.FunctionCategory.ToString();
                    diag["beforeGroup"] = before.Group;
                    diag["beforeId"] = before.Id;
                }
                var lib = project.FunctionDefinitionLibrary;
                var defs = lib == null ? null : lib.FunctionDefinitions;
                FunctionDefinition chosen = null;
                if (defs != null)
                    foreach (var def in defs)
                    {
                        if (def == null) continue;
                        try
                        {
                            if (def.FunctionCategory == Eplan.EplApi.Base.Enums.FunctionCategory.TerminalDefText
                                && def.Group >= 0 && def.Id >= 0)
                            { chosen = def; break; }
                        }
                        catch { }
                    }
                if (chosen == null)
                {
                    ResultUtil.Warn(warnings,
                        "功能定义库中未找到有效 TerminalDefText 定义，"
                        + "端子排定义仍可能报 102/-1/-1。");
                    diag["assigned"] = false;
                    return diag;
                }
                strip.FunctionDefinition = chosen;
                var after = strip.FunctionDefinition;
                diag["assigned"] = true;
                diag["category"] = after.FunctionCategory.ToString();
                diag["group"] = after.Group;
                diag["id"] = after.Id;
                try { diag["name"] = after.Name == null ? null : after.Name.ToString(); } catch { }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "赋端子排功能定义失败：" + ex.Message);
                diag["assigned"] = false;
                diag["error"] = ex.Message;
            }
            return diag;
        }

        /// <summary>抑制交叉引用显示（FUNC_SUPPRESSCROSSREFERENCE）。</summary>
        public static bool SuppressCrossReference(Function fn, JArray warnings)
        {
            try
            {
                var props = ReflectUtil.GetProp(fn, "Properties");
                string error = null;
                if (props != null && ReflectUtil.TrySetProp(props,
                        "FUNC_SUPPRESSCROSSREFERENCE", true, out error))
                    return true;
                ResultUtil.Warn(warnings,
                    "抑制交叉引用失败：" + error);
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "抑制交叉引用失败：" + ex.Message);
            }
            return false;
        }

        /// <summary>隐藏全部属性放置（端子排定义不占图面）。</summary>
        public static int HideAllPropertyPlacements(Function fn, JArray warnings)
        {
            var hidden = 0;
            try
            {
                if (!fn.UseLocalPropertyPlacements)
                    fn.SwitchLocalPropertyPlacements(true);
                var all = fn.PropertyPlacements;
                if (all != null)
                    foreach (var pp in all)
                    {
                        if (pp == null) continue;
                        try
                        {
                            pp.IsVisible = false;
                            try { pp.IsSetAsVisible = Placement.Visibility.Invisible; }
                            catch { }
                            hidden++;
                        }
                        catch { }
                    }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings, "隐藏属性放置失败：" + ex.Message);
            }
            return hidden;
        }

        /// <summary>
        /// 确保某属性在图面有可见放置（如端子代号 20030 显示 L1）：
        /// 已有放置只补可见开关，没有才 SwitchLocal 后新建，
        /// 位置偏移到元件左上（dx/dy 相对元件原点）。
        /// </summary>
        public static bool EnsurePropertyDisplay(Function fn, int propertyId,
            double dx, double dy, JArray warnings)
        {
            try
            {
                Func<List<PropertyPlacement>> find = () =>
                {
                    var list = new List<PropertyPlacement>();
                    var all = fn.PropertyPlacements;
                    if (all != null)
                        foreach (var pp in all)
                        {
                            if (pp == null) continue;
                            try
                            {
                                if (pp.DisplayedProperty.AsInt == propertyId)
                                    list.Add(pp);
                            }
                            catch { }
                        }
                    return list;
                };
                var existing = find();
                if (existing.Count == 0)
                {
                    if (!fn.UseLocalPropertyPlacements)
                        fn.SwitchLocalPropertyPlacements(true);
                    existing = find();
                }
                if (existing.Count == 0)
                {
                    var pp = new PropertyPlacement();
                    pp.Create(fn, propertyId);
                    pp.IsVisible = true;
                    try { pp.IsSetAsVisible = Placement.Visibility.Visible; } catch { }
                    try { pp.Height = 2.5; } catch { }
                    try
                    {
                        pp.Location = new PointD(fn.Location.X + dx, fn.Location.Y + dy);
                    }
                    catch { }
                    return true;
                }
                foreach (var pp in existing)
                {
                    try { pp.IsVisible = true; } catch { }
                    try { pp.IsSetAsVisible = Placement.Visibility.Visible; } catch { }
                }
                return true;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "确保属性 " + propertyId + " 显示失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 写索引属性（如 FUNC_CONNECTIONDESIGNATION[1] 连接点代号）。
        /// PropertyList 索引/非索引双重载必须精确匹配索引重载。
        /// </summary>
        public static bool TrySetIndexedProp(
            object props, string name, int index, object value, out string error)
        {
            error = null;
            try
            {
                var prop = ReflectUtil.FindProperty(props.GetType(), name, indexed: true);
                if (prop != null)
                {
                    var pv = prop.GetValue(props, new object[] { index })
                        as PropertyValue;
                    if (pv == null) { error = "PropertyValue 为 null：" + name; return false; }
                    ReflectUtil.SetPropertyValue(pv, value);
                    return true;
                }
                prop = ReflectUtil.FindProperty(props.GetType(), name, indexed: false);
                if (prop == null) { error = "属性不存在：" + name; return false; }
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
                while (inner is TargetInvocationException && inner.InnerException != null)
                    inner = inner.InnerException;
                error = inner.Message;
                return false;
            }
        }

        /// <summary>
        /// 批量写连接点代号 FUNC_CONNECTIONDESIGNATION[1..n]（#20022）。
        /// 缺代号是 check_run "功能无连接点代号" error 的根源
        /// （模板图实测 29 个）。values 与引脚顺序对应，多余截断、
        /// 不足按序号补。返回实际写入个数。
        /// </summary>
        public static int TrySetConnectionDesignations(
            Function fn, string[] values, JArray warnings)
        {
            var written = 0;
            try
            {
                var props = ReflectUtil.GetProp(fn, "Properties");
                if (props == null) return 0;
                var pinCount = 0;
                try
                {
                    var pins = fn.Pins;
                    pinCount = pins == null ? 0 : pins.Length;
                }
                catch { }
                var count = pinCount > 0 ? pinCount
                    : (values == null ? 0 : values.Length);
                for (var i = 0; i < count; i++)
                {
                    var value = values != null && i < values.Length
                        && !string.IsNullOrWhiteSpace(values[i])
                        ? values[i] : (i + 1).ToString();
                    string error;
                    if (TrySetIndexedProp(props, "FUNC_CONNECTIONDESIGNATION",
                            i + 1, value, out error))
                        written++;
                    else
                        ResultUtil.Warn(warnings,
                            "写连接点代号[" + (i + 1) + "]=" + value
                            + " 失败：" + error);
                }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings, "批量写连接点代号失败：" + ex.Message);
            }
            return written;
        }

        /// <summary>
        /// 写连接点逻辑「允许的目标数」FUNC_LOGDEF_DESTINATIONCOUNT
        /// (#20324，索引与引脚顺序对应，0/负数=不写保留功能定义
        /// 默认)。check_run P005025「一个连接点的连接过多」的官方
        /// 修复之一就是按实际分支需求调高该值：T 节点分支网在
        /// 连接生成时按目标指定分解成引脚对连接，分支可能集中到
        /// 网内任一引脚（如正反转进线母线 5 引脚网、QF 出线分
        /// KM1/KM2 两支），功能定义默认目标数不足即报 error。
        /// 调用方须按网的实际最大分支度给值，不得无条件放大掩盖
        /// 误连（如相间短路时实际目标数仍会超限保留报错）。
        /// 返回实际写入个数，失败逐项进 warnings。
        /// </summary>
        public static int TrySetPinTargetCounts(
            Function fn, int[] counts, JArray warnings)
        {
            if (counts == null || counts.Length == 0) return 0;
            var written = 0;
            try
            {
                var props = ReflectUtil.GetProp(fn, "Properties");
                if (props == null)
                {
                    ResultUtil.Warn(warnings,
                        "写允许目标数失败：Function.Properties 为空。");
                    return 0;
                }
                for (var i = 0; i < counts.Length; i++)
                {
                    if (counts[i] <= 0) continue;
                    string error;
                    if (TrySetIndexedProp(props,
                            "FUNC_LOGDEF_DESTINATIONCOUNT",
                            i + 1, counts[i], out error))
                        written++;
                    else
                        ResultUtil.Warn(warnings,
                            "写允许目标数[" + (i + 1) + "]=" + counts[i]
                            + " 失败：" + error);
                }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "批量写允许目标数失败：" + ex.Message);
            }
            return written;
        }

        /// <summary>
        /// 触点映像控制：Function.ContactImageType
        /// None=删除映像对象（防页底堆叠）/ InPath=页底路径内 /
        /// OnComponent=元件旁。mode: none|in_path|on_component。
        /// </summary>
        public static bool TrySetContactImage(Function fn, string mode, JArray warnings)
        {
            if (string.IsNullOrWhiteSpace(mode)) return false;
            var m = mode.Trim().ToLowerInvariant().Replace("-", "_");
            try
            {
                if (m == "none" || m == "off")
                    fn.ContactImageType =
                        Eplan.EplApi.DataModel.Graphics.ContactImage.Enums.ContactImageType.None;
                else if (m == "in_path" || m == "inpath")
                    fn.ContactImageType =
                        Eplan.EplApi.DataModel.Graphics.ContactImage.Enums.ContactImageType.InPath;
                else if (m == "on_component" || m == "oncomponent")
                    fn.ContactImageType =
                        Eplan.EplApi.DataModel.Graphics.ContactImage.Enums.ContactImageType.OnComponent;
                else
                {
                    ResultUtil.Warn(warnings,
                        "contact_image 须为 none|in_path|on_component：" + mode);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings, "设置 ContactImageType 失败：" + ex.Message);
                return false;
            }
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
            // 显示名 + DT 属性放置（否则标识图面不显示）。
            EnsureDeviceTagDisplay(fn, warnings);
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
