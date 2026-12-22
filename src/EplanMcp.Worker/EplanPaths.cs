using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Newtonsoft.Json.Linq;

namespace EplanMcp.Worker
{
    /// <summary>
    /// EPLAN 安装路径探测（纯文件系统，不引用 EPLAN 类型，
    /// 保证 EPLAN 程序集缺失时 handshake/capabilities 仍可工作）。
    ///
    /// - Platform Bin：API 程序集（Eplan.EplApi.*u.dll）所在目录，
    ///   非托管依赖要求从这里加载。环境变量 EPLAN_BIN_DIR 可覆盖。
    /// - 变体 Bin：含 w3u.exe 的产品目录（如 Electric P8），
    ///   EplApplication.EplanBinFolder 必须指向它且在 Init 前设置。
    ///   环境变量 EPLAN_VARIANT_BIN_DIR 可覆盖。
    /// 默认版本 2022.0.3（用户 PC 实机版本）；探测时也扫描其它版本目录。
    /// </summary>
    public static class EplanPaths
    {
        public const string DefaultVersion = "2022.0.3";
        public const string DefaultPlatformBin = @"C:\Program Files\EPLAN\Platform\2022.0.3\Bin";
        public const string DefaultVariantBin = @"C:\Program Files\EPLAN\Electric P8\2022.0.3\Bin";

        public static readonly string[] ApiAssemblyFiles =
        {
            "Eplan.EplApi.Systemu.dll",
            "Eplan.EplApi.AFu.dll",
            "Eplan.EplApi.Baseu.dll",
            "Eplan.EplApi.DataModelu.dll",
            "Eplan.EplApi.HEServicesu.dll",
            "Eplan.EplApi.EServicesu.dll",
            "Eplan.EplApi.MasterDatau.dll",
            "Eplan.EplApi.Starteru.dll"
        };

        /// <summary>程序集解析搜索目录（按优先级）。</summary>
        public static List<string> AssemblySearchDirs()
        {
            var dirs = new List<string>();
            AddIfNew(dirs, Environment.GetEnvironmentVariable("EPLAN_BIN_DIR"));
            AddIfNew(dirs, DefaultPlatformBin);
            AddIfNew(dirs, Environment.GetEnvironmentVariable("EPLAN_VARIANT_BIN_DIR"));
            AddIfNew(dirs, DefaultVariantBin);
            // 扫描其它版本 Platform Bin（版本目录降序，取较新的在前）。
            foreach (var d in ScanVersionBins(@"C:\Program Files\EPLAN\Platform"))
                AddIfNew(dirs, d);
            AddIfNew(dirs, AppDomain.CurrentDomain.BaseDirectory);
            return dirs;
        }

        private static void AddIfNew(List<string> dirs, string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            dir = dir.Trim().TrimEnd('\\', '/');
            foreach (var d in dirs)
                if (string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)) return;
            dirs.Add(dir);
        }

        private static List<string> ScanVersionBins(string parent)
        {
            var result = new List<string>();
            try
            {
                if (!Directory.Exists(parent)) return result;
                var versions = new List<string>(Directory.GetDirectories(parent));
                versions.Sort(StringComparer.OrdinalIgnoreCase);
                versions.Reverse();
                foreach (var v in versions)
                {
                    var bin = Path.Combine(v, "Bin");
                    if (Directory.Exists(bin)) result.Add(bin);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[eplan-mcp-worker] scan bins failed: " + ex.Message);
            }
            return result;
        }

        /// <summary>Platform Bin：优先环境变量，其次默认路径，其次扫描到的第一个含 API DLL 的。</summary>
        public static string ResolvePlatformBin()
        {
            var env = Environment.GetEnvironmentVariable("EPLAN_BIN_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim().TrimEnd('\\', '/');
            if (Directory.Exists(DefaultPlatformBin)) return DefaultPlatformBin;
            foreach (var d in ScanVersionBins(@"C:\Program Files\EPLAN\Platform"))
            {
                if (File.Exists(Path.Combine(d, "Eplan.EplApi.DataModelu.dll"))) return d;
            }
            return DefaultPlatformBin;
        }

        /// <summary>变体 Bin（含 w3u.exe）：优先环境变量，其次默认，其次扫描 EPLAN 下各产品目录。</summary>
        public static string ResolveVariantBin()
        {
            var env = Environment.GetEnvironmentVariable("EPLAN_VARIANT_BIN_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim().TrimEnd('\\', '/');
            if (File.Exists(Path.Combine(DefaultVariantBin, "w3u.exe"))) return DefaultVariantBin;
            try
            {
                var root = @"C:\Program Files\EPLAN";
                if (Directory.Exists(root))
                {
                    foreach (var product in Directory.GetDirectories(root))
                    {
                        foreach (var bin in ScanVersionBins(product))
                        {
                            if (File.Exists(Path.Combine(bin, "w3u.exe"))) return bin;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[eplan-mcp-worker] scan variant bin failed: " + ex.Message);
            }
            return DefaultVariantBin;
        }

        public static string FileVersionOf(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var v = FileVersionInfo.GetVersionInfo(path).FileVersion;
                return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>capabilities 用的安装探测报告（不触发 EPLAN Init）。</summary>
        public static JObject ProbeInstall()
        {
            var platformBin = ResolvePlatformBin();
            var variantBin = ResolveVariantBin();
            var dlls = new JArray();
            var missing = new JArray();
            foreach (var file in ApiAssemblyFiles)
            {
                var full = Path.Combine(platformBin, file);
                var exists = File.Exists(full);
                var item = new JObject
                {
                    ["file"] = file,
                    ["path"] = full,
                    ["exists"] = exists
                };
                if (exists)
                {
                    item["fileVersion"] = FileVersionOf(full);
                    try { item["sizeBytes"] = new FileInfo(full).Length; }
                    catch { /* 大小拿不到不影响报告 */ }
                }
                else
                {
                    missing.Add(file);
                }
                dlls.Add(item);
            }
            var searchDirs = new JArray();
            foreach (var d in AssemblySearchDirs()) searchDirs.Add(d);
            return new JObject
            {
                ["platformBin"] = platformBin,
                ["platformBinExists"] = Directory.Exists(platformBin),
                ["variantBin"] = variantBin,
                ["variantBinExists"] = Directory.Exists(variantBin),
                ["variantExeExists"] = File.Exists(Path.Combine(variantBin, "w3u.exe")),
                ["assemblySearchDirs"] = searchDirs,
                ["apiAssemblies"] = dlls,
                ["missingAssemblies"] = missing,
                ["apiAssembliesComplete"] = missing.Count == 0
            };
        }

        /// <summary>handshake 用的版本字符串：DataModel DLL 文件版本（未 Init 时的近似）。</summary>
        public static string DllVersionHint()
        {
            return FileVersionOf(Path.Combine(ResolvePlatformBin(), "Eplan.EplApi.DataModelu.dll"));
        }
    }
}
