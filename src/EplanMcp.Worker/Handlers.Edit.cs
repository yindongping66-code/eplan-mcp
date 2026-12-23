using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.HEServices;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 受控编辑（v0.4.0）：page_remove / function_remove /
    /// function_move / page_rename / connection_designate。
    /// 删除默认 dry-run：confirm=true 才真删；Server 转发前自动备份工程；
    /// 同名多候选必须 page_name+x/y 或 index 消歧，歧义拒绝并回候选清单。
    /// API 签名 2026-12-23 反射 .ref DLL 查证：Placement.Remove()、
    /// Page.Remove()、Placement.Location set、Page.RenamePageAndAdjustPlacementNames、
    /// ConnectionService.DesignateConnections/PlaceConnectionDefinitionPoints。
    /// Remove/移动/改名/线号 2026-12-23 已真机沙盒验证（Tools37_Verify）。
    /// </summary>
    public static class EditHandlers
    {
        private static List<Function> FindAll(Project project, string tag)
        {
            var wanted = EplanHelpers.NormalizeTag(tag);
            var list = new List<Function>();
            foreach (var page in project.Pages ?? new Page[0])
            {
                Function[] fns;
                try { fns = page.Functions; } catch { continue; }
                if (fns == null) continue;
                foreach (var fn in fns)
                    if (EplanHelpers.NormalizeTag(EplanHelpers.FunctionTag(fn, "FUNC_FULLDEVICETAG")) == wanted
                        || EplanHelpers.NormalizeTag(EplanHelpers.FunctionTag(fn, "FUNC_IDENTDEVICETAG")) == wanted)
                        list.Add(fn);
            }
            return list;
        }

        private static Function Resolve(Project project, Params p, string tag)
        {
            var candidates = FindAll(project, tag);
            if (candidates.Count == 0)
                throw WorkerException.NotFound("找不到设备标识 " + tag + " 的功能。",
                    new JObject { ["deviceTag"] = tag });
            var pageName = p.GetString("page_name", "pageName", "page");
            if (!string.IsNullOrWhiteSpace(pageName))
            {
                var wanted = EplanHelpers.NormalizePageName(pageName);
                candidates = candidates.FindAll(fn =>
                {
                    try
                    {
                        var pg = ReflectUtil.GetProp(fn, "Page") as Page;
                        return pg != null && EplanHelpers.NormalizePageName(pg.IdentifyingName) == wanted;
                    }
                    catch { return false; }
                });
            }
            if (p.Has("x") && p.Has("y"))
            {
                var x = p.GetDouble(0, "x"); var y = p.GetDouble(0, "y");
                var tol = Math.Max(0.01, p.GetDouble(1.0, "tolerance"));
                candidates = candidates.FindAll(fn =>
                {
                    try { return Math.Abs(fn.Location.X - x) <= tol && Math.Abs(fn.Location.Y - y) <= tol; }
                    catch { return false; }
                });
            }
            if (candidates.Count == 0)
                throw WorkerException.NotFound("消歧条件（page_name/x/y）下找不到 " + tag + "。",
                    new JObject { ["deviceTag"] = tag });
            if (p.Has("index"))
            {
                var idx = p.GetInt(-1, "index");
                if (idx < 0 || idx >= candidates.Count)
                    throw WorkerException.Validation("index 超出候选范围 0.." + (candidates.Count - 1),
                        new JObject { ["field"] = "index", ["candidateCount"] = candidates.Count });
                return candidates[idx];
            }
            if (candidates.Count > 1)
            {
                var arr = new JArray();
                foreach (var fn in candidates) arr.Add(EplanHelpers.FunctionInfoJson(fn));
                throw WorkerException.Validation(
                    "设备标识 " + tag + " 有 " + candidates.Count + " 个候选，拒绝歧义操作；"
                    + "请加 page_name+x/y 或 index 消歧。候选见 details.candidates。",
                    new JObject { ["deviceTag"] = tag, ["candidates"] = arr });
            }
            return candidates[0];
        }

        public static JObject PageRemove(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var confirm = p.GetBool(false, "confirm");
            return session.WithProject(linkPath, project =>
            {
                var pages = project.Pages ?? new Page[0];
                if (pages.Length <= 1)
                    throw WorkerException.Validation("拒绝删除工程最后一页。",
                        new JObject { ["pageCount"] = pages.Length });
                var page = EplanHelpers.FindPage(project, pageName);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["placementCount"] = EplanHelpers.PlacementCount(page);
                try { r["isReportPage"] = ReflectUtil.GetProp(page, "ReportBlock") != null; }
                catch { r["isReportPage"] = null; }
                r["dryRun"] = !confirm;
                if (!confirm)
                {
                    ResultUtil.Warn(warnings, "dry-run：未删除。确认无误后传 confirm=true 真删（转发前已自动备份工程）。");
                    return r;
                }
                page.Remove();
                r["removed"] = true;
                r["pageCountAfter"] = (project.Pages ?? new Page[0]).Length;
                ResultUtil.Warn(warnings, "页已删除；请跑 check_run/drawing_validate 核对交叉引用。");
                return r;
            }, "page_remove");
        }

        public static JObject FunctionRemove(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var tag = p.RequireString("device_tag", "device_tag", "deviceTag", "tag");
            var confirm = p.GetBool(false, "confirm");
            return session.WithProject(linkPath, project =>
            {
                var fn = Resolve(project, p, tag);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["function"] = EplanHelpers.FunctionInfoJson(fn);
                r["dryRun"] = !confirm;
                if (!confirm)
                {
                    ResultUtil.Warn(warnings, "dry-run：未删除。确认后传 confirm=true（转发前已自动备份）。");
                    return r;
                }
                fn.Remove();
                try { new Generate().Connections(project, true); }
                catch (Exception ex) { ResultUtil.Warn(warnings, "删后重建连接失败：" + ex.Message); }
                r["removed"] = true;
                r["remainingSameTag"] = FindAll(project, tag).Count;
                ResultUtil.Warn(warnings, "功能已删除并重建连接；请校验主/辅助功能连带影响。");
                return r;
            }, "function_remove");
        }

        public static JObject FunctionMove(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var tag = p.RequireString("device_tag", "device_tag", "deviceTag", "tag");
            var targetPageName = p.GetString("target_page", "targetPage", "to_page");
            return session.WithProject(linkPath, project =>
            {
                var fn = Resolve(project, p, tag);
                var before = fn.Location;
                string beforePage = null;
                try { beforePage = fn.Page == null ? null : fn.Page.IdentifyingName; } catch { }
                double nx, ny;
                if (p.Has("new_x") || p.Has("new_y"))
                {
                    nx = p.GetDouble(before.X, "new_x", "newX");
                    ny = p.GetDouble(before.Y, "new_y", "newY");
                }
                else if (p.Has("dx") || p.Has("dy"))
                {
                    nx = before.X + p.GetDouble(0, "dx");
                    ny = before.Y + p.GetDouble(0, "dy");
                }
                else if (!string.IsNullOrWhiteSpace(targetPageName))
                { nx = before.X; ny = before.Y; }
                else throw WorkerException.Validation("移动须给 new_x/new_y（绝对）、dx/dy（增量）或 target_page（跨页）。",
                    new JObject { ["field"] = "new_x" });
                var crossPage = false;
                if (!string.IsNullOrWhiteSpace(targetPageName)
                    && EplanHelpers.NormalizePageName(targetPageName)
                       != EplanHelpers.NormalizePageName(beforePage))
                {
                    // Placement.Page 有 setter（2022 DLL 元数据查证
                    // get_Page/set_Page）；跨页后同步名称/交叉引用
                    // 并重建连接，回读页名+引脚连接数验证。
                    var target = EplanHelpers.FindPage(project, targetPageName);
                    fn.Page = target;
                    try { fn.ManualPlacementType = target.PageType; } catch { }
                    crossPage = true;
                }
                fn.Location = new PointD(nx, ny);
                if (crossPage)
                {
                    try { new NameService(fn.Page).EvaluateAndSetAllNames(); }
                    catch (Exception ex) { ResultUtil.Warn(warnings, "跨页后同步名称失败：" + ex.Message); }
                }
                try { new Generate().Connections(project, true); }
                catch (Exception ex) { ResultUtil.Warn(warnings, "移动后重建连接失败：" + ex.Message); }
                string afterPage = null;
                try { afterPage = fn.Page == null ? null : fn.Page.IdentifyingName; } catch { }
                var pinConns = new JArray();
                try
                {
                    foreach (var pin in fn.Pins ?? new Pin[0])
                        pinConns.Add(new JObject
                        {
                            ["index"] = pin.Index,
                            ["connectionCount"] = pin.Connections == null ? 0 : pin.Connections.Length
                        });
                }
                catch { }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["crossPage"] = crossPage;
                r["before"] = new JObject { ["x"] = before.X, ["y"] = before.Y, ["page"] = beforePage };
                r["after"] = new JObject { ["x"] = fn.Location.X, ["y"] = fn.Location.Y, ["page"] = afterPage };
                r["pinConnections"] = pinConns;
                r["function"] = EplanHelpers.FunctionInfoJson(fn);
                ResultUtil.Warn(warnings, crossPage
                    ? "跨页移动完成（Placement.Page setter）并重建连接；原页连接线已断，目标页须与相邻引脚对齐才逻辑连通，请跑 drawing_validate/check_run 核对交叉引用。"
                    : "同页移动完成并重建连接。请跑 drawing_validate。");
                return r;
            }, "function_move");
        }

        public static JObject PageRename(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var newName = p.RequireString("new_page_name", "new_page_name", "newPageName", "new_name");
            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                var wanted = EplanHelpers.NormalizePageName(newName);
                foreach (var other in project.Pages ?? new Page[0])
                {
                    if (other == page) continue;
                    string idn = null;
                    try { idn = other.IdentifyingName; } catch { }
                    if (EplanHelpers.NormalizePageName(idn) == wanted)
                        throw WorkerException.Validation("目标页名已存在：" + newName,
                            new JObject { ["field"] = "new_page_name" });
                }
                string fa, loc, counter;
                ProjectHandlers.ParseStructuredPageNamePublic(newName, out fa, out loc, out counter);
                if (string.IsNullOrWhiteSpace(counter))
                    throw WorkerException.Validation("new_page_name 无法解析页计数器：" + newName,
                        new JObject { ["field"] = "new_page_name" });
                var props = new PagePropertyList();
                ProjectHandlers.SetPagePropPublic(props, "PAGE_COUNTER", counter, warnings);
                if (!string.IsNullOrWhiteSpace(fa))
                    ProjectHandlers.SetPagePropPublic(props, "DESIGNATION_FUNCTIONALASSIGNMENT", fa, warnings);
                if (!string.IsNullOrWhiteSpace(loc))
                    ProjectHandlers.SetPagePropPublic(props, "DESIGNATION_LOCATION", loc, warnings);
                var oldName = page.IdentifyingName;
                // 旧 RenamePageAndAdjustPlacementNames 已过时（CS0618）：
                // 官方建议 SetName + NameService.EvaluateAndSetAllNames。
                page.SetName(props);
                try
                {
                    // 2022 DLL 元数据查证：NameService 构造接受 Page，
                    // EvaluateAndSetAllNames 只有无参/(Page) 重载；
                    // 传 Project 会报方法未找到（2026-12-23 真机警告根因）。
                    var ns = new NameService(page);
                    ns.EvaluateAndSetAllNames();
                }
                catch (Exception ex) { ResultUtil.Warn(warnings, "EvaluateAndSetAllNames 失败：" + ex.Message); }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["oldPageName"] = oldName;
                r["page"] = EplanHelpers.PageInfoJson(page);
                ResultUtil.Warn(warnings, "页已重命名并同步放置名称；请核对交叉引用。");
                return r;
            }, "page_rename");
        }

        public static JObject ConnectionDesignate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var scheme = p.GetString("scheme", "scheme_name", "schemeName") ?? "";
            var overwrite = (p.GetString("overwrite") ?? "except_manuals").Trim().ToLowerInvariant();
            var placeCdp = p.GetBool(true, "place_cdp", "placeCdp");
            var markManual = p.GetBool(false, "mark_manual", "markManual");
            var regen = p.GetBool(true, "regen", "regenerate");
            return session.WithProject(linkPath, project =>
            {
                var svc = new ConnectionService();
                if (placeCdp)
                {
                    try { svc.PlaceConnectionDefinitionPoints(project, scheme, false); }
                    catch (Exception ex) { ResultUtil.Warn(warnings, "放置连接定义点失败（继续编号）：" + ex.Message); }
                }
                var ow = overwrite == "all" ? ConnectionService.DesignateOverwrition.All
                    : overwrite == "none" ? ConnectionService.DesignateOverwrition.None
                    : ConnectionService.DesignateOverwrition.ExceptManuals;
                svc.DesignateConnections(project, scheme, ow, markManual, regen);
                // 回读线号统计
                var total = 0; var empty = 0;
                var seen = new Dictionary<string, int>();
                var sample = new JArray();
                try
                {
                    var finder = new DMObjectsFinder(project);
                    var conns = finder.GetConnections(new ConnectionsFilter());
                    if (conns != null)
                        foreach (var c in conns)
                        {
                            total++;
                            string d = null;
                            try { d = ReflectUtil.GetPropString(ReflectUtil.GetProp(c, "Properties"), "CONNECTION_DESIGNATION"); }
                            catch { }
                            if (string.IsNullOrWhiteSpace(d)) empty++;
                            else
                            {
                                int n; seen.TryGetValue(d, out n); seen[d] = n + 1;
                                if (sample.Count < 20) sample.Add(d);
                            }
                        }
                }
                catch (Exception ex) { ResultUtil.Warn(warnings, "回读连接线号失败：" + ex.Message); }
                var dup = 0;
                foreach (var kv in seen) if (kv.Value > 1) dup++;
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["scheme"] = scheme;
                r["connectionCount"] = total;
                r["emptyDesignationCount"] = empty;
                r["duplicateDesignationCount"] = dup;
                r["sampleDesignations"] = sample;
                if (string.IsNullOrEmpty(scheme))
                    ResultUtil.Warn(warnings, "scheme 为空=用 GUI 上次/默认方案（2026-12-23 真机空 scheme 编号 001-012 正常）；结果异常时显式传 scheme。");
                ResultUtil.Warn(warnings, "线号编号完成（2026-12-23 真机验证空号/重号 0）；请 PDF 目检连接定义点位置与线号。");
                return r;
            }, "connection_designate");
        }
    }
}
