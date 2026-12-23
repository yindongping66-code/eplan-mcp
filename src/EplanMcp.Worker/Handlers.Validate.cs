using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.DataModel.EObjects;
using Eplan.EplApi.DataModel.MasterData;
using Eplan.EplApi.HEServices;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 符号语义目录 / 图纸校验 / 起保停电路模板。
    /// 针对 2026-12-22 起保停实测暴露的画图层问题：
    /// KM 主触点拆 3 个 S、无进电、触点映像页底堆叠、标识 +- 前缀、
    /// 多试错页同名交叉引用乱。校验工具把这些变成结构化问题清单，
    /// 模板工具一键生成带进电的干净起保停页。
    /// </summary>
    public static class ValidateHandlers
    {
        // ---------- symbol_catalog ----------

        public static JObject SymbolCatalogTool(Params p)
        {
            var warnings = new JArray();
            var query = p.GetString("query", "keyword", "key");
            var r = ResultUtil.NewResult(warnings);
            r["query"] = query;
            r["entries"] = SymbolCatalog.ToJson(query);
            r["count"] = ((JArray)r["entries"]).Count;
            r["note"] = "verified: measured=真机放置验证，exists=库中实测存在，"
                + "inferred=推测用前沙盒验证。画图选符号先查本目录，"
                + "不要按符号名猜语义。";
            return r;
        }

        // ---------- drawing_validate ----------

        private sealed class FnInfo
        {
            public Function Fn;
            public string Page, Tag, Ident, Visible, Symbol;
            public double X, Y;
        }

        public static JObject DrawingValidate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageFilter = p.GetString("page_name", "pageName", "page");
            var requireParts = p.GetBool(false,
                "require_parts", "requireParts", "check_parts", "checkParts");
            return session.WithProject(linkPath, project =>
            {
                var issues = new JArray();
                var infos = new List<FnInfo>();
                var interruptionPoints = new JArray();
                var pinsViaInterruptionPoint = new JArray();
                var pagesChecked = new JArray();

                foreach (var page in project.Pages ?? new Page[0])
                {
                    string pageName = null;
                    try { pageName = page.IdentifyingName ?? page.Name; } catch { }
                    if (!string.IsNullOrWhiteSpace(pageFilter)
                        && EplanHelpers.NormalizePageName(pageName)
                           != EplanHelpers.NormalizePageName(pageFilter))
                        continue;
                    pagesChecked.Add(pageName);
                    Function[] fns;
                    try { fns = page.Functions ?? new Function[0]; }
                    catch { continue; }
                    foreach (var fn in fns)
                    {
                        var info = new FnInfo { Fn = fn, Page = pageName };
                        info.Ident = EplanHelpers.FunctionTag(fn, "FUNC_IDENTDEVICETAG");
                        info.Tag = EplanHelpers.NormalizeTag(info.Ident);
                        info.Visible = EplanHelpers.FunctionTag(fn, "FUNC_VISIBLEDEVICETAG");
                        try
                        {
                            var variant = ReflectUtil.GetProp(fn, "SymbolVariant");
                            var parent = variant == null ? null
                                : ReflectUtil.GetProp(variant, "Parent");
                            if (parent != null)
                                info.Symbol = ReflectUtil.GetPropString(parent, "Name");
                        }
                        catch { }
                        try { info.X = fn.Location.X; info.Y = fn.Location.Y; }
                        catch { }
                        infos.Add(info);
                    }
                    // 中断点（红色箭头 BP）是 FunctionBase 不是 Function，
                    // 不在 page.Functions 里，从 AllPlacements 收集。
                    try
                    {
                        var all = ReflectUtil.GetProp(page, "AllPlacements");
                        foreach (var pl in ReflectUtil.ToObjectList(all))
                        {
                            var ip = pl as InterruptionPoint;
                            if (ip == null) continue;
                            string ipName = null, ipSymbol = null;
                            try { ipName = ip.Name; } catch { }
                            try
                            {
                                var v = ReflectUtil.GetProp(ip, "SymbolVariant");
                                var parent = v == null ? null
                                    : ReflectUtil.GetProp(v, "Parent");
                                if (parent != null)
                                    ipSymbol = ReflectUtil.GetPropString(parent, "Name");
                            }
                            catch { }
                            var ipo = new JObject
                            {
                                ["page"] = pageName,
                                ["name"] = ipName,
                                // 回读名带结构前缀（=+-L1），归一化
                                // 后才是电位名 L1，进电判定用它。
                                ["normalizedName"] =
                                    EplanHelpers.NormalizeTag(ipName),
                                ["symbol"] = ipSymbol
                            };
                            try { ipo["visibleName"] = ip.VisibleName; }
                            catch { }
                            try
                            {
                                ipo["x"] = ip.Location.X;
                                ipo["y"] = ip.Location.Y;
                            }
                            catch { }
                            // 自动连接线段回读：中断点连接不进
                            // Pin.Connections，以线段为连通证据。
                            var gcs = EplanHelpers.GraphicalConnectionsJson(ip);
                            ipo["graphicalConnectionCount"] = gcs.Count;
                            ipo["graphicalConnections"] = gcs;
                            var pps = new JArray();
                            try
                            {
                                var allPp = ip.PropertyPlacements;
                                if (allPp != null)
                                    foreach (var pp in allPp)
                                    {
                                        if (pp == null) continue;
                                        var po = new JObject();
                                        try { po["displayedPropertyId"] = pp.DisplayedProperty.AsInt; } catch { }
                                        try { po["isVisible"] = pp.IsVisible; } catch { }
                                        try { po["displayString"] = pp.GetDisplayString(); } catch { }
                                        pps.Add(po);
                                    }
                            }
                            catch { }
                            ipo["propertyPlacements"] = pps;
                            interruptionPoints.Add(ipo);
                        }
                    }
                    catch { }
                }

                // 1) 进电缺失：无电位/中断点/进线端子符号且无 L1/L/N 标识。
                var hasPower = false;
                foreach (var i in infos)
                {
                    var s = (i.Symbol ?? "").ToUpperInvariant();
                    var t = (i.Ident ?? "").ToUpperInvariant();
                    // 端子代号（L1/L2/L3/L/N）存在 FUNC_PINORTERMINALNUMBER
                    // (#20030) / FUNC_TERMINALDESIGNATION，不在 Ident 里。
                    var termDesig = (EplanHelpers.FunctionTag(i.Fn,
                            "FUNC_PINORTERMINALNUMBER") ?? "")
                        + "|" + (EplanHelpers.FunctionTag(i.Fn,
                            "FUNC_TERMINALDESIGNATION") ?? "");
                    if (s == "PDEF" || s.StartsWith("PDP") || s.StartsWith("TP")
                        || s == "X" || s == "X2"
                        || t.Contains("L1") || t.Contains("L2") || t.Contains("L3")
                        || termDesig.Contains("L1") || termDesig.Contains("L2")
                        || termDesig.Contains("L3"))
                        hasPower = true;
                }
                // 红色箭头中断点（BP，命名 L1/L2/L3/L/N）也是进电。
                // 回读名带 =+- 结构前缀，必须归一化后判定
                // （2026-12-23 Arrow 版误报 NO_POWER_INFEED）。
                foreach (JObject ipo in interruptionPoints)
                {
                    var n = (string)ipo["normalizedName"] ?? "";
                    var sym = ((string)ipo["symbol"] ?? "").ToUpperInvariant();
                    if (sym.StartsWith("BP")
                        && (n == "L1" || n == "L2" || n == "L3"
                            || n == "L" || n == "N"))
                        hasPower = true;
                    // 中断点名称图面未显示（VisibleName 空/带前导符）。
                    var vis = ((string)ipo["visibleName"] ?? "").Trim();
                    if (n.Length > 0
                        && (vis.Length == 0
                            || vis.StartsWith("+-", StringComparison.Ordinal)
                            || vis.StartsWith("=+", StringComparison.Ordinal)))
                        AddIssue(issues, "warning",
                            "INTERRUPTION_POINT_NAME_NOT_DISPLAYED",
                            "中断点 " + ipo["name"] + " 名称图面未显示"
                            + "（VisibleName=" + vis + "），应显示 " + n + "。",
                            (string)ipo["page"], (string)ipo["name"], null);
                }
                if (infos.Count > 0 && !hasPower)
                    AddIssue(issues, "error", "NO_POWER_INFEED",
                        "图纸无进电：未找到箭头中断点(BP 命名 L1/L2/L3/L/N)"
                        + "/电位定义点(PDEF)/进线端子(X)"
                        + "，主回路应有 L1/L2/L3、控制回路应有 L/N 进线。",
                        null, null, null);

                // 2) 同名标识同符号跨页重复（试错页残留导致交叉引用乱）。
                var byTagSymbol = new Dictionary<string, HashSet<string>>();
                foreach (var i in infos)
                {
                    if (string.IsNullOrEmpty(i.Tag) || string.IsNullOrEmpty(i.Symbol))
                        continue;
                    var key = i.Tag + "|" + i.Symbol.ToUpperInvariant();
                    HashSet<string> set;
                    if (!byTagSymbol.TryGetValue(key, out set))
                        byTagSymbol[key] = set = new HashSet<string>();
                    set.Add(i.Page ?? "");
                }
                foreach (var kv in byTagSymbol)
                {
                    if (kv.Value.Count > 1)
                        AddIssue(issues, "warning", "DUPLICATE_TAG_ACROSS_PAGES",
                            "标识 " + kv.Key.Split('|')[0] + " 的同类符号 "
                            + kv.Key.Split('|')[1] + " 出现在 " + kv.Value.Count
                            + " 页（" + string.Join(", ", new List<string>(kv.Value).ToArray())
                            + "），疑似试错页残留，交叉引用会混乱。",
                            null, kv.Key.Split('|')[0], null);
                }

                // 自锁辅助触点豁免：同页同标识已有 SL 主触点时，
                // S 触点是自锁辅助而非错选主触点，不报 WRONG_SYMBOL_ROLE。
                var mainContactKeys = new HashSet<string>();
                foreach (var i in infos)
                    if ((i.Symbol ?? "").ToUpperInvariant() == "SL")
                        mainContactKeys.Add((i.Page ?? "") + "|" + (i.Tag ?? ""));

                foreach (var i in infos)
                {
                    // 3) 标识未显示 / 前缀不干净。
                    if (!string.IsNullOrEmpty(i.Tag)
                        && string.IsNullOrWhiteSpace(i.Visible))
                        AddIssue(issues, "warning", "TAG_NOT_DISPLAYED",
                            "标识 " + i.Ident + " 图面未显示（VisibleDeviceTag 为空），"
                            + "用 function_set_properties ensure_display 补显示。",
                            i.Page, i.Ident, i);
                    else if (!string.IsNullOrWhiteSpace(i.Visible)
                        && (i.Visible.Trim().StartsWith("+-", StringComparison.Ordinal)
                            || i.Visible.Trim().StartsWith("=+", StringComparison.Ordinal)))
                        AddIssue(issues, "warning", "TAG_PREFIX_DIRTY",
                            "标识显示为 " + i.Visible.Trim()
                            + "，含空结构块前导符，应为 -" + i.Tag + "。",
                            i.Page, i.Ident, i);

                    // 4) 错选符号启发式（目录避坑规则）。
                    var sym = (i.Symbol ?? "").ToUpperInvariant();
                    var tag = i.Tag ?? "";
                    if (sym == "S" && tag.StartsWith("KM")
                        && !mainContactKeys.Contains((i.Page ?? "") + "|" + tag))
                        AddIssue(issues, "warning", "WRONG_SYMBOL_ROLE",
                            tag + " 用普通辅助触点 S，接触器主触点应用 SL（功率触点）；"
                            + "若此为自锁辅助触点可忽略。",
                            i.Page, i.Ident, i);
                    if ((sym == "SSN" || sym == "SON") && tag.StartsWith("SB"))
                        AddIssue(issues, "warning", "WRONG_SYMBOL_ROLE",
                            tag + " 用 " + sym + "（凸轮开关），按钮应用 SSD(NO)/SOD(NC)。",
                            i.Page, i.Ident, i);
                    if (sym.StartsWith("FTR") && tag.StartsWith("FR"))
                        AddIssue(issues, "warning", "WRONG_SYMBOL_ROLE",
                            tag + " 用 " + sym + "（熔断器式隔离开关），热继应用 FT3/FT1。",
                            i.Page, i.Ident, i);
                    if (sym == "Q3" && tag.StartsWith("QF"))
                        AddIssue(issues, "warning", "WRONG_SYMBOL_ROLE",
                            tag + " 用 Q3（负荷开关），断路器应用 FA3/QL3。",
                            i.Page, i.Ident, i);

                    // 5) 触点映像页底堆叠。
                    try
                    {
                        var cit = i.Fn.ContactImageType.ToString();
                        if (cit == "InPath")
                        {
                            var ci = i.Fn.ContactImage;
                            AddIssue(issues, "warning", "CONTACT_IMAGE_IN_PATH",
                                (i.Ident ?? tag) + " 触点映像为 InPath（页底路径内）"
                                + (ci == null ? "" : "，位置 (" + ci.Location.X
                                    + "," + ci.Location.Y + ")")
                                + "，多台设备会在页底堆叠；建议 contact_image=none 或 on_component。",
                                i.Page, i.Ident, i);
                        }
                    }
                    catch { }

                    // 6) 未连接引脚（逻辑 Connection 为准，非图形线）。
                    try
                    {
                        var pins = i.Fn.Pins;
                        if (pins != null)
                        {
                            var unconnected = new JArray();
                            foreach (var pin in pins)
                            {
                                try
                                {
                                    // Undefined 方向引脚是端子鞍型跳线
                                    // 内部连接点（X 端子实测 pins 2/3），
                                    // 本就不接外部线，不算未连接。
                                    if (pin.Direction.ToString() == "Undefined")
                                        continue;
                                    var conns = pin.Connections;
                                    if (conns == null || conns.Length == 0)
                                    {
                                        // 中断点箭头连接不进
                                        // Pin.Connections（沙盒实测各
                                        // 变体/间距恒为 0）：引脚方向
                                        // 正对同页中断点且任一侧有自动
                                        // 连接线段回读时，视为经中断点
                                        // 连通（电位由中断点名推断），
                                        // 不报未连接，记入结果清单。
                                        var pinAbsX = i.X + pin.Location.X;
                                        var pinAbsY = i.Y + pin.Location.Y;
                                        var dir = pin.Direction.ToString();
                                        JObject viaIp = null;
                                        foreach (JObject ipo in interruptionPoints)
                                        {
                                            if ((string)ipo["page"] != i.Page)
                                                continue;
                                            double ipX, ipY;
                                            try
                                            {
                                                ipX = (double)ipo["x"];
                                                ipY = (double)ipo["y"];
                                            }
                                            catch { continue; }
                                            var aligned =
                                                (dir == "Up" && Math.Abs(ipX - pinAbsX) < 0.6 && ipY > pinAbsY)
                                                || (dir == "Down" && Math.Abs(ipX - pinAbsX) < 0.6 && ipY < pinAbsY)
                                                || (dir == "Left" && Math.Abs(ipY - pinAbsY) < 0.6 && ipX < pinAbsX)
                                                || (dir == "Right" && Math.Abs(ipY - pinAbsY) < 0.6 && ipX > pinAbsX);
                                            if (!aligned) continue;
                                            var ipSegs = 0;
                                            try { ipSegs = (int)ipo["graphicalConnectionCount"]; } catch { }
                                            var fnSegs = EplanHelpers
                                                .GraphicalConnectionsJson(i.Fn).Count;
                                            if (ipSegs > 0 || fnSegs > 0)
                                            { viaIp = ipo; break; }
                                        }
                                        if (viaIp != null)
                                        {
                                            pinsViaInterruptionPoint.Add(
                                                new JObject
                                                {
                                                    ["page"] = i.Page,
                                                    ["deviceTag"] = i.Ident,
                                                    ["pinIndex"] = pin.Index,
                                                    ["pinName"] = SafeStr(() => pin.Name),
                                                    ["interruptionPoint"] = viaIp["normalizedName"],
                                                    ["ipGraphicalConnectionCount"] = viaIp["graphicalConnectionCount"]
                                                });
                                            continue;
                                        }
                                        var po = new JObject
                                        {
                                            ["index"] = pin.Index,
                                            ["name"] = SafeStr(() => pin.Name)
                                        };
                                        // 引脚绝对坐标/方向：分支对齐排查
                                        // 直接看这里，不用再沙盒试错。
                                        try
                                        {
                                            po["x"] = pin.Location.X;
                                            po["y"] = pin.Location.Y;
                                        }
                                        catch { }
                                        try { po["direction"] = pin.Direction.ToString(); }
                                        catch { }
                                        unconnected.Add(po);
                                    }
                                }
                                catch { }
                            }
                            if (unconnected.Count > 0)
                            {
                                var issue = AddIssue(issues, "warning", "UNCONNECTED_PIN",
                                    (i.Ident ?? tag) + " 有 " + unconnected.Count
                                    + " 个引脚无逻辑连接（先跑 connection_generate 再校验；"
                                    + "图形线不算逻辑连接）。",
                                    i.Page, i.Ident, i);
                                issue["pins"] = unconnected;
                            }
                        }
                    }
                    catch { }
                }

                // 6b) 自锁并联范围：KM 自锁辅助触点(S)必须只并联
                // SB2 启动按钮两端，不能跨 SB1 停止按钮（跨了按停止
                // 也断不开）。判据：自锁触点中心 Y 应与 SB2 中心 Y
                // 对齐（容差 12mm），且其上引脚低于 SB1 下引脚。
                // 2026-12-23 用户反馈 Final2 自锁支路画法不对后加入：
                // 支路节点压在 SB2 引脚上、横线穿符号，现模板改矩形
                // 支路（节点在 SB2 上下方的竖线上），本校验防跨 SB1。
                foreach (var pageGroup in GroupByPage(infos))
                {
                    FnInfo sb1 = null, sb2 = null;
                    var auxes = new List<FnInfo>();
                    foreach (var i in pageGroup.Value)
                    {
                        var sym2 = (i.Symbol ?? "").ToUpperInvariant();
                        if (sym2 == "SOD" && (i.Tag ?? "").StartsWith("SB")) sb1 = i;
                        if (sym2 == "SSD" && (i.Tag ?? "").StartsWith("SB")) sb2 = i;
                        if (sym2 == "S" && (i.Tag ?? "").StartsWith("KM")) auxes.Add(i);
                    }
                    if (sb2 == null) continue;
                    foreach (var aux in auxes)
                    {
                        var aligned = Math.Abs(aux.Y - sb2.Y) <= 12;
                        var crossesStop = sb1 != null && aux.Y + 4 >= sb1.Y - 4;
                        if (!aligned || crossesStop)
                            AddIssue(issues, "error", "SELF_LOCK_WRONG_SCOPE",
                                "自锁辅助触点 " + aux.Ident + "（y=" + aux.Y
                                + "）未只并联启动按钮 " + sb2.Ident + "（y=" + sb2.Y
                                + "）两端"
                                + (crossesStop
                                    ? "，且上端已跨过停止按钮 " + sb1.Ident
                                      + "（y=" + sb1.Y + "），按停止将断不开"
                                    : "")
                                + "；自锁支路节点应落在 SB2 上下方的竖线上、"
                                + "触点与 SB2 同高。",
                                aux.Page, aux.Ident, aux);
                    }
                }

                // 6c) 熔断器/保险符号提示：用户要求 KM 线圈回路无保险
                // （2026-12-23）。图上有 F 系列熔断器符号时提醒确认，
                // 主回路确需熔断器可忽略；热继辅助触点 O 不是保险。
                foreach (var i in infos)
                {
                    var sym3 = (i.Symbol ?? "").ToUpperInvariant();
                    if (sym3 == "F" || sym3 == "F1" || sym3 == "F2"
                        || sym3 == "F3" || sym3.StartsWith("FU"))
                        AddIssue(issues, "warning", "FUSE_SYMBOL_PRESENT",
                            (i.Ident ?? i.Tag) + " 是熔断器/保险符号 " + sym3
                            + "；线圈回路不应串保险，如确为有意保留请忽略。",
                            i.Page, i.Ident, i);
                }

                // 7) 异常坐标堆叠：同页 >=4 个功能 x 接近且 y<40（页底）。
                var bottomByPage = new Dictionary<string, int>();
                foreach (var i in infos)
                {
                    if (i.Y < 40 && i.Y > -1)
                    {
                        int c;
                        bottomByPage.TryGetValue(i.Page ?? "", out c);
                        bottomByPage[i.Page ?? ""] = c + 1;
                    }
                }
                foreach (var kv in bottomByPage)
                {
                    if (kv.Value >= 4)
                        AddIssue(issues, "warning", "BOTTOM_STACKED_PLACEMENTS",
                            "页 " + kv.Key + " 页底区域（y<40）有 " + kv.Value
                            + " 个功能放置，疑似触点映像/异常堆叠。",
                            kv.Key, null, null);
                }

                // 8) 部件绑定汇总：主功能按标识去重统计已绑定/未绑定。
                // 默认只汇总不报 issue（示例部件库环境下未绑定是已知限制，
                // 不应污染起保停 0 warning 基线）；require_parts=true 时
                // 每个未绑定主功能报 UNBOUND_PART warning。
                var mainByTag = new Dictionary<string, FnInfo>();
                var mainUnknown = 0;
                foreach (var i in infos)
                {
                    var isMain = EplanHelpers.IsMainFunction(i.Fn);
                    if (!isMain.HasValue) { mainUnknown++; continue; }
                    if (!isMain.Value) continue;
                    var key = i.Tag ?? i.Ident ?? "";
                    if (key.Length == 0) continue;
                    if (!mainByTag.ContainsKey(key)) mainByTag[key] = i;
                }
                var boundTags = new JArray();
                var unboundTags = new JArray();
                foreach (var kv in mainByTag)
                {
                    if (EplanHelpers.HasBoundPart(kv.Value.Fn))
                        boundTags.Add(kv.Key);
                    else
                    {
                        unboundTags.Add(kv.Key);
                        if (requireParts)
                            AddIssue(issues, "warning", "UNBOUND_PART",
                                "主功能 " + (kv.Value.Ident ?? kv.Key)
                                + " 未绑定部件号，BOM 不可采购；"
                                + "请用 part_assign 绑定用户部件库中的真实部件号。",
                                kv.Value.Page, kv.Value.Ident, kv.Value);
                    }
                }
                var partBinding = new JObject
                {
                    ["mainFunctionCount"] = mainByTag.Count,
                    ["boundCount"] = boundTags.Count,
                    ["unboundCount"] = unboundTags.Count,
                    ["boundTags"] = boundTags,
                    ["unboundTags"] = unboundTags,
                    ["mainFunctionUnknownCount"] = mainUnknown,
                    ["requireParts"] = requireParts,
                    ["note"] = "未绑定部件时 BOM 不是可采购清单；"
                        + "真实部件号必须来自用户部件库，本工具不编造。"
                };

                // 9) 版面：同页同坐标重叠放置 / 负坐标越界。
                var byLocation = new Dictionary<string, List<FnInfo>>();
                foreach (var i in infos)
                {
                    if (i.X < 0 || i.Y < 0)
                        AddIssue(issues, "warning", "PLACEMENT_OUT_OF_FRAME",
                            (i.Ident ?? i.Tag) + " 坐标 (" + i.X + "," + i.Y
                            + ") 为负，疑似超出图框。",
                            i.Page, i.Ident, i);
                    var locKey = (i.Page ?? "") + "|" + i.X + "|" + i.Y;
                    List<FnInfo> atLoc;
                    if (!byLocation.TryGetValue(locKey, out atLoc))
                        byLocation[locKey] = atLoc = new List<FnInfo>();
                    atLoc.Add(i);
                }
                foreach (var kv in byLocation)
                {
                    if (kv.Value.Count < 2) continue;
                    var tags = new List<string>();
                    foreach (var i in kv.Value)
                        tags.Add(i.Ident ?? i.Tag ?? i.Symbol ?? "?");
                    AddIssue(issues, "warning", "PLACEMENT_OVERLAP",
                        "同页同坐标重叠放置 " + kv.Value.Count + " 个功能："
                        + string.Join(", ", tags.ToArray())
                        + "（" + kv.Key + "），图面会互相遮挡。",
                        kv.Value[0].Page, null, kv.Value[0]);
                }

                var errors = 0; var warns = 0;
                foreach (JObject issue in issues)
                {
                    if ((string)issue["severity"] == "error") errors++;
                    else warns++;
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["pagesChecked"] = pagesChecked;
                r["functionCount"] = infos.Count;
                r["interruptionPoints"] = interruptionPoints;
                r["pinsViaInterruptionPoint"] = pinsViaInterruptionPoint;
                r["issueCount"] = issues.Count;
                r["errorCount"] = errors;
                r["warningCount"] = warns;
                r["passed"] = errors == 0;
                r["partBinding"] = partBinding;
                r["issues"] = issues;
                return r;
            }, "drawing_validate");
        }

        private static Dictionary<string, List<FnInfo>> GroupByPage(
            List<FnInfo> infos)
        {
            var map = new Dictionary<string, List<FnInfo>>();
            foreach (var i in infos)
            {
                List<FnInfo> list;
                if (!map.TryGetValue(i.Page ?? "", out list))
                    map[i.Page ?? ""] = list = new List<FnInfo>();
                list.Add(i);
            }
            return map;
        }

        private static string SafeStr(Func<string> getter)
        {
            try { return getter(); } catch { return null; }
        }

        private static JObject AddIssue(JArray issues, string severity, string code,
            string message, string page, string tag, FnInfo info)
        {
            var issue = new JObject
            {
                ["severity"] = severity,
                ["code"] = code,
                ["message"] = message,
                ["page"] = page,
                ["deviceTag"] = tag
            };
            if (info != null)
                issue["location"] = new JObject { ["x"] = info.X, ["y"] = info.Y };
            issues.Add(issue);
            return issue;
        }

        // ---------- circuit_start_stop（起保停模板） ----------

        /// <summary>
        /// 一键生成干净起保停页：进电/出点红色箭头中断点 BP
        /// （L1/L2/L3 进、U/V/W 出、控制 L/N），
        /// QF(FA3)→KM 主触点(3×SL 同标识)→FR(FT3)→M(M3)，
        /// SB1(SOD NC)→SB2(SSD NO) 矩形支路并联 KM 自锁(S)
        /// →FR 辅助(O)→KM 线圈(K)，线圈回路无保险符号，
        /// 标识干净显示，触点映像关闭，生成连接。
        /// 页不存在时自动建页；页上已有功能时拒绝（防叠画）。
        /// </summary>
        public static JObject CircuitStartStop(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.GetString("page_name", "pageName", "page") ?? "+EAA/2";
            var ox = p.GetDouble(0, "x", "origin_x", "originX");
            var oy = p.GetDouble(0, "y", "origin_y", "originY");
            var qf = Tag(p, "qf_tag", "-QF1");
            var km = Tag(p, "km_tag", "-KM1");
            var fr = Tag(p, "fr_tag", "-FR1");
            var motor = Tag(p, "motor_tag", "-M1");
            var sb1 = Tag(p, "sb1_tag", "-SB1");
            var sb2 = Tag(p, "sb2_tag", "-SB2");

            return session.WithProject(linkPath, project =>
            {
                Page page = null;
                try { page = EplanHelpers.FindPage(project, pageName); }
                catch (WorkerException) { page = null; }
                if (page == null)
                {
                    // 复用 page_create 的结构标识解析：直接构造 Circuit 页。
                    var props = new PagePropertyList();
                    string fa, loc, counter;
                    ParsePageName(pageName, out fa, out loc, out counter);
                    string err;
                    ReflectUtil.TrySetProp(props, "PAGE_COUNTER", counter, out err);
                    if (fa != null)
                        ReflectUtil.TrySetProp(props,
                            "DESIGNATION_FUNCTIONALASSIGNMENT", fa, out err);
                    if (loc != null)
                        ReflectUtil.TrySetProp(props, "DESIGNATION_LOCATION", loc, out err);
                    ReflectUtil.TrySetProp(props, "PAGE_NOMINATIOMN", "起保停电路", out err);
                    page = new Page(project,
                        DocumentTypeManager.DocumentType.Circuit, props);
                    ResultUtil.Warn(warnings, "页 " + pageName + " 不存在，已新建。");
                }
                else
                {
                    var existing = page.Functions;
                    if (existing != null && existing.Length > 0)
                        throw WorkerException.Validation(
                            "页 " + pageName + " 已有 " + existing.Length
                            + " 个功能，模板拒绝叠画；请换新页名。",
                            new JObject { ["pageName"] = pageName });
                }

                var placed = new JArray();
                _placedInterruptionPoints.Clear();
                // 2026-12-23 用户看 Final2 后三处反馈，本模板据此改：
                // 1) 自锁支路：旧版 T 节点压在 SB2 引脚 (200,204/196)
                //    上、横线与 SB2/KM 辅助触点同高穿符号，用户指
                //    "SB2并KM1那边是错的"。新版矩形支路：节点落在
                //    SB2 上下方的竖线上 (y=208/176)，KM 自锁触点与
                //    SB2 同高 (y=192)，只并 SB2 两端、不跨 SB1。
                // 2) 进电/出点用红色箭头中断点 BP（SPECIAL，变体3
                //    箭头向下），命名 L1/L2/L3、U/V/W、L、N，不再
                //    用 -X1/-X2 端子排（用户："进电和出点用红色箭头
                //    那种"）。中断点同名自动配对、单端开放不报错。
                // 3) KM 线圈回路无保险：旧版其实没有熔断器符号，
                //    线圈支路只有 SB1/SB2/KM自锁/FR辅助(O)/线圈(K)；
                //    FR 辅助触点是热继保护触点不是保险，保留并标
                //    -FR1 95/96。本模板不放任何 F/FU 熔断器符号。
                // 主回路三相 x=80/88/96，控制回路 x=200，自锁 x=236。
                PlaceInterruptionPoint(project, page, "L1",
                    ox + 80, oy + 252, placed, warnings);
                PlaceInterruptionPoint(project, page, "L2",
                    ox + 88, oy + 252, placed, warnings);
                PlaceInterruptionPoint(project, page, "L3",
                    ox + 96, oy + 252, placed, warnings);
                PlaceFn(project, page, "breaker_3p", ox + 80, oy + 228, qf, placed, warnings,
                    new[] { "1", "2", "3", "4", "5", "6" });
                // KM 三极 3×SL 同一标识，只让第一极显示 -KM1，
                // 其余隐藏标识显示（防三标签挤叠）。
                PlaceFn(project, page, "contactor_main_no", ox + 80, oy + 196, km, placed, warnings,
                    new[] { "1", "2" });
                PlaceFn(project, page, "contactor_main_no", ox + 88, oy + 196, km, placed, warnings,
                    new[] { "3", "4" }, hideTagDisplay: true);
                PlaceFn(project, page, "contactor_main_no", ox + 96, oy + 196, km, placed, warnings,
                    new[] { "5", "6" }, hideTagDisplay: true);
                PlaceFn(project, page, "thermal_3p", ox + 80, oy + 164, fr, placed, warnings,
                    new[] { "1", "2", "3", "4", "5", "6" });
                // 出线箭头：FR 下方、电机上方，命名 U/V/W 向下指电机。
                PlaceInterruptionPoint(project, page, "U",
                    ox + 80, oy + 148, placed, warnings);
                PlaceInterruptionPoint(project, page, "V",
                    ox + 88, oy + 148, placed, warnings);
                PlaceInterruptionPoint(project, page, "W",
                    ox + 96, oy + 148, placed, warnings);
                PlaceFn(project, page, "motor_3ph", ox + 80, oy + 124, motor, placed, warnings,
                    new[] { "U", "V", "W", "PE" });
                // 电机 PE 接地：ERDE 三横线接地符号（沙盒实测单引脚
                // 相对 (0,+2) 向上）。M3 的 PE 引脚相对 (+16,-8)
                // 即绝对 (96,116)，ERDE 放 (96,114) 引脚相接
                // (96,116)。标识 -PE 隐藏显示且须标主功能（否则
                // check_run 报设备无主功能，2026-12-22 实测）。
                PlaceFn(project, page, "earth", ox + 96, oy + 114, "-PE",
                    placed, warnings, new[] { "PE" }, hideTagDisplay: true,
                    mainFunction: true);

                PlaceInterruptionPoint(project, page, "L",
                    ox + 200, oy + 252, placed, warnings);
                PlaceFn(project, page, "pushbutton_nc", ox + 200, oy + 224, sb1, placed, warnings,
                    new[] { "11", "12" });
                PlaceFn(project, page, "pushbutton_no", ox + 200, oy + 192, sb2, placed, warnings,
                    new[] { "13", "14" });
                PlaceFn(project, page, "aux_no", ox + 236, oy + 192, km, placed, warnings,
                    new[] { "13", "14" });
                PlaceFn(project, page, "aux_nc", ox + 200, oy + 156, fr, placed, warnings,
                    new[] { "95", "96" });
                var coil = PlaceFn(project, page, "coil", ox + 200, oy + 124, km, placed, warnings,
                    new[] { "A1", "A2" });
                PlaceInterruptionPoint(project, page, "N",
                    ox + 200, oy + 104, placed, warnings);

                // 自锁矩形支路：左 TOUR×2 落在 SB2 上下方竖线上
                // (200,208)/(200,176)；右拐角用转角符号 CO
                // （Routing，2 连接点，2026-12-23 沙盒实测变体：
                // v3=Left+Down 右上拐角、v2=Left+Up 右下拐角，
                // 完整回路上下文中上下支路均真逻辑连通）。
                // 旧版右拐角用 T 节点 TOUL/TLRO，第三引脚在图面
                // 留小竖/斜桩残桩，CO 无多余引脚无残桩。
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 208, placed, warnings);
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 176, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 236, oy + 208, placed, warnings, 3);
                PlaceConnSymbol(project, page, "CO", ox + 236, oy + 176, placed, warnings, 2);

                // 触点映像关闭（防页底堆叠）：线圈/热继等全部关。
                foreach (var fn in page.Functions ?? new Function[0])
                    EplanHelpers.TrySetContactImage(fn, "none", warnings);

                new Generate().Connections(project, true);

                // 生成后回读每个中断点的自动连接线段：箭头与
                // 相邻引脚的连通不进 Pin.Connections，以线段
                // 回读为证据（count=0 说明箭头未接上回路）。
                foreach (var kv in _placedInterruptionPoints)
                {
                    var gcs = EplanHelpers.GraphicalConnectionsJson(kv.Key);
                    kv.Value["graphicalConnectionCount"] = gcs.Count;
                    kv.Value["graphicalConnections"] = gcs;
                    try { kv.Value["visibleNameAfterGenerate"] = kv.Key.VisibleName; }
                    catch { }
                }
                _placedInterruptionPoints.Clear();

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placed"] = placed;
                r["powerInfeed"] = "红色箭头中断点 BP（变体3向下）：主回路进电 "
                    + "L1/L2/L3、出线 U/V/W（FR 与电机之间），控制进电 L、"
                    + "线圈回 N；无端子排 -X1/-X2，线圈回路无保险符号";
                ResultUtil.Warn(warnings,
                    "进电/出点为 BP 箭头中断点（InterruptionPoint 命名），"
                    + "同名自动配对；自锁为矩形支路只并 SB2；"
                    + "FR 辅助触点 O 是热继保护触点，不是保险。");
                return r;
            }, "circuit_start_stop");
        }

        private static string Tag(Params p, string key, string fallback)
        {
            var v = p.GetString(key);
            return string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();
        }

        private static Function PlaceFn(Project project, Page page, string catalogKey,
            double x, double y, string tag, JArray placed, JArray warnings,
            string[] connectionDesignations = null, bool hideTagDisplay = false,
            bool mainFunction = false)
        {
            var symbol = SymbolCatalog.SymbolFor(catalogKey);
            var library = SymbolCatalog.LibraryFor(catalogKey);
            var variant = EplanHelpers.ResolveSymbolVariant(
                project, library, symbol, 0, warnings);
            var fn = new Function();
            fn.Create(page, variant);
            fn.Location = new PointD(x, y);
            try { fn.ManualPlacementType = page.PageType; } catch { }
            EplanHelpers.TrySetDeviceTag(fn, tag, warnings);
            if (mainFunction)
            {
                try { fn.IsMainFunction = true; }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings,
                        "设主功能标记失败（" + tag + "）：" + ex.Message);
                }
            }
            // 连接点代号批量写（消 check_run 无代号 error）。
            var desigWritten = EplanHelpers.TrySetConnectionDesignations(
                fn, connectionDesignations, warnings);
            var tagHidden = 0;
            var crossRefSuppressed = false;
            if (hideTagDisplay)
            {
                tagHidden = EplanHelpers.HideDeviceTagDisplay(fn, warnings);
                // 同设备多极只留一处交叉引用，防 /2.4 重复显示。
                crossRefSuppressed =
                    EplanHelpers.SuppressCrossReference(fn, warnings);
            }
            placed.Add(new JObject
            {
                ["catalogKey"] = catalogKey,
                ["symbol"] = symbol,
                ["library"] = library,
                ["deviceTag"] = tag,
                ["x"] = x,
                ["y"] = y,
                ["connectionDesignationsWritten"] = desigWritten,
                ["tagDisplayHidden"] = hideTagDisplay,
                ["tagPlacementsHidden"] = tagHidden,
                ["crossReferenceSuppressed"] = crossRefSuppressed,
                ["isMainFunction"] = mainFunction,
                ["function"] = EplanHelpers.FunctionInfoJson(fn)
            });
            return fn;
        }


        /// <summary>
        /// 放红色箭头中断点（SPECIAL BP，变体3箭头向下，连接点
        /// (0,-1)Down/(0,0)Up，2026-12-23 沙盒实测）：经
        /// SymbolReference.Create 静态工厂创建（按符号类型派发
        /// InterruptionPoint 子类），普通 Function 创建 BP 报
        /// S063085。命名即电位名（L1/L2/L3/U/V/W/L/N），同名
        /// 自动配对，单端开放不算错误（官方中断点语义）；U/V/W
        /// 上下两端同名配对即出线电位贯通。命名后必须补
        /// VisibleName+属性放置否则图面不显示名称（Arrow 版
        /// 实测 VisibleName 为空）。placed 回读名称/可见名/
        /// 连接点/显示诊断，供部署后核对。
        /// </summary>
        private static InterruptionPoint PlaceInterruptionPoint(
            Project project, Page page, string name,
            double x, double y, JArray placed, JArray warnings)
        {
            var variant = EplanHelpers.ResolveSymbolVariant(
                project, "SPECIAL", "BP", 3, warnings);
            InterruptionPoint ip = null;
            try
            {
                ip = SymbolReference.Create(variant, page)
                    as InterruptionPoint;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "SymbolReference.Create 中断点 " + name
                    + " 失败，回退 InterruptionPoint.Create：" + ex.Message);
            }
            if (ip == null)
            {
                ip = new InterruptionPoint();
                ip.Create(page, variant);
            }
            ip.Location = new PointD(x, y);
            try { ip.Name = name; }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "中断点命名 " + name + " 失败：" + ex.Message);
            }
            var display = EplanHelpers.EnsureInterruptionPointDisplay(
                ip, name, warnings);
            var entry = new JObject
            {
                ["catalogKey"] = "interruption_point_arrow",
                ["symbol"] = "BP",
                ["library"] = "SPECIAL",
                ["variant"] = 3,
                ["name"] = name,
                ["x"] = x,
                ["y"] = y,
                ["display"] = display
            };
            try { entry["readbackName"] = ip.Name; } catch { }
            try { entry["visibleName"] = ip.VisibleName; } catch { }
            try
            {
                var pts = new JArray();
                var gcp = ip.GraphicalConnectionPoints;
                if (gcp != null)
                    foreach (var pt in gcp)
                    {
                        if (pt == null) continue;
                        var po = new JObject();
                        try { po["index"] = pt.Index; } catch { }
                        try { po["x"] = pt.Location.X; po["y"] = pt.Location.Y; } catch { }
                        try { po["direction"] = pt.Direction.ToString(); } catch { }
                        pts.Add(po);
                    }
                entry["graphicalConnectionPoints"] = pts;
            }
            catch { }
            placed.Add(entry);
            // 生成连接后回读自动连接线段（连通证据）：
            // 调用方在 Generate 后统一刷新，见 CircuitStartStop。
            _placedInterruptionPoints.Add(
                new KeyValuePair<InterruptionPoint, JObject>(ip, entry));
            return ip;
        }

        private static readonly List<KeyValuePair<InterruptionPoint, JObject>>
            _placedInterruptionPoints =
                new List<KeyValuePair<InterruptionPoint, JObject>>();

        /// <summary>
        /// 建端子排定义（TerminalStrip.Create(Page)，官方 API）：
        /// 定义本身放置在页上但设为不可见，端子挂在其下，
        /// 消 check_run "缺端子排定义"。失败返回 null，调用方
        /// 回退普通 Function 端子并在 warnings 说明。
        /// </summary>
        private static TerminalStrip PlaceTerminalStrip(Project project, Page page,
            string stripTag, double x, double y, JArray placed, JArray warnings)
        {
            try
            {
                var strip = new TerminalStrip();
                strip.Create(page);
                strip.Location = new PointD(x, y);
                EplanHelpers.TrySetDeviceTag(strip, stripTag, warnings);
                try { strip.IsMainFunction = true; } catch { }
                // 赋有效功能定义（消 check_run 102/-1/-1）。
                var defDiag = EplanHelpers.AssignTerminalStripDefinition(
                    project, strip, warnings);
                // 定义符号不占图面：隐藏全部属性放置 + 放置不可见，
                // 位置与首个端子重合，防图面留小红叉。
                EplanHelpers.HideAllPropertyPlacements(strip, warnings);
                try
                {
                    strip.IsSetAsVisible =
                        Placement.Visibility.Invisible;
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings,
                        "端子排定义 " + stripTag + " 设不可见失败：" + ex.Message);
                }
                placed.Add(new JObject
                {
                    ["catalogKey"] = "terminal_strip_definition",
                    ["deviceTag"] = stripTag,
                    ["x"] = x,
                    ["y"] = y,
                    ["functionDefinition"] = defDiag,
                    ["function"] = EplanHelpers.FunctionInfoJson(strip)
                });
                return strip;
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "建端子排定义 " + stripTag + " 失败，回退普通端子功能："
                    + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 放进电端子：真实 Terminal（Terminal.Create(strip,page,variant)，
        /// 官方重载）挂端子排定义，端子代号只写 FUNC_PINORTERMINALNUMBER
        /// (#20030，TERMINALDESIGNATION 只读 S063113）并确保图面显示代号
        /// （L1/L2/L3/L/N）；连接点代号 a/b/c/d 一并写。
        /// strip 为 null 时回退普通 Function X（代号照写照显示）。
        /// </summary>
        private static Function PlaceTerminal(Project project, Page page,
            TerminalStrip strip, string stripTag, string designation,
            double x, double y, JArray placed, JArray warnings,
            bool hideTagDisplay = false, string symbolName = "X")
        {
            SymbolVariant variant;
            try
            {
                variant = EplanHelpers.ResolveSymbolVariant(
                    project, "GB_symbol", symbolName, 0, warnings);
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "端子符号 " + symbolName + " 解析失败，回退 X：" + ex.Message);
                symbolName = "X";
                variant = EplanHelpers.ResolveSymbolVariant(
                    project, "GB_symbol", "X", 0, warnings);
            }
            Function fn = null;
            var isTerminal = false;
            if (strip != null)
            {
                try
                {
                    var terminal = new Terminal();
                    terminal.Create(strip, page, variant);
                    fn = terminal;
                    isTerminal = true;
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings,
                        "Terminal.Create(" + stripTag + ":" + designation
                        + ") 失败，回退普通端子功能：" + ex.Message);
                }
            }
            if (fn == null)
            {
                fn = new Function();
                fn.Create(page, variant);
            }
            fn.Location = new PointD(x, y);
            try { fn.ManualPlacementType = page.PageType; } catch { }
            EplanHelpers.TrySetDeviceTag(fn, stripTag, warnings);
            // 端子代号只写 FUNC_PINORTERMINALNUMBER (#20030)：
            // FUNC_TERMINALDESIGNATION 实测只读报 S063113，不再写。
            var props = ReflectUtil.GetProp(fn, "Properties");
            var desigWritten = new JArray();
            if (props != null)
            {
                string error;
                if (ReflectUtil.TrySetProp(props,
                        "FUNC_PINORTERMINALNUMBER", designation, out error))
                    desigWritten.Add("FUNC_PINORTERMINALNUMBER");
                else
                    ResultUtil.Warn(warnings,
                        "端子 " + stripTag + ":" + designation
                        + " 写 FUNC_PINORTERMINALNUMBER 失败：" + error);
            }
            var tagHidden = 0;
            var crossRefSuppressed = false;
            if (hideTagDisplay)
            {
                tagHidden = EplanHelpers.HideDeviceTagDisplay(fn, warnings);
                crossRefSuppressed =
                    EplanHelpers.SuppressCrossReference(fn, warnings);
            }
            // 图面显示代号（20030 放置，元件左上）+ 连接点代号。
            EplanHelpers.EnsurePropertyDisplay(fn, 20030, -6, 4, warnings);
            // 只写真实上下引脚 a/b；c/d 是鞍型跳线内部点，不写代号。
            var connWritten = EplanHelpers.TrySetConnectionDesignations(
                fn, new[] { "a", "b" }, warnings);
            placed.Add(new JObject
            {
                ["catalogKey"] = "terminal",
                ["symbol"] = symbolName,
                ["library"] = "GB_symbol",
                ["deviceTag"] = stripTag,
                ["tagDisplayHidden"] = hideTagDisplay,
                ["tagPlacementsHidden"] = tagHidden,
                ["crossReferenceSuppressed"] = crossRefSuppressed,
                ["terminalDesignation"] = designation,
                ["isTerminalObject"] = isTerminal,
                ["designationWrittenTo"] = desigWritten,
                ["connectionDesignationsWritten"] = connWritten,
                ["x"] = x,
                ["y"] = y,
                ["function"] = EplanHelpers.FunctionInfoJson(fn)
            });
            return fn;
        }

        private static void PlaceConnSymbol(Project project, Page page, string symbol,
            double x, double y, JArray placed, JArray warnings, int variantIndex = 0)
        {
            var variant = EplanHelpers.ResolveSymbolVariant(
                project, "SPECIAL", symbol, variantIndex, warnings);
            var created = SymbolReference.Create(variant, page);
            created.Location = new PointD(x, y);
            var entry = new JObject
            {
                ["catalogKey"] = "connection_symbol",
                ["symbol"] = symbol,
                ["library"] = "SPECIAL",
                ["variant"] = variantIndex,
                ["x"] = x,
                ["y"] = y
            };
            try
            {
                var pts = new JArray();
                var gcp = created.GraphicalConnectionPoints;
                if (gcp != null)
                    foreach (var pt in gcp)
                    {
                        if (pt == null) continue;
                        var po = new JObject();
                        try { po["index"] = pt.Index; } catch { }
                        try { po["x"] = pt.Location.X; po["y"] = pt.Location.Y; } catch { }
                        try { po["direction"] = pt.Direction.ToString(); } catch { }
                        pts.Add(po);
                    }
                entry["connectionPoints"] = pts;
            }
            catch { }
            placed.Add(entry);
        }

        private static void ParsePageName(string pageName,
            out string fa, out string loc, out string counter)
        {
            fa = null; loc = null;
            var s = pageName.Trim().Replace(" ", "");
            var slash = s.LastIndexOf('/');
            counter = slash >= 0 ? s.Substring(slash + 1) : s;
            var structure = slash >= 0 ? s.Substring(0, slash) : "";
            var plus = structure.IndexOf('+');
            if (structure.StartsWith("=", StringComparison.Ordinal))
            {
                if (plus > 0)
                {
                    fa = structure.Substring(1, plus - 1);
                    loc = structure.Substring(plus + 1);
                }
                else fa = structure.Substring(1);
            }
            else if (plus == 0) loc = structure.Substring(1);
            if (string.IsNullOrEmpty(fa)) fa = null;
            if (string.IsNullOrEmpty(loc)) loc = null;
        }
    }
}
