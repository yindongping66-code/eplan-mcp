using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Collections;
using System.Collections.Specialized;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.Base;
using Eplan.EplApi.DataModel;
using Eplan.EplApi.DataModel.Graphics;
using Eplan.EplApi.HEServices;
using Eplan.EplApi.ApplicationFramework;
using Eplan.EplApi.EServices;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 生成/编号/检查/报表/导出/Action：
    /// connection_generate / renumber / check_run / report_update /
    /// export_pdf / export_bom / action_execute。
    /// 未查证签名（Renumber 枚举、Export 颜色枚举、PartsService、
    /// CommandLineInterpreter.Execute 返回值）一律反射调用。
    /// </summary>
    public static class GenerateHandlers
    {
        // ---------- connection_generate ----------

        public static JObject ConnectionGenerate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var rebuildAll = p.GetBool(true, "rebuild_all", "rebuildAll", "all");
            return session.WithProject(linkPath, project =>
            {
                // Generate().Connections(project, bool=全部重建)
                new Generate().Connections(project, rebuildAll);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["rebuildAll"] = rebuildAll;
                r["project"] = EplanHelpers.ProjectInfoJson(project);
                return r;
            }, "connection_generate");
        }


        // ---------- connection_line_place ----------

        /// <summary>
        /// 在页上画连接线折线段（Graphics.Line 逐段 Create）。
        /// points_json: [[x,y],...] 至少 2 点；或 x1/y1/x2/y2 单段。
        /// layer 可选：图层名（自动连接线图层由工程图层表决定，
        /// 不传用默认图层并在结果里列出工程图层名供核对）。
        /// 逻辑连接仍需端点与连接点对齐 + connection_generate。
        /// </summary>
        public static JObject ConnectionLinePlace(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var layerName = p.GetString("layer", "layer_name", "layerName");
            var points = new List<PointD>();
            var rawPoints = p.Raw["points"] as JArray;
            if (rawPoints != null)
            {
                foreach (var item in rawPoints)
                {
                    var arr = item as JArray;
                    if (arr == null || arr.Count < 2)
                        throw WorkerException.Validation(
                            "points 每项须为 [x, y]。", new JObject { ["field"] = "points" });
                    points.Add(new PointD(arr[0].Value<double>(), arr[1].Value<double>()));
                }
            }
            else if (p.Has("x1") && p.Has("y1") && p.Has("x2") && p.Has("y2"))
            {
                points.Add(new PointD(p.GetDouble(0, "x1"), p.GetDouble(0, "y1")));
                points.Add(new PointD(p.GetDouble(0, "x2"), p.GetDouble(0, "y2")));
            }
            if (points.Count < 2)
                throw WorkerException.Validation(
                    "需 points（至少 2 点）或 x1/y1/x2/y2。",
                    new JObject { ["field"] = "points" });

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                GraphicalLayer layer = null;
                var layerNames = new JArray();
                try
                {
                    var table = project.LayerTable;
                    foreach (var l in table.Layers)
                    {
                        layerNames.Add(l.Name);
                        if (!string.IsNullOrWhiteSpace(layerName)
                            && string.Equals(l.Name, layerName.Trim(),
                                StringComparison.OrdinalIgnoreCase))
                            layer = l;
                    }
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "枚举工程图层失败：" + ex.Message);
                }
                if (!string.IsNullOrWhiteSpace(layerName) && layer == null)
                    ResultUtil.Warn(warnings,
                        "图层 " + layerName + " 在工程图层表中不存在，用默认图层。");

                var segments = new JArray();
                for (var i = 0; i + 1 < points.Count; i++)
                {
                    var line = new Line();
                    line.Create(page, points[i], points[i + 1]);
                    if (layer != null)
                    {
                        try { line.Layer = layer; }
                        catch (Exception ex)
                        {
                            ResultUtil.Warn(warnings, "设置线图层失败：" + ex.Message);
                        }
                    }
                    segments.Add(new JObject
                    {
                        ["x1"] = points[i].X, ["y1"] = points[i].Y,
                        ["x2"] = points[i + 1].X, ["y2"] = points[i + 1].Y
                    });
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["segmentCount"] = segments.Count;
                r["segments"] = segments;
                r["layer"] = layerName;
                r["projectLayers"] = layerNames;
                ResultUtil.Warn(warnings,
                    "连接线为图形线段，不生成逻辑连接；真逻辑分支请用 "
                    + "connection_symbol_place 放 SPECIAL 连接符号（TLRU/TOUR 等）"
                    + "后跑 connection_generate。");
                return r;
            }, "connection_line_place");
        }


        // ---------- connection_symbol_place ----------

        /// <summary>
        /// 放置连接符号（SPECIAL 库 T 节点/转角，如 TLRU/TOUR）做
        /// 真逻辑分支。连接符号不是 Function：function_place 的
        /// new Function().Create 对其报 S063085。正确路径是
        /// SymbolReference.Create(Page, SymbolVariant)（官方 API +
        /// 2022 DLL 元数据查证），失败且页上无新增放置时再试
        /// SymbolVariant.Create(Page)。放后跑 connection_generate，
        /// 连接点对齐时生成红线逻辑连接。
        /// </summary>
        public static JObject ConnectionSymbolPlace(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
            var symbolName = p.RequireString("symbol_name",
                "symbol_name", "symbolName", "symbol");
            var library = p.GetString("library", "symbol_library", "library_name", "libraryName")
                          ?? "SPECIAL";
            var variantIndex = p.GetInt(0, "variant", "variant_index", "variantIndex");
            var x = p.GetDouble(0, "x", "position_x", "positionX");
            var y = p.GetDouble(0, "y", "position_y", "positionY");

            return session.WithProject(linkPath, project =>
            {
                var page = EplanHelpers.FindPage(project, pageName);
                var variant = EplanHelpers.ResolveSymbolVariant(
                    project, library, symbolName, variantIndex, warnings);
                var before = EplanHelpers.PlacementCount(page);
                var attempts = new JArray();
                SymbolReference created = null;
                string createdVia = null;

                try
                {
                    created = SymbolReference.Create(variant, page);
                    createdVia = "SymbolReference.Create(SymbolVariant,Page) static";
                }
                catch (Exception ex)
                {
                    attempts.Add(new JObject
                    {
                        ["via"] = "SymbolReference.Create(SymbolVariant,Page) static",
                        ["error"] = ex.Message
                    });
                }
                if (created == null && EplanHelpers.PlacementCount(page) == before)
                {
                    try
                    {
                        var sr = new SymbolReference();
                        sr.Create(page, variant);
                        created = sr;
                        createdVia = "SymbolReference.Create(Page,SymbolVariant)";
                    }
                    catch (Exception ex)
                    {
                        attempts.Add(new JObject
                        {
                            ["via"] = "SymbolReference.Create(Page,SymbolVariant)",
                            ["error"] = ex.Message
                        });
                    }
                }
                if (created == null && EplanHelpers.PlacementCount(page) == before)
                {
                    try
                    {
                        created = variant.Create(page);
                        createdVia = "SymbolVariant.Create(Page)";
                    }
                    catch (Exception ex)
                    {
                        attempts.Add(new JObject
                        {
                            ["via"] = "SymbolVariant.Create(Page)",
                            ["error"] = ex.Message
                        });
                    }
                }
                if (created == null)
                    throw WorkerException.EplanUnavailable(
                        "连接符号 " + symbolName + "（库 " + library
                        + "）放置失败，两种 SymbolReference 路径均报错，见 details.attempts。",
                        new JObject { ["attempts"] = attempts, ["symbolName"] = symbolName });

                created.Location = new PointD(x, y);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["symbolName"] = symbolName;
                r["library"] = library;
                r["variant"] = variantIndex;
                r["location"] = new JObject { ["x"] = x, ["y"] = y };
                r["createdVia"] = createdVia;
                r["createdType"] = created.GetType().FullName;
                // 符号类型诊断：连接符号应为 TNode*/Routing；
                // 若为 Function 说明传错符号（静态工厂会派发成 Function）。
                try
                {
                    if (variant.Parent != null)
                    {
                        r["symbolType"] = variant.Parent.Type.ToString();
                        if (r["symbolType"].ToString() == "Function")
                            ResultUtil.Warn(warnings,
                                "符号 " + symbolName + " 类型为 Function，不是连接符号；"
                                + "已按 SymbolReference 路径放置，请核对符号名。");
                    }
                }
                catch { }
                try { r["isPlaced"] = created.IsPlaced; } catch { }
                // 连接点回读：核对引脚坐标/方向与相邻连接点对齐。
                try
                {
                    var pins = new JArray();
                    var points = created.GraphicalConnectionPoints;
                    if (points != null)
                        foreach (var pin in points)
                        {
                            if (pin == null) continue;
                            var pinObj = new JObject();
                            try { pinObj["index"] = pin.Index; } catch { }
                            try
                            {
                                pinObj["x"] = pin.Location.X;
                                pinObj["y"] = pin.Location.Y;
                            }
                            catch { }
                            try { pinObj["direction"] = pin.Direction.ToString(); } catch { }
                            pins.Add(pinObj);
                        }
                    r["connectionPoints"] = pins;
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "回读连接符号连接点失败：" + ex.Message);
                }
                r["placementCountBefore"] = before;
                r["placementCountAfter"] = EplanHelpers.PlacementCount(page);
                if (attempts.Count > 0) r["failedAttempts"] = attempts;
                ResultUtil.Warn(warnings,
                    "连接符号已放置；逻辑连接需其连接点与相邻元件连接点对齐，"
                    + "请跑 connection_generate 并核对红线/连接清单。");
                return r;
            }, "connection_symbol_place");
        }

        // ---------- report_update ----------

        // 报表 form 扩展名映射（官方占位符文档查证：f01 部件清单/
        // f02 部件汇总/f03 设备标识清单/f06 目录）。其他类型不猜，
        // 须显式传 forms（与 document_types 一一对应）。
        private static string DefaultFormFile(DocumentTypeManager.DocumentType type)
        {
            switch (type)
            {
                case DocumentTypeManager.DocumentType.PartsList: return "F01_001.f01";
                case DocumentTypeManager.DocumentType.PartsSumList: return "F02_001.f02";
                case DocumentTypeManager.DocumentType.DeviceList: return "F03_001.f03";
                case DocumentTypeManager.DocumentType.TableOfContents: return "F06_001.f06";
                default: return null;
            }
        }

        private static List<DocumentTypeManager.DocumentType> ParseDocTypes(string raw)
        {
            var types = new List<DocumentTypeManager.DocumentType>();
            foreach (var part in (raw ?? "").Split(','))
            {
                var name = part.Trim();
                if (name.Length == 0) continue;
                try
                {
                    types.Add((DocumentTypeManager.DocumentType)Enum.Parse(
                        typeof(DocumentTypeManager.DocumentType), name, true));
                }
                catch
                {
                    throw WorkerException.Validation(
                        "document_types 含未知枚举名：" + name,
                        new JObject { ["field"] = "document_types" });
                }
            }
            return types;
        }

        /// <summary>
        /// 直接生成报表页：系统 form 经 Masterdata.AddToProjectEx 入工程
        /// 主数据池，再用 transient ReportBlock(Type+FormName) 调
        /// Reports.CreateReport(block, firstPageName) 建页。
        /// 注意：ReportBlock.Create 只是 transient 对象、不是存入工程的
        /// 报表模板（2026-12-23 真机实测：只建 ReportBlock 后
        /// GenerateProject/CreateReportsFromTemplates 无页可生，且每次
        /// 都重复报已补模板）。注意 CreateReport 不是覆盖：2026-12-23
        /// 真机实测重复调用会在同位置续建 /2 页。故已有同类型同位置
        /// 报表页时改走 Reports.Update 原地刷新（实测不增页），
        /// 不再 CreateReport。
        /// </summary>
        private static string ReportFirstPageName(DocumentTypeManager.DocumentType type)
        {
            switch (type)
            {
                case DocumentTypeManager.DocumentType.TableOfContents: return "=REPORT+TOC/1";
                case DocumentTypeManager.DocumentType.PartsSumList: return "=REPORT+PARTS/1";
                case DocumentTypeManager.DocumentType.PartsList: return "=REPORT+PARTLIST/1";
                case DocumentTypeManager.DocumentType.DeviceList: return "=REPORT+DEVICES/1";
                default:
                    var n = type.ToString().ToUpperInvariant();
                    if (n.Length > 12) n = n.Substring(0, 12);
                    return "=REPORT+" + n + "/1";
            }
        }

        private static JArray CreateReportsDirect(Project project,
            List<DocumentTypeManager.DocumentType> types, string[] forms, JArray warnings)
        {
            var created = new JArray();
            var formsDir = "";
            try { formsDir = new ProjectManager().Paths.Forms ?? ""; } catch { }
            var reports = new Reports();
            for (var i = 0; i < types.Count; i++)
            {
                var type = types[i];
                var formFile = (forms != null && i < forms.Length
                    && !string.IsNullOrWhiteSpace(forms[i]))
                    ? Path.GetFileName(forms[i].Trim()) : DefaultFormFile(type);
                if (string.IsNullOrWhiteSpace(formFile))
                {
                    ResultUtil.Warn(warnings, "报表类型 " + type
                        + " 无默认 form 映射，未生成；请显式传 forms。");
                    continue;
                }
                if (formsDir.Length > 0 && !File.Exists(Path.Combine(formsDir, formFile)))
                {
                    var ext = Path.GetExtension(formFile);
                    string found = null;
                    try
                    {
                        var candidates = Directory.GetFiles(formsDir, "*" + ext);
                        Array.Sort(candidates);
                        foreach (var c in candidates)
                            if (c.IndexOf("_en_US", StringComparison.OrdinalIgnoreCase) < 0)
                            { found = Path.GetFileName(c); break; }
                        if (found == null && candidates.Length > 0)
                            found = Path.GetFileName(candidates[0]);
                    }
                    catch { }
                    if (found != null)
                    {
                        ResultUtil.Warn(warnings, "默认 form " + formFile + " 不存在，改用系统表格 "
                            + found + "。");
                        formFile = found;
                    }
                    else
                        ResultUtil.Warn(warnings, "form 文件 " + formFile + " 不在系统表格目录 "
                            + formsDir + "，仍尝试入池（AddToProjectEx 结果见警告）。");
                }
                // 已有同类型同位置报表页：原地 Update 刷新，不重复建页。
                var firstPageExisting = ReportFirstPageName(type);
                var prefix = firstPageExisting.Substring(0,
                    firstPageExisting.LastIndexOf('/') + 1);
                var existing = new List<Page>();
                foreach (var pg in project.Pages ?? new Page[0])
                {
                    try
                    {
                        if (ReflectUtil.GetProp(pg, "ReportBlock") == null) continue;
                        if (pg.PageType.ToString() != type.ToString()) continue;
                        var idn = pg.IdentifyingName ?? "";
                        if (idn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            existing.Add(pg);
                    }
                    catch { }
                }
                if (existing.Count > 0)
                {
                    var updatedNames = new JArray();
                    var updOk = true;
                    foreach (var pg in existing)
                    {
                        try
                        {
                            reports.Update(pg);
                            updatedNames.Add(pg.IdentifyingName);
                        }
                        catch (Exception ex)
                        {
                            updOk = false;
                            ResultUtil.Warn(warnings, "报表页 Update 异常 "
                                + pg.IdentifyingName + "：" + ex.Message);
                        }
                    }
                    ResultUtil.Warn(warnings, "已有 " + type + " 报表页 "
                        + existing.Count + " 页，已原地更新不重复建页"
                        + "（form 沿用既有报表页，如需换 form 请先删报表页再生成）。");
                    created.Add(new JObject
                    {
                        ["documentType"] = type.ToString(),
                        ["formFile"] = formFile,
                        ["formName"] = Path.GetFileNameWithoutExtension(formFile),
                        ["firstPageName"] = firstPageExisting,
                        ["created"] = false,
                        ["updated"] = updOk,
                        ["existingPages"] = updatedNames
                    });
                    continue;
                }
                try
                {
                    var entries = new StringCollection { formFile };
                    var errors = new Masterdata().AddToProjectEx(project, entries);
                    if (errors != null)
                        foreach (DictionaryEntry e in errors)
                            ResultUtil.Warn(warnings, "form 入工程主数据池失败 "
                                + e.Key + "：" + (e.Value == null ? "" : e.Value.ToString()));
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "form 入池异常 " + formFile + "：" + ex.Message);
                }
                var firstPage = ReportFirstPageName(type);
                var ok = false;
                try
                {
                    var block = new ReportBlock();
                    block.Create(project);
                    block.Type = type;
                    block.FormName = Path.GetFileNameWithoutExtension(formFile);
                    ok = reports.CreateReport(block, firstPage);
                    if (!ok)
                        ResultUtil.Warn(warnings, "CreateReport 返回 false：" + type
                            + " form=" + formFile + " firstPage=" + firstPage
                            + "（可能该类型无数据，如部件未绑定时部件汇总为空）。");
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "CreateReport 异常 " + type + "：" + ex.Message);
                }
                created.Add(new JObject
                {
                    ["documentType"] = type.ToString(),
                    ["formFile"] = formFile,
                    ["formName"] = Path.GetFileNameWithoutExtension(formFile),
                    ["firstPageName"] = firstPage,
                    ["created"] = ok,
                    ["updated"] = false
                });
            }
            return created;
        }

        public static JObject ReportUpdate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var mode = (p.GetString("mode") ?? "generate").Trim().ToLowerInvariant();
            if (mode != "generate" && mode != "from_templates" && mode != "update_page")
                throw WorkerException.Validation(
                    "mode 必须是 generate / from_templates / update_page：" + mode,
                    new JObject { ["field"] = "mode" });
            var types = ParseDocTypes(p.GetString("document_types", "documentTypes"));
            if (mode == "from_templates" && types.Count == 0)
                throw WorkerException.Validation(
                    "mode=from_templates 须给 document_types（逗号分隔，如 TableOfContents,PartsSumList）。",
                    new JObject { ["field"] = "document_types" });
            if (mode == "generate" && types.Count == 0)
                types = ParseDocTypes("TableOfContents,PartsSumList");
            var ensureTemplates = p.GetBool(mode != "update_page",
                "ensure_templates", "ensureTemplates");
            var formsRaw = p.GetString("forms", "form_files", "formFiles");
            var forms = string.IsNullOrWhiteSpace(formsRaw) ? null : formsRaw.Split(',');
            return session.WithProject(linkPath, project =>
            {
                var before = ReportPagesJson(project);
                var createdTemplates = new JArray();
                var reports = new Reports();
                if (ensureTemplates && mode != "update_page")
                {
                    // 直接建报表页（transient ReportBlock + CreateReport）；
                    // ensure_templates=false 时才走工程既有模板生成。
                    createdTemplates = CreateReportsDirect(project, types, forms, warnings);
                }
                else if (mode == "generate")
                {
                    reports.GenerateProject(project);
                }
                else if (mode == "from_templates")
                {
                    reports.CreateReportsFromTemplates(project, types);
                }
                else
                {
                    var pageName = p.RequireString("page_name", "page_name", "pageName", "page");
                    var page = EplanHelpers.FindPage(project, pageName);
                    reports.Update(page);
                }
                var after = ReportPagesJson(project);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["mode"] = mode;
                r["documentTypes"] = new JArray(types.ConvertAll(t => t.ToString()).ToArray());
                r["createdTemplates"] = createdTemplates;
                r["reportPagesBefore"] = before;
                r["reportPagesAfter"] = after;
                r["reportPageCountBefore"] = before.Count;
                r["reportPageCountAfter"] = after.Count;
                // 旧字段兼容（计数，非工程总页数）
                r["pagesBefore"] = before.Count;
                r["pagesAfter"] = after.Count;
                if (after.Count == 0)
                    ResultUtil.Warn(warnings,
                        "未生成任何报表页：工程可能无对应报表模板/form，或该类型无数据"
                        + "（如部件汇总在部件未绑定时为空）。已尝试生成数="
                        + createdTemplates.Count + "，请核对 document_types/forms。");
                else
                    ResultUtil.Warn(warnings,
                        "报表 mode=" + mode + " 已生成/更新，报表页 " + before.Count
                        + " -> " + after.Count + "；请 PDF 目检报表页内容。");
                return r;
            }, "report_update");
        }

        private static JArray ReportPagesJson(Project project)
        {
            var arr = new JArray();
            foreach (var page in project.Pages ?? new Page[0])
            {
                try
                {
                    if (ReflectUtil.GetProp(page, "ReportBlock") == null) continue;
                    arr.Add(EplanHelpers.PageInfoJson(page));
                }
                catch { }
            }
            return arr;
        }

        // ---------- check_run ----------

        public static JObject CheckRun(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var scheme = p.GetString("scheme", "scheme_name", "schemeName", "check_scheme");
            var limit = p.GetInt(200, "limit");
            if (limit <= 0) limit = 200;
            return session.WithProject(linkPath, project =>
            {
                var check = new Check();
                if (!string.IsNullOrWhiteSpace(scheme))
                    check.VerifyProject(project, scheme.Trim());
                else
                    check.VerifyProject(project);
                // 消息回读：PrjMessagesCollection 反映上次检查运行消息
                // （官方示例路径，2022 DLL 签名实测）。
                var messages = new JArray();
                var counts = new JObject
                { ["error"] = 0, ["warning"] = 0, ["hint"] = 0, ["unknown"] = 0 };
                var total = 0;
                try
                {
                    var col = new PrjMessagesCollection(project);
                    var it = col.GetPrjMsgEnumerator();
                    while (it.MoveNext())
                    {
                        var msg = it.CurrentProjectMessage as ProjectMessage;
                        if (msg == null) continue;
                        total++;
                        var cat = "unknown";
                        try
                        {
                            var c = msg.GetCategory().ToString();
                            cat = c == "Error" ? "error"
                                : c == "Warning" ? "warning"
                                : c == "Hint" ? "hint" : "unknown";
                        }
                        catch { }
                        counts[cat] = (int)counts[cat] + 1;
                        if (messages.Count < limit)
                        {
                            var o = new JObject { ["category"] = cat };
                            try { o["group"] = msg.GetGroup().ToString(); } catch { }
                            try { o["id"] = msg.GetId(); } catch { }
                            try { o["text"] = msg.GetText(); } catch { }
                            try { o["done"] = msg.GetDone(); } catch { }
                            try
                            {
                                var obj = msg.GetObject1();
                                if (obj != null) o["object"] = obj.ToString();
                            }
                            catch { }
                            messages.Add(o);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings, "回读检查消息失败：" + ex.Message);
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["scheme"] = scheme;
                r["messageCount"] = total;
                r["counts"] = counts;
                r["messages"] = messages;
                if (total > messages.Count)
                    ResultUtil.Warn(warnings,
                        "消息共 " + total + " 条，仅返回前 " + messages.Count + " 条（limit）。");
                ResultUtil.Warn(warnings,
                    "消息集合反映上次检查运行（含历史在线消息），未清空消息管理。");
                return r;
            }, "check_run");
        }

        // ---------- renumber ----------

        public static JObject Renumber(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var scope = (p.GetString("scope") ?? "devices").Trim().ToLowerInvariant();
            if (scope != "devices" && scope != "pages" && scope != "terminals")
                throw WorkerException.Validation(
                    "scope 必须是 devices / pages / terminals：" + scope,
                    new JObject { ["field"] = "scope" });

            return session.WithProject(linkPath, project =>
            {
                var renumberType = typeof(Generate).Assembly.GetType(
                    "Eplan.EplApi.HEServices.Renumber")
                    ?? ReflectUtil.FindTypeByName("Renumber", "HEServices");
                if (renumberType == null)
                    throw WorkerException.NotImplemented(
                        "反射找不到 Renumber 类型，renumber 暂不可用；"
                        + "可用 action_execute 的 renumber Action 代替（离线可用性待实机验证）。",
                        new JObject { ["gap"] = "Renumber type not found" });
                var renumber = Activator.CreateInstance(renumberType);

                if (scope == "devices")
                    return RenumberDevices(project, renumberType, renumber, linkPath, warnings, p);
                if (scope == "pages")
                    return RenumberPages(project, renumberType, renumber, linkPath, warnings, p);
                return RenumberTerminals(project, renumberType, renumber, linkPath, warnings, p);
            }, "renumber");
        }

        private static JObject RenumberDevices(
            Project project, Type renumberType, object renumber,
            string linkPath, JArray warnings, Params p)
        {
            var functions = new List<Function>();
            foreach (var page in project.Pages ?? new Page[0])
            {
                try
                {
                    var fns = page.Functions;
                    if (fns != null) functions.AddRange(fns);
                }
                catch { /* 单页读取失败跳过 */ }
            }
            if (functions.Count == 0)
                throw WorkerException.NotFound(
                    "工程中没有功能可重编号。",
                    new JObject { ["projectPath"] = linkPath });

            // DeviceTags(Function[], Int32, String, Int32, Int32)：
            // 枚举 int 含义未查证。反射找方法并按参数类型填：
            // 枚举参数取 Renumber.Enums.DeviceTags 第一个值（或参数枚举的第一个值），
            // 字符串传 ""，整数传 0，全部在 warnings 注明。
            var method = FindMethod(renumberType, "DeviceTags", 5, typeof(Function[]));
            if (method == null)
                throw WorkerException.NotImplemented(
                    "Renumber.DeviceTags(5 参) 反射未找到，devices 重编号暂不可用；"
                    + "可用 action_execute 的 renumber Action 代替。",
                    new JObject { ["gap"] = "DeviceTags method not found" });
            // DeviceTags(Function[], int kind, string scheme, int start, int increment)
            // kind 位标志 Enums.DeviceTags: PostNumerate=1/OmitNumeratedBySPS=2/NumerateCables=4。
            var scheme = p.GetString("scheme", "scheme_name", "schemeName") ?? "";
            var args = new object[]
            {
                functions.ToArray(),
                p.GetInt(1, "kind", "device_tag_kind"),
                scheme,
                p.GetInt(1, "start", "start_value", "startValue"),
                p.GetInt(1, "increment", "step")
            };
            InvokeRenumber(renumber, method, args, "Renumber.DeviceTags");
            var r = ResultUtil.NewResult(warnings);
            r["projectPath"] = linkPath;
            r["scope"] = "devices";
            r["functionCount"] = functions.Count;
            r["scheme"] = scheme;
            ResultUtil.Warn(warnings,
                "scheme 为空时是否等同默认/上次方案官方未明文，"
                + "若抛 InvalidScheme 请传工程已有编号方案名。");
            return r;
        }

        private static JObject RenumberPages(
            Project project, Type renumberType, object renumber,
            string linkPath, JArray warnings, Params p)
        {
            // Renumber.Pages 签名集合类型未查证：反射找方法，
            // 参数形态能明确匹配（页数组/集合在首参）才调用，否则 NOT_IMPLEMENTED。
            MethodInfo method = null;
            foreach (var m in renumberType.GetMethods(
                BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name == "Pages") { method = m; break; }
            }
            if (method == null)
                throw WorkerException.NotImplemented(
                    "Renumber.Pages 方法反射未找到，pages 重编号暂不可用；"
                    + "可用 action_execute 的 renumber Action 代替。",
                    new JObject { ["gap"] = "Renumber.Pages not found" });
            var pages = project.Pages ?? new Page[0];
            var ps = method.GetParameters();
            if (ps.Length == 0 || !ps[0].ParameterType.IsInstanceOfType(pages))
                throw WorkerException.NotImplemented(
                    "Renumber.Pages 签名未查证且首参不是 Page[]（实际："
                    + DescribeSignature(method) + "），pages 重编号暂不可用，"
                    + "不猜测调用。可用 action_execute 的 renumber Action 代替。",
                    new JObject
                    {
                        ["gap"] = "Renumber.Pages signature unverified",
                        ["signature"] = DescribeSignature(method)
                    });
            var ps2 = method.GetParameters();
            var args = new object[ps2.Length];
            args[0] = pages;
            for (var i = 1; i < ps2.Length; i++)
            {
                var t = ps2[i].ParameterType;
                if (t == typeof(bool)) args[i] = false;
                else if (t == typeof(int))
                    args[i] = ps2[i].Name.ToLowerInvariant().Contains("start")
                        ? p.GetInt(1, "start", "start_value", "startValue")
                        : p.GetInt(1, "increment", "step");
                else if (t.IsEnum) args[i] = Enum.GetValues(t).GetValue(0);
                else if (t.IsValueType) args[i] = Activator.CreateInstance(t);
            }
            InvokeRenumber(renumber, method, args, "Renumber.Pages");
            var r = ResultUtil.NewResult(warnings);
            r["projectPath"] = linkPath;
            r["scope"] = "pages";
            r["pageCount"] = pages.Length;
            ResultUtil.Warn(warnings,
                "Pages 参数：structureOriented/keepInterval/keepText=false，"
                + "SubPages=Retain，start/increment 可传参覆盖。");
            return r;
        }

        private static JObject RenumberTerminals(
            Project project, Type renumberType, object renumber,
            string linkPath, JArray warnings, Params p)
        {
            // Renumber.Terminals(Project, TerminalsSequence,
            //   TerminalsPotential x3, MultipleTerminals,
            //   TerminalsWithAlphabeticalCharacters, string scheme,
            //   int start, int increment, string prefix, string suffix,
            //   bool onlyMarked, bool alsoByPlc, bool permitSort, bool fillGaps)
            // 16 参 Project 版（2022 DLL 签名实测）。枚举按名反射构造，
            // 避免强引用嵌套枚举类型名拼写风险。
            MethodInfo method = null;
            foreach (var m in renumberType.GetMethods(
                BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "Terminals") continue;
                var ps = m.GetParameters();
                if (ps.Length == 16 && ps[0].ParameterType.IsAssignableFrom(typeof(Project)))
                { method = m; break; }
            }
            if (method == null)
                throw WorkerException.NotImplemented(
                    "Renumber.Terminals(Project,16参) 反射未找到，terminals 重编号暂不可用。",
                    new JObject { ["gap"] = "Terminals method not found" });
            var scheme = p.GetString("scheme", "scheme_name", "schemeName") ?? "";
            var potential = p.GetString("potential", "potential_mode") ?? "IgnoreNumbering";
            var ps3 = method.GetParameters();
            var args = new object[16];
            args[0] = project;
            for (var i = 1; i < 16; i++)
            {
                var t = ps3[i].ParameterType;
                var n = ps3[i].Name.ToLowerInvariant();
                if (t.IsEnum)
                {
                    // 顺序/电位/多端子/字母：默认取语义最保守的成员名。
                    string want = null;
                    if (t.Name == "TerminalsSequence") want = p.GetString("sequence") ?? "Collector";
                    else if (t.Name == "TerminalsPotential") want = potential;
                    else if (t.Name == "MultipleTerminals") want = "DontModify";
                    else if (t.Name == "TerminalsWithAlphabeticalCharacters") want = "DontModify";
                    try { args[i] = Enum.Parse(t, want, true); }
                    catch { args[i] = Enum.GetValues(t).GetValue(0); }
                }
                else if (t == typeof(string))
                    args[i] = n.Contains("scheme") ? scheme
                        : n.Contains("prefix") ? (p.GetString("prefix") ?? "")
                        : (p.GetString("suffix") ?? "");
                else if (t == typeof(int))
                    args[i] = n.Contains("start")
                        ? p.GetInt(1, "start", "start_value", "startValue")
                        : p.GetInt(1, "increment", "step");
                else if (t == typeof(bool)) args[i] = false;
                else if (t.IsValueType) args[i] = Activator.CreateInstance(t);
            }
            InvokeRenumber(renumber, method, args, "Renumber.Terminals");
            var r = ResultUtil.NewResult(warnings);
            r["projectPath"] = linkPath;
            r["scope"] = "terminals";
            r["scheme"] = scheme;
            r["potentialMode"] = potential;
            ResultUtil.Warn(warnings,
                "端子编号默认 Sequence=Collector、N/PE/SH 电位="
                + potential + "、多端子/字母不改；scheme 为空是否等同默认方案"
                + "官方未明文，抛 InvalidScheme 时请传方案名。");
            return r;
        }

        private static MethodInfo FindMethod(Type type, string name, int argCount,
            Type firstArgType = null)
        {
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != name) continue;
                var ps = m.GetParameters();
                if (ps.Length != argCount) continue;
                // (String,...)/(Project,...) 双重载必须按首参类型区分，
                // 否则会把 Project 传给 String 参数（真机 export_pdf 已踩中）。
                if (firstArgType != null && ps.Length > 0
                    && !ps[0].ParameterType.IsAssignableFrom(firstArgType))
                    continue;
                return m;
            }
            return null;
        }

        private static string DescribeSignature(MethodInfo m)
        {
            var parts = new List<string>();
            foreach (var ps in m.GetParameters())
                parts.Add(ps.ParameterType.Name + " " + ps.Name);
            return m.DeclaringType.Name + "." + m.Name
                + "(" + string.Join(", ", parts.ToArray()) + ")";
        }

        /// <summary>按参数类型填重编号参数：首参给集合，其余枚举首值/空串/0/false。</summary>
        private static void InvokeRenumber(
            object renumber, MethodInfo method, object[] args, string context)
        {
            try
            {
                method.Invoke(renumber, args);
            }
            catch (TargetInvocationException ex)
            {
                throw WorkerException.Wrap(ex, context, outcomeUnknown: true);
            }
        }

        // ---------- export_pdf ----------

        public static JObject ExportPdf(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var outputRaw = p.RequireString("output_path",
                "output_path", "outputPath", "output", "file_path", "filePath");
            var outputPath = policy.CheckPath(outputRaw, "output_path");
            if (!outputPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                throw WorkerException.Validation(
                    "output_path 应为 .pdf 文件：" + outputPath,
                    new JObject { ["field"] = "output_path" });
            var schema = p.GetString("schema", "scheme", "scheme_name") ?? "";
            var language = p.GetString("language", "lang") ?? "zh_CN";

            Policy.EnsureDirectory(Path.GetDirectoryName(outputPath));
            return session.WithProject(linkPath, project =>
            {
                // 强类型调用（签名已用真实 DLL 核对）：PdfProject 有
                // (String,...)/(Project,...) 双重载，反射按参数个数选
                // 会选错，真机已报 Project 无法转 String。
                var export = new Export();
                try
                {
                    export.PdfProject(project, schema, outputPath,
                        Export.DegreeOfColor.Color, false, language, false);
                }
                catch (Exception ex)
                {
                    throw WorkerException.Wrap(ex, "Export.PdfProject", outcomeUnknown: true);
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["outputPath"] = outputPath;
                r["schema"] = schema;
                r["language"] = language;
                AddOutputFileInfo(r, outputPath, warnings);
                return r;
            }, "export_pdf");
        }


        private static void AddOutputFileInfo(JObject r, string outputPath, JArray warnings)
        {
            if (File.Exists(outputPath))
            {
                r["outputExists"] = true;
                r["outputSizeBytes"] = new FileInfo(outputPath).Length;
            }
            else
            {
                r["outputExists"] = false;
                r["outputSizeBytes"] = 0;
                ResultUtil.Warn(warnings,
                    "导出调用已返回但输出文件不存在：" + outputPath
                    + "，请核对导出方案/语言设置。");
            }
        }

        // ---------- export_bom ----------

        public static JObject ExportBom(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            var outputRaw = p.RequireString("output_path",
                "output_path", "outputPath", "output", "file_path", "filePath");
            var outputPath = policy.CheckPath(outputRaw, "output_path");
            Policy.EnsureDirectory(Path.GetDirectoryName(outputPath));
            // PartsService.Format 只有 XML/CSV；按扩展名选，
            // 其余扩展名明确拒绝（不再传空 converter 必抛 InvalidConverter）。
            var ext = Path.GetExtension(outputPath).ToLowerInvariant();
            PartsService.Format format;
            if (ext == ".csv" || ext == ".tsv" || ext == ".txt")
                format = PartsService.Format.CSV;
            else if (ext == ".xml")
                format = PartsService.Format.XML;
            else
                throw WorkerException.Validation(
                    "export_bom 只支持 .csv/.xml（PartsService.Format 仅 CSV/XML）："
                    + outputPath,
                    new JObject { ["field"] = "output_path" });
            // 官方：导出路径扩展名自动添加，传带扩展名可能变 .csv.csv，
            // 故剥掉扩展名传入，导出后核对实际文件并改名到目标。
            var basePath = outputPath.Substring(0, outputPath.Length - ext.Length);

            return session.WithProject(linkPath, project =>
            {
                new PartsService().ExportPartsList(project, basePath, format);
                var produced = basePath + ext;
                if (!File.Exists(produced))
                {
                    // 兜底找同目录同名前缀的新文件。
                    var dir = Path.GetDirectoryName(outputPath);
                    var stem = Path.GetFileName(basePath);
                    foreach (var f in Directory.GetFiles(dir, stem + ".*"))
                    {
                        produced = f;
                        break;
                    }
                }
                if (File.Exists(produced)
                    && !string.Equals(produced, outputPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(outputPath)) File.Delete(outputPath);
                    File.Move(produced, outputPath);
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["outputPath"] = outputPath;
                r["method"] = "PartsService.ExportPartsList(Project,path,Format." + format + ")";
                r["format"] = format.ToString();
                // BOM 完整性：主功能按标识去重统计绑定情况。
                // 未绑定时导出的清单不是可采购 BOM，明确警告。
                try
                {
                    var mainByTag = new System.Collections.Generic.Dictionary<string, Function>();
                    foreach (var page in project.Pages ?? new Page[0])
                    {
                        Function[] fns;
                        try { fns = page.Functions ?? new Function[0]; }
                        catch { continue; }
                        foreach (var fn in fns)
                        {
                            var isMain = EplanHelpers.IsMainFunction(fn);
                            if (!isMain.HasValue || !isMain.Value) continue;
                            var tag = EplanHelpers.NormalizeTag(
                                EplanHelpers.FunctionTag(fn, "FUNC_IDENTDEVICETAG"));
                            if (tag.Length == 0) continue;
                            if (!mainByTag.ContainsKey(tag))
                                mainByTag[tag] = fn;
                        }
                    }
                    var unbound = new JArray();
                    var bound = 0;
                    foreach (var kv in mainByTag)
                    {
                        if (EplanHelpers.HasBoundPart(kv.Value)) bound++;
                        else unbound.Add(kv.Key);
                    }
                    r["bomIntegrity"] = new JObject
                    {
                        ["mainFunctionCount"] = mainByTag.Count,
                        ["boundCount"] = bound,
                        ["unboundCount"] = unbound.Count,
                        ["unboundTags"] = unbound,
                        ["complete"] = mainByTag.Count > 0 && unbound.Count == 0
                    };
                    if (unbound.Count > 0)
                    {
                        var names = new List<string>();
                        foreach (var t in unbound) names.Add((string)t);
                        ResultUtil.Warn(warnings,
                            "BOM 不完整：" + unbound.Count + " 个主功能未绑定部件号（"
                            + string.Join(", ", names.ToArray())
                            + "），导出的清单不可直接采购；"
                            + "请绑定用户部件库中的真实部件号后重新导出。");
                    }
                    if (mainByTag.Count == 0)
                        ResultUtil.Warn(warnings,
                            "未识别到主功能（IsMainFunction 回读为空），"
                            + "BOM 完整性无法确认。");
                }
                catch (Exception ex)
                {
                    ResultUtil.Warn(warnings,
                        "BOM 完整性统计失败：" + ex.Message);
                }
                AddOutputFileInfo(r, outputPath, warnings);
                if (!File.Exists(outputPath))
                    throw WorkerException.EplanUnavailable(
                        "ExportPartsList 已返回但未生成输出文件：" + outputPath
                        + "（工程可能无部件引用）。",
                        new JObject { ["outputPath"] = outputPath });
                return r;
            }, "export_bom");
        }

        // ---------- action_execute ----------

        public static JObject ActionExecute(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var actionName = p.RequireString("action_name", "action_name", "actionName", "action");
            // 白名单校验（与 Server 同表；删除类硬拒绝）。
            var normalized = policy.CheckActionAllowed(actionName);
            var parameters = p.GetObject("parameters_json", "parametersJson", "parameters")
                             ?? new JObject();
            var projectRaw = p.GetString("project_path", "projectPath", "project");

            var command = BuildActionCommand(actionName.Trim(), parameters, warnings);

            if (string.IsNullOrWhiteSpace(projectRaw))
            {
                return session.WithLockingStep(() =>
                {
                    var ret = ExecuteActionCommand(command, warnings);
                    var r = ResultUtil.NewResult(warnings);
                    r["action"] = actionName.Trim();
                    r["normalizedAction"] = normalized;
                    r["command"] = command;
                    r["executeReturn"] = ret == null ? null : ret.ToString();
                    AddOfflineActionWarning(warnings);
                    return r;
                }, "action_execute");
            }

            var linkPath = ProjectHandlers.RequireProjectPath(policy, p);
            // 调用方未给 PROJECTNAME 时注入工程链接文件路径。
            var hasProjectParam = false;
            foreach (var prop in parameters.Properties())
            {
                if (string.Equals(prop.Name, "PROJECTNAME", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "PROJECT", StringComparison.OrdinalIgnoreCase))
                    hasProjectParam = true;
            }
            if (!hasProjectParam)
                command += " /PROJECTNAME:" + QuoteActionValue(linkPath);

            return session.WithProject(linkPath, project =>
            {
                var ret = ExecuteActionCommand(command, warnings);
                var r = ResultUtil.NewResult(warnings);
                r["action"] = actionName.Trim();
                r["normalizedAction"] = normalized;
                r["command"] = command;
                r["projectPath"] = linkPath;
                r["executeReturn"] = ret == null ? null : ret.ToString();
                AddOfflineActionWarning(warnings);
                return r;
            }, "action_execute");
        }

        private static void AddOfflineActionWarning(JArray warnings)
        {
            ResultUtil.Warn(warnings,
                "离线模式下 Action 可用性官方未明文确认，执行结果待实机验证；"
                + "返回 true 不必然代表 Action 完整成功。");
        }

        /// <summary>
        /// parameters_json 转 /KEY:value 串。键名只允许字母数字下划线；
        /// 值禁止引号注入，含空格时加引号。
        /// </summary>
        public static string BuildActionCommand(
            string actionName, JObject parameters, JArray warnings)
        {
            foreach (var c in actionName)
            {
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != ' ')
                    throw WorkerException.Validation(
                        "action_name 含非法字符 '" + c + "'：" + actionName,
                        new JObject { ["field"] = "action_name" });
            }
            var command = actionName;
            foreach (var prop in parameters.Properties())
            {
                var key = prop.Name;
                if (key.Length == 0)
                    throw WorkerException.Validation(
                        "parameters_json 键名不能为空。",
                        new JObject { ["field"] = "parameters_json" });
                foreach (var c in key)
                {
                    if (!char.IsLetterOrDigit(c) && c != '_')
                        throw WorkerException.Validation(
                            "parameters_json 键名只允许字母数字下划线：" + key,
                            new JObject { ["field"] = "parameters_json", ["key"] = key });
                }
                var value = prop.Value.Type == JTokenType.String
                    ? prop.Value.Value<string>()
                    : prop.Value.Type == JTokenType.Boolean
                        ? (prop.Value.Value<bool>() ? "1" : "0")
                        : prop.Value.ToString();
                command += " /" + key + ":" + QuoteActionValue(value ?? "");
            }
            return command;
        }

        public static string QuoteActionValue(string value)
        {
            if (value.IndexOf('"') >= 0 || value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0)
                throw WorkerException.Validation(
                    "Action 参数值含引号/换行，拒绝拼接（防注入）：" + value,
                    new JObject { ["field"] = "parameters_json" });
            if (value.Length == 0) return "\"\"";
            if (value.IndexOf(' ') >= 0 || value.IndexOf('\t') >= 0)
                return "\"" + value + "\"";
            return value;
        }

        /// <summary>
        /// CommandLineInterpreter(bool throwExceptions, bool collectMessages)
        /// .Execute(String, ActionCallingContext)，返回 bool（推断，反射读）。
        /// SysMessages 反射读并记入 warnings（截断）。
        /// </summary>
        private static object ExecuteActionCommand(string command, JArray warnings)
        {
            var interpreter = new CommandLineInterpreter(true, true);
            var context = new ActionCallingContext();
            object ret;
            try
            {
                ret = ReflectUtil.Invoke(interpreter, "Execute", command, context);
            }
            catch (MissingMethodException)
            {
                throw WorkerException.NotImplemented(
                    "CommandLineInterpreter.Execute(String, ActionCallingContext) "
                    + "反射未找到（签名未查证），action_execute 暂不可用。",
                    new JObject { ["gap"] = "Execute method not found" });
            }
            try
            {
                var messages = ReflectUtil.GetProp(context, "SysMessages");
                var list = ReflectUtil.ToObjectList(messages);
                if (list.Count > 0)
                {
                    var shown = new List<string>();
                    foreach (var m in list)
                    {
                        if (shown.Count >= 10) break;
                        shown.Add(m == null ? "" : m.ToString());
                    }
                    ResultUtil.Warn(warnings,
                        "Action 系统消息（" + list.Count + " 条，显示前 "
                        + shown.Count + "）：" + string.Join(" | ", shown.ToArray()));
                }
            }
            catch { /* SysMessages 读不到不影响主结果 */ }
            return ret;
        }
    }
}
