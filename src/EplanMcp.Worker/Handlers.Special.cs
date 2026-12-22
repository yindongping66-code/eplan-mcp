using System;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.DataModel.EObjects;
using Eplan.EplApi.DataModel.MasterData;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 特殊功能：terminal_create / plc_box_create / cable_create
    /// （Eplan.EplApi.DataModel.EObjects）。
    ///
    /// 符号不编造：symbol_name 未传时在工程符号库里按关键词
    /// （Terminal/PLC/Cable）反射枚举找第一个并在 warnings 注明所选；
    /// 找不到返回 VALIDATION_ERROR 要求传 symbol_name（+library）。
    /// Create 的实例/静态形态未逐一查证，用反射按参数匹配调用。
    /// </summary>
    public static class SpecialHandlers
    {
        private static SymbolVariant ResolveSpecialSymbol(
            Project project, Params p, string keyword, JArray warnings,
            out string usedSymbol, out string usedLibrary)
        {
            var symbolName = p.GetString("symbol_name", "symbolName", "symbol");
            var library = p.GetString("library", "symbol_library", "library_name", "libraryName");
            var variantIndex = p.GetInt(0, "variant", "variant_index", "variantIndex");
            if (!string.IsNullOrWhiteSpace(symbolName))
            {
                usedSymbol = symbolName.Trim();
                usedLibrary = library;
                return EplanHelpers.ResolveSymbolVariant(
                    project, library, usedSymbol, variantIndex, warnings);
            }
            // 未传符号：枚举工程符号库按关键词找。
            var libraries = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(library)) libraries.Add(library.Trim());
            else libraries.AddRange(
                EplanHelpers.EnumerateProjectSymbolLibraries(project, warnings));
            foreach (var libName in libraries)
            {
                string error;
                var names = EplanHelpers.ListLibrarySymbols(
                    project, libName, keyword, 1, out error);
                if (names != null && names.Count > 0)
                {
                    usedSymbol = names[0];
                    usedLibrary = libName;
                    ResultUtil.Warn(warnings,
                        "未传 symbol_name，自动选用含 \"" + keyword + "\" 的符号："
                        + libName + " / " + usedSymbol + "，请核对是否符合预期。");
                    return EplanHelpers.ResolveSymbolVariant(
                        project, libName, usedSymbol, variantIndex, warnings);
                }
            }
            throw WorkerException.Validation(
                "需要传 symbol_name（可选 library）指定符号："
                + "自动枚举未找到含 \"" + keyword + "\" 的符号"
                + "（工程符号库枚举未查证，可能需要显式 library）。"
                + "可先用 symbol_search 查看可用符号。",
                new JObject { ["field"] = "symbol_name", ["keyword"] = keyword });
        }

        /// <summary>反射调用 Create（兼容实例/静态形态，按参数类型匹配）。</summary>
        private static void InvokeCreate(object instance, string context, params object[] args)
        {
            var type = instance.GetType();
            MethodInfo best = null;
            foreach (var m in type.GetMethods(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                if (m.Name != "Create") continue;
                var ps = m.GetParameters();
                if (ps.Length != args.Length) continue;
                var match = true;
                for (var i = 0; i < ps.Length; i++)
                {
                    if (args[i] != null && !ps[i].ParameterType.IsInstanceOfType(args[i]))
                    {
                        match = false;
                        break;
                    }
                }
                if (match) { best = m; break; }
            }
            if (best == null)
                throw WorkerException.NotImplemented(
                    context + "：反射未找到参数匹配的 Create 方法（签名未查证）。",
                    new JObject { ["type"] = type.FullName, ["argCount"] = args.Length });
            try
            {
                best.Invoke(best.IsStatic ? null : instance, args);
            }
            catch (TargetInvocationException ex)
            {
                throw WorkerException.Wrap(ex, context, outcomeUnknown: true);
            }
        }

        private static void TrySetLocation(object target, double x, double y, JArray warnings)
        {
            string error;
            if (!ReflectUtil.TrySetProp(target, "Location", new PointD(x, y), out error))
                ResultUtil.Warn(warnings, "设置 Location 失败：" + error);
        }

        private static bool TrySetTagOn(object target, string tag, JArray warnings)
        {
            if (string.IsNullOrWhiteSpace(tag)) return false;
            // 设备标识正确入口 FunctionBase.Name（IDENTDEVICETAG 只读）。
            var fn = target as Function;
            if (fn != null) return EplanHelpers.TrySetDeviceTag(fn, tag, warnings);
            string error;
            if (ReflectUtil.TrySetProp(target, "Name", tag, out error))
                return true;
            ResultUtil.Warn(warnings,
                "写入 Name=" + tag + " 失败：" + error);
            return false;
        }

        // ---------- terminal_create ----------

        public static JObject TerminalCreate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var stripName = p.GetString("strip_name", "stripName", "terminal_strip",
                "terminalStrip", "strip");
            var terminalNumber = p.GetString("terminal_number", "terminalNumber",
                "number", "designation", "name", "device_tag", "deviceTag");
            var x = p.GetDouble(0, "x", "position_x", "positionX");
            var y = p.GetDouble(0, "y", "position_y", "positionY");

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                string usedSymbol, usedLibrary;
                var variant = ResolveSpecialSymbol(project, p, "Terminal", warnings,
                    out usedSymbol, out usedLibrary);

                // 找/建端子排：遍历 page.TerminalStrips（反射，成员未查证）按名匹配。
                TerminalStrip strip = null;
                var stripCreated = false;
                var strips = ReflectUtil.ToObjectList(
                    ReflectUtil.GetProp(page, "TerminalStrips"));
                foreach (var s in strips)
                {
                    var candidate = s as TerminalStrip;
                    if (candidate == null) continue;
                    if (string.IsNullOrWhiteSpace(stripName)) { strip = candidate; break; }
                    var props = ReflectUtil.GetProp(candidate, "Properties");
                    var tag = ReflectUtil.GetPropString(props, "FUNC_IDENTDEVICETAG")
                              ?? ReflectUtil.GetPropString(props, "FUNC_FULLDEVICETAG");
                    if (EplanHelpers.NormalizeTag(tag)
                        == EplanHelpers.NormalizeTag(stripName))
                    {
                        strip = candidate;
                        break;
                    }
                }
                if (strip == null)
                {
                    strip = new TerminalStrip();
                    InvokeCreate(strip, "TerminalStrip.Create(Page)", page);
                    stripCreated = true;
                    if (!string.IsNullOrWhiteSpace(stripName))
                        TrySetTagOn(strip, stripName.Trim(), warnings);
                    ResultUtil.Warn(warnings,
                        "页上未找到端子排" + (string.IsNullOrWhiteSpace(stripName)
                            ? "" : " " + stripName) + "，已新建。");
                }

                var terminal = new Terminal();
                InvokeCreate(terminal, "Terminal.Create(TerminalStrip, SymbolVariant)",
                    strip, variant);
                TrySetLocation(terminal, x, y, warnings);
                var numberWritten = false;
                if (!string.IsNullOrWhiteSpace(terminalNumber))
                {
                    // 端子号属性名未查证：依次试 FUNC_IDENTDEVICETAG /
                    // FUNC_COUNTER / FUNC_CONNECTIONDESIGNATION。
                    var props = ReflectUtil.GetProp(terminal, "Properties");
                    if (props != null)
                    {
                        foreach (var propName in new[]
                        {
                            "FUNC_IDENTDEVICETAG", "FUNC_COUNTER",
                            "FUNC_CONNECTIONDESIGNATION"
                        })
                        {
                            string error;
                            if (ReflectUtil.TrySetProp(props, propName,
                                    terminalNumber.Trim(), out error))
                            {
                                numberWritten = true;
                                ResultUtil.Warn(warnings,
                                    "端子号写入属性 " + propName
                                    + "（属性名未查证，请实机核对）。");
                                break;
                            }
                        }
                    }
                    if (!numberWritten)
                        ResultUtil.Warn(warnings,
                            "端子号 " + terminalNumber + " 未能写入（属性名未查证）。");
                }

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["stripName"] = stripName;
                r["stripCreated"] = stripCreated;
                r["terminalNumber"] = terminalNumber;
                r["terminalNumberWritten"] = numberWritten;
                r["symbolName"] = usedSymbol;
                r["library"] = usedLibrary;
                r["location"] = new JObject { ["x"] = x, ["y"] = y };
                return r;
            }, "terminal_create");
        }

        // ---------- plc_box_create ----------

        public static JObject PlcBoxCreate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.GetString("page_name", "page_name", "pageName", "page");
            var deviceTag = p.GetString("device_tag", "deviceTag", "tag", "name");
            var x = p.GetDouble(0, "x", "position_x", "positionX");
            var y = p.GetDouble(0, "y", "position_y", "positionY");

            return session.WithProject(linkPath, project =>
            {
                string usedSymbol, usedLibrary;
                var variant = ResolveSpecialSymbol(project, p, "PLC", warnings,
                    out usedSymbol, out usedLibrary);
                var plc = new PLC();
                Page page = null;
                if (!string.IsNullOrWhiteSpace(pageName))
                {
                    page = EplanHelpers.FindPage(project, pageName);
                    // 继承的 Create(Page, SymbolVariant)。
                    InvokeCreate(plc, "PLC.Create(Page, SymbolVariant)", page, variant);
                    TrySetLocation(plc, x, y, warnings);
                }
                else
                {
                    // PLC.Create(Project, SymbolVariant)：不放置到页。
                    InvokeCreate(plc, "PLC.Create(Project, SymbolVariant)", project, variant);
                    ResultUtil.Warn(warnings,
                        "未传 page_name：PLC 功能建在工程级未放置到页；"
                        + "传 page_name 可放置到指定页。");
                }
                var tagWritten = TrySetTagOn(plc, deviceTag, warnings);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                if (page != null) r["page"] = EplanHelpers.PageInfoJson(page);
                r["deviceTag"] = deviceTag;
                r["deviceTagWritten"] = tagWritten;
                r["symbolName"] = usedSymbol;
                r["library"] = usedLibrary;
                r["location"] = new JObject { ["x"] = x, ["y"] = y };
                ResultUtil.Warn(warnings,
                    "PLC 盒子/卡的完整结构（机架、插槽、IO 点）v0.1 只建 PLC 功能本身，"
                    + "其余需后续版本或人工补齐。");
                return r;
            }, "plc_box_create");
        }

        // ---------- cable_create ----------

        public static JObject CableCreate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var deviceTag = p.GetString("device_tag", "deviceTag", "tag", "name");
            var x1 = p.GetDouble(0, "x1", "start_x", "startX", "x");
            var y1 = p.GetDouble(0, "y1", "start_y", "startY", "y");
            var x2 = p.GetDouble(x1 + 100, "x2", "end_x", "endX");
            var y2 = p.GetDouble(y1, "y2", "end_y", "endY");

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                string usedSymbol, usedLibrary;
                var variant = ResolveSpecialSymbol(project, p, "Cable", warnings,
                    out usedSymbol, out usedLibrary);
                var cable = new Cable();
                // Cable.Create(Page, SymbolVariant, PointD, PointD)
                InvokeCreate(cable, "Cable.Create(Page, SymbolVariant, PointD, PointD)",
                    page, variant, new PointD(x1, y1), new PointD(x2, y2));
                var tagWritten = TrySetTagOn(cable, deviceTag, warnings);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["deviceTag"] = deviceTag;
                r["deviceTagWritten"] = tagWritten;
                r["symbolName"] = usedSymbol;
                r["library"] = usedLibrary;
                r["start"] = new JObject { ["x"] = x1, ["y"] = y1 };
                r["end"] = new JObject { ["x"] = x2, ["y"] = y2 };
                return r;
            }, "cable_create");
        }
    }
}
