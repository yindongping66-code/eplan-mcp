# EPLAN 自动画图 MCP（eplan-mcp）v0.1.0

基于 EPLAN 官方 API（Electric P8 2022.0.3，API Extension 授权）控制 EPLAN 自动画图的
**本地 stdio MCP Server**，供本机 agent（Claude Code / Codex 等支持 MCP 的 Host）直接使用：
Host 把 Server 作为子进程拉起，Server 再拉起 Worker 调用 EPLAN 离线 API。
无网络监听、无远程服务、无常驻部署。

宏驱动画图：放符号/插宏 → 填设备标识与部件 → 生成连接 → 编号 → 检查 → 导出。

## 一键安装（Windows）

前提：已安装 **EPLAN Electric P8 2022.0.3** 且授权含 **EPLAN API Extension**。
在 PowerShell 执行一条命令（脚本开源，可先打开链接查看再执行）：

```powershell
irm https://raw.githubusercontent.com/yindongping66-code/eplan-mcp/main/install.ps1 | iex
```

脚本会：下载预编译包（Server 自包含发布，免装 .NET；不含任何 EPLAN 程序集，
运行时调用你本机的 EPLAN）→ 安装到 `%LOCALAPPDATA%\eplan-mcp` → 检测 EPLAN →
生成 MCP 配置并尽量自动注册到 Claude Code（`claude mcp add`）/ Codex
（`~/.codex/config.toml`），否则打印可粘贴的 `mcpServers` JSON。
若预编译包不可用，脚本自动改为下载源码在本机构建（需 .NET SDK，
缺失时尝试 winget 安装；Worker 引用本机 EPLAN 程序集构建）。
不需要管理员权限，可重复运行（幂等升级）。

装好后重启本地 agent，让它调用 `eplan_capabilities` 验证（应返回 `mode=real`）。
工程默认只能建/改在 `C:\EPLAN_Projects`（白名单，可改配置 `EPLAN_MCP_ALLOWED_ROOTS`）。

卸载：删除 `%LOCALAPPDATA%\eplan-mcp` 目录，并从 agent 配置删除 `eplan` 一节
（Claude Code：`claude mcp remove eplan -s user`；Codex：删 config.toml 中
`[mcp_servers.eplan]` 段）。

手动构建/配置见下「本地使用」。

> v0.1 是基础版：离线 Worker 优先，不做 GUI/Add-in 实时控制。已在真实 EPLAN Electric P8
> 2022.0.3 上验证：建工程/建页/搜插宏/放符号/设设备标识/生成连接/导出 PDF 均跑通，
> 并已用 GB 国标模板逐元件画出电机直接启动回路。已知 gap 见下。

## 架构

```
本地 agent（Claude Code / Codex / 其他 MCP Host）
   │  stdio（Host 拉起子进程）
   ▼
EplanMcp.Server（net10，ModelContextProtocol 2.5.0）
   │  策略：白名单 / 只读 / 写前备份 / 审计 / 串行队列 / Action 白名单
   │  逐行 JSON-RPC 2.0（stdin/stdout）
   ▼
EplanMcp.Worker（net48 x64，常驻子进程）
   │  EplApplication 懒 Init（只 Init 一次，Exit 只在退出时）；每次调用 LockingStep 内开工程→操作→Close
   ▼
EPLAN Electric P8 2022.0.3 官方 API（Eplan.EplApi.*u.dll，离线模式，无 GUI）
```

Worker 用常驻进程而非一任务一进程：EPLAN 官方约束是 `Exit()` 后同进程不能再 `Init()`，
常驻模式 Init 一次、退出时 Exit 一次即可避开；Worker 崩溃/超时毒化时由 Server 重启进程
（已实现自动重启与写毒化）。EPLAN Init 较慢，常驻也避免每次调用重复付这个成本。

无 EPLAN 时可用 `EplanMcp.MockWorker`（内存模拟，`EPLAN_MCP_ALLOW_MOCK=1` 才允许，
绝不静默回退；mock 结果全程标注 `mock=true`）。

## 本地使用

### 前提

- Windows x64，已安装 **EPLAN Electric P8 2022.0.3**（其他 2022.x 需自行验证），
  且授权包含 **EPLAN API Extension**（无此授权离线 API Init 会失败）。
- .NET SDK（构建 Server/MockWorker，net10）；Worker 为 .NET Framework 4.8 x64，
  构建需引用本机 EPLAN Platform Bin 的 `Eplan.EplApi.*u.dll`（只引用、不复制分发）。
- 本地 agent 支持 stdio MCP（Claude Code、Codex 等均可）。

### 构建

```powershell
# 1) Server（net10）
dotnet publish src\EplanMcp.Server -c Release -r win-x64 --self-contained -o C:\Tools\eplan-mcp

# 2) Worker（net48，引用本机 EPLAN 程序集；EPLAN_BIN_DIR 按实际安装路径改）
$env:EPLAN_BIN_DIR = "C:\Program Files\EPLAN\Platform\2022.0.3\Bin"
dotnet build src\EplanMcp.Worker -c Release
# 产物 src\EplanMcp.Worker\bin\Release\net48\EplanMcp.Worker.exe + Newtonsoft.Json.dll，
# 复制到与 Server 相同目录（C:\Tools\eplan-mcp），或在配置里用 EPLAN_MCP_WORKER 指过去。
```

没有 .NET SDK 时也可用 `scripts\build-worker-pc.ps1` 以 csc 直接编译 Worker
（需支持 C# 7.3 的 Roslyn csc，如 Visual Studio 自带；系统自带旧 csc 不行），
输出到仓库 `bin\`。首次上机可用 `scripts\run-pc-validation.ps1` 一键冒烟：
在 `C:\EPLAN_Projects` 建沙盒工程 → 建页 → 搜符号 → 放符号 → 生成连接 → 导出 PDF。

### 配置到本地 agent

通用 `mcpServers` JSON（Claude Code 放 `.mcp.json` 或用户配置；Codex 按其
`config.toml` 的 `[mcp_servers.eplan]` 等价填写 command/args/env）：

```json
{
  "mcpServers": {
    "eplan": {
      "command": "C:\\Tools\\eplan-mcp\\EplanMcp.Server.exe",
      "args": [],
      "env": {
        "EPLAN_MCP_WORKER": "C:\\Tools\\eplan-mcp\\EplanMcp.Worker.exe",
        "EPLAN_MCP_ALLOWED_ROOTS": "C:\\EPLAN_Projects",
        "EPLAN_MCP_MACRO_DIRS": "C:\\Users\\Public\\EPLAN\\Data\\宏",
        "EPLAN_MCP_ALLOW_MOCK": "0",
        "EPLAN_MCP_READ_ONLY": "0",
        "EPLAN_MCP_TIMEOUT_SEC": "600",
        "EPLAN_MCP_AUDIT_LOG": "C:\\Tools\\eplan-mcp\\logs\\audit.log"
      }
    }
  }
}
```

完整示例（含 mock 联调配置）见 [config/mcp-config.example.json](config/mcp-config.example.json)。
`EPLAN_MCP_WORKER` 不设时 Server 在自身同目录找 `EplanMcp.Worker.exe`。
配好后先让 agent 调 `eplan_capabilities` 确认 `mode=real`、版本与白名单，再开始画图。

## 工具（24 个，命名 eplan_*）

风险：R0 只读；R1 可逆写（写前自动备份工程目录）；R2 结构写（同样备份）。

| 工具 | 风险 | 说明 | 状态 |
|---|---|---|---|
| eplan_capabilities | R0 | 版本/授权/程序集探测、Init 状态 | ✅ 授权模块清单无官方 API，标 gap；Init 成功即证明 API 授权可用 |
| eplan_project_create | R1 | 用模板（.zw9/.ept/.zw1）新建工程；无模板自动搜公共数据目录 | ✅ |
| eplan_project_open_info | R0 | 打开工程读基本信息 | ✅ |
| eplan_project_list_pages | R0 | 列页（分页） | ✅ |
| eplan_page_create | R1 | 建页，解析 `=A+B/1` 结构标识 | ✅ 仅 Circuit 原理图页，其余类型 NOT_IMPLEMENTED |
| eplan_macro_search | R0 | 扫描白名单/宏目录下 .ema/.emp | ✅ 文件系统扫描（无官方枚举 API） |
| eplan_macro_insert_window | R1 | 插窗口宏到指定页坐标 | ✅ 坐标为相对（MoveKind.Relative），warnings 注明 |
| eplan_macro_insert_page | R1 | 插页宏 | ✅ 覆盖语义 bool 未查证，warnings 注明 |
| eplan_placeholder_set | R1 | 占位符值集/变量赋值 | ⚠️ valueSet 反射 ApplyRecord；变量赋值找不到明确方法则 NOT_IMPLEMENTED |
| eplan_symbol_search | R0 | 枚举工程符号库符号 / 扫 .slk | ✅ 带 project_path 时枚举库内符号 |
| eplan_function_place | R1 | 按符号名放置功能、设设备标识 | ✅ |
| eplan_function_set_properties | R1 | 反射设功能属性，逐项报告 | ✅ |
| eplan_part_assign | R1 | 给功能分配部件号 | ✅ |
| eplan_terminal_create | R1 | 建端子排+端子 | ✅ 无符号名时按关键词枚举选符号并注明 |
| eplan_plc_box_create | R1 | 建 PLC 盒（EPLAN 类名 PLC） | ✅ 同上 |
| eplan_cable_create | R1 | 建电缆定义 | ✅ 同上 |
| eplan_connection_generate | R1 | 生成/重建连接 | ✅ |
| eplan_renumber | R2 | 设备/页/端子编号 | ⚠️ devices 反射调用；pages 签名确认后才调；terminals NOT_IMPLEMENTED |
| eplan_check_run | R0 | 检查运行 | ⚠️ 执行检查，消息清单未回读（API 未查证） |
| eplan_report_update | R1 | 更新/生成报表 | ✅ |
| eplan_export_pdf | R1 | 导出工程 PDF，校验输出文件 | ✅ |
| eplan_export_bom | R1 | 导出部件清单 | ⚠️ PartsService 反射试→Action fallback→不行 NOT_IMPLEMENTED |
| eplan_action_execute | R2 | 执行白名单 Action | ✅ 白名单+注入防护 |
| eplan_connection_line_place | R1 | 画连接线折线（图形线） | ⚠️ 图形线不生成逻辑连接；真逻辑分支需连接符号放置（待实现，SPECIAL 库 T 节点/转角） |

实现不了或 API 未查证的路径一律返回结构化 `NOT_IMPLEMENTED` 错误或 warnings 说明，
不假装成功。未查证签名清单见 [docs/API签名查证摘要.md](docs/API签名查证摘要.md)（16 项，含官方文档 URL）。

### 已知 gap（真机验证后）

- **连接符号逻辑连接**：图形线（Graphics.Line）换图层也不生成逻辑连接；并联支路等
  真逻辑分支需放置 SPECIAL 库连接符号（T 节点/转角），现有 function_place 放这类符号
  报 S063085，连接符号放置路径待实现。
- **设备标识显示**：标识已可写入并回读（FunctionBase.Name），但 PDF 上文字不显示
  （只有交叉引用），属性放置显示开关待修。
- **部件库**：依赖用户自有部件库；无自建库时部件分配只能用示例库或占位。
- 占位符变量赋值、端子编号、check_run 消息回读、export_bom、授权模块枚举仍为部分实现。

## 安全边界

- **工程目录白名单**：默认 `C:\EPLAN_Projects`（`EPLAN_MCP_ALLOWED_ROOTS` 分号分隔可改）。
  工程/宏/模板/输出路径规范化后必须在白名单内，`..` 穿越与大小写绕过均拒绝；
  Server 与 Worker 两侧各校验一遍。例外：宏另允许 `EPLAN_MCP_MACRO_DIRS`
  （默认 EPLAN 自带宏目录），模板另允许 EPLAN 公共数据目录（只读）。
- **写前自动备份**：带 project_path 的写工具转发前把工程目录复制到 `<工程>.backup-<时间戳>`，
  备份失败中止操作（`BACKUP_FAILED`），不转发。project_create 与只读工具不备份。
- **删除硬拒绝**：本版无删除工具；Action 白名单只放行 export/print/check/renumber/
  generateconnections/updatereports/compressproject/backupproject 前缀，其余 `POLICY_DENIED`。
- **不暴露任意脚本执行**：没有 script/eval 工具；Action 参数键值做注入校验。
- **只读模式**：`EPLAN_MCP_READ_ONLY=1` 拒绝全部写工具。
- **审计日志**：每次调用一行 JSON（时间/工具/风险/结果/耗时），不记参数内容。
- **串行执行**：同一时间一个在途调用，有界队列；发送后超时写操作标 outcomeUnknown 并毒化后续写。

主要环境变量：`EPLAN_MCP_WORKER`（Worker 路径）、`EPLAN_MCP_ALLOW_MOCK`、`EPLAN_MCP_READ_ONLY`、
`EPLAN_MCP_ALLOWED_ROOTS`、`EPLAN_MCP_MACRO_DIRS`、`EPLAN_MCP_TIMEOUT_SEC`（默认 600）、
`EPLAN_MCP_MAX_QUEUE`（默认 8）、`EPLAN_MCP_AUDIT_LOG`；Worker 侧 `EPLAN_BIN_DIR`
（Platform Bin 覆盖，非默认安装路径时设置）。

## 构建与验证（开发）

- Server / MockWorker（net10）：`dotnet build src/EplanMcp.Server -c Release`；
  冒烟 `python3 tests/smoke-server-mock.py`（stdio + MockWorker：tools/list、
  capabilities、备份落盘、白名单/穿越拒绝、审计日志），历史日志见
  [tests/smoke-server-mock.log](tests/smoke-server-mock.log)。
- Worker（net48）：引用本机 EPLAN 程序集构建（见上「本地使用」）；无 EPLAN 的机器
  上构建会因缺引用失败，属预期。

## 目录

```
src/EplanMcp.Server/    MCP Server（net10，stdio）
src/EplanMcp.Worker/    真实 Worker（net48，EPLAN 离线 API）
mock/EplanMcp.MockWorker/ 模拟 Worker（net10，无 EPLAN 联调）
scripts/                Worker 编译/冒烟/一键验证脚本
config/                 本地 agent MCP 配置示例
docs/                   API 签名查证摘要
tests/                  Server+Mock 冒烟脚本与日志
```
