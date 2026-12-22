using System;
using Newtonsoft.Json.Linq;
// EPLAN 类型只在本文件及 Handlers.* / EplanHelpers 中出现，
// 且只出现在方法体内（字段一律 object），保证 Program/WorkerHost
// 的 handshake 路径不会因 JIT 触发 EPLAN 程序集加载失败而崩溃。
using Eplan.EplApi.System;
using Eplan.EplApi.DataModel;

namespace EplanMcp.Worker
{
    /// <summary>
    /// EPLAN 离线会话：常驻 Worker 内 EplApplication 懒初始化。
    ///
    /// - 首次需要 EPLAN 的调用才 Init；Init 失败记录原因并返回结构化
    ///   错误，不崩进程（capabilities 可报告失败原因）。
    /// - Exit 只在 shutdown/EOF 时调用一次；Exit 后同进程不能再 Init
    ///   （官方约束），故 _exited 后一切 EPLAN 调用直接报错。
    /// - 每次业务调用在 LockingStep 内打开工程 → 操作 → Close 工程。
    ///   工程是数据库式存储，改即落盘，没有 Save()。
    /// - 单线程使用（主线程 STA），不做并发。
    /// </summary>
    public sealed class EplanSession
    {
        private object _app;               // EplApplication（object 避免类型加载提前触发）
        private bool _initAttempted;
        private bool _initialized;
        private bool _exited;
        private string _initError;
        private string _initErrorType;

        public bool Initialized { get { return _initialized; } }
        public bool InitAttempted { get { return _initAttempted; } }
        public bool Exited { get { return _exited; } }
        public string InitError { get { return _initError; } }

        /// <summary>
        /// 确保 EPLAN 已 Init。失败抛 EPLAN_UNAVAILABLE（结构化，不崩进程）。
        /// 已失败过则直接复报同一原因，不重复 Init（避免反复弹授权/耗时）。
        /// </summary>
        public void EnsureInit()
        {
            if (_initialized) return;
            if (_exited)
                throw WorkerException.EplanUnavailable(
                    "EPLAN 已 Exit，同一进程不能再次 Init；请重启 Worker。");
            if (_initAttempted)
                throw WorkerException.EplanUnavailable(
                    "EPLAN Init 此前已失败：" + _initError,
                    new JObject
                    {
                        ["initError"] = _initError,
                        ["exceptionType"] = _initErrorType
                    });
            _initAttempted = true;
            try
            {
                InitCore();
                _initialized = true;
                Console.Error.WriteLine("[eplan-mcp-worker] EPLAN Init ok, variantBin="
                    + EplanPaths.ResolveVariantBin());
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is System.Reflection.TargetInvocationException && inner.InnerException != null)
                    inner = inner.InnerException;
                _initError = inner.Message;
                _initErrorType = inner.GetType().FullName;
                Console.Error.WriteLine("[eplan-mcp-worker] EPLAN Init failed: "
                    + _initErrorType + ": " + _initError);
                throw WorkerException.EplanUnavailable(
                    "EPLAN Init 失败：" + _initError,
                    new JObject
                    {
                        ["initError"] = _initError,
                        ["exceptionType"] = _initErrorType,
                        ["variantBin"] = EplanPaths.ResolveVariantBin(),
                        ["platformBin"] = EplanPaths.ResolvePlatformBin()
                    });
            }
        }

        // 独立方法：JIT 时才解析 EplApplication 类型。
        private void InitCore()
        {
            var app = new EplApplication();
            // EplanBinFolder 必须在 Init 前设置，指向含 w3u.exe 的变体 Bin。
            app.EplanBinFolder = EplanPaths.ResolveVariantBin();
            // 三参版：(strApplicationModifier, bAllowCallingLicenseDialog,
            // bAllowCallingLoginDialog)。禁止弹窗，授权问题以异常形式返回。
            // 返回值官方文档未查证，按 void 调用。
            app.Init("", false, false);
            _app = app;
        }

        /// <summary>优雅退出：只调用一次 Exit。未 Init 过则什么都不做。</summary>
        public void Shutdown()
        {
            if (_exited) return;
            _exited = true;
            if (!_initialized || _app == null) return;
            try
            {
                ExitCore();
                Console.Error.WriteLine("[eplan-mcp-worker] EPLAN Exit done.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[eplan-mcp-worker] EPLAN Exit failed: " + ex.Message);
            }
            finally
            {
                _initialized = false;
                _app = null;
            }
        }

        private void ExitCore()
        {
            ((EplApplication)_app).Exit();
        }

        /// <summary>
        /// Init 后的应用信息（Variant/License/Version/InOfflineMode）。
        /// Version 类型未查证，用反射读并转字符串；未 Init 返回 null。
        /// </summary>
        public JObject AppInfoJson()
        {
            if (!_initialized || _app == null) return null;
            try
            {
                return AppInfoCore();
            }
            catch (Exception ex)
            {
                return new JObject { ["appInfoError"] = ex.Message };
            }
        }

        private JObject AppInfoCore()
        {
            var app = (EplApplication)_app;
            var info = new JObject();
            info["variant"] = SafeString(() => app.Variant);
            info["license"] = SafeString(() => app.License);
            info["eplanBinFolder"] = SafeString(() => app.EplanBinFolder);
            try { info["inOfflineMode"] = EplApplication.InOfflineMode; }
            catch (Exception ex) { info["inOfflineModeError"] = ex.Message; }
            // Version 类型未查证：反射读。
            var versionProp = ReflectUtil.FindProperty(
                app.GetType(), "Version", indexed: false);
            if (versionProp != null)
            {
                try
                {
                    var v = versionProp.GetValue(app, null);
                    info["version"] = v == null ? null : v.ToString();
                }
                catch (Exception ex) { info["versionError"] = ex.Message; }
            }
            else
            {
                info["version"] = null;
                info["versionNote"] = "EplApplication.Version 属性反射未找到（未查证项）。";
            }
            return info;
        }

        private static string SafeString(Func<string> getter)
        {
            try { return getter(); }
            catch (Exception ex) { return "(读取失败: " + ex.Message + ")"; }
        }

        public string VersionIfInitialized()
        {
            var info = AppInfoJson();
            if (info == null) return null;
            var v = info["version"];
            return v == null || v.Type == JTokenType.Null ? null : v.ToString();
        }

        // ---------- 工程打开/关闭模板 ----------

        /// <summary>
        /// 在 LockingStep 内打开工程执行操作，结束后 Close。
        /// projectLinkPath 为 .elk 链接文件全路径。
        /// 操作抛错时 outcomeUnknown=true（工程可能已部分落盘）。
        /// </summary>
        public JObject WithProject(string projectLinkPath, Func<Project, JObject> body, string context)
        {
            EnsureInit();
            return WithProjectCore(projectLinkPath, body, context);
        }

        private JObject WithProjectCore(string projectLinkPath, Func<Project, JObject> body, string context)
        {
            using (new LockingStep())
            {
                var pm = new ProjectManager();
                Project project = null;
                try
                {
                    // OpenMode 枚举命名空间未查证，只用单参 OpenProject。
                    project = pm.OpenProject(projectLinkPath);
                    if (project == null)
                        throw WorkerException.NotFound(
                            "打开工程返回 null：" + projectLinkPath,
                            new JObject { ["projectPath"] = projectLinkPath });
                    return body(project);
                }
                catch (WorkerException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw WorkerException.Wrap(ex, context, outcomeUnknown: true);
                }
                finally
                {
                    if (project != null)
                    {
                        try { project.Close(); }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine(
                                "[eplan-mcp-worker] project Close failed: " + ex.Message);
                        }
                    }
                }
            }
        }

        /// <summary>在 LockingStep 内执行任意 EPLAN 操作（建工程、Action 等）。</summary>
        public JObject WithLockingStep(Func<JObject> body, string context)
        {
            EnsureInit();
            return WithLockingStepCore(body, context);
        }

        private JObject WithLockingStepCore(Func<JObject> body, string context)
        {
            using (new LockingStep())
            {
                try
                {
                    return body();
                }
                catch (WorkerException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw WorkerException.Wrap(ex, context, outcomeUnknown: true);
                }
            }
        }
    }
}
