# EPLAN 自动画图 MCP（eplan-mcp）v0.7.0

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

> v0.7.0（43 工具）：新增 PLC IO 模板 eplan_circuit_plc_io
> （PLCC 盒+PLCCPP 连接点）与 24V 开关电源模板 eplan_circuit_power
> （DC 盒+DCP 端子 L/N/PE 入、+24V/0V/PE2 出），2026-12-23 真机
> 沙盒验证：两模板 drawing_validate/check_run 均 0 error（warning
> 仅部件未绑定）、PDF 整页目检通过。六模板（起保停/正反转/星三角/
> 变频器/PLC IO/电源）全部真机验证。
> v0.6.0（41 工具）：新增变频器 VFD 模板 eplan_circuit_vfd 与
> eplan_function_move 跨页移动（target_page），2026-12-23 真机沙盒验证：
> VFD 页 drawing_validate/check_run 0 error（warning 仅部件未绑定），
> DC 设备盒包围 R/S/T/U/V/W/COM 端子、DI1/COM 连通、R-U 不直通、
> 标识干净、PDF 整页目检通过；跨页移出/移回回读页名/坐标/引脚连接正确。
> v0.5.1（40 工具）：部件沙盒库闭环真机验证（2026-12-23）：
> part_create 传 database_path 时库不存在自动 CreateDatabase 建库，
> part_import/part_assign/模板绑定传沙盒库时临时切换选中库、事后恢复
> （导入不再误写示例库），part_search 单条句柄失效只跳过该条。
> 实测：沙盒库自动建库建 3 件测试部件、parts_json+parts_database_path
> 绑定 bound 3/7、BOM 出数据、XML 导入沙盒库 3→4 件且示例库 646 件
> 未变、选中库恢复 ESS_part001。
> v0.5.0（40 工具）：新增部件库三工具 part_search/part_create/part_import
> 与模板 parts_json 可选自动绑定。2026-12-23 真机验证部件绑定闭环：
> part_search 在示例库（646 个部件）搜到真实部件号，起保停模板
> parts_json 自动绑定 QF1/KM1/M1 三件 verified=true（KM1 绑主功能线圈），
> validate partBinding bound 3/7，BOM 与部件汇总报表有真实数据行。
> part_create/part_import 已于 v0.5.1 真机验证（见上）；示例部件功能模板
> 与图上功能数不匹配时 check_run 仍报 error，需真实部件库解决
> （见 docs/部件库与示例部件表.md）。
> v0.4.0（37 工具）：v0.3.0 全部功能（起保停/正反转/星三角模板）+
> 受控删页/删功能、功能移动、页改名、线号编号、报表闭环与 Worker 重启，
> 2026-12-23 全部真机沙盒验证。报表 generate 默认自动生成目录
> （F06）+ 部件汇总（F02）页：系统 form 入工程主数据池后 CreateReport
> 直接建页，已有同类报表页时原地 Update、不重复建页；目录页真机目检有
> 真实内容，部件未绑定时部件汇总为空。离线 Worker 优先，不做 GUI/Add-in
> 实时控制。已在真实 EPLAN Electric P8 2022.0.3 上验证：建工程/建页/
> 搜插宏/放符号/设设备标识/生成连接/编号/检查/报表/导出 PDF/BOM 均跑通；
> 三个电路模板 drawing_validate/check_run 0 error、PDF 整页目检通过。
> 已知 gap 见下。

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

## 工具（43 个，命名 eplan_*）

风险：R0 只读；R1 可逆写（写前自动备份工程目录）；R2 结构写（同样备份）。

| 工具 | 风险 | 说明 | 状态 |
|---|---|---|---|
| eplan_capabilities | R0 | 版本/授权/程序集探测、Init 状态 | ✅ licenseModules 经 License.GetLicenseModules 枚举 |
| eplan_project_create | R1 | 用模板（.zw9/.ept/.zw1）新建工程；无模板自动搜公共数据目录 | ✅ |
| eplan_project_open_info | R0 | 打开工程读基本信息 | ✅ |
| eplan_project_list_pages | R0 | 列页（分页） | ✅ |
| eplan_page_create | R1 | 建页，解析 `=A+B/1` 结构标识 | ✅ circuit/title/contents/terminal/panel/overview/graphic（非 Circuit 未真机验证，warnings 注明） |
| eplan_macro_search | R0 | 扫描白名单/宏目录下 .ema/.emp | ✅ 文件系统扫描（无官方枚举 API） |
| eplan_macro_insert_window | R1 | 插窗口宏到指定页坐标 | ✅ coordinate_mode relative/absolute，返回新增功能标识回读 |
| eplan_macro_insert_page | R1 | 插页宏 | ✅ 覆盖语义 bool 未查证，warnings 注明 |
| eplan_placeholder_set | R1 | 占位符值集/变量赋值 | ✅ PlaceHolder.SetValue(record,var)+ApplyRecord 强类型 |
| eplan_symbol_search | R0 | 枚举工程符号库符号 / 扫 .slk | ✅ 带 project_path 时枚举库内符号 |
| eplan_function_place | R1 | 按符号名放置功能、设设备标识 | ✅ |
| eplan_function_set_properties | R1 | 反射设功能属性，逐项报告；特殊键 device_tag/visible_name/ensure_display/contact_image | ✅ 标识显示干净化（-QF1 非 +-QF1）；contact_image=none 防页底堆叠 |
| eplan_part_assign | R1 | 给功能分配部件号（优先绑主功能，变量缺省 1） | ✅ 写入后回读 PartNr/VariantNr 验证 partVerified；2026-12-23 真机绑定闭环验证；真实部件号须来自用户部件库 |
| eplan_part_search | R0 | 搜索部件库（部件号/变量/描述/制造商/型号/订货号） | ✅ 2026-12-23 真机验证（示例库 646 件）；绑前确认部件号存在 |
| eplan_part_create | R1 | 批量建部件（CSV 转 JSON） | ✅ 2026-12-23 真机验证（沙盒库自动建库）；写选中库须 confirm |
| eplan_part_import | R1 | 导入厂家 EDZ/XML 部件包 | ✅ 2026-12-23 真机验证（XML 导入沙盒库）；写选中库须 confirm |
| eplan_terminal_create | R1 | 建端子排+端子 | ✅ 无符号名走目录已实测符号 X，不按关键词猜 |
| eplan_plc_box_create | R1 | 建 PLC 盒（EPLAN 类名 PLC） | ✅ 无符号名走目录 PLC_CBOX |
| eplan_cable_create | R1 | 建电缆定义 | ⚠️ 无已实测目录符号，必须显式传 symbol_name |
| eplan_connection_generate | R1 | 生成/重建连接 | ✅ |
| eplan_renumber | R2 | 设备/页/端子编号 | ✅ terminals=Renumber.Terminals(Project 版)；scheme/start/increment 可传 |
| eplan_check_run | R0 | 检查运行+消息回读 | ✅ VerifyProject+PrjMessagesCollection |
| eplan_report_update | R1 | 报表闭环：generate/from_templates/update_page；generate 默认目录 F06+部件汇总 F02，系统 form 经 AddToProjectEx 入工程主数据池后 CreateReport 直接建页，已有同类页原地 Update 不重复建页，回读 reportPagesBefore/After 与计数 | ✅ 2026-12-23 真机验证（目录页有真实内容、重复生成不增页、删重复页后 2→2、validate/check 0 error）；部件未绑定时汇总为空 |
| eplan_export_pdf | R1 | 导出工程 PDF，校验输出文件 | ✅ |
| eplan_export_bom | R1 | 导出部件清单（.csv/.xml） | ✅ PartsService.Format 强类型 + bomIntegrity 完整性汇总 |
| eplan_action_execute | R2 | 执行白名单 Action | ✅ 白名单+注入防护 |
| eplan_connection_line_place | R1 | 画连接线折线（图形线） | ⚠️ 图形线不生成逻辑连接；真逻辑分支用下行连接符号 |
| eplan_connection_symbol_place | R1 | 放 SPECIAL 连接符号（TLRU/TOUR 等 T 节点/转角）做真逻辑分支 | ✅ 真机验证自锁红线逻辑连接 |
| eplan_symbol_catalog | R0 | 常用器件符号语义目录（正确符号/库/极数/避坑） | 🆕 画图选符号先查；S 是辅助触点、主触点用 SL、按钮 SSD/SOD、热继 FT3、断路器 FA3 |
| eplan_drawing_validate | R0 | 图纸校验（进电/自锁范围/正反转换相与互锁/星三角三接触器与KT延时触点/重复主功能/跨页同名/标识显示/错选符号/触点映像/未连接引脚/重叠越界） | ✅ 结构化问题清单 + partBinding 汇总，require_parts 可选报未绑定 |
| eplan_circuit_start_stop | R1 | 一键生成干净起保停页（红色箭头进电/出点+三极KM+矩形自锁+PE接地） | ✅ 页已有功能拒绝叠画，真机 0 error |
| eplan_circuit_forward_reverse | R1 | 一键生成正反转页（KM2 极序反排换相+按钮/电气双重互锁+双自锁；复合按钮 NC 取消主功能、母线轨距 5mm、分支引脚允许目标数） | ✅ 真机复验 drawing_validate/check_run 0 error、PDF 目检通过 |
| eplan_circuit_star_delta | R1 | 一键生成星三角页（KM1 主/KM2 角 L1→W2·L2→U2·L3→V2/KM3 星短接+六端子电机 M2YD+KT 通电延时 OSV 断星/SOV 合角+星角互锁） | ✅ 真机复验 drawing_validate/check_run 0 error、星点/PE 引脚回读连通、PDF 目检通过 |
| eplan_function_find | R0 | 按标识/符号名定位既有功能（页/坐标/符号/主功能/部件引用） | 🆕 编辑既有工程前先定位 |
| eplan_page_remove | R2 | 受控删页（dry-run 默认、confirm=true 真删、备份、拒删最后一页） | ✅ 2026-12-23 真机沙盒验证（dry-run/confirm/拒删最后一页） |
| eplan_function_remove | R2 | 受控删功能（dry-run/confirm/备份，同名须消歧，删后重建连接） | ✅ 2026-12-23 真机验证 |
| eplan_circuit_plc_io | R1 | 一键生成 PLC IO 页（PLCC 盒+PLCCPP 左 L+/M/I0.0~I0.3 右 Q0.0~Q0.3，DI 按钮/限位、DO 灯/线圈，P24/M 进电） | ✅ 2026-12-23 真机验证 validate/check_run 0 error、PDF 目检通过 |
| eplan_circuit_power | R1 | 一键生成 24V 开关电源页（BP L/N/PE 进电、QF1 FA2、DC 盒+DCP 端子 L/N/PE 入/+24V/0V/PE2 出、QF2 FA1 输出保护、BP P24/M 出线、PE 接地） | ✅ 2026-12-23 真机验证 validate/check_run 0 error、PDF 目检通过 |
| eplan_circuit_vfd | R1 | 一键生成变频器页（DC 设备盒+DCP 端子 R/S/T/U/V/W/DI1/COM+QF+电机+PE） | ✅ 2026-12-23 真机验证 validate/check_run 0 error、PDF 整页目检通过（GBOX33 是整流器非变频，未采用） |
| eplan_function_move | R1 | 移动功能（同页绝对/增量；target_page 跨页，同步名称+重建连接+回读） | ✅ 同页/跨页 2026-12-23 真机验证（跨页移出移回回读正确） |
| eplan_page_rename | R1 | 页重命名并同步放置名称（NameService(page).EvaluateAndSetAllNames） | ✅ 2026-12-23 真机验证；NameService(page) 修复后复验无 EvaluateAndSetAllNames 警告 |
| eplan_connection_designate | R2 | 线号编号（连接定义点+DesignateConnections，回读空号/重号） | ✅ 2026-12-23 真机验证（空 scheme 编号 001-012，空号/重号 0） |
| eplan_worker_restart | R2 | 重启 Worker（confirm=true，毒化/挂死恢复，不自动重试原写） | ✅ 2026-12-23 真机验证（confirm=false 拒绝、confirm=true 重启后 validate/check/PDF 正常） |

实现不了或 API 未查证的路径一律返回结构化 `NOT_IMPLEMENTED` 错误或 warnings 说明，
不假装成功。未查证签名清单见 [docs/API签名查证摘要.md](docs/API签名查证摘要.md)（16 项，含官方文档 URL）。

### 已知 gap（真机验证后）

- **部件库**：绑定机制已真机闭环验证（示例库真实部件号绑定 QF1/KM1/M1，
  BOM/部件汇总出数据）；但验证环境只有 EPLAN 示例部件库，示例部件
  功能模板与图上功能数不匹配时 check_run 报 error，未绑设备与价格
  仍使 BOM 不是可采购清单。真实部件号必须来自用户部件库
  （part_create 批量建 / part_import 导入厂家 EDZ·XML，两者已真机验证），
  本工具不编造选型。
- **版本范围**：只真机验证 EPLAN Electric P8 2022.0.3 + GB_symbol/SPECIAL
  符号库；其他版本/符号库未经验证，`eplan_capabilities` 的 support
  矩阵会明确标注并在版本不一致时警告。
- **页面类型**：`eplan_page_create` 支持 circuit/title/contents/
  terminal/panel/overview/graphic；非 Circuit 类型枚举已查证但
  未经真机建页验证，warnings 会注明。
- **宏语义**：窗口宏支持 coordinate_mode relative/absolute
  （默认 relative）；页宏覆盖 bool 语义未完全查证，warnings
  会注明；宏搜索为文件系统扫描，不解析 `$(MD_MACROS)`。
- **电路模板**：起保停/正反转/星三角三个一键模板均已真机验证；
  其他电路需用基础工具组合，并先查 `eplan_symbol_catalog`。
- **受控删除/移动/改名/线号/报表**：2026-12-23 已真机沙盒验证
  （Tools37_Verify / ReportFix_Verify：dry-run/confirm/拒删最后一页/
  移动/改名/空 scheme 线号 001-012/worker_restart；报表 generate
  生成目录+部件汇总页、重复生成原地更新不增页，validate/check 0 error）。
  已有报表页沿用既有 form，换 form 须先删报表页再生成；
  部件未绑定时部件汇总为空。
- 一键安装脚本已加 SHA256 校验与失败分类提示，但尚未在干净
  Windows 上完整实测；首次安装请按脚本输出核对 capabilities。

## 安全边界

- **工程目录白名单**：默认 `C:\EPLAN_Projects`（`EPLAN_MCP_ALLOWED_ROOTS` 分号分隔可改）。
  工程/宏/模板/输出路径规范化后必须在白名单内，`..` 穿越与大小写绕过均拒绝；
  Server 与 Worker 两侧各校验一遍。例外：宏另允许 `EPLAN_MCP_MACRO_DIRS`
  （默认 EPLAN 自带宏目录），模板另允许 EPLAN 公共数据目录（只读）。
- **写前自动备份**：带 project_path 的写工具转发前把工程目录复制到 `<工程>.backup-<时间戳>`，
  备份失败中止操作（`BACKUP_FAILED`），不转发。project_create 与只读工具不备份。
  每工程只保留最近 20 份备份（`EPLAN_MCP_BACKUP_KEEP` 可调，0=不限），旧备份删除会在 warnings 列明。
- **受控删除**：仅 page_remove/function_remove（dry-run 默认、confirm=true、写前备份）；
  其余删除硬拒绝。Action 白名单只放行 export/print/check/renumber/
  generateconnections/updatereports/compressproject/backupproject 前缀，其余 `POLICY_DENIED`。
- **不暴露任意脚本执行**：没有 script/eval 工具；Action 参数键值做注入校验。
- **只读模式**：`EPLAN_MCP_READ_ONLY=1` 拒绝全部写工具。
- **审计日志**：每次调用一行 JSON（时间/工具/风险/结果/耗时），不记参数内容。
- **串行执行与超时恢复**：同一时间一个在途调用，有界队列；发送后超时写标 outcomeUnknown
  并毒化后续写，毒化记录时间与备份路径，超阈值（`EPLAN_MCP_POISON_RESTART_SEC`，默认=超时，
  0=禁用）自动重启 Worker 且绝不自动重试原写；capabilities 暴露 poison 状态，
  也可 `eplan_worker_restart`（confirm=true）手动重启。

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
- 真机回归：Windows 上 `python tests/regression-real.py` 新建沙盒工程跑
  capabilities→起保停→校验→检查→定位→导出全链路；CI 自动跑 Mock 冒烟。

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
