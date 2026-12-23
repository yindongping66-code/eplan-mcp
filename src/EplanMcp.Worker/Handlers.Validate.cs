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
            public List<string> PinNames = new List<string>();
            public int UnconnectedPins;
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
                var pinsViaConnectionSymbol = new JArray();
                var connectionSymbols = new JArray();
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
                        try
                        {
                            foreach (var pin in fn.Pins ?? new Pin[0])
                            {
                                var pn = SafeStr(() => pin.Name);
                                if (!string.IsNullOrWhiteSpace(pn))
                                    info.PinNames.Add(pn.Trim());
                            }
                        }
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
                            // 连接符号（T 节点/拐角）不是 Function：
                            // 母线分支引脚的连接不进 Pin.Connections
                            // （2026-12-23 PLC IO 真机：TOUR/TOUL
                            // 分支 8 引脚恒 0，图面红线连通），收集
                            // 位置作对齐判据证据。
                            var sr = pl as SymbolReference;
                            if (sr != null && !(pl is InterruptionPoint)
                                && !(pl is Function))
                            {
                                string csSymbol = null;
                                try
                                {
                                    var cv = ReflectUtil.GetProp(sr, "SymbolVariant");
                                    var cp = cv == null ? null
                                        : ReflectUtil.GetProp(cv, "Parent");
                                    if (cp != null)
                                        csSymbol = ReflectUtil.GetPropString(cp, "Name");
                                }
                                catch { }
                                var cs = (csSymbol ?? "").ToUpperInvariant();
                                if (cs == "TOUR" || cs == "TOUL" || cs == "TLRO"
                                    || cs == "TLRU" || cs == "TP" || cs == "CO")
                                {
                                    var cso = new JObject
                                    {
                                        ["page"] = pageName,
                                        ["symbol"] = csSymbol,
                                        ["graphicalConnectionCount"] =
                                            EplanHelpers.GraphicalConnectionsJson(sr).Count
                                    };
                                    try
                                    {
                                        cso["x"] = sr.Location.X;
                                        cso["y"] = sr.Location.Y;
                                    }
                                    catch { }
                                    connectionSymbols.Add(cso);
                                }
                                continue;
                            }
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
                            || n == "L" || n == "N" || n == "P24"
                            || n == "+24V" || n == "24V" || n == "M"))
                        hasPower = true;
                    // 中断点名称图面未显示（VisibleName 空/带前导符）。
                    var vis = ((string)ipo["visibleName"] ?? "").Trim();
                    if (n.Length > 0
                        && (vis.Length == 0
                            || vis.StartsWith(">", StringComparison.Ordinal)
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
                    // SL 主触点或同标识线圈 K 在页时，S 是该设备
                    // 辅助触点（自锁/运行指示），非错选主触点。
                    if ((i.Symbol ?? "").ToUpperInvariant() == "SL"
                        || (i.Symbol ?? "").ToUpperInvariant() == "K")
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
                        && (i.Visible.Trim().StartsWith(">", StringComparison.Ordinal)
                            || i.Visible.Trim().StartsWith("+-", StringComparison.Ordinal)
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
                                        // 经 T 节点/拐角连接符号分支：
                                        // 引脚正对同页连接符号（距离
                                        // 4~48mm）且该符号有自动连接
                                        // 线段回读，视为连通。
                                        JObject viaCs = null;
                                        if (viaIp == null)
                                            foreach (JObject cso in connectionSymbols)
                                            {
                                                if ((string)cso["page"] != i.Page) continue;
                                                double csX, csY;
                                                try
                                                {
                                                    csX = (double)cso["x"];
                                                    csY = (double)cso["y"];
                                                }
                                                catch { continue; }
                                                var dist = Math.Abs(csX - pinAbsX)
                                                    + Math.Abs(csY - pinAbsY);
                                                var alignedCs =
                                                    (dir == "Left" && Math.Abs(csY - pinAbsY) < 0.6 && csX < pinAbsX)
                                                    || (dir == "Right" && Math.Abs(csY - pinAbsY) < 0.6 && csX > pinAbsX)
                                                    || (dir == "Up" && Math.Abs(csX - pinAbsX) < 0.6 && csY > pinAbsY)
                                                    || (dir == "Down" && Math.Abs(csX - pinAbsX) < 0.6 && csY < pinAbsY);
                                                if (!alignedCs || dist < 4 || dist > 48)
                                                    continue;
                                                var csSegs = 0;
                                                try { csSegs = (int)cso["graphicalConnectionCount"]; } catch { }
                                                if (csSegs > 0) { viaCs = cso; break; }
                                            }
                                        if (viaCs != null)
                                        {
                                            pinsViaConnectionSymbol.Add(
                                                new JObject
                                                {
                                                    ["page"] = i.Page,
                                                    ["deviceTag"] = i.Ident,
                                                    ["pinIndex"] = pin.Index,
                                                    ["pinName"] = SafeStr(() => pin.Name),
                                                    ["connectionSymbol"] = viaCs["symbol"],
                                                    ["graphicalConnectionCount"] = viaCs["graphicalConnectionCount"]
                                                });
                                            continue;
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
                            i.UnconnectedPins = unconnected.Count;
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
                    // 停止按钮取同页最高的 SOD（正反转的按钮互锁 NC
                    // 在支路下方，不是停止按钮）。
                    FnInfo sb1 = null;
                    var starts = new List<FnInfo>();
                    var auxes = new List<FnInfo>();
                    foreach (var i in pageGroup.Value)
                    {
                        var sym2 = (i.Symbol ?? "").ToUpperInvariant();
                        if (sym2 == "SOD" && (i.Tag ?? "").StartsWith("SB")
                            && (sb1 == null || i.Y > sb1.Y)) sb1 = i;
                        if (sym2 == "SSD" && (i.Tag ?? "").StartsWith("SB")) starts.Add(i);
                        if (sym2 == "S" && (i.Tag ?? "").StartsWith("KM")) auxes.Add(i);
                    }
                    if (starts.Count == 0) continue;
                    foreach (var aux in auxes)
                    {
                        FnInfo nearest = null;
                        foreach (var s in starts)
                            if (nearest == null
                                || Math.Abs(aux.Y - s.Y) < Math.Abs(aux.Y - nearest.Y))
                                nearest = s;
                        var aligned = Math.Abs(aux.Y - nearest.Y) <= 12;
                        var crossesStop = sb1 != null && aux.Y + 4 >= sb1.Y - 4;
                        if (!aligned || crossesStop)
                            AddIssue(issues, "error", "SELF_LOCK_WRONG_SCOPE",
                                "自锁辅助触点 " + aux.Ident + "（y=" + aux.Y
                                + "）未只并联启动按钮 " + nearest.Ident + "（y=" + nearest.Y
                                + "）两端"
                                + (crossesStop
                                    ? "，且上端已跨过停止按钮 " + sb1.Ident
                                      + "（y=" + sb1.Y + "），按停止将断不开"
                                    : "")
                                + "；自锁支路节点应落在启动按钮上下方的竖线上、"
                                + "触点与启动按钮同高。",
                                aux.Page, aux.Ident, aux);
                    }
                }

                // 6d) 正反转：同页两台 KM 主触点（SL）时查换相与互锁。
                foreach (var pageGroup in GroupByPage(infos))
                {
                    var kmTags = new List<string>();
                    var polesByKm = new Dictionary<string, List<FnInfo>>();
                    foreach (var i in pageGroup.Value)
                    {
                        if ((i.Symbol ?? "").ToUpperInvariant() != "SL") continue;
                        var tag2 = i.Tag ?? "";
                        if (!tag2.StartsWith("KM")) continue;
                        if (!polesByKm.ContainsKey(tag2))
                        { polesByKm[tag2] = new List<FnInfo>(); kmTags.Add(tag2); }
                        polesByKm[tag2].Add(i);
                    }
                    // 正反转恰两台 KM；星三角三台 KM 走下方星三角检查。
                    if (kmTags.Count != 2) continue;
                    foreach (var tag2 in kmTags)
                        if (polesByKm[tag2].Count != 3)
                            AddIssue(issues, "error", "MAIN_POLE_COUNT",
                                tag2 + " 主触点 SL 有 " + polesByKm[tag2].Count
                                + " 极，应为 3 极（一台接触器三极同标识）。",
                                pageGroup.Key, tag2, polesByKm[tag2][0]);
                    // 换相：两台 KM 中应有一台极序反排（代号 1 的极
                    // 在最右、代号 5 的极在最左），另一台正排。
                    var reversedCount = 0;
                    foreach (var tag2 in kmTags)
                    {
                        FnInfo pole1 = null, pole5 = null;
                        foreach (var pole in polesByKm[tag2])
                        {
                            if (pole.PinNames.Contains("1")) pole1 = pole;
                            if (pole.PinNames.Contains("5")) pole5 = pole;
                        }
                        if (pole1 == null || pole5 == null)
                        {
                            AddIssue(issues, "warning", "PHASE_ORDER_UNKNOWN",
                                tag2 + " 主触点缺连接点代号 1/5，无法判定极序/换相。",
                                pageGroup.Key, tag2, polesByKm[tag2][0]);
                            continue;
                        }
                        if (pole1.X > pole5.X) reversedCount++;
                    }
                    if (reversedCount == 0)
                        AddIssue(issues, "error", "PHASE_SWAP_MISSING",
                            "两台 KM 极序均正排，无换相：反转接触器应极序"
                            + "反排（L3/L2/L1），否则正反转同向。",
                            pageGroup.Key, null, null);
                    else if (reversedCount > 1)
                        AddIssue(issues, "error", "PHASE_SWAP_BOTH_REVERSED",
                            "两台 KM 极序均反排，相对相序未交换，正反转同向；"
                            + "应只有反转接触器反排。",
                            pageGroup.Key, null, null);
                    // 电气互锁：每台 KM 应有 NC 辅助触点(O)。
                    foreach (var tag2 in kmTags)
                    {
                        var hasNcAux = false;
                        foreach (var i in pageGroup.Value)
                            if ((i.Symbol ?? "").ToUpperInvariant() == "O"
                                && i.Tag == tag2) hasNcAux = true;
                        if (!hasNcAux)
                            AddIssue(issues, "error", "INTERLOCK_MISSING",
                                tag2 + " 无 NC 辅助触点(O)做电气互锁，"
                                + "正反转可能同时吸合短路。",
                                pageGroup.Key, tag2, null);
                    }
                    // 按钮互锁：启动按钮应各有 NO(SSD)+NC(SOD) 两触点。
                    var btnTags = new List<string>();
                    foreach (var i in pageGroup.Value)
                        if ((i.Symbol ?? "").ToUpperInvariant() == "SSD"
                            && (i.Tag ?? "").StartsWith("SB")
                            && !btnTags.Contains(i.Tag)) btnTags.Add(i.Tag);
                    foreach (var bt in btnTags)
                    {
                        var hasNc = false;
                        foreach (var i in pageGroup.Value)
                            if ((i.Symbol ?? "").ToUpperInvariant() == "SOD"
                                && i.Tag == bt) hasNc = true;
                        if (!hasNc)
                            AddIssue(issues, "warning", "BUTTON_INTERLOCK_MISSING",
                                bt + " 只有 NO 触点、无 NC 触点做按钮互锁；"
                                + "双重互锁要求对方支路串本按钮 NC。",
                                pageGroup.Key, bt, null);
                    }
                }

                // 6e) 星三角：同页有六端子电机 M2YD 时查三接触器
                // 极数、电机端子代号、KT 延时触点与星角互锁。
                foreach (var pageGroup in GroupByPage(infos))
                {
                    FnInfo motorYd = null;
                    foreach (var i in pageGroup.Value)
                        if ((i.Symbol ?? "").ToUpperInvariant() == "M2YD")
                            motorYd = i;
                    if (motorYd == null) continue;
                    var polesByKmYd = new Dictionary<string, int>();
                    foreach (var i in pageGroup.Value)
                    {
                        if ((i.Symbol ?? "").ToUpperInvariant() != "SL") continue;
                        var tagYd = i.Tag ?? "";
                        if (!tagYd.StartsWith("KM")) continue;
                        int c; polesByKmYd.TryGetValue(tagYd, out c);
                        polesByKmYd[tagYd] = c + 1;
                    }
                    if (polesByKmYd.Count != 3)
                        AddIssue(issues, "error", "STAR_DELTA_CONTACTOR_COUNT",
                            "星三角应有 KM1 主/KM2 角/KM3 星三台接触器，"
                            + "本页 SL 主触点设备有 " + polesByKmYd.Count + " 台。",
                            pageGroup.Key, motorYd.Ident, motorYd);
                    foreach (var kv in polesByKmYd)
                        if (kv.Value != 3)
                            AddIssue(issues, "error", "MAIN_POLE_COUNT",
                                kv.Key + " 主触点 SL 有 " + kv.Value
                                + " 极，应为 3 极（一台接触器三极同标识）。",
                                pageGroup.Key, kv.Key, null);
                    foreach (var term in new[] { "U1", "V1", "W1",
                                                 "U2", "V2", "W2", "PE" })
                        if (!motorYd.PinNames.Contains(term))
                            AddIssue(issues, "error", "MOTOR_TERMINALS_MISSING",
                                "六端子电机 " + motorYd.Ident + " 缺端子代号 "
                                + term + "（应 U1/V1/W1/U2/V2/W2/PE 齐全）。",
                                pageGroup.Key, motorYd.Ident, motorYd);
                    var hasKtCoil = false; var hasSov = false; var hasOsv = false;
                    var ncAuxTags = new HashSet<string>();
                    var hasSelfLock = false;
                    foreach (var i in pageGroup.Value)
                    {
                        var symYd = (i.Symbol ?? "").ToUpperInvariant();
                        if (symYd == "KA2") hasKtCoil = true;
                        if (symYd == "SOV") hasSov = true;
                        if (symYd == "OSV") hasOsv = true;
                        if (symYd == "O" && (i.Tag ?? "").StartsWith("KM"))
                            ncAuxTags.Add(i.Tag);
                        if (symYd == "S" && (i.Tag ?? "").StartsWith("KM"))
                            hasSelfLock = true;
                    }
                    if (!hasKtCoil || !hasSov || !hasOsv)
                        AddIssue(issues, "error", "STAR_DELTA_TIMER_MISSING",
                            "星三角时间继电器不全：KT 线圈 KA2="
                            + hasKtCoil + "、NO 延时闭合 SOV=" + hasSov
                            + "、NC 延时断开 OSV=" + hasOsv
                            + "，三者须同标识 -KT1 齐全（OSV 断星、SOV 合角）。",
                            pageGroup.Key, null, null);
                    if (ncAuxTags.Count < 2)
                        AddIssue(issues, "error", "STAR_DELTA_INTERLOCK_MISSING",
                            "星角互锁 NC 辅助触点(O)只有 " + ncAuxTags.Count
                            + " 台 KM 有，应 KM2/KM3 各一台互锁对方线圈支路，"
                            + "否则星角可能同时吸合短路。",
                            pageGroup.Key, null, null);
                    // 星三角模板每引脚都应逻辑连通：未连引脚在此升
                    // error（2026-12-23 真机：进线/回线中间 TOUR 无
                    // Left 引脚使星/角支路成悬空孤岛、星点母线交叉
                    // 使 KM3 下端未连，validate/check 却 0 error，
                    // 靠 PDF 目检才发现；不能再只报 warning）。
                    foreach (var i in pageGroup.Value)
                        if (i.UnconnectedPins > 0)
                            AddIssue(issues, "error", "STAR_DELTA_UNCONNECTED_PIN",
                                (i.Ident ?? i.Tag) + " 有 " + i.UnconnectedPins
                                + " 个引脚无逻辑连接，星三角回路不完整"
                                + "（查进线/回线/星点母线分支节点方向）。",
                                pageGroup.Key, i.Ident, i);
                    if (!hasSelfLock)
                        AddIssue(issues, "warning", "STAR_DELTA_SELF_LOCK_MISSING",
                            "未找到 KM 自锁辅助触点(S)，启动按钮松开后"
                            + "KM1/KT 将失电。",
                            pageGroup.Key, null, null);
                }

                // 6e) DC 设备盒（变频器/开关电源共用 DC+DCP）：
                // 按 DCP 端子代号区分——含 R/S/T/U/V/W/DI1 为
                // 变频，含 L/N/+24V/0V/P24 为电源；DCP 未连接
                // 引脚升 error，端子不足 6 个升 error。
                foreach (var pageGroup in GroupByPage(infos))
                {
                    var dcCount = 0; var dcpCount = 0;
                    var isPower = false; var isVfd = false;
                    var pinNamesAll = new HashSet<string>();
                    foreach (var i in pageGroup.Value)
                    {
                        var symV = (i.Symbol ?? "").ToUpperInvariant();
                        if (symV == "DC") dcCount++;
                        if (symV == "DCP")
                        {
                            dcpCount++;
                            foreach (var pn in i.PinNames)
                                pinNamesAll.Add(pn.ToUpperInvariant());
                        }
                    }
                    foreach (var pn in pinNamesAll)
                    {
                        if (pn == "R" || pn == "S" || pn == "T"
                            || pn == "U" || pn == "V" || pn == "W"
                            || pn == "DI1") isVfd = true;
                        if (pn == "L" || pn == "N" || pn == "+24V"
                            || pn == "0V" || pn == "P24") isPower = true;
                    }
                    var kind = isPower && !isVfd ? "电源" : "变频";
                    var codePrefix = isPower && !isVfd ? "POWER" : "VFD";
                    foreach (var i in pageGroup.Value)
                    {
                        if ((i.Symbol ?? "").ToUpperInvariant() != "DCP")
                            continue;
                        if (i.UnconnectedPins > 0)
                            AddIssue(issues, "error",
                                codePrefix + "_TERMINAL_UNCONNECTED",
                                (i.Ident ?? i.Tag) + " " + kind
                                + "端子 DCP 引脚无逻辑连接，回路断开"
                                + "（先 connection_generate 再校验）。",
                                i.Page, i.Ident, i);
                    }
                    if (dcCount > 0 && dcpCount < 6)
                        AddIssue(issues, "error",
                            codePrefix + "_TERMINALS_MISSING",
                            kind + " DC 盒只有 " + dcpCount
                            + " 个 DCP 端子，应至少 6 个"
                            + (codePrefix == "POWER"
                                ? "（L/N/PE 入、+24V/0V/PE2 出）。"
                                : "（R/S/T/U/V/W+DI1/COM）。"),
                            pageGroup.Key, null, null);
                    if (dcCount > 0 && codePrefix == "POWER")
                        foreach (var term in new[] { "L", "N", "PE",
                                                     "+24V", "0V", "PE2" })
                            if (!pinNamesAll.Contains(term))
                                AddIssue(issues, "error",
                                    "POWER_TERMINALS_MISSING",
                                    "开关电源缺端子代号 " + term
                                    + "（应 L/N/PE 入、+24V/0V/PE2 出齐全）。",
                                    pageGroup.Key, null, null);
                    // 电源页任一未连引脚升 error（同 PLC IO：
                    // QF/接地悬空不能只报 warning）。
                    if (dcCount > 0 && codePrefix == "POWER")
                        foreach (var i in pageGroup.Value)
                            if (i.UnconnectedPins > 0
                                && (i.Symbol ?? "").ToUpperInvariant()
                                   != "DCP")
                                AddIssue(issues, "error",
                                    "POWER_UNCONNECTED_PIN",
                                    (i.Ident ?? i.Tag) + " 有 "
                                    + i.UnconnectedPins
                                    + " 个引脚无逻辑连接，电源回路不完整"
                                    + "（查 QF/PE 接地路由）。",
                                    pageGroup.Key, i.Ident, i);
                }

                // 6f) PLC IO：PLCC 盒须配 PLCCPP 连接点
                // （电源 L+/M+DI+DO 至少 6 个），连接点未连接
                // 升 error（IO 点悬空即回路断）。
                foreach (var pageGroup in GroupByPage(infos))
                {
                    var plccCount = 0; var pointCount = 0;
                    foreach (var i in pageGroup.Value)
                    {
                        var symP = (i.Symbol ?? "").ToUpperInvariant();
                        if (symP == "PLCC") plccCount++;
                        if (symP == "PLCCPP")
                        {
                            pointCount++;
                            if (i.UnconnectedPins > 0)
                                AddIssue(issues, "error", "PLC_IO_POINT_UNCONNECTED",
                                    (i.Ident ?? i.Tag) + " PLC 连接点 PLCCPP 引脚无逻辑连接，"
                                    + "IO/电源回路断开（先 connection_generate 再校验）。",
                                    i.Page, i.Ident, i);
                        }
                    }
                    if (plccCount > 0)
                        foreach (var i in pageGroup.Value)
                            if (i.UnconnectedPins > 0
                                && (i.Symbol ?? "").ToUpperInvariant() != "PLCCPP")
                                AddIssue(issues, "error", "PLC_IO_UNCONNECTED_PIN",
                                    (i.Ident ?? i.Tag) + " 有 " + i.UnconnectedPins
                                    + " 个引脚无逻辑连接，PLC IO 支路不完整"
                                    + "（查母线分支节点方向/电源点路由）。",
                                    pageGroup.Key, i.Ident, i);
                    if (plccCount > 0 && pointCount < 6)
                        AddIssue(issues, "error", "PLC_IO_POINTS_MISSING",
                            "PLC 盒 PLCC 只有 " + pointCount + " 个 PLCCPP 连接点，"
                            + "应至少电源 L+/M 与 DI/DO 共 6 个。",
                            pageGroup.Key, null, null);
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
                var mainGroups = new Dictionary<string, List<FnInfo>>();
                var mainUnknown = 0;
                foreach (var i in infos)
                {
                    var isMain = EplanHelpers.IsMainFunction(i.Fn);
                    if (!isMain.HasValue) { mainUnknown++; continue; }
                    if (!isMain.Value) continue;
                    var key = i.Tag ?? i.Ident ?? "";
                    if (key.Length == 0) continue;
                    if (!mainByTag.ContainsKey(key)) mainByTag[key] = i;
                    List<FnInfo> group;
                    if (!mainGroups.TryGetValue(key, out group))
                        mainGroups[key] = group = new List<FnInfo>();
                    group.Add(i);
                }
                // 同一设备只能有一个主功能（check_run DeviceTags
                // 「设备标识符多次出现,过多主功能」error）。复合按钮
                // NO+NC 两触点默认都是主功能，正反转真机实测
                // -SB2/-SB3 各报一条；模板须把 NC 互锁触点显式
                // 设 IsMainFunction=false，NO 触点保留主功能。
                foreach (var kv in mainGroups)
                {
                    if (kv.Value.Count < 2) continue;
                    var spots = new List<string>();
                    foreach (var i in kv.Value)
                        spots.Add((i.Symbol ?? "?") + "(" + i.X + "," + i.Y + ")");
                    AddIssue(issues, "error", "DUPLICATE_MAIN_FUNCTION",
                        "设备 " + kv.Key + " 有 " + kv.Value.Count
                        + " 个主功能（" + string.Join(", ", spots.ToArray())
                        + "），同一设备只能保留一个主功能，其余功能须设 "
                        + "IsMainFunction=false（如复合按钮只留 NO 触点为"
                        + "主功能、NC 互锁触点取消主功能）。",
                        kv.Value[0].Page, kv.Key, kv.Value[0]);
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
                r["pinsViaConnectionSymbol"] = pinsViaConnectionSymbol;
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
        /// 模板可选自动绑部件：parts_json={"-QF1":"部件号",...}。
        /// 部件号须已存在于当前部件库（先 part_search/part_create/
        /// part_import），不存在时回读 partNumber 为空、verified=false
        /// 并警告，不假装绑定成功。未传 parts_json 返回 null。
        /// </summary>
        private static JArray BindTemplateParts(Project project, Policy policy, Params p,
            JArray warnings)
        {
            var raw = p.GetString("parts_json", "partsJson", "parts");
            if (string.IsNullOrWhiteSpace(raw)) return null;
            JObject map;
            try { map = JObject.Parse(raw); }
            catch (Exception ex)
            {
                throw WorkerException.Validation(
                    "parts_json 不是 JSON 对象：" + ex.Message,
                    new JObject { ["field"] = "parts_json" });
            }
            var arr = new JArray();
            // 部件在沙盒库时传 parts_database_path 临时切换选中库。
            return PartsHandlers.WithSelectedDb(policy,
                p.GetString("parts_database_path", "partsDatabasePath",
                    "database_path", "databasePath"),
                warnings, () =>
            {
            foreach (var kv in map)
            {
                var tag = kv.Key.Trim();
                if (!tag.StartsWith("-")) tag = "-" + tag;
                // 值可为 "部件号" 或 {"part_number":..,"variant":..}；
                // 变量缺省 "1"（空变量 check_run 报变量未存储，实测）。
                var nr = "";
                var variant = "1";
                if (kv.Value is JObject vo)
                {
                    nr = ((string)(vo["part_number"] ?? vo["partNumber"]) ?? "").Trim();
                    variant = ((string)vo["variant"] ?? "1").Trim();
                    if (variant.Length == 0) variant = "1";
                }
                else nr = ((string)kv.Value ?? "").Trim();
                var o = new JObject
                    { ["deviceTag"] = tag, ["partNumber"] = nr,
                      ["variant"] = variant };
                try
                {
                    var fn = EplanHelpers.FindMainFunction(project, tag);
                    fn.AddArticleReference(nr, variant, 1, false);
                    var refs = EplanHelpers.ArticleReferencesJson(fn);
                    var verified = false;
                    foreach (JObject r0 in refs)
                        if (string.Equals((string)r0["partNumber"], nr,
                                StringComparison.OrdinalIgnoreCase))
                            verified = true;
                    o["verified"] = verified;
                    if (!verified)
                        ResultUtil.Warn(warnings, "模板绑部件 " + tag
                            + " -> " + nr + " 回读未确认：部件号可能"
                            + "不存在于当前部件库，先 part_search 核对，"
                            + "不要当作已绑定。");
                }
                catch (Exception ex)
                {
                    o["verified"] = false;
                    o["error"] = ex.Message;
                    ResultUtil.Warn(warnings, "模板绑部件 " + tag
                        + " 失败：" + ex.Message);
                }
                arr.Add(o);
            }
            return arr;
            });
        }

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
                var page = EnsureEmptyCircuitPage(project, pageName,
                    "起保停电路", warnings);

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

                FinishCircuitTemplate(project, page, warnings);

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placed"] = placed;
                r["placedCount"] = placed.Count;
                var partBindings = BindTemplateParts(project, policy, p, warnings);
                if (partBindings != null) r["partBindings"] = partBindings;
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



        // ---------- circuit_forward_reverse（正反转模板） ----------

        /// <summary>
        /// 一键生成正反转页（双重互锁）：
        /// 主回路 BP 进电 L1/L2/L3→QF(FA3)→上母线分 KM1/KM2 两支：
        /// KM1 三极 SL 极序 L1/L2/L3（x=80/88/96），KM2 三极 SL
        /// 极序反排 L3/L2/L1（x=120/128/136，连接点代号 5/6、3/4、
        /// 1/2）实现换相；下母线汇流 U/V/W→FR(FT3)→BP 出线
        /// U/V/W→M(M3)+PE 接地(ERDE)。母线为 TOUR 分支+CO 拐角的
        /// 自动连接线，轨距 5mm 使异相轨交叉点避开 TOUR/CO 引脚
        /// （交叉无连接符号不连通；旧轨距 4 交叉点距引脚仅 2mm）。
        /// 控制回路 BP L→SB1 停止(SOD NC)→分正/反两支：
        /// 正支 SB2 NO(SSD)+KM1 自锁(S)矩形并联→SB3 NC(SOD 按钮
        /// 互锁)→KM2 NC 辅助(O 电气互锁)→KM1 线圈(K)；
        /// 反支 SB3 NO+KM2 自锁→SB2 NC→KM1 NC 辅助→KM2 线圈；
        /// 两支汇流经 FR 辅助(O 95/96)→BP N。线圈回路无保险。
        /// 复合按钮 SB2/SB3 只留 NO 触点为主功能，NC 互锁触点
        /// 显式取消主功能；分支网引脚写允许目标数（3 引脚网=2、
        /// 进线母线 5 引脚网=4）。2026-12-23 真机复验通过
        /// （ForwardReverse_FixVerify_20261223，check_run 0 error）。
        /// 页不存在自动建，已有功能拒绝叠画。
        /// </summary>
        public static JObject CircuitForwardReverse(EplanSession session,
            Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.GetString("page_name", "pageName", "page") ?? "+EAA/2";
            var ox = p.GetDouble(0, "x", "origin_x", "originX");
            var oy = p.GetDouble(0, "y", "origin_y", "originY");
            var qf = Tag(p, "qf_tag", "-QF1");
            var km1 = Tag(p, "km1_tag", "-KM1");
            var km2 = Tag(p, "km2_tag", "-KM2");
            var fr = Tag(p, "fr_tag", "-FR1");
            var motor = Tag(p, "motor_tag", "-M1");
            var sb1 = Tag(p, "sb1_tag", "-SB1");
            var sb2 = Tag(p, "sb2_tag", "-SB2");
            var sb3 = Tag(p, "sb3_tag", "-SB3");

            return session.WithProject(linkPath, project =>
            {
                var page = EnsureEmptyCircuitPage(project, pageName,
                    "正反转电路", warnings);
                var placed = new JArray();
                _placedInterruptionPoints.Clear();

                // ---- 主回路 ----
                // 进电箭头与 QF：x=80/88/96，BP y=268，QF y=244。
                PlaceInterruptionPoint(project, page, "L1",
                    ox + 80, oy + 268, placed, warnings);
                PlaceInterruptionPoint(project, page, "L2",
                    ox + 88, oy + 268, placed, warnings);
                PlaceInterruptionPoint(project, page, "L3",
                    ox + 96, oy + 268, placed, warnings);
                // 分支网引脚允许目标数按网实际最大分支度给（3 引脚
                // 网=2）：QF 出线分 KM1/KM2、KM 极上下均为母线
                // 分支网、FR 进线汇 KM1/KM2。功能定义默认目标数
                // 不足时 check_run 报 P005025「连接过多」。
                PlaceFn(project, page, "breaker_3p", ox + 80, oy + 244, qf,
                    placed, warnings, new[] { "1", "2", "3", "4", "5", "6" },
                    allowedTargets: new[] { 0, 2, 0, 2, 0, 2 });
                // KM1 正转三极（极序 L1/L2/L3），只第一极显示标识。
                PlaceFn(project, page, "contactor_main_no", ox + 80, oy + 204, km1,
                    placed, warnings, new[] { "1", "2" },
                    allowedTargets: new[] { 2, 2 });
                PlaceFn(project, page, "contactor_main_no", ox + 88, oy + 204, km1,
                    placed, warnings, new[] { "3", "4" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 2 });
                PlaceFn(project, page, "contactor_main_no", ox + 96, oy + 204, km1,
                    placed, warnings, new[] { "5", "6" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 2 });
                // KM2 反转三极：极序反排，x=120 接 L3（代号 5/6）、
                // x=128 接 L2（3/4）、x=136 接 L1（1/2），换相由此实现。
                PlaceFn(project, page, "contactor_main_no", ox + 120, oy + 204, km2,
                    placed, warnings, new[] { "5", "6" },
                    allowedTargets: new[] { 2, 2 });
                PlaceFn(project, page, "contactor_main_no", ox + 128, oy + 204, km2,
                    placed, warnings, new[] { "3", "4" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 2 });
                PlaceFn(project, page, "contactor_main_no", ox + 136, oy + 204, km2,
                    placed, warnings, new[] { "1", "2" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 2 });
                // 上母线：L1 轨 y=228、L2 轨 y=223、L3 轨 y=218
                // （轨距 5，2026-12-23 真机 check_run 2 条 P005025
                // 后改：旧轨距 4 与 TOUR/CO 引脚偏移同量级，异相
                // 轨交叉点距下方 TOUR 的 Up 引脚仅 2mm（引脚偏移
                // 若为 4mm 则引脚正落在异相轨上逻辑误连）；轨距 5
                // 后交叉点距任一 TOUR/CO 引脚至少 1mm（偏移 2mm
                // 时 3mm），交叉无连接符号不连通。TOUR 在
                // QF→KM1 竖线上分支，CO 拐入 KM2 极顶。
                PlaceConnSymbol(project, page, "TOUR", ox + 80, oy + 228, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 136, oy + 228, placed, warnings, 3);
                PlaceConnSymbol(project, page, "TOUR", ox + 88, oy + 223, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 128, oy + 223, placed, warnings, 3);
                PlaceConnSymbol(project, page, "TOUR", ox + 96, oy + 218, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 120, oy + 218, placed, warnings, 3);
                // 下母线汇流：U 轨 y=190、V 轨 y=185、W 轨 y=180
                // （轨距同上改 5），KM2 极底经 CO/TOUR 汇入
                // KM1→FR 竖线。
                PlaceConnSymbol(project, page, "TOUR", ox + 80, oy + 190, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 136, oy + 190, placed, warnings, 2);
                PlaceConnSymbol(project, page, "TOUR", ox + 88, oy + 185, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 128, oy + 185, placed, warnings, 2);
                PlaceConnSymbol(project, page, "TOUR", ox + 96, oy + 180, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 120, oy + 180, placed, warnings, 2);
                PlaceFn(project, page, "thermal_3p", ox + 80, oy + 164, fr,
                    placed, warnings, new[] { "1", "2", "3", "4", "5", "6" },
                    allowedTargets: new[] { 2, 0, 2, 0, 2, 0 });
                PlaceInterruptionPoint(project, page, "U",
                    ox + 80, oy + 148, placed, warnings);
                PlaceInterruptionPoint(project, page, "V",
                    ox + 88, oy + 148, placed, warnings);
                PlaceInterruptionPoint(project, page, "W",
                    ox + 96, oy + 148, placed, warnings);
                PlaceFn(project, page, "motor_3ph", ox + 80, oy + 124, motor,
                    placed, warnings, new[] { "U", "V", "W", "PE" });
                PlaceFn(project, page, "earth", ox + 96, oy + 114, "-PE",
                    placed, warnings, new[] { "PE" }, hideTagDisplay: true,
                    mainFunction: true);

                // ---- 控制回路 ----
                // 正支 x=208、自锁 x=240；反支 x=272、自锁 x=304。
                PlaceInterruptionPoint(project, page, "L",
                    ox + 208, oy + 268, placed, warnings);
                // 进线母线网 5 引脚（SB1 出线分正/反两支+两自锁），
                // 目标指定分解可能把分支集中到网内任一引脚，网内
                // 引脚允许目标数按最大分支度给 4；自锁下端网与
                // 公共回线网均为 3 引脚网，给 2。
                PlaceFn(project, page, "pushbutton_nc", ox + 208, oy + 244, sb1,
                    placed, warnings, new[] { "11", "12" },
                    allowedTargets: new[] { 0, 4 });
                // 进线母线 y=228：TOUR 分支去反支，CO 拐入反支顶。
                PlaceConnSymbol(project, page, "TOUR", ox + 208, oy + 228, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 272, oy + 228, placed, warnings, 3);
                // 正支：SB2 NO + KM1 自锁矩形并联（只并 SB2）。
                // SB2/SB3 为复合按钮：NO 触点保留默认主功能，
                // 对方支路的 NC 互锁触点显式取消主功能（见下），
                // 否则同一设备两个主功能报 DeviceTags error。
                PlaceFn(project, page, "pushbutton_no", ox + 208, oy + 204, sb2,
                    placed, warnings, new[] { "13", "14" },
                    allowedTargets: new[] { 4, 2 });
                PlaceFn(project, page, "aux_no", ox + 240, oy + 204, km1,
                    placed, warnings, new[] { "13", "14" },
                    allowedTargets: new[] { 4, 2 });
                PlaceConnSymbol(project, page, "TOUR", ox + 208, oy + 220, placed, warnings);
                PlaceConnSymbol(project, page, "TOUR", ox + 208, oy + 188, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 240, oy + 220, placed, warnings, 3);
                PlaceConnSymbol(project, page, "CO", ox + 240, oy + 188, placed, warnings, 2);
                // 正支互锁：SB3 NC（按钮互锁，取消主功能）+
                // KM2 NC 辅助（电气互锁）。
                PlaceFn(project, page, "pushbutton_nc", ox + 208, oy + 172, sb3,
                    placed, warnings, new[] { "11", "12" },
                    mainFunction: false, allowedTargets: new[] { 2, 0 });
                PlaceFn(project, page, "aux_nc", ox + 208, oy + 148, km2,
                    placed, warnings, new[] { "21", "22" });
                PlaceFn(project, page, "coil", ox + 208, oy + 116, km1,
                    placed, warnings, new[] { "A1", "A2" },
                    allowedTargets: new[] { 0, 2 });
                // 反支：SB3 NO + KM2 自锁矩形并联（只并 SB3）。
                PlaceFn(project, page, "pushbutton_no", ox + 272, oy + 204, sb3,
                    placed, warnings, new[] { "13", "14" },
                    allowedTargets: new[] { 4, 2 });
                PlaceFn(project, page, "aux_no", ox + 304, oy + 204, km2,
                    placed, warnings, new[] { "13", "14" },
                    allowedTargets: new[] { 4, 2 });
                PlaceConnSymbol(project, page, "TOUR", ox + 272, oy + 220, placed, warnings);
                PlaceConnSymbol(project, page, "TOUR", ox + 272, oy + 188, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 304, oy + 220, placed, warnings, 3);
                PlaceConnSymbol(project, page, "CO", ox + 304, oy + 188, placed, warnings, 2);
                // 反支互锁：SB2 NC（按钮互锁，取消主功能）+
                // KM1 NC 辅助（电气互锁）。
                PlaceFn(project, page, "pushbutton_nc", ox + 272, oy + 172, sb2,
                    placed, warnings, new[] { "11", "12" },
                    mainFunction: false, allowedTargets: new[] { 2, 0 });
                PlaceFn(project, page, "aux_nc", ox + 272, oy + 148, km1,
                    placed, warnings, new[] { "21", "22" });
                PlaceFn(project, page, "coil", ox + 272, oy + 116, km2,
                    placed, warnings, new[] { "A1", "A2" },
                    allowedTargets: new[] { 0, 2 });
                // 公共回线 y=100 汇流→FR 辅助 95/96→N。
                PlaceConnSymbol(project, page, "TOUR", ox + 208, oy + 100, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 272, oy + 100, placed, warnings, 2);
                PlaceFn(project, page, "aux_nc", ox + 208, oy + 84, fr,
                    placed, warnings, new[] { "95", "96" },
                    allowedTargets: new[] { 2, 0 });
                PlaceInterruptionPoint(project, page, "N",
                    ox + 208, oy + 60, placed, warnings);

                FinishCircuitTemplate(project, page, warnings);

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placed"] = placed;
                r["placedCount"] = placed.Count;
                var partBindings = BindTemplateParts(project, policy, p, warnings);
                if (partBindings != null) r["partBindings"] = partBindings;
                r["powerInfeed"] = "红色箭头中断点 BP：主回路进电 L1/L2/L3、"
                    + "出线 U/V/W（FR 与电机之间），控制进电 L、回线 N；"
                    + "KM2 极序反排（L3/L2/L1）换相，上下母线汇流；"
                    + "双重互锁=按钮 NC 互锁+接触器 NC 辅助互锁，线圈回路无保险";
                ResultUtil.Warn(warnings,
                    "正反转模板已真机复验通过（2026-12-23 "
                    + "ForwardReverse_FixVerify_20261223：drawing_validate "
                    + "0 error、check_run 0 error、PDF 整页目检换相/双重"
                    + "互锁/自锁正确）；部件未绑定属示例库限制。");
                return r;
            }, "circuit_forward_reverse");
        }

        // ---------- circuit_star_delta（星三角模板） ----------

        /// <summary>
        /// 一键生成星三角（Y-Δ）降压启动页：
        /// 主回路 BP 进电 L1/L2/L3→QF(FA3)→上母线分两路：
        /// KM1 主接触器(3×SL x=80/88/96)→FR(FT3)→六端子电机
        /// M2YD 上排 U1/V1/W1；KM2 角接触器(3×SL x=128/136/144，
        /// 上端 L1/L2/L3、下端经 Δ 母线分别接 W2/U2/V2 实现角接)；
        /// KM3 星接触器(3×SL x=80/88/96，电机下方)上端接
        /// U2/V2/W2、下端经星点母线短接。PE 引脚在 M2YD 右上
        /// (相对 +24,+8)，ERDE 按此对齐。母线轨距 5mm，交叉无
        /// 连接符号不连通（正反转真机验证的母线画法）。
        /// 控制回路 BP L→SB1 停止(SOD NC)→分三支：KM1 支
        /// SB2 启动(SSD)+KM1 自锁(S)矩形并联→KM1 线圈(K)，
        /// KT 时间继电器线圈(KA2 通电延时)与 KM1 线圈并联；
        /// KM3 星支 KT NC 延时断开(OSV)→KM2 NC 辅助(O 互锁)
        /// →KM3 线圈；KM2 角支 KT NO 延时闭合(SOV)→KM3 NC
        /// 辅助(O 互锁)→KM2 线圈；三支汇流经 FR 辅助(O 95/96)
        /// →BP N。启动时 KM1+KM3+KT 吸合（星），KT 延时到 OSV
        /// 断开 KM3、SOV 闭合 KM2（角），星角双互锁防同时吸合。
        /// KT 延时触点显式取消主功能（线圈 KA2 为主功能），
        /// 分支网引脚写允许目标数，线圈回路无保险，触点映像关。
        /// 符号 2026-12-23 沙盒实测：M2YD 引脚上排 (0/8/16,+8)、
        /// 下排 (0/8/16,-8)、PE (+24,+8)；KA2/SOV/OSV 引脚 (0,±4)。
        /// 页不存在自动建，已有功能拒绝叠画。2026-12-23 真机复验全过（StarDelta_Fix2Verify_20261223，validate/check 0 error）。
        /// </summary>
        public static JObject CircuitStarDelta(EplanSession session,
            Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.GetString("page_name", "pageName", "page") ?? "+EAA/2";
            var ox = p.GetDouble(0, "x", "origin_x", "originX");
            var oy = p.GetDouble(0, "y", "origin_y", "originY");
            var qf = Tag(p, "qf_tag", "-QF1");
            var km1 = Tag(p, "km1_tag", "-KM1");
            var km2 = Tag(p, "km2_tag", "-KM2");
            var km3 = Tag(p, "km3_tag", "-KM3");
            var kt = Tag(p, "kt_tag", "-KT1");
            var fr = Tag(p, "fr_tag", "-FR1");
            var motor = Tag(p, "motor_tag", "-M1");
            var sb1 = Tag(p, "sb1_tag", "-SB1");
            var sb2 = Tag(p, "sb2_tag", "-SB2");

            return session.WithProject(linkPath, project =>
            {
                var page = EnsureEmptyCircuitPage(project, pageName,
                    "星三角电路", warnings);
                var placed = new JArray();
                _placedInterruptionPoints.Clear();

                // ---- 主回路 ----
                PlaceInterruptionPoint(project, page, "L1",
                    ox + 80, oy + 268, placed, warnings);
                PlaceInterruptionPoint(project, page, "L2",
                    ox + 88, oy + 268, placed, warnings);
                PlaceInterruptionPoint(project, page, "L3",
                    ox + 96, oy + 268, placed, warnings);
                // QF 出线网 3 引脚（QF+KM1+KM2），目标数 2。
                PlaceFn(project, page, "breaker_3p", ox + 80, oy + 244, qf,
                    placed, warnings, new[] { "1", "2", "3", "4", "5", "6" },
                    allowedTargets: new[] { 0, 2, 0, 2, 0, 2 });
                // KM1 主接触器三极，只第一极显示标识。
                PlaceFn(project, page, "contactor_main_no", ox + 80, oy + 216, km1,
                    placed, warnings, new[] { "1", "2" },
                    allowedTargets: new[] { 2, 0 });
                PlaceFn(project, page, "contactor_main_no", ox + 88, oy + 216, km1,
                    placed, warnings, new[] { "3", "4" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 0 });
                PlaceFn(project, page, "contactor_main_no", ox + 96, oy + 216, km1,
                    placed, warnings, new[] { "5", "6" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 0 });
                // KM2 角接触器三极：x=128 上 L1 下 W2、x=136 上 L2
                // 下 U2、x=144 上 L3 下 V2（绕组 Δ 对应）。
                PlaceFn(project, page, "contactor_main_no", ox + 128, oy + 216, km2,
                    placed, warnings, new[] { "1", "2" },
                    allowedTargets: new[] { 2, 2 });
                PlaceFn(project, page, "contactor_main_no", ox + 136, oy + 216, km2,
                    placed, warnings, new[] { "3", "4" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 2 });
                PlaceFn(project, page, "contactor_main_no", ox + 144, oy + 216, km2,
                    placed, warnings, new[] { "5", "6" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 2 });
                // 上母线 L1/L2/L3 轨 y=232/227/222（轨距 5）。
                PlaceConnSymbol(project, page, "TOUR", ox + 80, oy + 232, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 128, oy + 232, placed, warnings, 3);
                PlaceConnSymbol(project, page, "TOUR", ox + 88, oy + 227, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 136, oy + 227, placed, warnings, 3);
                PlaceConnSymbol(project, page, "TOUR", ox + 96, oy + 222, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 144, oy + 222, placed, warnings, 3);
                PlaceFn(project, page, "thermal_3p", ox + 80, oy + 188, fr,
                    placed, warnings, new[] { "1", "2", "3", "4", "5", "6" });
                // 六端子电机 M2YD：上排 U1/V1/W1 引脚 y=160，
                // 下排 U2/V2/W2 引脚 y=144，PE 引脚 (104,160)。
                // 下排引脚网 3 引脚（电机+KM2+KM3），目标数 2。
                PlaceFn(project, page, "motor_star_delta", ox + 80, oy + 152, motor,
                    placed, warnings,
                    new[] { "U1", "V1", "W1", "U2", "V2", "W2", "PE" },
                    allowedTargets: new[] { 0, 0, 0, 2, 2, 2, 0 });
                // PE 接地：电机 PE 引脚 (104,160) 方向 Up。ERDE
                // 变体0 引脚 (0,+2) 也 Up，同向不生成连接（上移
                // 164 仍未连，2026-12-23 复验实测）；用变体2
                // 引脚 (0,-2) Down 放 (104,168)，引脚 (104,166)
                // 与电机 PE 相向，沙盒实测两端 connectionCount=1。
                // 标识隐藏+主功能。
                PlaceFn(project, page, "earth", ox + 104, oy + 168, "-PE",
                    placed, warnings, new[] { "PE" }, hideTagDisplay: true,
                    mainFunction: true, variantIndex: 2);
                // Δ 母线：W2 轨 y=136、U2 轨 y=131、V2 轨 y=126，
                // TOUR 在电机下排竖线上，CO 拐入 KM2 极底竖线。
                PlaceConnSymbol(project, page, "TOUR", ox + 96, oy + 136, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 128, oy + 136, placed, warnings, 2);
                PlaceConnSymbol(project, page, "TOUR", ox + 80, oy + 131, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 136, oy + 131, placed, warnings, 2);
                PlaceConnSymbol(project, page, "TOUR", ox + 88, oy + 126, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 144, oy + 126, placed, warnings, 2);
                // KM3 星接触器三极（电机下方），上端 U2/V2/W2。
                PlaceFn(project, page, "contactor_main_no", ox + 80, oy + 104, km3,
                    placed, warnings, new[] { "1", "2" },
                    allowedTargets: new[] { 2, 2 });
                PlaceFn(project, page, "contactor_main_no", ox + 88, oy + 104, km3,
                    placed, warnings, new[] { "3", "4" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 2 });
                PlaceFn(project, page, "contactor_main_no", ox + 96, oy + 104, km3,
                    placed, warnings, new[] { "5", "6" }, hideTagDisplay: true,
                    allowedTargets: new[] { 2, 2 });
                // 星点母线：三极下端（y=100）单轨 y=92 短接：
                // 左 CO 变体1(Right+Up)、中 TLRO(TNodeUp，
                // Left/Right/Up)、右 CO 变体2(Left+Up)。
                // 旧三轨汇公共竖线画法真机 KM3 三下端恒未连：
                // TOUR 下端悬空桩使整网不生成连接（沙盒实测
                // TOUR Down 必须落到功能引脚，BP 箭头作终端
                // 也不行）；TLRO 无下桩，沙盒实测三极下端
                // connectionCount=1/2/1（2026-12-23）。
                PlaceConnSymbol(project, page, "CO", ox + 80, oy + 92, placed, warnings, 1);
                PlaceConnSymbol(project, page, "TLRO", ox + 88, oy + 92, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 96, oy + 92, placed, warnings, 2);

                // ---- 控制回路 ----
                // KM1 支 x=200、自锁 x=228、KT 支 x=256、
                // KM3 星支 x=292、KM2 角支 x=356。
                PlaceInterruptionPoint(project, page, "L",
                    ox + 200, oy + 268, placed, warnings);
                // 进线网 5 引脚（SB1 出+SB2+自锁+OSV+SOV），目标数 4。
                PlaceFn(project, page, "pushbutton_nc", ox + 200, oy + 244, sb1,
                    placed, warnings, new[] { "11", "12" },
                    allowedTargets: new[] { 0, 4 });
                // 进线母线错轨分两支（TOUR 引脚 Down/Up/Right
                // 无 Left，中间分支 TOUR 接不到左侧横轨，旧画法
                // 星/角支路成悬空孤岛，2026-12-23 真机实测）：
                // 远支 KM2 高轨 y=234、近支 KM3 低轨 y=229，
                // 横轨不穿竖线。
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 234, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 356, oy + 234, placed, warnings, 3);
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 229, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 292, oy + 229, placed, warnings, 3);
                // KM1 支：SB2 启动 + KM1 自锁矩形并联（只并 SB2）。
                // SB2 后网 4 引脚（SB2+自锁+KM1 线圈+KT 线圈），目标数 3。
                PlaceFn(project, page, "pushbutton_no", ox + 200, oy + 204, sb2,
                    placed, warnings, new[] { "13", "14" },
                    allowedTargets: new[] { 4, 3 });
                PlaceFn(project, page, "aux_no", ox + 228, oy + 204, km1,
                    placed, warnings, new[] { "13", "14" },
                    allowedTargets: new[] { 4, 3 });
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 220, placed, warnings);
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 188, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 228, oy + 220, placed, warnings, 3);
                PlaceConnSymbol(project, page, "CO", ox + 228, oy + 188, placed, warnings, 2);
                // KT 线圈与 KM1 线圈并联：上端经 y=180 轨接 SB2 后网。
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 180, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 256, oy + 180, placed, warnings, 3);
                // 回线网 5 引脚（三线圈+KT+FR 辅助），目标数 4。
                PlaceFn(project, page, "coil", ox + 200, oy + 148, km1,
                    placed, warnings, new[] { "A1", "A2" },
                    allowedTargets: new[] { 3, 4 });
                PlaceFn(project, page, "timer_coil_on_delay", ox + 256, oy + 148, kt,
                    placed, warnings, new[] { "A1", "A2" },
                    allowedTargets: new[] { 3, 4 });
                // KM3 星支：KT NC 延时断开 OSV（取消主功能）+
                // KM2 NC 辅助互锁 → KM3 线圈。
                PlaceFn(project, page, "timer_nc_delay_open", ox + 292, oy + 204, kt,
                    placed, warnings, new[] { "21", "22" },
                    mainFunction: false, allowedTargets: new[] { 4, 0 });
                PlaceFn(project, page, "aux_nc", ox + 292, oy + 180, km2,
                    placed, warnings, new[] { "21", "22" });
                PlaceFn(project, page, "coil", ox + 292, oy + 148, km3,
                    placed, warnings, new[] { "A1", "A2" },
                    allowedTargets: new[] { 0, 4 });
                // KM2 角支：KT NO 延时闭合 SOV（取消主功能）+
                // KM3 NC 辅助互锁 → KM2 线圈。
                PlaceFn(project, page, "timer_no_delay_close", ox + 356, oy + 204, kt,
                    placed, warnings, new[] { "13", "14" },
                    mainFunction: false, allowedTargets: new[] { 4, 0 });
                PlaceFn(project, page, "aux_nc", ox + 356, oy + 180, km3,
                    placed, warnings, new[] { "21", "22" });
                PlaceFn(project, page, "coil", ox + 356, oy + 148, km2,
                    placed, warnings, new[] { "A1", "A2" },
                    allowedTargets: new[] { 0, 4 });
                // 公共回线错轨汇流→FR 辅助 95/96→N（同进线：
                // 中间 TOUR 无 Left 引脚接不到横轨）：KT 轨
                // y=124、KM3 轨 y=119、KM2 轨 y=114，远支低轨，
                // 横轨不穿竖线。
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 124, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 256, oy + 124, placed, warnings, 2);
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 119, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 292, oy + 119, placed, warnings, 2);
                PlaceConnSymbol(project, page, "TOUR", ox + 200, oy + 114, placed, warnings);
                PlaceConnSymbol(project, page, "CO", ox + 356, oy + 114, placed, warnings, 2);
                PlaceFn(project, page, "aux_nc", ox + 200, oy + 100, fr,
                    placed, warnings, new[] { "95", "96" },
                    allowedTargets: new[] { 4, 0 });
                PlaceInterruptionPoint(project, page, "N",
                    ox + 200, oy + 76, placed, warnings);

                FinishCircuitTemplate(project, page, warnings);

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placed"] = placed;
                r["placedCount"] = placed.Count;
                var partBindings = BindTemplateParts(project, policy, p, warnings);
                if (partBindings != null) r["partBindings"] = partBindings;
                r["powerInfeed"] = "红色箭头中断点 BP：主回路进电 L1/L2/L3，"
                    + "控制进电 L、回线 N；KM1 主+KM2 角(L1→W2/L2→U2/"
                    + "L3→V2)+KM3 星短接 U2/V2/W2，六端子电机 M2YD，"
                    + "KT(KA2) 通电延时 OSV 断星/SOV 合角，星角 NC 辅助"
                    + "互锁，线圈回路无保险";
                ResultUtil.Warn(warnings,
                    "星三角模板已真机复验全过（StarDelta_Fix2Verify_20261223）：drawing_validate "
                    + "0 error、check_run 0 error、PDF 整页目检（Δ 母线"
                    + "绕组对应、星点短接、KT 延时触点与星角互锁、"
                    + "单标识、无触点映像）。");
                return r;
            }, "circuit_star_delta");
        }


        // ---------- circuit_vfd（变频器模板） ----------

        /// <summary>
        /// 一键生成变频器页：BP 进电 L1/L2/L3→QF(FA3)→变频器
        /// DC 设备盒(SPECIAL/DC)+DCP 端子 R/S/T 入、U/V/W 出
        /// →BP 出线 U/V/W→M(M3)+PE 接地(ERDE)；控制 BP L→
        /// SB1 停止(SOD)→SB2 启动(SSD)→DCP DI1 运行命令，
        /// DCP COM→BP N。符号实测（2026-12-23 沙盒+PDF）：
        /// GBOX33/G33 是整流器不是变频器；ESS Frequency_Control
        /// 宏中变频器为 DC 盒+DCP 端子。DCP 变体0引脚(0,+3)Up、
        /// 变体2(0,-4)Down、变体3(+2,0)Right，上端子变体0、
        /// 下端子变体2、右边缘控制端子变体3。
        /// 盒体（fix3）：旧版 PlaceFn 两参 Create 只得 DC 符号
        /// 默认小框、端子不在盒边（fix2 整页目检）。改用官方
        /// Function.Create(Page,SymbolVariant,PointD,PointD)
        /// （2022 DLL 元数据+官方文档：该重载设置 LogicalArea；
        /// BoxedDevice 为黑盒类、Create(Page) 无符号参数，
        /// 不换类以免功能定义变化），逻辑区 (64,164)-(124,212)
        /// 包围 R/S/T/U/V/W，DI1 落右边缘 x=124 引脚朝右经
        /// CO 转角接 SB2，COM 落底边 (112,176) 引脚朝下直下接 N（fix4）。页上 DC 盒使后续功能可见名带
        /// ">+-" 前缀，EnsureDeviceTagDisplay 已清洗。
        /// 页不存在自动建，已有功能拒绝叠画。2026-12-23 真机验证通过。
        /// </summary>
        public static JObject CircuitVfd(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.GetString("page_name", "pageName", "page") ?? "+EAA/2";
            var ox = p.GetDouble(0, "x", "origin_x", "originX");
            var oy = p.GetDouble(0, "y", "origin_y", "originY");
            var qf = Tag(p, "qf_tag", "-QF1");
            var vfd = Tag(p, "vfd_tag", "-U1");
            var motor = Tag(p, "motor_tag", "-M1");
            var sb1 = Tag(p, "sb1_tag", "-SB1");
            var sb2 = Tag(p, "sb2_tag", "-SB2");

            return session.WithProject(linkPath, project =>
            {
                var page = EnsureEmptyCircuitPage(project, pageName,
                    "变频器电路", warnings);
                var placed = new JArray();
                _placedInterruptionPoints.Clear();

                PlaceInterruptionPoint(project, page, "L1", ox + 80, oy + 252, placed, warnings);
                PlaceInterruptionPoint(project, page, "L2", ox + 88, oy + 252, placed, warnings);
                PlaceInterruptionPoint(project, page, "L3", ox + 96, oy + 252, placed, warnings);
                PlaceFn(project, page, "breaker_3p", ox + 80, oy + 228, qf, placed, warnings,
                    new[] { "1", "2", "3", "4", "5", "6" });
                // 变频输入端子 R/S/T：DCP 变体0引脚(0,+3)Up 朝上接 QF
                // 下引脚（2026-12-23 真机复验：变体2引脚朝下与 QF 同向
                // 不连通，且与输出端子上下直通短接变频器）。
                PlaceFn(project, page, "vfd_terminal", ox + 80, oy + 204, vfd, placed, warnings,
                    new[] { "R" }, hideTagDisplay: true, mainFunction: false, variantIndex: 0);
                PlaceFn(project, page, "vfd_terminal", ox + 88, oy + 204, vfd, placed, warnings,
                    new[] { "S" }, hideTagDisplay: true, mainFunction: false, variantIndex: 0);
                PlaceFn(project, page, "vfd_terminal", ox + 96, oy + 204, vfd, placed, warnings,
                    new[] { "T" }, hideTagDisplay: true, mainFunction: false, variantIndex: 0);
                // DC 设备盒本体（主功能，唯一显示 -U1）：逻辑区
                // (64,164)-(124,212) 包围上下端子，端子在盒内
                // 上下边缘、引线穿盒边（fix3，见 PlaceVfdBox）。
                PlaceVfdBox(project, page, ox, oy, vfd, placed, warnings);
                // 变频输出端子 U/V/W：DCP 变体2引脚(0,-4)Down 朝下接
                // 出线箭头/电机（与输入端子引脚相背，不直通）。
                PlaceFn(project, page, "vfd_terminal", ox + 80, oy + 176, vfd, placed, warnings,
                    new[] { "U" }, hideTagDisplay: true, mainFunction: false, variantIndex: 2);
                PlaceFn(project, page, "vfd_terminal", ox + 88, oy + 176, vfd, placed, warnings,
                    new[] { "V" }, hideTagDisplay: true, mainFunction: false, variantIndex: 2);
                PlaceFn(project, page, "vfd_terminal", ox + 96, oy + 176, vfd, placed, warnings,
                    new[] { "W" }, hideTagDisplay: true, mainFunction: false, variantIndex: 2);
                PlaceInterruptionPoint(project, page, "U", ox + 80, oy + 148, placed, warnings);
                PlaceInterruptionPoint(project, page, "V", ox + 88, oy + 148, placed, warnings);
                PlaceInterruptionPoint(project, page, "W", ox + 96, oy + 148, placed, warnings);
                PlaceFn(project, page, "motor_3ph", ox + 80, oy + 124, motor, placed, warnings,
                    new[] { "U", "V", "W", "PE" });
                PlaceFn(project, page, "earth", ox + 96, oy + 114, "-PE",
                    placed, warnings, new[] { "PE" }, hideTagDisplay: true,
                    mainFunction: true);

                // 控制回路 x=200（与起保停同布局）：L→SB1→SB2，
                // SB2 下引脚 (200,188) 经 CO 转角 (200,184)
                // Left+Up（变体2，星三角/正反转实测）横接盒右
                // 边缘 DI1 (124,184) 变体3引脚 (+2,0)Right
                // （fix3 真机 DI1 connectionCount=1）。
                // COM 改落盒底边 (112,176) 变体2引脚朝下，与
                // U/V/W 同排，竖线直下接 N 中断点 (112,148)
                // （fix4：fix3 COM 在右边缘经 CO 转角接 N，
                // 图面连通但中断点网不进 Pin.Connections、
                // validate 直线对齐判据不认弯折路由，误报
                // VFD_TERMINAL_UNCONNECTED 1 error；直下路由
                // 与 U/V/W 出线同判据，不放宽校验）。
                PlaceInterruptionPoint(project, page, "L", ox + 200, oy + 252, placed, warnings);
                PlaceFn(project, page, "pushbutton_nc", ox + 200, oy + 224, sb1, placed, warnings,
                    new[] { "11", "12" });
                PlaceFn(project, page, "pushbutton_no", ox + 200, oy + 192, sb2, placed, warnings,
                    new[] { "13", "14" });
                PlaceFn(project, page, "vfd_terminal", ox + 124, oy + 184, vfd, placed, warnings,
                    new[] { "DI1" }, hideTagDisplay: true, mainFunction: false, variantIndex: 3);
                PlaceConnSymbol(project, page, "CO", ox + 200, oy + 184, placed, warnings, 2);
                PlaceFn(project, page, "vfd_terminal", ox + 112, oy + 176, vfd, placed, warnings,
                    new[] { "COM" }, hideTagDisplay: true, mainFunction: false, variantIndex: 2);
                PlaceInterruptionPoint(project, page, "N", ox + 112, oy + 148, placed, warnings);

                FinishCircuitTemplate(project, page, warnings);

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placed"] = placed;
                r["placedCount"] = placed.Count;
                var partBindings = BindTemplateParts(project, policy, p, warnings);
                if (partBindings != null) r["partBindings"] = partBindings;
                r["powerInfeed"] = "红色箭头 BP：主进电 L1/L2/L3→QF→变频 R/S/T，"
                    + "变频 U/V/W→BP 出线→电机，控制 L→SB1→SB2→DI1、COM→N";
                ResultUtil.Warn(warnings,
                    "变频器为 DC 设备盒+DCP 端子（宏实证画法）；"
                    + "DI1/COM 为运行命令端子，参数/通讯/制动电阻未画，"
                    + "按实际变频器手册核对端子名。");
                return r;
            }, "circuit_vfd");
        }


        // ---------- circuit_plc_io（PLC IO 模板） ----------

        /// <summary>
        /// 一键生成 PLC IO 页：BP P24/M 24V 进电，PLC 盒
        /// PLCC(SPECIAL)+PLCCPP 连接点（左边缘变体1引脚朝左：
        /// L+/M 电源、I0.0~I0.3 DI；右边缘变体3引脚朝右：
        /// Q0.0~Q0.3 DO）。DI 支路 P24 母线(x=72,TOUR 分支)
        /// →SB1/SB2 按钮(SSD 变体1横向)/SQ1/SQ2 限位(SSM
        /// 变体1)→DI 点；DO 支路 DO 点→H1/H2 灯(H 变体1)/
        /// KM1/KM2 线圈(K 变体1)→M 母线(x=288,TOUL 分支)。
        /// 符号实测（2026-12-23）：P8 Tutorial PLC_DI_DO 宏
        /// 回读 PLCC 主功能+PLCCPP 左 DI/右 DO；沙盒放置
        /// PLCCPP 变体0/1/2/3 引脚 Up/Left/Down/Right，
        /// SSD/SSM/H 变体1 引脚 (±4,0) 横向。盒体四参 Create
        /// 设 LogicalArea (148,116)-(228,236) 包围连接点
        /// （同 VFD DC 盒 fix3/fix4 路径）。页不存在自动建，
        /// 已有功能拒绝叠画。2026-12-23 真机验证 validate/check_run 0 error、PDF 目检通过。
        /// </summary>
        public static JObject CircuitPlcIo(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.GetString("page_name", "pageName", "page") ?? "+EAA/2";
            var ox = p.GetDouble(0, "x", "origin_x", "originX");
            var oy = p.GetDouble(0, "y", "origin_y", "originY");
            var plc = Tag(p, "plc_tag", "-A1");

            return session.WithProject(linkPath, project =>
            {
                var page = EnsureEmptyCircuitPage(project, pageName,
                    "PLC IO 电路", warnings);
                var placed = new JArray();
                _placedInterruptionPoints.Clear();
                var rows = new[] { 188.0, 172.0, 156.0, 140.0 };
                var diKeys = new[] { "pushbutton_no", "pushbutton_no",
                    "sensor_limit_no", "sensor_limit_no" };
                var diTags = new[] { "-SB1", "-SB2", "-SQ1", "-SQ2" };
                var doKeys = new[] { "lamp", "lamp", "coil", "coil" };
                var doTags = new[] { "-H1", "-H2", "-KM1", "-KM2" };
                var doDesig = new[] { new[] { "X1", "X2" },
                    new[] { "X1", "X2" }, new[] { "A1", "A2" },
                    new[] { "A1", "A2" } };

                // P24 母线 x=72：上下 BP 同名配对，TOUR 向右分支
                // （下端接 BP 不留悬空桩，星三角实测教训）。
                // 母线只在上端放 BP：上下两端+电源点同名 3 个
                // 中断点会报环形连接（2026-12-23 真机 check
                // InterruptionPoints error x2）；下端止于最低
                // 分支 TOUR，不留悬空桩。
                PlaceInterruptionPoint(project, page, "P24",
                    ox + 72, oy + 252, placed, warnings);
                for (var i = 0; i < 4; i++)
                {
                    PlaceConnSymbol(project, page, "TOUR",
                        ox + 72, oy + rows[i], placed, warnings);
                    PlaceFn(project, page, diKeys[i], ox + 104,
                        oy + rows[i], diTags[i], placed, warnings,
                        new[] { "13", "14" }, variantIndex: 1);
                    PlaceFn(project, page, "plc_point", ox + 148,
                        oy + rows[i], plc, placed, warnings,
                        new[] { "I0." + i }, hideTagDisplay: true,
                        mainFunction: false, variantIndex: 1);
                }
                // PLC 电源点 L+/M 落盒顶边（变体0引脚朝上），
                // BP 在正上方竖直接入（同 VFD COM 底边路径）。
                // 旧版左边缘+左侧 BP：BP 竖直符号上下相邻
                // 彼此直连成 P24-M 短接图面、电源点实际悬空，
                // validate 对齐判据还误认连通（2026-12-23
                // 真机 PDF 目检）。P24/M 各恰 2 个同名中断点
                // （母线端+电源端）不成环。
                PlaceFn(project, page, "plc_point", ox + 164, oy + 236,
                    plc, placed, warnings, new[] { "L+" },
                    hideTagDisplay: true, mainFunction: false,
                    variantIndex: 0);
                PlaceInterruptionPoint(project, page, "P24",
                    ox + 164, oy + 252, placed, warnings);
                PlaceFn(project, page, "plc_point", ox + 180, oy + 236,
                    plc, placed, warnings, new[] { "M" },
                    hideTagDisplay: true, mainFunction: false,
                    variantIndex: 0);
                PlaceInterruptionPoint(project, page, "M",
                    ox + 180, oy + 252, placed, warnings);
                PlacePlcBox(project, page, ox, oy, plc, placed, warnings);
                // DO 支路 + M 母线 x=288（TOUL 向左分支）。
                PlaceInterruptionPoint(project, page, "M",
                    ox + 288, oy + 252, placed, warnings);
                for (var i = 0; i < 4; i++)
                {
                    PlaceFn(project, page, "plc_point", ox + 228,
                        oy + rows[i], plc, placed, warnings,
                        new[] { "Q0." + i }, hideTagDisplay: true,
                        mainFunction: false, variantIndex: 3);
                    if (i < 2)
                    {
                        // 指示灯经对应 KM 辅助触点（S 变体1
                        // 横向，2026-12-23 沙盒实测引脚 ±4）
                        // 串联作运行指示；同时线圈有匹配触点，
                        // 否则 check 报线圈无匹配触点 error。
                        PlaceFn(project, page, "aux_no", ox + 244,
                            oy + rows[i], "-KM" + (i + 1), placed,
                            warnings, new[] { "13", "14" },
                            mainFunction: false, variantIndex: 1);
                        PlaceFn(project, page, doKeys[i], ox + 268,
                            oy + rows[i], doTags[i], placed, warnings,
                            doDesig[i], variantIndex: 1);
                    }
                    else
                        PlaceFn(project, page, doKeys[i], ox + 256,
                            oy + rows[i], doTags[i], placed, warnings,
                            doDesig[i], variantIndex: 1);
                    PlaceConnSymbol(project, page, "TOUL",
                        ox + 288, oy + rows[i], placed, warnings);
                }

                FinishCircuitTemplate(project, page, warnings);

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placed"] = placed;
                r["placedCount"] = placed.Count;
                var partBindings = BindTemplateParts(project, policy, p, warnings);
                if (partBindings != null) r["partBindings"] = partBindings;
                r["powerInfeed"] = "红色箭头 BP：P24(+24V)/M(0V) 进电，"
                    + "PLC 电源 L+/M，DI I0.0~I0.3（SB/SQ→P24），"
                    + "DO Q0.0~Q0.3（H/KM 负载→M）";
                ResultUtil.Warn(warnings,
                    "PLC 为 PLCC 盒+PLCCPP 连接点（宏实证画法）；"
                    + "DI 为两线触点示意，三线传感器供电/DO 公共端"
                    + "接法按实际 PLC 与器件手册核对。2026-12-23 真机验证 validate/check_run 0 error、PDF 目检通过。");
                return r;
            }, "circuit_plc_io");
        }


        // ---------- circuit_power（24V 开关电源模板） ----------

        /// <summary>
        /// 一键生成 24V 开关电源页：BP 进电 L/N/PE，L/N 经
        /// QF1(FA2 二极，极距16) 入电源盒，PE 直入；电源本体
        /// DC 设备盒(SPECIAL/DC)+DCP 端子 L/N/PE 入、+24V/0V/PE2
        /// 出（下排 PE 改代号 PE2：同设备两端子同代号 PE
        /// 触发 check 连接点代号重复，2026-12-23 真机首验）；+24V 经 QF2(FA1 单极) 输出保护→BP P24 出线，
        /// 0V→BP M 出线，PE→BP PE+ERDE 接地。符号实测
        /// （2026-12-23）：ESS 24VDC_Supply 宏 -TB1=DC 盒+
        /// DCP/DCP2 端子；Tutorial Supply_24DC 宏 -TA1=G22
        /// 变换器（引脚(0,±8)/(16,±8)）无端子代号位不用，
        /// FC 为 FA1；沙盒放置 FA2 引脚(0,±4)/(16,±4)、
        /// FA1/F1 引脚(0,±4)、GBOX32 五引脚盒语义未定不用。
        /// 盒体四参 Create 逻辑区 (64,164)-(128,212) 包围端子
        /// （同 VFD fix3/fix4 路径）。页不存在自动建，已有
        /// 功能拒绝叠画。2026-12-23 真机验证 validate/check_run 0 error、PDF 目检通过。
        /// </summary>
        public static JObject CircuitPower(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.GetString("page_name", "pageName", "page") ?? "+EAA/2";
            var ox = p.GetDouble(0, "x", "origin_x", "originX");
            var oy = p.GetDouble(0, "y", "origin_y", "originY");
            var qf1 = Tag(p, "qf_tag", "-QF1");
            var qf2 = Tag(p, "qf2_tag", "-QF2");
            var psu = Tag(p, "psu_tag", "-G1");

            return session.WithProject(linkPath, project =>
            {
                var page = EnsureEmptyCircuitPage(project, pageName,
                    "24V 开关电源电路", warnings);
                var placed = new JArray();
                _placedInterruptionPoints.Clear();

                PlaceInterruptionPoint(project, page, "L", ox + 80, oy + 252, placed, warnings);
                PlaceInterruptionPoint(project, page, "N", ox + 96, oy + 252, placed, warnings);
                PlaceInterruptionPoint(project, page, "PE", ox + 112, oy + 252, placed, warnings);
                // FA2 二极极距 16：L 极 x=80、N 极 x=96。
                PlaceFn(project, page, "breaker_2p", ox + 80, oy + 228, qf1, placed, warnings,
                    new[] { "1", "2", "3", "4" });
                PlaceFn(project, page, "psu_terminal", ox + 80, oy + 204, psu, placed, warnings,
                    new[] { "L" }, hideTagDisplay: true, mainFunction: false, variantIndex: 0);
                PlaceFn(project, page, "psu_terminal", ox + 96, oy + 204, psu, placed, warnings,
                    new[] { "N" }, hideTagDisplay: true, mainFunction: false, variantIndex: 0);
                PlaceFn(project, page, "psu_terminal", ox + 112, oy + 204, psu, placed, warnings,
                    new[] { "PE" }, hideTagDisplay: true, mainFunction: false, variantIndex: 0);
                PlaceDeviceBox(project, page, ox, oy, psu, placed, warnings,
                    64, 164, 128, 212, 78, 190, "psu_box");
                PlaceFn(project, page, "psu_terminal", ox + 80, oy + 176, psu, placed, warnings,
                    new[] { "+24V" }, hideTagDisplay: true, mainFunction: false, variantIndex: 2);
                PlaceFn(project, page, "psu_terminal", ox + 96, oy + 176, psu, placed, warnings,
                    new[] { "0V" }, hideTagDisplay: true, mainFunction: false, variantIndex: 2);
                PlaceFn(project, page, "psu_terminal", ox + 112, oy + 176, psu, placed, warnings,
                    new[] { "PE2" }, hideTagDisplay: true, mainFunction: false, variantIndex: 2);
                // +24V 输出保护 FA1→BP P24；0V→BP M；PE→BP PE+接地。
                PlaceFn(project, page, "breaker_1p", ox + 80, oy + 140, qf2, placed, warnings,
                    new[] { "1", "2" });
                PlaceInterruptionPoint(project, page, "P24", ox + 80, oy + 116, placed, warnings);
                PlaceInterruptionPoint(project, page, "M", ox + 96, oy + 140, placed, warnings);
                PlaceInterruptionPoint(project, page, "PE", ox + 112, oy + 140, placed, warnings);
                PlaceFn(project, page, "earth", ox + 112, oy + 124, "-PE",
                    placed, warnings, new[] { "PE" }, hideTagDisplay: true,
                    mainFunction: true);

                FinishCircuitTemplate(project, page, warnings);

                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placed"] = placed;
                r["placedCount"] = placed.Count;
                var partBindings = BindTemplateParts(project, policy, p, warnings);
                if (partBindings != null) r["partBindings"] = partBindings;
                r["powerInfeed"] = "红色箭头 BP：进电 L/N/PE→QF1(FA2)→电源 L/N/PE，"
                    + "+24V→QF2(FA1)→BP P24 出线，0V→BP M，PE→BP PE+ERDE 接地";
                ResultUtil.Warn(warnings,
                    "开关电源为 DC 设备盒+DCP 端子（ESS 24VDC_Supply 宏实证）；"
                    + "输入电压/功率/冗余/缓冲未画，按实际电源手册核对端子与保护定值。"
                    + "2026-12-23 真机验证 validate/check_run 0 error、PDF 目检通过。");
                return r;
            }, "circuit_power");
        }

        /// <summary>放 PLC PLCC 盒：逻辑区 (148,116)-(228,236)
        /// 包围左右连接点，-A1 标识移盒内左上（同 PlaceVfdBox）。</summary>
        private static Function PlacePlcBox(Project project, Page page,
            double ox, double oy, string tag, JArray placed, JArray warnings)
        {
            var variant = EplanHelpers.ResolveSymbolVariant(
                project, "SPECIAL", "PLCC", 0, warnings);
            var start = new PointD(ox + 148, oy + 116);
            var end = new PointD(ox + 228, oy + 236);
            var fn = new Function();
            var createdVia = "Function.Create(Page,SymbolVariant,PointD,PointD)";
            try { fn.Create(page, variant, start, end); }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "PLCC 盒四参 Create 失败，回退两参+SetLogicalArea："
                    + ex.Message);
                fn = new Function();
                fn.Create(page, variant);
                fn.Location = start;
                createdVia = "Function.Create(Page,SymbolVariant)+SetLogicalArea";
                try { fn.SetLogicalArea(start, end); }
                catch (Exception ex2)
                {
                    ResultUtil.Warn(warnings,
                        "PLCC 盒 SetLogicalArea 失败，盒体可能仍是默认"
                        + "小框，请整页目检：" + ex2.Message);
                }
            }
            try { fn.ManualPlacementType = page.PageType; } catch { }
            EplanHelpers.TrySetDeviceTag(fn, tag, warnings);
            try { fn.IsMainFunction = true; }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "设 PLCC 盒主功能标记失败（" + tag + "）：" + ex.Message);
            }
            var crossRefSuppressed =
                EplanHelpers.SuppressCrossReference(fn, warnings);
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
                            if (pp.DisplayedProperty.AsInt != 20010) continue;
                            pp.Location = new PointD(
                                ox + 158 - fn.Location.X,
                                oy + 230 - fn.Location.Y);
                        }
                        catch { }
                    }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "移动 PLCC 盒标识放置失败：" + ex.Message);
            }
            var entry = new JObject
            {
                ["catalogKey"] = "plc_box",
                ["symbol"] = "PLCC",
                ["library"] = "SPECIAL",
                ["deviceTag"] = tag,
                ["createdVia"] = createdVia,
                ["logicalAreaStart"] = new JObject
                    { ["x"] = start.X, ["y"] = start.Y },
                ["logicalAreaEnd"] = new JObject
                    { ["x"] = end.X, ["y"] = end.Y },
                ["crossReferenceSuppressed"] = crossRefSuppressed,
                ["isMainFunction"] = true,
                ["function"] = EplanHelpers.FunctionInfoJson(fn)
            };
            try { entry["logicalAreaReadback"] = fn.GetLogicalArea().ToString(); }
            catch (Exception ex)
            { entry["logicalAreaReadbackError"] = ex.Message; }
            try
            {
                var bb = fn.GetBoundingBox();
                var arr = new JArray();
                if (bb != null)
                    foreach (var pt in bb)
                        arr.Add(new JObject { ["x"] = pt.X, ["y"] = pt.Y });
                entry["boundingBox"] = arr;
            }
            catch (Exception ex)
            { entry["boundingBoxError"] = ex.Message; }
            placed.Add(entry);
            return fn;
        }

        /// <summary>模板共用：页不存在自动建 Circuit 页；已有功能拒绝叠画。</summary>
        private static Page EnsureEmptyCircuitPage(Project project,
            string pageName, string title, JArray warnings)
        {
            Page page = null;
            try { page = EplanHelpers.FindPage(project, pageName); }
            catch (WorkerException) { page = null; }
            if (page == null)
            {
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
                ReflectUtil.TrySetProp(props, "PAGE_NOMINATIOMN", title, out err);
                page = new Page(project,
                    DocumentTypeManager.DocumentType.Circuit, props);
                ResultUtil.Warn(warnings, "页 " + pageName + " 不存在，已新建。");
                return page;
            }
            var existing = page.Functions;
            if (existing != null && existing.Length > 0)
                throw WorkerException.Validation(
                    "页 " + pageName + " 已有 " + existing.Length
                    + " 个功能，模板拒绝叠画；请换新页名。",
                    new JObject { ["pageName"] = pageName });
            return page;
        }

        /// <summary>模板共用收尾：关触点映像、生成连接、回读中断点线段。</summary>
        private static void FinishCircuitTemplate(Project project, Page page,
            JArray warnings)
        {
            foreach (var fn in page.Functions ?? new Function[0])
                EplanHelpers.TrySetContactImage(fn, "none", warnings);
            new Generate().Connections(project, true);
            foreach (var kv in _placedInterruptionPoints)
            {
                var gcs = EplanHelpers.GraphicalConnectionsJson(kv.Key);
                kv.Value["graphicalConnectionCount"] = gcs.Count;
                kv.Value["graphicalConnections"] = gcs;
                try { kv.Value["visibleNameAfterGenerate"] = kv.Key.VisibleName; }
                catch { }
            }
            _placedInterruptionPoints.Clear();
        }

        private static string Tag(Params p, string key, string fallback)
        {
            var v = p.GetString(key);
            return string.IsNullOrWhiteSpace(v) ? fallback : v.Trim();
        }

        /// <summary>
        /// 模板放功能。mainFunction 三态：null=保留符号/功能定义
        /// 默认（多数器件），true=显式设主功能（ERDE 接地无主
        /// 功能会报 error），false=显式取消主功能（复合按钮 NC
        /// 互锁触点默认与 NO 触点同为主功能，同一设备两个主
        /// 功能报 DeviceTags error，正反转真机实测）。
        /// allowedTargets 与引脚顺序对应（0=不写），给分支网
        /// 引脚写连接点逻辑允许目标数（见 TrySetPinTargetCounts）。
        /// </summary>
        private static Function PlaceFn(Project project, Page page, string catalogKey,
            double x, double y, string tag, JArray placed, JArray warnings,
            string[] connectionDesignations = null, bool hideTagDisplay = false,
            bool? mainFunction = null, int[] allowedTargets = null,
            int variantIndex = 0)
        {
            var symbol = SymbolCatalog.SymbolFor(catalogKey);
            var library = SymbolCatalog.LibraryFor(catalogKey);
            var variant = EplanHelpers.ResolveSymbolVariant(
                project, library, symbol, variantIndex, warnings);
            var fn = new Function();
            fn.Create(page, variant);
            fn.Location = new PointD(x, y);
            try { fn.ManualPlacementType = page.PageType; } catch { }
            EplanHelpers.TrySetDeviceTag(fn, tag, warnings);
            if (mainFunction.HasValue)
            {
                try { fn.IsMainFunction = mainFunction.Value; }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings,
                        "设主功能标记=" + mainFunction.Value
                        + " 失败（" + tag + "）：" + ex.Message);
                }
            }
            // 连接点代号批量写（消 check_run 无代号 error）。
            var desigWritten = EplanHelpers.TrySetConnectionDesignations(
                fn, connectionDesignations, warnings);
            var targetsWritten = EplanHelpers.TrySetPinTargetCounts(
                fn, allowedTargets, warnings);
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
                // 请求值（null=保留默认）；实际回读见 function.isMainFunction。
                ["isMainFunction"] = mainFunction.HasValue
                    ? (JToken)mainFunction.Value : null,
                ["allowedTargets"] = allowedTargets == null
                    ? null : JArray.FromObject(allowedTargets),
                ["allowedTargetsWritten"] = targetsWritten,
                ["function"] = EplanHelpers.FunctionInfoJson(fn)
            });
            return fn;
        }


        /// <summary>
        /// 放变频器 DC 设备盒（fix3）：逻辑区 (ox+64,oy+164)-
        /// (ox+124,oy+212)，包围 R/S/T（y=204）与 U/V/W
        /// （y=176）端子，DI1 落右边缘 x=ox+124，COM 落底边 x=ox+112。
        /// 创建走官方 Function.Create(Page,SymbolVariant,
        /// PointD,PointD) 重载（2022 DLL 元数据查证参数
        /// page/oSymbolVariant/oStartPoint/oEndPoint，官方文档
        /// 明示该重载设置 LogicalArea）；旧版两参 Create 只得
        /// DC 符号默认小框（fix2 目检：左侧小矩形、端子不在
        /// 盒边）。四参失败回退两参 + SymbolReference.
        /// SetLogicalArea(PointD,PointD)（同为元数据查证签名），
        /// 两条都失败如实警告不假装盒体已扩大。回读
        /// GetLogicalArea/GetBoundingBox/Location 进 placed，
        /// 供部署后核对盒体实际尺寸。-U1 标识放置移到盒内
        /// 左上（属性放置 Location 为相对功能 Location 的
        /// 偏移，2026-12-23 沙盒回读证实），交叉引用抑制。
        /// </summary>
        private static Function PlaceVfdBox(Project project, Page page,
            double ox, double oy, string tag, JArray placed, JArray warnings)
        {
            return PlaceDeviceBox(project, page, ox, oy, tag, placed,
                warnings, 64, 164, 124, 212, 68, 206, "vfd_box");
        }

        private static Function PlaceDeviceBox(Project project, Page page,
            double ox, double oy, string tag, JArray placed, JArray warnings,
            double x0, double y0, double x1, double y1,
            double tagX, double tagY, string catalogKey)
        {
            var variant = EplanHelpers.ResolveSymbolVariant(
                project, "SPECIAL", "DC", 0, warnings);
            var start = new PointD(ox + x0, oy + y0);
            var end = new PointD(ox + x1, oy + y1);
            var fn = new Function();
            var createdVia = "Function.Create(Page,SymbolVariant,PointD,PointD)";
            try { fn.Create(page, variant, start, end); }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "DC 盒四参 Create（设 LogicalArea）失败，回退两参 "
                    + "+ SetLogicalArea：" + ex.Message);
                fn = new Function();
                fn.Create(page, variant);
                fn.Location = start;
                createdVia = "Function.Create(Page,SymbolVariant)+SetLogicalArea";
                try { fn.SetLogicalArea(start, end); }
                catch (Exception ex2)
                {
                    ResultUtil.Warn(warnings,
                        "DC 盒 SetLogicalArea 失败，盒体可能仍是默认"
                        + "小框，请整页目检：" + ex2.Message);
                }
            }
            try { fn.ManualPlacementType = page.PageType; } catch { }
            EplanHelpers.TrySetDeviceTag(fn, tag, warnings);
            try { fn.IsMainFunction = true; }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "设 DC 盒主功能标记失败（" + tag + "）：" + ex.Message);
            }
            var crossRefSuppressed =
                EplanHelpers.SuppressCrossReference(fn, warnings);
            // -U1 标识移到盒内左上 (ox+68, oy+206)。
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
                            if (pp.DisplayedProperty.AsInt != 20010) continue;
                            pp.Location = new PointD(
                                ox + tagX - fn.Location.X,
                                oy + tagY - fn.Location.Y);
                        }
                        catch { }
                    }
            }
            catch (Exception ex)
            {
                ResultUtil.Warn(warnings,
                    "移动 DC 盒标识放置失败：" + ex.Message);
            }
            var entry = new JObject
            {
                ["catalogKey"] = catalogKey,
                ["symbol"] = "DC",
                ["library"] = "SPECIAL",
                ["deviceTag"] = tag,
                ["createdVia"] = createdVia,
                ["logicalAreaStart"] = new JObject
                    { ["x"] = start.X, ["y"] = start.Y },
                ["logicalAreaEnd"] = new JObject
                    { ["x"] = end.X, ["y"] = end.Y },
                ["crossReferenceSuppressed"] = crossRefSuppressed,
                ["isMainFunction"] = true,
                ["function"] = EplanHelpers.FunctionInfoJson(fn)
            };
            try { entry["logicalAreaReadback"] = fn.GetLogicalArea().ToString(); }
            catch (Exception ex)
            { entry["logicalAreaReadbackError"] = ex.Message; }
            try
            {
                var bb = fn.GetBoundingBox();
                var arr = new JArray();
                if (bb != null)
                    foreach (var pt in bb)
                        arr.Add(new JObject { ["x"] = pt.X, ["y"] = pt.Y });
                entry["boundingBox"] = arr;
            }
            catch (Exception ex)
            { entry["boundingBoxError"] = ex.Message; }
            placed.Add(entry);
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
