#!/usr/bin/env python3
"""EPLAN MCP Server + MockWorker 冒烟测试。

以 EPLAN_MCP_ALLOW_MOCK=1、EPLAN_MCP_WORKER 指向 MockWorker 启动 Server（stdio），
发 MCP initialize + tools/list + tools/call，验证：
- tools/list 数量与工具名
- eplan_capabilities 返回 mock 标注与策略
- Linux 临时路径下 project_create -> page_create（写前备份真实落盘）-> list_pages 自洽
- function_place / part_assign / check_run / export_bom / action 白名单
- Windows 路径白名单校验（C:\\Windows\\evil 拒绝、.. 穿越拒绝、白名单内放行、大小写不敏感）
- 审计日志落盘且不含参数内容
用法：python3 tests/smoke-server-mock.py [server_exe] [mock_exe]
默认使用 Release 构建产物。退出码 0 = 全部通过。
"""
import json
import os
import queue
import shutil
import subprocess
import sys
import tempfile
import threading

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SERVER = sys.argv[1] if len(sys.argv) > 1 else os.path.join(
    ROOT, "src/EplanMcp.Server/bin/Release/net10.0/EplanMcp.Server")
MOCK = sys.argv[2] if len(sys.argv) > 2 else os.path.join(
    ROOT, "mock/EplanMcp.MockWorker/bin/Release/net10.0/EplanMcp.MockWorker")

FAILURES = []


def check(label, condition, detail=""):
    status = "PASS" if condition else "FAIL"
    print(f"[{status}] {label}" + (f" -- {detail}" if detail else ""))
    if not condition:
        FAILURES.append(label)


class McpClient:
    def __init__(self, env_extra, stderr_path):
        env = dict(os.environ)
        # VM 上 dotnet SDK 在 ~/dotnet-sdk，apphost 需要 DOTNET_ROOT 才能找到运行时
        # （MockWorker 子进程继承同一环境）。
        sdk = os.path.expanduser("~/dotnet-sdk")
        if "DOTNET_ROOT" not in env and os.path.isdir(sdk):
            env["DOTNET_ROOT"] = sdk
        env.update(env_extra)
        self.stderr_file = open(stderr_path, "w", encoding="utf-8")
        self.proc = subprocess.Popen(
            [SERVER], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=self.stderr_file, env=env, text=True, encoding="utf-8")
        self.lines = queue.Queue()
        self.reader = threading.Thread(target=self._pump, daemon=True)
        self.reader.start()
        self.next_id = 0

    def _pump(self):
        for line in self.proc.stdout:
            line = line.strip()
            if line:
                self.lines.put(line)

    def send(self, obj):
        self.proc.stdin.write(json.dumps(obj) + "\n")
        self.proc.stdin.flush()

    def request(self, method, params=None, timeout=60):
        self.next_id += 1
        rid = self.next_id
        self.send({"jsonrpc": "2.0", "id": rid, "method": method, "params": params or {}})
        while True:
            line = self.lines.get(timeout=timeout)
            msg = json.loads(line)
            if msg.get("id") == rid:
                return msg
            # 跳过通知/无关消息

    def initialize(self):
        resp = self.request("initialize", {
            "protocolVersion": "2025-03-26",
            "capabilities": {},
            "clientInfo": {"name": "smoke-server-mock", "version": "0.1.0"},
        })
        self.send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        return resp

    def call_tool(self, name, arguments=None):
        resp = self.request("tools/call", {"name": name, "arguments": arguments or {}})
        if "error" in resp:
            raise AssertionError(f"{name} MCP error: {resp['error']}")
        result = resp["result"]
        text = None
        for item in result.get("content", []):
            if item.get("type") == "text":
                text = item["text"]
                break
        if text is None and "structuredContent" in result:
            return result["structuredContent"]
        return json.loads(text)

    def close(self):
        try:
            self.proc.stdin.close()
            self.proc.wait(timeout=10)
        except Exception:
            self.proc.kill()
        self.stderr_file.close()


def main():
    print(f"server: {SERVER}")
    print(f"mock:   {MOCK}")
    tmp = tempfile.mkdtemp(prefix="eplan-mcp-smoke-")
    print(f"tmp root (allowed root): {tmp}")
    audit_log = os.path.join(tmp, "audit.log")
    try:
        # ---------- 场景 A：Linux 临时路径全链路 ----------
        client = McpClient({
            "EPLAN_MCP_ALLOW_MOCK": "1",
            "EPLAN_MCP_WORKER": MOCK,
            "EPLAN_MCP_ALLOWED_ROOTS": tmp,
            "EPLAN_MCP_AUDIT_LOG": audit_log,
            "EPLAN_MCP_TIMEOUT_SEC": "60",
        }, os.path.join(tmp, "server-a.stderr.log"))
        try:
            init = client.initialize()
            server_info = init["result"]["serverInfo"]
            print(f"initialize serverInfo: {json.dumps(server_info, ensure_ascii=False)}")
            check("initialize 返回 eplan-mcp", server_info.get("name") == "eplan-mcp")

            tools_resp = client.request("tools/list")
            tools = tools_resp["result"]["tools"]
            tool_names = [t["name"] for t in tools]
            print(f"tools/list count: {len(tools)}")
            print(f"tools: {', '.join(tool_names)}")
            check("tools/list 数量 = 43", len(tools) == 43)
            check("tools/list 含 eplan_capabilities 与 eplan_action_execute",
                  "eplan_capabilities" in tool_names and "eplan_action_execute" in tool_names)

            caps = client.call_tool("eplan_capabilities")
            print(f"capabilities envelope ok={caps['ok']} mode={caps['mode']} mock={caps['mock']} "
                  f"risk={caps['risk']} backupPath={caps['backupPath']}")
            worker_doc = caps["result"]["worker"]
            print(f"capabilities worker eplanVersion={worker_doc.get('eplanVersion')} "
                  f"generation={worker_doc.get('generation')} running={worker_doc.get('running')}")
            print(f"capabilities policy allowedRoots={caps['result']['policy']['allowedRoots']} "
                  f"deletePolicy={caps['result']['policy']['deletePolicy']}")
            check("capabilities ok 且 mock 标注", caps["ok"] and caps["mock"] and caps["mode"] == "mock")
            check("capabilities 含假 EPLAN 版本且标注 mock",
                  "mock" in str(worker_doc.get("eplanVersion", "")))

            created = client.call_tool("eplan_project_create",
                                       {"name": "SmokeProject", "directory": tmp})
            print(f"project_create ok={created['ok']} backupPath={created['backupPath']} "
                  f"result={json.dumps(created['result'], ensure_ascii=False)}")
            check("project_create ok 且不备份（新建）",
                  created["ok"] and created["backupPath"] is None)
            project_path = created["result"]["projectPath"]
            check("工程目录真实创建", os.path.isdir(project_path), project_path)

            page = client.call_tool("eplan_page_create", {
                "project_path": project_path, "page_name": "2",
                "description": "电机回路", "document_type": "schematic"})
            print(f"page_create ok={page['ok']} backupPath={page['backupPath']}")
            check("page_create ok", page["ok"])
            check("写前备份目录真实存在且含工程文件",
                  bool(page["backupPath"]) and os.path.isfile(
                      os.path.join(page["backupPath"], "mock-project.json")),
                  str(page["backupPath"]))

            pages = client.call_tool("eplan_project_list_pages", {"project_path": project_path})
            page_names = [p["name"] for p in pages["result"]["pages"]]
            print(f"list_pages total={pages['result']['total']} pages={page_names} "
                  f"backupPath={pages['backupPath']}")
            check("list_pages 能看到 page_create 建的页（状态自洽）",
                  pages["ok"] and "1" in page_names and "2" in page_names)
            check("只读工具不备份", pages["backupPath"] is None)

            placed = client.call_tool("eplan_function_place", {
                "project_path": project_path, "page_name": "2",
                "symbol_name": "IEC_contactor", "x": 100, "y": 50, "device_tag": "-K1"})
            check("function_place ok 且有备份", placed["ok"] and bool(placed["backupPath"]))

            conn_sym = client.call_tool("eplan_connection_symbol_place", {
                "project_path": project_path, "page_name": "2",
                "symbol_name": "TLRU", "x": 100, "y": 54})
            check("connection_symbol_place ok 且有备份",
                  conn_sym["ok"] and bool(conn_sym["backupPath"])
                  and conn_sym["result"]["symbolName"] == "TLRU")

            part = client.call_tool("eplan_part_assign", {
                "project_path": project_path, "page_name": "2",
                "device_tag": "-K1", "part_number": "Siemens.3RT2026-1BB40"})
            check("part_assign ok", part["ok"]
                  and part["result"]["function"]["partNumber"] == "Siemens.3RT2026-1BB40")

            ps = client.call_tool("eplan_part_search", {"query": "MOCK"})
            check("part_search ok", ps["ok"] and ps["result"]["count"] >= 2)
            pc = client.call_tool("eplan_part_create", {
                "parts_json": '[{"part_number":"MOCK.FR1-EXAMPLE","description":"mock thermal example"}]',
                "confirm_selected_db": True})
            check("part_create ok", pc["ok"]
                  and len(pc["result"]["createdOrUpdated"]) == 1)
            pi = client.call_tool("eplan_part_import", {
                "file_path": os.path.join(tmp, "parts.edz"),
                "confirm_selected_db": True})
            check("part_import ok", pi["ok"]
                  and pi["result"]["converter"] == "IXPartsImportExportEdz")

            checked = client.call_tool("eplan_check_run", {"project_path": project_path})
            print(f"check_run ok={checked['ok']} errorCount={checked['result']['errorCount']} "
                  f"backupPath={checked['backupPath']}")
            check("check_run R0 ok 且不备份", checked["ok"] and checked["backupPath"] is None)

            bom_path = os.path.join(tmp, "bom.csv")
            bom = client.call_tool("eplan_export_bom",
                                   {"project_path": project_path, "output_path": bom_path})
            check("export_bom ok 且文件落盘含 -K1",
                  bom["ok"] and os.path.isfile(bom_path)
                  and "-K1" in open(bom_path, encoding="utf-8").read())

            catalog = client.call_tool("eplan_symbol_catalog", {"query": "接触器"})
            check("symbol_catalog ok", catalog["ok"] and catalog["result"]["count"] > 0)

            circuit = client.call_tool("eplan_circuit_start_stop", {
                "project_path": project_path, "page_name": "+EAA/2"})
            check("circuit_start_stop ok 且有备份",
                  circuit["ok"] and bool(circuit["backupPath"])
                  and circuit["result"]["placedCount"] == 20)

            fr = client.call_tool("eplan_circuit_forward_reverse", {
                "project_path": project_path, "page_name": "+EAA/3"})
            check("circuit_forward_reverse ok 且有备份",
                  fr["ok"] and bool(fr["backupPath"])
                  and fr["result"]["placedCount"] == 30)

            sd = client.call_tool("eplan_circuit_star_delta", {
                "project_path": project_path, "page_name": "+EAA/4"})
            check("circuit_star_delta ok 且有备份",
                  sd["ok"] and bool(sd["backupPath"])
                  and sd["result"]["placedCount"] == 30)

            vfd = client.call_tool("eplan_circuit_vfd", {
                "project_path": project_path, "page_name": "+EAA/5"})
            check("circuit_vfd ok 且有备份",
                  vfd["ok"] and bool(vfd["backupPath"])
                  and vfd["result"]["placedCount"] == 24)

            plc = client.call_tool("eplan_circuit_plc_io", {
                "project_path": project_path, "page_name": "+EAA/6"})
            check("circuit_plc_io ok 且有备份",
                  plc["ok"] and bool(plc["backupPath"])
                  and plc["result"]["placedCount"] == 33)

            power = client.call_tool("eplan_circuit_power", {
                "project_path": project_path, "page_name": "+EAA/7"})
            check("circuit_power ok 且有备份",
                  power["ok"] and bool(power["backupPath"])
                  and power["result"]["placedCount"] == 16)

            validate = client.call_tool("eplan_drawing_validate",
                                        {"project_path": project_path})
            check("drawing_validate ok 且进电通过",
                  validate["ok"] and validate["result"]["passed"]
                  and "partBinding" in validate["result"])

            found = client.call_tool("eplan_function_find", {
                "project_path": project_path, "query": "KM1"})
            check("function_find 定位 KM1",
                  found["ok"] and found["result"]["totalMatched"] >= 3)

            # 受控编辑：dry-run 不删、confirm 真删、移动/改名/线号/报表模式/重启
            dry = client.call_tool("eplan_function_remove", {
                "project_path": project_path, "device_tag": "-K1"})
            check("function_remove dry-run 不删",
                  dry["ok"] and dry["result"]["dryRun"] and not dry["result"]["removed"])
            moved = client.call_tool("eplan_function_move", {
                "project_path": project_path, "device_tag": "-K1", "dx": 8, "dy": 0})
            check("function_move ok", moved["ok"] and moved["result"]["after"]["x"] == 108)
            cross = client.call_tool("eplan_function_move", {
                "project_path": project_path, "device_tag": "-K1",
                "target_page": "+EAA/5", "new_x": 200, "new_y": 100})
            check("function_move 跨页 ok",
                  cross["ok"] and cross["result"]["crossPage"]
                  and cross["result"]["after"]["page"] == "+EAA/5")
            back = client.call_tool("eplan_function_move", {
                "project_path": project_path, "device_tag": "-K1",
                "page_name": "+EAA/5", "target_page": "+EAA/2"})
            check("function_move 跨页移回 ok",
                  back["ok"] and back["result"]["after"]["page"] == "+EAA/2")
            designated = client.call_tool("eplan_connection_designate", {
                "project_path": project_path, "scheme": "mock-scheme"})
            check("connection_designate ok", designated["ok"]
                  and designated["result"]["duplicateDesignationCount"] == 0)
            renamed = client.call_tool("eplan_page_rename", {
                "project_path": project_path, "page_name": "2", "new_page_name": "22"})
            check("page_rename ok", renamed["ok"])
            report = client.call_tool("eplan_report_update", {
                "project_path": project_path, "mode": "from_templates",
                "document_types": "TableOfContents,PartsSumList"})
            check("report_update from_templates ok",
                  report["ok"] and report["result"]["mode"] == "from_templates")
            check("report_update 报表页字段 reportPages/计数/旧字段兼容",
                  report["result"]["reportPageCountAfter"] == 2
                  and report["result"]["pagesAfter"] == 2
                  and len(report["result"]["reportPagesAfter"]) == 2
                  and len(report["result"]["createdTemplates"]) == 2)
            removed_fn = client.call_tool("eplan_function_remove", {
                "project_path": project_path, "device_tag": "-K1", "confirm": True})
            check("function_remove confirm 真删",
                  removed_fn["ok"] and removed_fn["result"]["removed"])
            dry_page = client.call_tool("eplan_page_remove", {
                "project_path": project_path, "page_name": "22"})
            check("page_remove dry-run 不删",
                  dry_page["ok"] and dry_page["result"]["dryRun"])
            removed_page = client.call_tool("eplan_page_remove", {
                "project_path": project_path, "page_name": "22", "confirm": True})
            check("page_remove confirm 真删",
                  removed_page["ok"] and removed_page["result"]["removed"])
            restart_no = client.call_tool("eplan_worker_restart", {})
            check("worker_restart 无 confirm 拒绝", not restart_no["ok"])
            restarted = client.call_tool("eplan_worker_restart", {"confirm": True})
            check("worker_restart confirm 重启并握手",
                  restarted["ok"] and restarted["result"]["restarted"])
            caps2 = client.call_tool("eplan_capabilities")
            check("重启后 capabilities 含 poison 状态",
                  caps2["ok"] and caps2["result"]["poison"]["poisoned"] is False)

            denied_action = client.call_tool("eplan_action_execute", {
                "action_name": "deleteproject", "project_path": project_path})
            print(f"action_execute deleteproject ok={denied_action['ok']} "
                  f"error={json.dumps(denied_action.get('error'), ensure_ascii=False)}")
            check("删除类 Action 硬拒绝 POLICY_DENIED",
                  not denied_action["ok"] and denied_action["error"]["code"] == "POLICY_DENIED")

            ok_action = client.call_tool("eplan_action_execute", {
                "action_name": "export", "project_path": project_path,
                "parameters_json": "{\"type\":\"PDF\"}"})
            check("白名单 Action export 放行且有备份",
                  ok_action["ok"] and bool(ok_action["backupPath"]))

            evil = client.call_tool("eplan_project_open_info",
                                    {"project_path": r"C:\Windows\evil"})
            print(f"open_info C:\\Windows\\evil ok={evil['ok']} "
                  f"error.code={evil.get('error', {}).get('code')}")
            check("白名单外 Windows 路径 POLICY_DENIED",
                  not evil["ok"] and evil["error"]["code"] == "POLICY_DENIED")
        finally:
            client.close()

        # ---------- 场景 B：Windows 路径白名单语义 ----------
        client = McpClient({
            "EPLAN_MCP_ALLOW_MOCK": "1",
            "EPLAN_MCP_WORKER": MOCK,
            "EPLAN_MCP_ALLOWED_ROOTS": r"C:\EPLAN_Projects",
            "EPLAN_MCP_AUDIT_LOG": audit_log,
            "EPLAN_MCP_TIMEOUT_SEC": "60",
        }, os.path.join(tmp, "server-b.stderr.log"))
        try:
            client.initialize()

            evil = client.call_tool("eplan_project_open_info",
                                    {"project_path": r"C:\Windows\evil"})
            print(f"[win] C:\\Windows\\evil -> ok={evil['ok']} code={evil.get('error', {}).get('code')}")
            check("[win] C:\\Windows\\evil POLICY_DENIED",
                  not evil["ok"] and evil["error"]["code"] == "POLICY_DENIED")

            traversal = client.call_tool("eplan_project_open_info",
                                         {"project_path": r"C:\EPLAN_Projects\..\Windows\evil"})
            print(f"[win] C:\\EPLAN_Projects\\..\\Windows\\evil -> ok={traversal['ok']} "
                  f"code={traversal.get('error', {}).get('code')}")
            check("[win] .. 穿越规范化后 POLICY_DENIED",
                  not traversal["ok"] and traversal["error"]["code"] == "POLICY_DENIED")

            inside = client.call_tool("eplan_project_open_info",
                                      {"project_path": r"C:\EPLAN_Projects\Demo.elk"})
            print(f"[win] C:\\EPLAN_Projects\\Demo.elk -> ok={inside['ok']} "
                  f"code={inside.get('error', {}).get('code')}")
            check("[win] 白名单内路径放行到 Worker（mock NOT_FOUND，非 POLICY_DENIED）",
                  not inside["ok"] and inside["error"]["code"] == "NOT_FOUND")

            lower = client.call_tool("eplan_project_open_info",
                                     {"project_path": r"c:\eplan_projects\demo.elk"})
            print(f"[win] c:\\eplan_projects\\demo.elk -> ok={lower['ok']} "
                  f"code={lower.get('error', {}).get('code')}")
            check("[win] Windows 路径大小写不敏感放行",
                  not lower["ok"] and lower["error"]["code"] == "NOT_FOUND")

            relative = client.call_tool("eplan_project_open_info",
                                        {"project_path": r"relative\path.elk"})
            print(f"[win] relative\\path.elk -> ok={relative['ok']} "
                  f"code={relative.get('error', {}).get('code')}")
            check("[win] 相对路径 VALIDATION_ERROR",
                  not relative["ok"] and relative["error"]["code"] == "VALIDATION_ERROR")

            elsewhere = client.call_tool("eplan_project_create",
                                         {"name": "Nope", "directory": r"D:\Elsewhere"})
            print(f"[win] project_create D:\\Elsewhere -> ok={elsewhere['ok']} "
                  f"code={elsewhere.get('error', {}).get('code')}")
            check("[win] 白名单外新建目录 POLICY_DENIED",
                  not elsewhere["ok"] and elsewhere["error"]["code"] == "POLICY_DENIED")
        finally:
            client.close()

        # ---------- 审计日志 ----------
        audit_text = open(audit_log, encoding="utf-8").read()
        audit_lines = [ln for ln in audit_text.splitlines() if ln.strip()]
        print(f"audit log lines: {len(audit_lines)}")
        print(f"audit sample: {audit_lines[0] if audit_lines else '(empty)'}")
        check("审计日志有记录（每次工具调用一行）", len(audit_lines) >= 15)
        check("审计日志不含参数内容（工程名 SmokeProject）", "SmokeProject" not in audit_text)
        parsed = [json.loads(ln) for ln in audit_lines]
        check("审计行含 operationId/tool/risk/ok/durationMs",
              all(all(k in e for k in ("operationId", "tool", "risk", "ok", "durationMs"))
                  for e in parsed if e.get("kind") == "tool"))
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

    print()
    if FAILURES:
        print(f"SMOKE FAILED: {len(FAILURES)} 项未通过：{FAILURES}")
        return 1
    print("SMOKE PASSED: 全部断言通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
