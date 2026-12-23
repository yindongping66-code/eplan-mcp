using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.MasterData;

namespace EplanMcp.Worker
{
    /// <summary>
    /// 部件库：part_search / part_create / part_import。
    /// 官方 API（Eplan.EplApi.MasterData，2022 程序集元数据查证）：
    /// MDPartsManagement.OpenDatabase() 打开当前选中部件库，
    /// OpenDatabase(string) 打开指定库；MDPartsDatabase.Parts/GetPart/
    /// AddPart(partNr[,variant])/ExistsPart；MDPart.PartNr/Variant/
    /// ProductGroup，描述等经 Properties[Properties.MDPartsDatabaseItem.*]；
    /// MDPartsManagement.ImportParts(file, converter, ImportMode, bool,
    /// ImportIdentifier, fieldMappingScheme)，converter: XML 用
    /// XPamImportXml，EDZ 用 IXPartsImportExportEdz。
    /// 注意（2026-12-23 沙盒实测）：AddArticleReference 绑不存在的部件号
    /// 只留下 count、回读 partNumber 为空，hasBoundPart=false；
    /// 必须先用 part_search 确认部件号存在于当前库再 part_assign。
    /// 写操作默认只允许白名单内 database_path（沙盒库）；写当前选中库
    /// （可能是示例库 ESS_part001）须显式 confirm_selected_db=true，
    /// 防误污染主数据。
    /// </summary>
    public static class PartsHandlers
    {
        private static MDPartsDatabase OpenDb(Policy policy, Params p,
            JArray warnings, out string dbLabel, bool forWrite)
        {
            var pm = new MDPartsManagement();
            var path = p.GetString("database_path", "databasePath", "db_path");
            if (!string.IsNullOrWhiteSpace(path))
            {
                path = policy.CheckPath(path.Trim(), "database_path");
                dbLabel = path;
                if (!File.Exists(path))
                {
                    // OpenDatabase 打开不存在的库抛 S030035（2026-12-23
                    // 沙盒实测）；写路径先 CreateDatabase 建新库，
                    // 读路径明确报不存在，不假装空库。
                    if (!forWrite)
                        throw WorkerException.NotFound(
                            "部件库不存在：" + path
                            + "。先用 part_create 传同一 database_path 建库，"
                            + "或核对路径。",
                            new JObject { ["databasePath"] = path });
                    pm.CreateDatabase(path);
                    ResultUtil.Warn(warnings,
                        "部件库不存在，已新建：" + path);
                }
                return pm.OpenDatabase(path);
            }
            dbLabel = SafeSelected(pm);
            if (forWrite && !p.GetBool(false, "confirm_selected_db",
                    "confirmSelectedDb"))
                throw WorkerException.Validation(
                    "写部件库须二选一：传 database_path（白名单内沙盒库）"
                    + "或 confirm_selected_db=true（写当前选中库："
                    + dbLabel + "，可能是示例库 ESS_part001）。",
                    new JObject { ["field"] = "database_path" });
            return pm.OpenDatabase();
        }

        private static string SafeSelected(MDPartsManagement pm)
        {
            try { return MDPartsManagement.SelectedPartsDatabaseAsString ?? ""; }
            catch { return ""; }
        }

        /// <summary>
        /// 临时把指定库设为当前选中库执行 action，事后恢复原选中库。
        /// ImportParts/AddArticleReference 只认当前选中（系统）库：
        /// 传 database_path 却不切换会把部件导进/绑到示例库
        /// （2026-12-23 代码审查发现）。path 为空直接执行。
        /// </summary>
        public static T WithSelectedDb<T>(Policy policy, string path,
            JArray warnings, Func<T> action)
        {
            if (string.IsNullOrWhiteSpace(path)) return action();
            path = policy.CheckPath(path.Trim(), "database_path");
            var pm = new MDPartsManagement();
            MDPartsDatabase previous = null;
            try { previous = pm.SelectedPartsDatabase; } catch { }
            if (!File.Exists(path))
            {
                pm.CreateDatabase(path);
                ResultUtil.Warn(warnings, "部件库不存在，已新建：" + path);
            }
            pm.SelectedPartsDatabase = pm.OpenDatabase(path);
            try { return action(); }
            finally
            {
                try { pm.SelectedPartsDatabase = previous; } catch { }
            }
        }

        private static string Prop(MDPart part,
            Properties.MDPartsDatabaseItem id)
        {
            try
            {
                var v = part.Properties[id];
                if (v == null || v.IsEmpty) return null;
                var s = v.ToString();
                return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            }
            catch { return null; }
        }

        private static JObject PartJson(MDPart part)
        {
            var o = new JObject
            {
                ["partNumber"] = part.PartNr,
                ["variant"] = part.Variant,
            };
            try { o["productGroup"] = part.ProductGroup.ToString(); }
            catch { }
            try { o["productSubGroup"] = part.ProductSubGroup.ToString(); }
            catch { }
            var d1 = Prop(part, Properties.MDPartsDatabaseItem.ARTICLE_DESCR1);
            if (d1 != null) o["description"] = d1;
            var man = Prop(part,
                Properties.MDPartsDatabaseItem.ARTICLE_MANUFACTURER_NAME)
                ?? Prop(part, Properties.MDPartsDatabaseItem.ARTICLE_MANUFACTURER);
            if (man != null) o["manufacturer"] = man;
            var tn = Prop(part, Properties.MDPartsDatabaseItem.ARTICLE_TYPENR);
            if (tn != null) o["typeNumber"] = tn;
            var on = Prop(part, Properties.MDPartsDatabaseItem.ARTICLE_ORDERNR);
            if (on != null) o["orderNumber"] = on;
            return o;
        }

        public static JObject PartSearch(EplanSession session, Policy policy,
            Params p)
        {
            var warnings = new JArray();
            var query = (p.GetString("query", "keyword", "name") ?? "").Trim();
            var limit = p.GetInt(100, "limit");
            if (limit <= 0 || limit > 1000) limit = 100;
            return session.WithLockingStep(() =>
            {
                string dbLabel;
                var db = OpenDb(policy, p, warnings, out dbLabel, false);
                var all = db.Parts ?? new MDPart[0];
                var found = new JArray();
                var matched = 0;
                var invalid = 0;
                foreach (var part in all)
                {
                    if (part == null) continue;
                    // 单条句柄失效（S030006）只跳过该条，不整查失败
                    // （2026-12-23 实测关键词 3RV2011 曾整查报 S030006）。
                    try
                    {
                        if (query.Length > 0)
                        {
                            var hay = (part.PartNr ?? "") + " "
                                + (part.Variant ?? "") + " "
                                + (Prop(part, Properties.MDPartsDatabaseItem
                                    .ARTICLE_DESCR1) ?? "") + " "
                                + (Prop(part, Properties.MDPartsDatabaseItem
                                    .ARTICLE_MANUFACTURER_NAME) ?? "");
                            if (hay.IndexOf(query,
                                    StringComparison.OrdinalIgnoreCase) < 0)
                                continue;
                        }
                        matched++;
                        if (found.Count < limit) found.Add(PartJson(part));
                    }
                    catch { invalid++; }
                }
                if (invalid > 0)
                    ResultUtil.Warn(warnings,
                        invalid + " 条部件句柄失效已跳过（S030006 类），"
                        + "其余结果正常；可重启 Worker 后重试。");
                var r = ResultUtil.NewResult(warnings);
                r["database"] = dbLabel;
                r["query"] = query;
                r["totalParts"] = all.Length;
                r["totalMatched"] = matched;
                r["count"] = found.Count;
                r["truncated"] = matched > found.Count;
                r["parts"] = found;
                if (all.Length == 0)
                    ResultUtil.Warn(warnings,
                        "部件库为空或未打开到部件：当前库 " + dbLabel
                        + "。示例库 ESS_part001 只有示例部件，"
                        + "真实选型须导入厂家 EDZ/XML 或用 part_create 建部件。");
                return r;
            }, "part_search");
        }

        /// <summary>
        /// 批量建部件（用户 CSV/表格转 JSON 数组传入）：
        /// parts_json = [{part_number, variant?, description?,
        /// manufacturer?, type_number?, order_number?}, ...]
        /// 已存在跳过（skip_existing 默认 true）或更新描述字段。
        /// 型号由用户提供，本工具不编造选型。
        /// </summary>
        public static JObject PartCreate(EplanSession session, Policy policy,
            Params p)
        {
            var warnings = new JArray();
            var raw = p.RequireString("parts_json", "parts_json", "partsJson",
                "parts");
            JArray rows;
            try { rows = JArray.Parse(raw); }
            catch (Exception ex)
            {
                throw WorkerException.Validation(
                    "parts_json 不是 JSON 数组：" + ex.Message,
                    new JObject { ["field"] = "parts_json" });
            }
            if (rows.Count == 0 || rows.Count > 500)
                throw WorkerException.Validation(
                    "parts_json 须 1..500 条。",
                    new JObject { ["field"] = "parts_json" });
            return session.WithLockingStep(() =>
            {
                string dbLabel;
                var db = OpenDb(policy, p, warnings, out dbLabel, true);
                var created = new JArray();
                var skipped = new JArray();
                foreach (JObject row in rows)
                {
                    var nr = ((string)row["part_number"]
                        ?? (string)row["partNumber"] ?? "").Trim();
                    if (nr.Length == 0)
                    {
                        skipped.Add(new JObject
                            { ["reason"] = "part_number 为空" });
                        continue;
                    }
                    var variant = ((string)row["variant"] ?? "").Trim();
                    if (variant.Length == 0) variant = "1";
                    MDPart part;
                    var exists = false;
                    try { exists = db.ExistsPart(nr); } catch { }
                    if (exists)
                    {
                        part = db.GetPart(nr, variant);
                        if (part == null)
                        {
                            skipped.Add(new JObject
                            {
                                ["partNumber"] = nr,
                                ["reason"] = "已存在但该 variant 未找到"
                            });
                            continue;
                        }
                    }
                    else
                    {
                        part = db.AddPart(nr, variant);
                    }
                    SetProp(part, Properties.MDPartsDatabaseItem.ARTICLE_DESCR1,
                        (string)row["description"]);
                    SetProp(part,
                        Properties.MDPartsDatabaseItem.ARTICLE_MANUFACTURER_NAME,
                        (string)row["manufacturer"]);
                    SetProp(part, Properties.MDPartsDatabaseItem.ARTICLE_TYPENR,
                        (string)row["type_number"]
                        ?? (string)row["typeNumber"]);
                    SetProp(part, Properties.MDPartsDatabaseItem.ARTICLE_ORDERNR,
                        (string)row["order_number"]
                        ?? (string)row["orderNumber"]);
                    var o = PartJson(part);
                    o["created"] = !exists;
                    created.Add(o);
                }
                var r = ResultUtil.NewResult(warnings);
                r["database"] = dbLabel;
                r["createdOrUpdated"] = created;
                r["skipped"] = skipped;
                ResultUtil.Warn(warnings,
                    "部件号/型号来自调用方输入，本工具未校验供应商数据；"
                    + "示例型号不可直接采购，须用户确认选型。");
                return r;
            }, "part_create");
        }

        private static void SetProp(MDPart part,
            Properties.MDPartsDatabaseItem id, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            try { part.Properties[id].Set(value.Trim()); } catch { }
        }

        /// <summary>
        /// 导入厂家部件包：.edz（IXPartsImportExportEdz）/
        /// .xml（XPamImportXml）。file_path 须白名单内。
        /// mode: append（默认）/update/update_append。
        /// </summary>
        public static JObject PartImport(EplanSession session, Policy policy,
            Params p)
        {
            var warnings = new JArray();
            var file = policy.CheckPath(
                p.RequireString("file_path", "file_path", "filePath", "path"),
                "file_path");
            if (!File.Exists(file))
                throw WorkerException.NotFound("导入文件不存在：" + file,
                    new JObject { ["filePath"] = file });
            var ext = Path.GetExtension(file).ToLowerInvariant();
            var converter = p.GetString("converter");
            if (string.IsNullOrWhiteSpace(converter))
            {
                if (ext == ".edz") converter = "IXPartsImportExportEdz";
                else if (ext == ".xml") converter = "XPamImportXml";
                else throw WorkerException.Validation(
                    "只支持 .edz/.xml 部件包（CSV 请转 JSON 用 part_create）："
                    + ext, new JObject { ["field"] = "file_path" });
            }
            var modeRaw = (p.GetString("mode") ?? "append").Trim()
                .ToLowerInvariant();
            MDPartsManagement.ImportMode mode;
            if (modeRaw == "append")
                mode = MDPartsManagement.ImportMode.AppendNewRecords;
            else if (modeRaw == "update")
                mode = MDPartsManagement.ImportMode.UpdateExistingRecords;
            else if (modeRaw == "update_append")
                mode = MDPartsManagement.ImportMode.UpdateAndAppend;
            else throw WorkerException.Validation(
                "mode 须 append/update/update_append：" + modeRaw,
                new JObject { ["field"] = "mode" });
            // 写库确认同 part_create。
            var dbPath = p.GetString("database_path", "databasePath");
            if (string.IsNullOrWhiteSpace(dbPath)
                && !p.GetBool(false, "confirm_selected_db",
                    "confirmSelectedDb"))
                throw WorkerException.Validation(
                    "导入到当前选中部件库须 confirm_selected_db=true"
                    + "（可能是示例库 ESS_part001）；"
                    + "或传 database_path 指定白名单内库。",
                    new JObject { ["field"] = "confirm_selected_db" });
            return session.WithLockingStep(() =>
            {
                var pm = new MDPartsManagement();
                string before = null;
                int countBefore = -1, countAfter = -1;
                try
                {
                    var db0 = string.IsNullOrWhiteSpace(dbPath)
                        ? pm.OpenDatabase()
                        : pm.OpenDatabase(policy.CheckPath(
                            dbPath.Trim(), "database_path"));
                    before = string.IsNullOrWhiteSpace(dbPath)
                        ? SafeSelected(pm) : dbPath;
                    countBefore = (db0.Parts ?? new MDPart[0]).Length;
                }
                catch { }
                // ImportParts 只导入当前选中库；传 database_path 时
                // 必须临时切换，否则会导进示例库。
                WithSelectedDb<object>(policy,
                    string.IsNullOrWhiteSpace(dbPath) ? null : dbPath,
                    warnings, () =>
                    {
                        pm.ImportParts(file, converter, mode, false,
                            MDPartsManagement.ImportIdentifier.PartNumber, "");
                        return null;
                    });
                try
                {
                    var db1 = string.IsNullOrWhiteSpace(dbPath)
                        ? pm.OpenDatabase()
                        : pm.OpenDatabase(policy.CheckPath(
                            dbPath.Trim(), "database_path"));
                    countAfter = (db1.Parts ?? new MDPart[0]).Length;
                }
                catch { }
                var r = ResultUtil.NewResult(warnings);
                r["database"] = before;
                r["filePath"] = file;
                r["converter"] = converter;
                r["mode"] = modeRaw;
                r["partCountBefore"] = countBefore;
                r["partCountAfter"] = countAfter;
                if (countAfter >= 0 && countBefore >= 0
                    && countAfter == countBefore && modeRaw == "append")
                    ResultUtil.Warn(warnings,
                        "导入后部件数未增加：包内部件可能已存在，"
                        + "或 converter/格式不匹配，请核对厂家包。");
                return r;
            }, "part_import");
        }
    }
}
