using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using EplanMcp.Server;

// 本地 stdio MCP Server：由本机 MCP Host（Claude Code / Codex 等本地 agent）
// 作为子进程拉起，stdin/stdout 走 MCP 协议。无网络监听、无远程模式。
var builder = Host.CreateApplicationBuilder(args);

// stdio 传输下 stdout 只能走 MCP 协议，所有日志强制到 stderr
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

// 工厂注册让容器负责 Dispose（关闭 Worker 子进程）。
builder.Services.AddSingleton(_ => new WorkerClient());
builder.Services.AddSingleton<EplanTools>();
builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = EplanContract.ServerName,
            Title = "EPLAN MCP",
            Version = EplanContract.ProductVersion,
            Description =
                "EPLAN Electric P8 2022 MCP 网关（v0.5.0）：工程/页/宏/占位符/符号功能/端子/PLC盒/电缆/" +
                "连接生成/重编号/检查/报表/PDF与BOM导出/白名单Action。" +
                "路径白名单、只读模式、写前自动备份、删除硬拒绝；mock 全程标注，绝不静默回退。"
        };
        options.ServerInstructions =
            "先调用 eplan_capabilities 确认 mode（real/mock）与策略；mock 结果只是模拟。" +
            "写操作分级 R0 只读 / R1 可逆写 / R2 结构写；带 project_path 的写工具转发前自动备份工程目录，" +
            "备份路径在信封 backupPath。删除类操作一律硬拒绝。Action 只允许白名单只读/生成类。" +
            "工具返回 JSON 信封，先看 ok/mode/mock/risk/warnings/backupPath，ok=false 时读 error 与 outcomeUnknown。";
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();
return 0;
