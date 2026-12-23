# EPLAN API 签名查证摘要（Worker v0.1 依据）

> 用途：记录 `src/EplanMcp.Worker` 写代码时依据的官方 API 查证结果。
> 原则：已查证的签名直接调用；未查证的一律反射调用或标 `NOT_IMPLEMENTED`，
> 不编造。实机（EPLAN Electric P8 2022.0.3）验证后应回填本文件。
> 官方文档入口：EPLAN Help Infoportal 的 API 部分（各版本路径形如
> `https://www.eplan.help/en-us/Infoportal/Content/api/<版本>/...`）。

## 官方参考 URL（查证时实际命中的页面）

- EplApplication 类（2025 版文档）：
  https://www.eplan.help/en-us/Infoportal/Content/api/2025/Eplan.EplApi.Systemu~Eplan.EplApi.System.EplApplication.html
- 离线应用与程序集加载（2023 版文档，含 Starter/AssemblyResolver 与
  「API 程序集必须从 Platform\<版本>\Bin 加载」说明）：
  https://www.eplan.help/en-US/infoportal/content/api/2023/UsingEplanAssemblies.html
- Locking / LockingStep（2022 版文档，与实机版本一致）：
  https://www.eplan.help/en-us/Infoportal/Content/api/2022/Locking.html
- API DataModel 概述（2025 版文档）：
  https://www.eplan.help/en-us/Infoportal/Content/api/2025/API_DataModel.html
- ProjectManager.CreateProject（2.9 版文档）：
  https://eplan.help/en-us/infoportal/content/api/2.9/Eplan.EplApi.DataModelu~Eplan.EplApi.DataModel.ProjectManager~CreateProject.html
- DataModel 命名空间（2025 版文档）：
  https://www.eplan.help/en-us/Infoportal/Content/api/2025/Eplan.EplApi.DataModelu~Eplan.EplApi.DataModel_namespace.html

说明：除 Locking 页外，公开索引命中的多为其它版本文档；签名跨版本基本稳定，
但 2022.0.3 实机行为仍需冒烟验证（`scripts/smoke-worker-pc.ps1`）。

## 1. 初始化与进程模型

- `using Eplan.EplApi.System; var app = new EplApplication();`
- `app.EplanBinFolder` = 变体 Bin（含 `w3u.exe`，如
  `C:\Program Files\EPLAN\Electric P8\2022.0.3\Bin`），**必须在 Init 前设置**。
- `app.Init("", false, false)` 三参版：
  `(strApplicationModifier, bAllowCallingLicenseDialog, bAllowCallingLoginDialog)`；
  返回值未查证，Worker 按 `void` 调用。
- `app.Exit()` 只能调用一次，Exit 后同进程不能再 Init，主线程调用。
  Worker 因此采用常驻进程 + 懒初始化，Exit 只在 shutdown/EOF 时调用。
- 属性：`InOfflineMode`、`License`(string)、`Variant`(string)、
  `Version`（类型未查证，Worker 反射读）、`EplanBinFolder`。
- Starter：`Eplan.EplApi.Starter.EplanFinder.SelectEplanVersion(true)`
  返回 Bin 路径；`AssemblyResolver.SetEplanBinPath/PinToEplan/GetEplanBinPath`。
  Worker v0.1 用自有 `AssemblyResolve` 替代（避免弹窗选版本）。
- API 程序集必须从 `Platform\<版本>\Bin` 加载（非托管依赖），
  不能只从变体 Bin 加载。Worker 的程序集搜索顺序据此排列。
- `LockingStep`（`Eplan.EplApi.DataModel`，`IDisposable`）：离线应用必须
  显式创建，否则抛 `NoLockingStepException`；一切 DataModel 操作在
  `using` 范围内；可嵌套；单线程。

## 2. 工程

- `ProjectManager` 无参构造。
- `CreateProject(String projectLinkFilePath, String projectTemplateFilePath) -> Project`
  （模板 `.zw9`/`.zw1`，创建后即打开）。
- `OpenProject(String)` / `OpenProject(String, OpenMode)` /
  `OpenProject(String, OpenMode, Boolean)`；`OpenMode` 枚举命名空间未查证
  （推测 DataModel，成员 Standard/ReadOnly/Exclusive），Worker 只用单参版。
- `Project` 属性：`ProjectName`、`ProjectDirectoryPath`（不是 ProjectDirectory）、
  `ProjectFullName`、`ProjectLinkFilePath`、`Pages`(`Page[]`)、`IsOpen`、
  `IsReadOnly`、`IsExclusive`。
- `Close()` 关闭；**没有 `Save()`**（数据库式存储，改即落盘，不要写 Save）。
- 不要 `new Project()`。
- 工程链接文件：`<directory>\<name>.elk`（`.elk` 链接 + `.edb` 目录）；
  `CreateProject` 首参是链接文件全路径。
- `project_create` 无模板时在 `C:\Users\Public\EPLAN\Data` 下找
  `.zw9`/`.ept` 模板文件（文件系统搜索），找不到返回结构化错误提示传
  `template_path`。

## 3. 页

- `new Page(project, DocumentTypeManager.DocumentType.Circuit, pagePropertyList)`
  构造即加入工程。
- `PagePropertyList` 属性：`DESIGNATION_LOCATION`（"+" 位置代号）、
  `DESIGNATION_FUNCTIONALASSIGNMENT`（"=" 功能分配）、`PAGE_COUNTER`、
  `PAGE_NOMINATIOMN`（官方拼写少一个 I，页描述）。
- `Page` 成员：`Name`、`IdentifyingName`、`NameParts`、`PageType`、
  `Properties`、`Functions`(`Function[]`)。
- v0.1 映射：`page_name` 解析 `=A+B/1` 形式的结构标识 + `PAGE_COUNTER`，
  `description` 写 `PAGE_NOMINATIOMN`，`document_type` 只支持 `Circuit`
  （其余 `NOT_IMPLEMENTED`）。
- 按名找页：遍历 `project.Pages` 比对 `Name`/`IdentifyingName`
  （去空白、大小写不敏感），找不到结构化错误并列出现有页名。

## 4. 符号与功能

- `SymbolLibrary(project, libName)`（`Eplan.EplApi.DataModel.MasterData`），
  `lib.Symbols`、`lib[name]` 索引器；`Symbol(lib, name)`；
  `SymbolVariant variant = new SymbolVariant(); variant.Initialize(sym, nVariant);`
- `Function f = new Function(); f.Create(page, variant);`
  `f.Location = new Eplan.EplApi.Base.PointD(x, y);`
  `f.ManualPlacementType = page.PageType;`
- 设备标识在 `Function.Properties`（`FunctionBasePropertyList`）：
  `FUNC_IDENTDEVICETAG`（#20005）、`FUNC_FULLDEVICETAG`、`FUNC_CODE`、
  `FUNC_COUNTER`；可写性未查证，Worker 尝试写 `FUNC_IDENTDEVICETAG`，
  异常记 warnings，不假装成功。
- 连接点：`f.Properties.FUNC_CONNECTIONDESIGNATION[1] = "1"`（1 起索引）。
- `symbol_search`：不编造默认库名。传 `project_path` 打开工程枚举符号库
  （枚举方式未查证，反射试 `Project.SymbolLibraries` 等成员，或传 `library`
  指定）；无工程时扫描主数据目录 `.slk` 文件名只报库文件。
- `function_set_properties`：`properties_json` 为 {属性名:值}，反射在
  `Function.Properties` 上赋值（string 转换；数组值按 1 起索引写索引属性），
  逐项报告成功/失败。

## 5. 宏与占位符

- `Insert`（`Eplan.EplApi.HEServices`）无参构造。
- `WindowMacro(String emaFile, Int32 variant, Page, PointD, Insert.MoveKind.Relative)`
  返回插入的 placements（确切类型未查证，Worker 不依赖返回值，
  插入后数页上 placements 变化报告）。`MoveKind.Absolute` 成员名未查证，
  只用 `Relative` 并在结果注明坐标为相对。
- `PageMacro(String, Page, Project, Boolean)` 等重载存在，bool 语义未逐一
  查证：Worker 传 `false` 并在 warnings 注明覆盖语义待实机确认；
  无目标页时要求传 `page_name`（不编造无页调用方式）。
- `macro_search`：文件系统扫描白名单内目录（默认 `C:\EPLAN_Projects` 及
  `EPLAN_MCP_MACRO_DIRS`）下 `.ema`/`.emp`，按 query 过滤文件名。
  不解析 `$(MD_MACROS)` 等主数据路径变量（未查证）。
- `placeholder_set`：`PlaceHolder` 类命名空间 2022 未查证（2024 为
  `Eplan.EplApi.DataModel.Graphics.PlaceHolder`，成员
  `Variables`/`ValueSets`/`Values` 字段，`ApplyRecord(String)`、
  `SetPropertyEntry(...)`）。Worker 反射在 DataModel 程序集找名为
  `PlaceHolder` 的类型，遍历 `page.AllPlacements` 过滤，按名称匹配；
  `valueSet` 走反射 `ApplyRecord`；变量赋值路径未查证，反射找不到明确
  方法返回 `NOT_IMPLEMENTED` 说明。

## 6. 部件

- `f.AddArticleReference(partNumber, variant, (uint)count, false)`，
  重载 `(String, String, UInt32, Boolean)`；返回值未查证，不依赖；
  bool 语义未查证，传 `false` 并 warnings 注明。

## 7. 特殊功能（EObjects）

- 命名空间 `Eplan.EplApi.DataModel.EObjects`。
- `Terminal.Create(TerminalStrip, SymbolVariant)`；
  `TerminalStrip.Create(Page)`；
  PLC 类（无 `PLCBox`）：`PLC.Create(Project, SymbolVariant)` 或继承的
  `Create(Page, SymbolVariant)`；`Cable.Create(Page, SymbolVariant, PointD, PointD)`。
  Create 的实例/静态形态未逐一查证，Worker 反射按参数匹配调用。
- 符号不编造：`symbol_name` 缺省时反射枚举符号库找含
  `Terminal`/`PLC`/`Cable` 的符号并在 warnings 注明所选；
  找不到返回 `VALIDATION_ERROR` 要求传 `symbol_name`（+`library`）。
- `terminal_create`：遍历 `page.TerminalStrips`（反射，成员未查证）按名找
  端子排，找不到新建并尝试设名；端子号属性名未查证，依次试
  `FUNC_IDENTDEVICETAG`/`FUNC_COUNTER`/`FUNC_CONNECTIONDESIGNATION`，
  失败 warnings。

## 8. 生成 / 编号 / 检查 / 报表（HEServices，均无参构造）

- `new Generate().Connections(project, true)`（bool = 全部重建）。
- `new Check().VerifyProject(project)` 或 `(project, scheme)`（反射选重载）；
  检查消息回读 API 未查证，v0.1 不回读消息清单并 warnings 注明。
- `new Reports().GenerateProject(project)`。
- `Renumber.DeviceTags(Function[], Int32, String, Int32, Int32)`，
  枚举 int 含义未查证：反射调用，枚举取第一个值、字符串传空、整数传 0，
  warnings 注明。`scope=pages` 用 `Renumber.Pages`（签名集合类型未查证，
  反射确认首参为 `Page[]` 才调用，否则 `NOT_IMPLEMENTED` 并给出实际签名）；
  `scope=terminals` 参数语义未查证，`NOT_IMPLEMENTED` 并给出反射到的
  疑似签名（如有）。替代路径：`action_execute` 的 renumber Action。

## 9. 导出

- `new Export().PdfProject(project, schema, pdfFileName, Export.DegreeOfColor.Color, false, "zh_CN", false)`；
  `DegreeOfColor` 成员名未查证（`Color` 据示例），反射取枚举值
  （优先 `Color`，找不到取第一个并 warnings）；`schema` 传 `""`。
- `export_bom`：`HEServices.PartsService.ExportPartsList(Project, String, String)`
  参数语义未查证，反射试 `(project, outputPath, "")`；失败 fallback 到
  Action `partslist`（参数名未查证）并 warnings；都不行 `NOT_IMPLEMENTED`。
- 导出后校验输出文件存在与大小并报告。

## 10. Action

- `Eplan.EplApi.ApplicationFramework.CommandLineInterpreter(bool throwExceptions, bool collectMessages)`，
  `Execute(String, ActionCallingContext)` 返回 bool（推断，反射读）；
  `ActionCallingContext.SysMessages` 反射读。
- 离线可用性未明文确认：`action_execute` 实现但 warnings 注明待实机验证。
- `parameters_json` 转 `/KEY:value` 串：键名只允许字母数字下划线，
  值禁止引号/换行注入，含空格加引号。
- `project_path` 可选：有则先打开工程，未给 `PROJECTNAME` 时注入
  `/PROJECTNAME:<链接文件路径>`。
- 白名单（Worker 与 Server 同表，前缀匹配、大小写不敏感、去空格/下划线/
  连字符）：`export`、`print`、`check`、`renumber`、`generateconnections`、
  `updatereports`、`compressproject`、`backupproject`；删除类硬拒绝。

## 11. 授权探测

- 无枚举已购模块的官方 API（gap）：`capabilities.licenseModules = null`
  并附说明；Init 成功即证明 API 授权可用。

## 12. 对象查找

- `DMObjectsFinder(project).GetFunctions(filter)`，filter 可 null
  （v0.1 未用，保留为后续优化路径）。
- 按 `device_tag` 找功能：遍历 `project.Pages` 的 `Functions` 比对
  `Properties.FUNC_FULLDEVICETAG`/`FUNC_IDENTDEVICETAG`（反射读，容错）。

## 未查证清单（实机验证后回填）

1. `EplApplication.Init` 三参版返回值；`EplApplication.Version` 类型。
2. `OpenMode` 枚举命名空间与成员（现只用单参 `OpenProject`）。
3. `PagePropertyList` 各属性类型（现反射 string 赋值）。
4. `FUNC_IDENTDEVICETAG` 等属性可写性；`FUNC_CONNECTIONDESIGNATION`
   索引属性形态。
5. 工程符号库枚举方式（`Project.SymbolLibraries` 等反射候选）。
6. `Insert.WindowMacro` 返回类型；`MoveKind.Absolute` 成员名；
   `PageMacro` bool 参数语义。
7. `PlaceHolder` 2022 命名空间、变量赋值路径、`ApplyRecord` 签名。
8. `AddArticleReference` bool 参数语义与返回值。
9. EObjects 各 `Create` 实例/静态形态；`Page.TerminalStrips` 成员；
   端子号属性名。
10. `Renumber.DeviceTags` 枚举/整数参数含义；`Renumber.Pages` 签名；
    端子重编号方法与参数。
11. `Check.VerifyProject` 重载与检查消息回读方式。
12. `Export.DegreeOfColor` 成员名；`PdfProject` 两个 bool 参数语义。
13. `PartsService.ExportPartsList` 参数语义；`partslist` Action 参数名。
14. `CommandLineInterpreter.Execute` 返回类型；离线 Action 可用性；
    `SysMessages` 元素类型。
15. 已购授权模块枚举（确认无官方 API）。
16. 编译期命名空间假设：`PagePropertyList`、`DocumentTypeManager` 在
    `Eplan.EplApi.DataModel`；`SymbolLibrary`/`Symbol` 在
    `Eplan.EplApi.DataModel.MasterData`；`CommandLineInterpreter`/
    `ActionCallingContext` 在 `Eplan.EplApi.ApplicationFramework`
    （程序集 `Eplan.EplApi.AFu.dll`）。若 PC 编译报 CS0234/CS0246，
    先核对这四处 using。


## 补正（2026-12-22 DLL 元数据实测）

- 授权模块枚举有官方 API：`Eplan.EplApi.ApplicationFramework.License.GetLicenseModules(ref Dictionary<LicenseOptions,bool>)`，此前"无枚举 API"结论作废，capabilities 已实现。
- check_run 消息回读：`Check.VerifyProject` 后 `Eplan.EplApi.EServices.PrjMessagesCollection` 枚举 ProjectMessage。
- export_bom：`PartsService.ExportPartsList(Project, path, Format)`，Format 仅 XML/CSV；传空 converter 必抛 InvalidConverter。
- placeholder：`Graphics.PlaceHolder.SetValue(record, var, MultiLangString)` + `ApplyRecord(record)`。
- 端子编号：`Renumber.Terminals(Project, ...)` 16 参版；空 scheme 语义未明文。
- 触点映像：`Function.ContactImageType` None/InPath/OnComponent；InPath 在页底路径内堆叠。
- 符号语义：主触点 SL、按钮 SSD/SOD、热继 FT3、断路器 FA3（见 eplan_symbol_catalog）。
