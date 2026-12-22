using System;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EplanMcp.Worker
{
    /// <summary>
    /// EPLAN MCP v0.1 真实 Worker 入口。
    ///
    /// 内部协议：逐行 JSON-RPC 2.0 over stdin/stdout（UTF-8 无 BOM）。
    /// - handshake → {protocolVersion, mode:"real", mock:false, product,
    ///   version, eplanVersion, tools, policy}
    /// - 业务方法见 WorkerHost.MethodNames，params 为 JSON 对象；
    ///   错误 error.data = {code,message,retryable,outcomeUnknown,details}
    /// - shutdown → 优雅退出（EPLAN Exit 只调用一次）；EOF 同样退出。
    /// stdout 只走协议，日志一律 stderr。
    ///
    /// 本文件不引用任何 EPLAN 类型：启动时注册 AssemblyResolve，
    /// EPLAN 程序集在首次业务调用 JIT 时才按需加载，
    /// 加载失败也只影响该次调用，不影响 handshake。
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            RegisterAssemblyResolver();

            Policy policy;
            try
            {
                policy = Policy.FromEnvironment();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[eplan-mcp-worker] policy init failed: " + ex.Message);
                return 2;
            }
            var host = new WorkerHost(policy);
            Console.Error.WriteLine("[eplan-mcp-worker] started, readOnly=" + policy.ReadOnly
                + ", allowedRoots=" + string.Join(";", policy.AllowedRoots.ToArray()));

            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            try
            {
                string line;
                while ((line = stdin.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var shouldExit = HandleLine(host, line, stdout);
                    if (shouldExit) break;
                }
            }
            finally
            {
                // shutdown 或 EOF：Exit EPLAN（只一次，EplanSession 内部保证）。
                host.Shutdown();
                Console.Error.WriteLine("[eplan-mcp-worker] exiting.");
            }
            return 0;
        }

        /// <summary>处理一行请求；返回 true 表示应退出进程。</summary>
        private static bool HandleLine(WorkerHost host, string line, StreamWriter stdout)
        {
            JObject request;
            try
            {
                request = JObject.Parse(line);
            }
            catch (Exception ex)
            {
                WriteError(stdout, null,
                    new WorkerException("VALIDATION_ERROR",
                        "请求不是合法 JSON：" + ex.Message));
                return false;
            }

            var id = request["id"];
            var method = request["method"] != null
                ? request["method"].ToString()
                : null;
            if (string.IsNullOrWhiteSpace(method))
            {
                WriteError(stdout, id,
                    WorkerException.Validation("method 不能为空。"));
                return false;
            }
            method = method.Trim();

            try
            {
                if (method == "handshake")
                {
                    WriteResult(stdout, id, host.Handshake());
                    return false;
                }
                if (method == "shutdown")
                {
                    WriteResult(stdout, id, new JObject
                    {
                        ["ok"] = true,
                        ["message"] = "shutting down"
                    });
                    return true;
                }
                var paramsObj = request["params"] as JObject ?? new JObject();
                var result = host.Dispatch(method, paramsObj);
                WriteResult(stdout, id, result);
                return false;
            }
            catch (WorkerException ex)
            {
                Console.Error.WriteLine("[eplan-mcp-worker] " + method
                    + " failed [" + ex.Code + "]: " + ex.Message);
                WriteError(stdout, id, ex);
                return false;
            }
            catch (Exception ex)
            {
                // 程序集加载失败等也结构化返回，不崩进程。
                var wrapped = WorkerException.Wrap(ex, method, outcomeUnknown: true);
                Console.Error.WriteLine("[eplan-mcp-worker] " + method
                    + " unexpected failure: " + ex);
                WriteError(stdout, id, wrapped);
                return false;
            }
        }

        private static void WriteResult(StreamWriter stdout, JToken id, JObject result)
        {
            var response = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id == null ? null : id.DeepClone(),
                ["result"] = result
            };
            stdout.WriteLine(response.ToString(Formatting.None));
        }

        private static void WriteError(StreamWriter stdout, JToken id, WorkerException ex)
        {
            var response = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id == null ? null : id.DeepClone(),
                ["error"] = new JObject
                {
                    ["code"] = -32000,
                    ["message"] = ex.Message,
                    ["data"] = ex.ToDataJson()
                }
            };
            stdout.WriteLine(response.ToString(Formatting.None));
        }

        /// <summary>
        /// 从 EPLAN_BIN_DIR / Platform Bin / 变体 Bin 加载 Eplan.* 程序集。
        /// API 程序集必须从 Platform\&lt;版本&gt;\Bin 加载（非托管依赖），
        /// 故 Platform 目录排在变体目录之前（见 EplanPaths.AssemblySearchDirs）。
        /// </summary>
        private static void RegisterAssemblyResolver()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            {
                try
                {
                    var simpleName = new AssemblyName(e.Name).Name;
                    if (!simpleName.StartsWith("Eplan.", StringComparison.OrdinalIgnoreCase))
                        return null;
                    foreach (var dir in EplanPaths.AssemblySearchDirs())
                    {
                        var candidate = Path.Combine(dir, simpleName + ".dll");
                        if (File.Exists(candidate))
                        {
                            Console.Error.WriteLine(
                                "[eplan-mcp-worker] resolving " + simpleName
                                + " from " + candidate);
                            return Assembly.LoadFrom(candidate);
                        }
                    }
                    Console.Error.WriteLine(
                        "[eplan-mcp-worker] assembly not found: " + simpleName);
                    return null;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(
                        "[eplan-mcp-worker] AssemblyResolve failed: " + ex.Message);
                    return null;
                }
            };
        }
    }
}
