using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using EplanMcp.Server;

// 传输模式：默认 stdio（本地 MCP Host 拉起子进程）；--http 或 EPLAN_MCP_TRANSPORT=http
// 进入 Streamable HTTP 远程模式（只绑定 127.0.0.1:8766 + Bearer 鉴权，见 HttpTransport.cs）。
var httpOptions = HttpTransportOptions.TryParse(args, out var parseError);
if (parseError is not null)
{
    Console.Error.WriteLine("[eplan-mcp] 启动配置错误：" + parseError);
    return 2;
}

static void ConfigureMcp(McpServerOptions options)
{
    options.ServerInfo = new Implementation
    {
        Name = EplanContract.ServerName,
        Title = "EPLAN MCP",
        Version = EplanContract.ProductVersion,
        Description =
            "EPLAN Electric P8 2022 MCP 网关（v0.1.0）：工程/页/宏/占位符/符号功能/端子/PLC盒/电缆/" +
            "连接生成/重编号/检查/报表/PDF与BOM导出/白名单Action。" +
            "路径白名单、只读模式、写前自动备份、删除硬拒绝；mock 全程标注，绝不静默回退。"
    };
    options.ServerInstructions =
        "先调用 eplan_capabilities 确认 mode（real/mock）与策略；mock 结果只是模拟。" +
        "写操作分级 R0 只读 / R1 可逆写 / R2 结构写；带 project_path 的写工具转发前自动备份工程目录，" +
        "备份路径在信封 backupPath。删除类操作一律硬拒绝。Action 只允许白名单只读/生成类。" +
        "工具返回 JSON 信封，先看 ok/mode/mock/risk/warnings/backupPath，ok=false 时读 error 与 outcomeUnknown。";
}

static void AddEplanServices(IServiceCollection services, bool remoteMode)
{
    // 工厂注册让容器负责 Dispose（关闭 Worker 子进程）。
    services.AddSingleton(_ => new WorkerClient(remoteMode));
    services.AddSingleton<EplanTools>();
}

if (httpOptions is null)
{
    var builder = Host.CreateApplicationBuilder(args);

    // stdio 传输下 stdout 只能走 MCP 协议，所有日志强制到 stderr
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

    AddEplanServices(builder.Services, remoteMode: false);
    builder.Services
        .AddMcpServer(ConfigureMcp)
        .WithStdioServerTransport()
        .WithToolsFromAssembly();

    await builder.Build().RunAsync();
    return 0;
}
else
{
    // 不把 --http 等参数传给 WebApplication 的配置系统。
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions());
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    // 只绑定回环：对外暴露靠 tailscale serve 转发，本进程永不监听局域网/公网。
    builder.WebHost.UseUrls($"http://127.0.0.1:{httpOptions.Port}");

    AddEplanServices(builder.Services, remoteMode: true);
    builder.Services
        .AddMcpServer(ConfigureMcp)
        .WithHttpTransport(options => options.Stateless = true)
        .WithToolsFromAssembly();

    var app = builder.Build();
    app.UseEplanHttpSecurity(httpOptions, new AuditLog(httpOptions.AuditLogPath));
    app.MapGet("/healthz", () => Results.Json(new
    {
        ok = true,
        version = EplanContract.ProductVersion,
        transport = "http"
    }));
    app.MapMcp("/mcp");

    Console.Error.WriteLine(
        $"[eplan-mcp] HTTP 模式监听 http://127.0.0.1:{httpOptions.Port}/mcp（Bearer 鉴权，只绑定回环）");
    await app.RunAsync();
    return 0;
}
