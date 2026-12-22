# EPLAN MCP v0.1 — PC 一键验证说明

## 这是什么

EPLAN 自动画图 MCP 的基础版验证包。Server 与 MockWorker 已在 VM 上构建并冒烟通过；
真实 Worker 引用你 PC 上的 EPLAN 2022.0.3 API 程序集，需要在 PC 上编译并实跑一次，
确认离线 API 初始化、建工程、建页、放符号、生成连接、导出 PDF 全链路可用。

## 前提

- EPLAN Electric P8 2022.0.3 已安装且能正常打开（API Extension 授权已有）。
- 不需要 .NET SDK、不需要 Python；用 Windows 自带 PowerShell + csc.exe 编译。
- 验证过程不打开 EPLAN 界面（离线 API），不修改已有工程与 EPLAN 安装。

## 一条命令跑完

解压本包到任意目录（例如 `C:\Tools\eplan-mcp`），在包根目录打开 PowerShell，执行：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\run-pc-validation.ps1
```

它会自动：

1. 探测 EPLAN Platform Bin，用 csc 编译 Worker 到 `bin\EplanMcp.Worker.exe`；
2. 在 `C:\EPLAN_Projects\EplanMcpSmoke_<时间戳>` 建沙盒测试工程；
3. 建一页 → 搜符号 → 放一个符号 → 生成连接 → 导出 `smoke.pdf`；
4. 结果写入 `logs\smoke-result.json`（结构化）与 `logs\smoke.log`；
5. 日志打包为 `logs\eplan-mcp-pc-logs.zip`。

首次 EPLAN 离线初始化可能要 1-3 分钟，整轮请耐心等它跑完，不要中途关窗口。

## 回传

把 `logs\eplan-mcp-pc-logs.zip` 发回即可。成功失败都发——失败日志里有编译错误或
每一步的结构化错误，能直接定位是命名空间、签名还是授权问题。

## 可选参数

```powershell
# 沙盒工程换目录（默认 C:\EPLAN_Projects）
powershell -ExecutionPolicy Bypass -File scripts\run-pc-validation.ps1 -ProjectRoot D:\EPLAN_Test

# 手动指定 EPLAN Platform Bin（默认自动探测最高版本）
powershell -ExecutionPolicy Bypass -File scripts\run-pc-validation.ps1 -EplanBinDir "C:\Program Files\EPLAN\Platform\2022.0.3\Bin"
```

## 包内容

- `src/EplanMcp.Worker/` Worker 源码（net48，PC 上编译）
- `src/EplanMcp.Server/` MCP Server 源码（net10，后续部署用，本次验证不编译它）
- `mock/` MockWorker 源码
- `scripts/` 编译/冒烟/一键验证脚本
- `Newtonsoft.Json.dll` Worker 编译依赖（13.0.3 net45，随包附带）
- `README.md` 架构、工具表、已实现/gap 清单、安全边界
- `docs/API签名查证摘要.md` 官方 API 查证记录与未查证项
