using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using Eplan.EplApi.DataModel;

namespace EplanMcp.Worker
{
    /// <summary>工程与页：project_create / project_open_info / project_list_pages / page_create。</summary>
    public static class ProjectHandlers
    {
        /// <summary>
        /// 解析工程链接文件路径（.elk）。接受：
        /// - .elk 文件全路径 → 原样；
        /// - 工程目录 → 目录内唯一的 .elk，或 &lt;目录名&gt;.elk。
        /// 返回规范化（白名单校验后）路径；文件不存在时由调用方决定报错方式。
        /// </summary>
        public static string ResolveProjectLinkPath(Policy policy, string rawPath, string field)
        {
            var normalized = policy.CheckPath(rawPath, field);
            if (normalized.EndsWith(".elk", StringComparison.OrdinalIgnoreCase))
                return normalized;
            // 目录形式：找目录内 .elk。
            if (Directory.Exists(normalized))
            {
                var elks = Directory.GetFiles(normalized, "*.elk");
                if (elks.Length == 1) return Policy.NormalizePath(elks[0], field);
                var dirName = Path.GetFileName(normalized.TrimEnd('\\'));
                var guess = normalized + "\\" + dirName + ".elk";
                if (File.Exists(guess)) return guess;
                if (elks.Length > 1)
                    throw WorkerException.Validation(
                        field + " 目录内有多个 .elk，请传具体的 .elk 路径：" + normalized,
                        new JObject { ["field"] = field, ["path"] = normalized });
            }
            // 不存在也按目录约定拼 .elk，让后续打开时给出明确的未找到错误。
            var name = Path.GetFileName(normalized.TrimEnd('\\'));
            return normalized + "\\" + name + ".elk";
        }

        public static string RequireProjectPath(Policy policy, Params p)
        {
            var raw = p.RequireString("project_path",
                "project_path", "projectPath", "project");
            var link = ResolveProjectLinkPath(policy, raw, "project_path");
            if (!File.Exists(link))
                throw WorkerException.NotFound(
                    "工程链接文件不存在：" + link
                    + "（project_path 应为 .elk 路径或含 .elk 的工程目录）。",
                    new JObject { ["projectPath"] = link });
            return link;
        }

        // ---------- project_create ----------

        public static JObject ProjectCreate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var name = p.RequireString("name", "name", "project_name", "projectName");
            ValidateProjectName(name);
            var directoryRaw = p.RequireString("directory",
                "directory", "project_directory", "directory_path", "directoryPath", "path");
            var directory = policy.CheckPath(directoryRaw, "directory");
            // directory 可以是父目录（工程建在 <directory>\<name>）或
            // 已含工程名的目录本身；以末段是否等于 name 判定。
            var lastSegment = Path.GetFileName(directory.TrimEnd('\\'));
            var projectDir = string.Equals(lastSegment, name, StringComparison.OrdinalIgnoreCase)
                ? directory
                : directory + "\\" + name;
            projectDir = policy.CheckPath(projectDir, "directory");
            var linkPath = projectDir + "\\" + name + ".elk";
            if (File.Exists(linkPath) || Directory.Exists(projectDir + "\\" + name + ".edb"))
                throw WorkerException.Validation(
                    "工程已存在，不覆盖：" + linkPath,
                    new JObject { ["projectPath"] = linkPath });

            string templatePath = null;
            var templateRaw = p.GetString("template_path", "templatePath", "template");
            if (!string.IsNullOrWhiteSpace(templateRaw))
            {
                templatePath = policy.CheckTemplatePath(templateRaw, "template_path");
                if (!File.Exists(templatePath))
                    throw WorkerException.NotFound(
                        "工程模板不存在：" + templatePath,
                        new JObject { ["templatePath"] = templatePath });
            }
            else
            {
                templatePath = FindDefaultTemplate(warnings);
                if (templatePath == null)
                    throw WorkerException.NotFound(
                        "未找到默认工程模板（已在 C:\\Users\\Public\\EPLAN\\Data 下搜索 .zw9/.ept）。"
                        + "请传 template_path 指定模板文件。",
                        new JObject { ["searchedRoot"] = @"C:\Users\Public\EPLAN\Data" });
            }

            Policy.EnsureDirectory(projectDir);
            var result = session.WithLockingStep(() =>
            {
                var pm = new ProjectManager();
                // CreateProject(链接文件路径, 模板路径)，创建后即打开。
                var project = pm.CreateProject(linkPath, templatePath);
                try
                {
                    var r = ResultUtil.NewResult(warnings);
                    r["projectPath"] = linkPath;
                    r["projectDirectory"] = projectDir;
                    r["templatePath"] = templatePath;
                    r["project"] = EplanHelpers.ProjectInfoJson(project);
                    return r;
                }
                finally
                {
                    try { project.Close(); }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine(
                            "[eplan-mcp-worker] created project Close failed: " + ex.Message);
                    }
                }
            }, "project_create");
            return result;
        }

        private static void ValidateProjectName(string name)
        {
            foreach (var c in name)
            {
                if (c == '\\' || c == '/' || c == '<' || c == '>' || c == '"'
                    || c == '|' || c == '?' || c == '*' || c == ':' || char.IsControl(c))
                    throw WorkerException.Validation(
                        "工程名含非法字符 '" + c + "'：" + name,
                        new JObject { ["field"] = "name" });
            }
            if (name.EndsWith(".", StringComparison.Ordinal)
                || name.EndsWith(" ", StringComparison.Ordinal))
                throw WorkerException.Validation(
                    "工程名不得以点或空格结尾：" + name,
                    new JObject { ["field"] = "name" });
        }

        /// <summary>在 EPLAN 公共数据目录下找默认工程模板（.zw9 优先，其次 .ept/.zw1）。</summary>
        private static string FindDefaultTemplate(JArray warnings)
        {
            var roots = new[]
            {
                @"C:\Users\Public\EPLAN\Data",
                @"C:\Users\Public\EPLAN"
            };
            foreach (var ext in new[] { "*.zw9", "*.ept", "*.zw1" })
            {
                foreach (var root in roots)
                {
                    try
                    {
                        if (!Directory.Exists(root)) continue;
                        var files = Directory.GetFiles(root, ext, SearchOption.AllDirectories);
                        if (files.Length > 0)
                        {
                            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                            ResultUtil.Warn(warnings,
                                "未传 template_path，使用自动找到的默认模板：" + files[0]);
                            return files[0];
                        }
                    }
                    catch (Exception ex)
                    {
                        ResultUtil.Warn(warnings,
                            "搜索默认模板失败（" + root + "）：" + ex.Message);
                    }
                }
            }
            return null;
        }

        // ---------- project_open_info / project_list_pages ----------

        public static JObject ProjectOpenInfo(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = RequireProjectPath(policy, p);
            return session.WithProject(linkPath, project =>
            {
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["project"] = EplanHelpers.ProjectInfoJson(project);
                return r;
            }, "project_open_info");
        }

        public static JObject ProjectListPages(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = RequireProjectPath(policy, p);
            var limit = p.GetInt(1000, "limit");
            if (limit <= 0) limit = 1000;
            return session.WithProject(linkPath, project =>
            {
                var pages = new JArray();
                var all = project.Pages ?? new Page[0];
                foreach (var page in all)
                {
                    if (pages.Count >= limit) break;
                    pages.Add(EplanHelpers.PageInfoJson(page));
                }
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["pageCount"] = all.Length;
                r["pages"] = pages;
                if (all.Length > pages.Count)
                    ResultUtil.Warn(warnings,
                        "页数 " + all.Length + " 超过 limit=" + limit + "，已截断。");
                return r;
            }, "project_list_pages");
        }

        // ---------- page_create ----------

        public static JObject PageCreate(EplanSession session, Policy policy, Params p)
        {
            var warnings = new JArray();
            var linkPath = RequireProjectPath(policy, p);
            var pageName = p.RequireString("page_name", "page_name", "pageName", "page", "name");
            var description = p.GetString("description", "page_description", "desc");
            var documentType = p.GetString("document_type", "documentType", "type");
            if (!string.IsNullOrWhiteSpace(documentType)
                && !string.Equals(documentType.Trim(), "Circuit", StringComparison.OrdinalIgnoreCase))
            {
                throw WorkerException.NotImplemented(
                    "document_type=" + documentType + " 暂未实现：v0.1 只支持 Circuit"
                    + "（DocumentTypeManager.DocumentType.Circuit 已查证，其余枚举成员未查证）。",
                    new JObject { ["documentType"] = documentType });
            }

            // 解析形如 "=A+B/1" 的结构标识；纯页名则整段作页计数器。
            string functionalAssignment = null;
            string location = null;
            string counter = pageName.Trim();
            ParseStructuredPageName(pageName, out functionalAssignment, out location, out counter);
            if (string.IsNullOrWhiteSpace(counter))
                throw WorkerException.Validation(
                    "page_name 无法解析出页名/页计数器：" + pageName,
                    new JObject { ["field"] = "page_name" });

            return session.WithProject(linkPath, project =>
            {
                var props = new PagePropertyList();
                // PAGE_COUNTER：页名/计数器。属性类型未逐一查证，
                // 反射赋值容错，失败记 warnings。
                SetPageProp(props, "PAGE_COUNTER", counter, warnings);
                if (!string.IsNullOrWhiteSpace(functionalAssignment))
                    SetPageProp(props, "DESIGNATION_FUNCTIONALASSIGNMENT",
                        functionalAssignment, warnings);
                if (!string.IsNullOrWhiteSpace(location))
                    SetPageProp(props, "DESIGNATION_LOCATION", location, warnings);
                if (!string.IsNullOrWhiteSpace(description))
                    // 官方拼写 PAGE_NOMINATIOMN（少一个 I），页描述。
                    SetPageProp(props, "PAGE_NOMINATIOMN", description, warnings);

                // 构造即加入工程。
                var page = new Page(project, DocumentTypeManager.DocumentType.Circuit, props);
                var r = ResultUtil.NewResult(warnings);
                r["projectPath"] = linkPath;
                r["page"] = EplanHelpers.PageInfoJson(page);
                r["requestedPageName"] = pageName;
                ResultUtil.Warn(warnings,
                    "v0.1 页名映射：page_name 解析为结构标识(=功能分配/+位置) + PAGE_COUNTER，"
                    + "description 写入 PAGE_NOMINATIOMN；实际 IdentifyingName 以返回 page 为准。");
                return r;
            }, "page_create");
        }

        private static void SetPageProp(PagePropertyList props, string name, string value,
            JArray warnings)
        {
            string error;
            if (!ReflectUtil.TrySetProp(props, name, value, out error))
                ResultUtil.Warn(warnings, "设置页属性 " + name + "=" + value + " 失败：" + error);
        }

        /// <summary>解析 "=A+B/1" / "+B/1" / "=A/1" / "1" 等形式。</summary>
        private static void ParseStructuredPageName(
            string pageName, out string functionalAssignment, out string location, out string counter)
        {
            functionalAssignment = null;
            location = null;
            var s = pageName.Trim().Replace(" ", "");
            var slash = s.LastIndexOf('/');
            string structure = "";
            counter = s;
            if (slash >= 0)
            {
                structure = s.Substring(0, slash);
                counter = s.Substring(slash + 1);
            }
            else if (s.StartsWith("=", StringComparison.Ordinal)
                     || s.StartsWith("+", StringComparison.Ordinal))
            {
                // 只有结构标识没有页计数器：整段是结构，计数器为空由调用方报错。
                structure = s;
                counter = "";
            }
            if (structure.Length > 0)
            {
                var plus = structure.IndexOf('+');
                if (structure.StartsWith("=", StringComparison.Ordinal))
                {
                    if (plus > 0)
                    {
                        functionalAssignment = structure.Substring(1, plus - 1);
                        location = structure.Substring(plus + 1);
                    }
                    else
                    {
                        functionalAssignment = structure.Substring(1);
                    }
                }
                else if (plus == 0)
                {
                    location = structure.Substring(1);
                }
                else
                {
                    // 无前缀的结构段无法判定语义，整段保留给计数器更安全：
                    counter = s;
                    functionalAssignment = null;
                    location = null;
                }
            }
            if (string.IsNullOrEmpty(functionalAssignment)) functionalAssignment = null;
            if (string.IsNullOrEmpty(location)) location = null;
        }
    }
}
