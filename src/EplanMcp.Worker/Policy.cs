using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;

namespace EplanMcp.Worker
{
    /// <summary>
    /// Worker 侧安全策略（纵深防御：不信任 Server，再校验一遍）。
    ///
    /// - 白名单根：环境变量 EPLAN_MCP_ALLOWED_ROOTS（分号分隔），
    ///   默认 C:\EPLAN_Projects。所有工程/输出/宏路径规范化后必须位于根内。
    /// - EPLAN_MCP_READ_ONLY=1：拒绝一切写方法。
    /// - action_execute 只允许只读/生成类 Action（前缀表与 Server 一致：
    ///   export / print / check / renumber / generateconnections /
    ///   updatereports / compressproject / backupproject，大小写不敏感，
    ///   去空格/下划线/连字符后等于或以表内前缀开头）；删除类硬拒绝。
    /// - 本 Worker 没有任何删除方法。
    /// - 宏目录 EPLAN_MCP_MACRO_DIRS（分号分隔，运维显式配置）作为宏
    ///   搜索/插入的附加允许根；模板文件另允许位于 EPLAN 公共数据目录
    ///   （只读用途，见 CheckTemplatePath）。
    /// </summary>
    public sealed class Policy
    {
        public const string DefaultAllowedRoot = @"C:\EPLAN_Projects";

        public bool ReadOnly { get; private set; }
        public List<string> AllowedRoots { get; private set; }
        public List<string> MacroDirs { get; private set; }

        /// <summary>只读方法（readOnly 模式下仍可调用）。其余业务方法一律视为写。</summary>
        private static readonly HashSet<string> ReadOnlyMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "capabilities", "project_open_info", "project_list_pages",
            "macro_search", "symbol_search", "symbol_catalog",
            "drawing_validate", "check_run", "function_find", "part_search"
        };

        public static readonly string[] AllowedActionPrefixes =
        {
            "export", "print", "check", "renumber",
            "generateconnections", "updatereports", "compressproject", "backupproject"
        };

        private Policy() { }

        public static Policy FromEnvironment()
        {
            var p = new Policy
            {
                ReadOnly = EnvBool("EPLAN_MCP_READ_ONLY"),
                AllowedRoots = ParseRoots(Environment.GetEnvironmentVariable("EPLAN_MCP_ALLOWED_ROOTS")),
                MacroDirs = ParseRoots(Environment.GetEnvironmentVariable("EPLAN_MCP_MACRO_DIRS"), allowEmpty: true)
            };
            if (p.AllowedRoots.Count == 0)
                p.AllowedRoots.Add(NormalizePath(DefaultAllowedRoot, "EPLAN_MCP_ALLOWED_ROOTS"));
            return p;
        }

        private static bool EnvBool(string name)
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (v == null) return false;
            v = v.Trim();
            return v == "1"
                || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> ParseRoots(string raw, bool allowEmpty = false)
        {
            var roots = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return roots;
            foreach (var part in raw.Split(';'))
            {
                var s = part.Trim();
                if (s.Length == 0) continue;
                // 配置错误直接暴露（抛错让启动失败），不静默放宽/收紧。
                roots.Add(NormalizePath(s, allowEmpty ? "EPLAN_MCP_MACRO_DIRS" : "EPLAN_MCP_ALLOWED_ROOTS"));
            }
            return roots;
        }

        public JObject ToJson()
        {
            var roots = new JArray();
            foreach (var r in AllowedRoots) roots.Add(r);
            var macros = new JArray();
            foreach (var m in MacroDirs) macros.Add(m);
            var actions = new JArray();
            foreach (var a in AllowedActionPrefixes) actions.Add(a);
            return new JObject
            {
                ["allowedRoots"] = roots,
                ["macroDirs"] = macros,
                ["readOnly"] = ReadOnly,
                ["deletePolicy"] = "controlled: page_remove/function_remove only (dry-run default, confirm=true, backup first); all other delete hard-denied",
                ["allowedActionPrefixes"] = actions
            };
        }

        // ---------- 方法级检查 ----------

        public bool IsReadOnlyMethod(string method)
        {
            return ReadOnlyMethods.Contains(method);
        }

        public void CheckWritable(string method)
        {
            CheckDeleteDenied(method);
            if (ReadOnly && !IsReadOnlyMethod(method))
                throw WorkerException.PolicyDenied(
                    "只读模式（EPLAN_MCP_READ_ONLY=1）拒绝写方法 " + method + "。",
                    new JObject { ["method"] = method, ["readOnly"] = true });
        }

        /// <summary>受控删除精确方法白名单（dry-run+confirm+备份三件套，见 Handlers.Edit）。</summary>
        private static readonly HashSet<string> ControlledRemoveMethods =
            new HashSet<string>(StringComparer.Ordinal) { "page_remove", "function_remove" };

        public static void CheckDeleteDenied(string operation)
        {
            if (operation != null && ControlledRemoveMethods.Contains(operation)) return;
            var normalized = NormalizeActionName(operation ?? "");
            foreach (var token in new[] { "delete", "remove", "erase", "destroy", "purge", "dropproject" })
            {
                if (normalized.IndexOf(token, StringComparison.Ordinal) >= 0)
                    throw WorkerException.PolicyDenied(
                        "删除类操作一律硬拒绝（命中：" + operation + "）。本版 EPLAN MCP 不提供删除能力。",
                        new JObject { ["operation"] = operation, ["deletePolicy"] = "hard-denied" });
            }
        }

        // ---------- Action 白名单 ----------

        public static string NormalizeActionName(string action)
        {
            var chars = new List<char>();
            foreach (var c in action)
            {
                if (char.IsWhiteSpace(c) || c == '_' || c == '-') continue;
                chars.Add(char.ToLowerInvariant(c));
            }
            return new string(chars.ToArray());
        }

        /// <summary>校验 action_name 并返回规范化名；不在白名单抛 POLICY_DENIED。</summary>
        public string CheckActionAllowed(string actionName)
        {
            if (string.IsNullOrWhiteSpace(actionName))
                throw WorkerException.Validation("action_name 不能为空。",
                    new JObject { ["field"] = "action_name" });
            CheckDeleteDenied(actionName);
            var normalized = NormalizeActionName(actionName.Trim());
            if (normalized.Length == 0)
                throw WorkerException.Validation("action_name 格式无效：" + actionName,
                    new JObject { ["field"] = "action_name" });
            foreach (var c in normalized)
            {
                if (!char.IsLetterOrDigit(c))
                    throw WorkerException.Validation("action_name 格式无效：" + actionName,
                        new JObject { ["field"] = "action_name" });
            }
            foreach (var prefix in AllowedActionPrefixes)
            {
                if (normalized == prefix || normalized.StartsWith(prefix, StringComparison.Ordinal))
                    return normalized;
            }
            throw WorkerException.PolicyDenied(
                "Action 不在白名单内：" + actionName +
                "。只允许只读/生成类（前缀：" + string.Join("、", AllowedActionPrefixes) + "）。",
                new JObject
                {
                    ["action"] = actionName,
                    ["allowedActionPrefixes"] = JArray.FromObject(AllowedActionPrefixes)
                });
        }

        // ---------- 路径检查 ----------

        /// <summary>工程/输出等路径：规范化后必须在白名单根内，返回规范化路径。</summary>
        public string CheckPath(string path, string field)
        {
            var normalized = NormalizePath(path, field);
            if (!IsUnderAny(normalized, AllowedRoots))
                throw WorkerException.PolicyDenied(
                    field + " 不在允许的根内（EPLAN_MCP_ALLOWED_ROOTS）：" + normalized,
                    new JObject
                    {
                        ["field"] = field,
                        ["path"] = normalized,
                        ["allowedRoots"] = JArray.FromObject(AllowedRoots)
                    });
            return normalized;
        }

        /// <summary>宏文件路径：白名单根或运维配置的宏目录内。</summary>
        public string CheckMacroPath(string path, string field)
        {
            var normalized = NormalizePath(path, field);
            if (IsUnderAny(normalized, AllowedRoots) || IsUnderAny(normalized, MacroDirs))
                return normalized;
            throw WorkerException.PolicyDenied(
                field + " 不在允许的根/宏目录内（EPLAN_MCP_ALLOWED_ROOTS / EPLAN_MCP_MACRO_DIRS）：" + normalized,
                new JObject { ["field"] = field, ["path"] = normalized });
        }

        /// <summary>
        /// 工程模板路径：白名单根内，或 EPLAN 公共主数据目录内（只读模板，
        /// 如 C:\Users\Public\EPLAN\Data\...）。模板只被读取，不写入。
        /// </summary>
        public string CheckTemplatePath(string path, string field)
        {
            var normalized = NormalizePath(path, field);
            if (IsUnderAny(normalized, AllowedRoots)) return normalized;
            foreach (var root in new[]
            {
                @"C:\Users\Public\EPLAN",
                @"C:\Program Files\EPLAN",
                @"C:\ProgramData\EPLAN"
            })
            {
                if (IsUnderRoot(normalized, NormalizePath(root, field))) return normalized;
            }
            throw WorkerException.PolicyDenied(
                field + " 不在允许的根或 EPLAN 公共数据目录内：" + normalized,
                new JObject { ["field"] = field, ["path"] = normalized });
        }

        public bool IsPathAllowed(string path)
        {
            try
            {
                var normalized = NormalizePath(path, "path");
                return IsUnderAny(normalized, AllowedRoots);
            }
            catch (WorkerException)
            {
                return false;
            }
        }

        private static bool IsUnderAny(string normalizedPath, List<string> roots)
        {
            foreach (var r in roots)
                if (IsUnderRoot(normalizedPath, r)) return true;
            return false;
        }

        // ---------- Windows 路径规范化（纯字符串，防穿越） ----------

        /// <summary>
        /// 词法规范化：统一分隔符、解析 . 与 ..（根处钳制）、去尾分隔符。
        /// 只接受 Windows 绝对路径（盘符或 UNC）；相对路径一律拒绝。
        /// Worker 只跑在 Windows 上，但仍用纯字符串处理，避免 Path 语义差异。
        /// </summary>
        public static string NormalizePath(string path, string field)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw WorkerException.Validation(field + " 不能为空。",
                    new JObject { ["field"] = field });
            var raw = path.Trim();
            foreach (var c in raw)
            {
                if (char.IsControl(c))
                    throw WorkerException.Validation(field + " 包含控制字符。",
                        new JObject { ["field"] = field });
            }
            if (raw.Length > 1024)
                throw WorkerException.Validation(field + " 路径过长（>1024 字符）。",
                    new JObject { ["field"] = field });

            string rootPrefix;
            string rest;
            if (raw.Length >= 3 && char.IsLetter(raw[0]) && raw[1] == ':'
                && (raw[2] == '\\' || raw[2] == '/'))
            {
                rootPrefix = char.ToUpperInvariant(raw[0]) + ":\\";
                rest = raw.Substring(3);
            }
            else if (raw.StartsWith(@"\\", StringComparison.Ordinal)
                     || raw.StartsWith("//", StringComparison.Ordinal))
            {
                var parts = raw.TrimStart('\\', '/')
                    .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                    throw WorkerException.Validation(
                        field + " UNC 路径必须含服务器与共享名：" + raw,
                        new JObject { ["field"] = field });
                rootPrefix = @"\\" + parts[0] + "\\" + parts[1] + "\\";
                rest = parts.Length > 2
                    ? string.Join("\\", parts, 2, parts.Length - 2)
                    : "";
            }
            else
            {
                throw WorkerException.Validation(
                    field + " 必须是 Windows 绝对路径（例如 C:\\EPLAN_Projects\\Demo.elk）：" + raw,
                    new JObject { ["field"] = field });
            }

            var segments = new List<string>();
            foreach (var seg in rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".") continue;
                if (seg == "..")
                {
                    if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                    continue;
                }
                ValidateSegment(seg, field);
                segments.Add(seg);
            }
            if (segments.Count == 0) return rootPrefix;
            return rootPrefix + string.Join("\\", segments.ToArray());
        }

        private static void ValidateSegment(string segment, string field)
        {
            foreach (var c in segment)
            {
                if (c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*' || c == ':')
                    throw WorkerException.Validation(
                        field + " 路径段含 Windows 非法字符 '" + c + "'：" + segment,
                        new JObject { ["field"] = field, ["segment"] = segment });
            }
            if (segment.EndsWith(".", StringComparison.Ordinal)
                || segment.EndsWith(" ", StringComparison.Ordinal))
                throw WorkerException.Validation(
                    field + " 路径段不得以点或空格结尾（Windows 语义）：" + segment,
                    new JObject { ["field"] = field, ["segment"] = segment });
        }

        /// <summary>规范化路径是否位于根内（等于根也算），大小写不敏感。</summary>
        public static bool IsUnderRoot(string normalizedPath, string normalizedRoot)
        {
            if (string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                return true;
            var prefix = normalizedRoot.EndsWith("\\", StringComparison.Ordinal)
                ? normalizedRoot
                : normalizedRoot + "\\";
            return normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>确保目录存在（白名单内路径的父目录等）。</summary>
        public static void EnsureDirectory(string dir)
        {
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
        }
    }
}
