using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.HEServices;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 受控编辑（v0.4 未发布）：page_remove / function_remove /
    /// function_move / page_rename / connection_designate。
    /// 删除默认 dry-run：confirm=true 才真删；Server 转发前自动备份工程；
    /// 同名多候选必须 page_name+x/y 或 index 消歧，歧义拒绝并回候选清单。
    /// API 签名 2026-12-23 反射 .ref DLL 查证：Placement.Remove()、
    /// Page.Remove()、Placement.Location set、Page.RenamePageAndAdjustPlacementNames、
    /// ConnectionService.DesignateConnections/PlaceConnectionDefinitionPoints。
    /// Remove 连带语义未经真机沙盒验证，部署后须沙盒复验。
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
                ResultUtil.Warn(warnings, "页已删除；Remove 连带语义未经真机沙盒验证，请跑 check_run/drawing_validate 核对交叉引用。");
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
                ResultUtil.Warn(warnings, "功能已删除并重建连接；Remove 对主/辅助功能连带语义未经真机沙盒验证，请校验。");
                return r;
            }, "function_remove");
        }

        public static JObject FunctionMove(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var tag = p.RequireString("device_tag", "device_tag", "deviceTag", "tag");
            return session.WithProject(linkPath, project =>
            {
                var fn = Resolve(project, p, tag);
                var before = fn.Location;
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
                else throw WorkerException.Validation("移动须给 new_x/new_y（绝对）或 dx/dy（增量）。",
                    new JObject { ["field"] = "new_x" });
                fn.Location = new PointD(nx, ny);
                try { new Generate().Connections(project, true); }
                catch (Exception ex) { ResultUtil.Warn(warnings, "移动后重建连接失败：" + ex.Message); }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["before"] = new JObject { ["x"] = before.X, ["y"] = before.Y };
                r["after"] = new JObject { ["x"] = fn.Location.X, ["y"] = fn.Location.Y };
                r["function"] = EplanHelpers.FunctionInfoJson(fn);
                ResultUtil.Warn(warnings, "同页移动完成并重建连接；跨页移动未开放（Placement.Page 语义未实测）。请跑 drawing_validate。");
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
                    var nsType = ReflectUtil.FindTypeByName("NameService", "HEServices");
                    if (nsType != null)
                    {
                        var ns = Activator.CreateInstance(nsType);
                        ReflectUtil.Invoke(ns, "EvaluateAndSetAllNames", project);
                    }
                    else ResultUtil.Warn(warnings, "NameService 未找到，放置名称未同步评估。");
                }
                catch (Exception ex) { ResultUtil.Warn(warnings, "EvaluateAndSetAllNames 失败：" + ex.Message); }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["oldPageName"] = oldName;
                r["page"] = EplanHelpers.PageInfoJson(page);
                ResultUtil.Warn(warnings, "页已重命名并同步放置名称；未经真机沙盒验证，请核对交叉引用。");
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
                    ResultUtil.Warn(warnings, "scheme 为空=官方语义用 GUI 上次方案，离线实际生效方案未经真机实测；结果异常时显式传 scheme。");
                ResultUtil.Warn(warnings, "线号编号未经真机沙盒验证，请 PDF 目检连接定义点位置与线号。");
                return r;
            }, "connection_designate");
        }
    }
}
