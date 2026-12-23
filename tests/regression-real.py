#!/usr/bin/env python3
"""eplan-mcp 真机回归集（Windows + 真实 EPLAN）。

在白名单目录下新建带时间戳的沙盒工程，依次验证：
capabilities(real) -> project_create -> circuit_start_stop ->
drawing_validate(0 error) -> check_run(0 error) -> function_find ->
export_pdf -> export_bom(含完整性汇总)。

用法（Windows，Server/Worker 已安装）：
  python tests/regression-real.py [server_exe] [allowed_root]
默认 server_exe 为 %LOCALAPPDATA%\\eplan-mcp\\EplanMcp.Server.exe，
allowed_root 为 C:\\EPLAN_Projects。退出码 0 = 全部通过。
注意：只新建沙盒工程，不改既有工程；不删除任何东西。
"""
import datetime
import json
import os
import queue
import subprocess
import sys
import threading

SERVER = sys.argv[1] if len(sys.argv) > 1 else os.path.join(
    os.environ.get("LOCALAPPDATA", ""), "eplan-mcp", "EplanMcp.Server.exe")
ROOT = sys.argv[2] if len(sys.argv) > 2 else r"C:\EPLAN_Projects"
FAILURES = []


def check(label, condition, detail=""):
    print(f"[{'PASS' if condition else 'FAIL'}] {label}"
          + (f" -- {detail}" if detail else ""))
    if not condition:
        FAILURES.append(label)


class McpClient:
    def __init__(self, env_extra):
        env = dict(os.environ)
        env.update(env_extra)
        self.proc = subprocess.Popen(
            [SERVER], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL, env=env, text=True, encoding="utf-8")
        self.lines = queue.Queue()
        threading.Thread(target=self._pump, daemon=True).start()
        self.next_id = 0

    def _pump(self):
        for line in self.proc.stdout:
            line = line.strip()
            if line:
                self.lines.put(line)

    def request(self, method, params=None, timeout=660):
        self.next_id += 1
        rid = self.next_id
        self.proc.stdin.write(json.dumps(
            {"jsonrpc": "2.0", "id": rid, "method": method,
             "params": params or {}}) + "\n")
        self.proc.stdin.flush()
        while True:
            msg = json.loads(self.lines.get(timeout=timeout))
            if msg.get("id") == rid:
                return msg

    def initialize(self):
        resp = self.request("initialize", {
            "protocolVersion": "2025-03-26", "capabilities": {},
            "clientInfo": {"name": "regression-real", "version": "0.4.0"}})
        self.proc.stdin.write(json.dumps(
            {"jsonrpc": "2.0", "method": "notifications/initialized"}) + "\n")
        self.proc.stdin.flush()
        return resp

    def call_tool(self, name, arguments=None):
        resp = self.request("tools/call",
                            {"name": name, "arguments": arguments or {}})
        if "error" in resp:
            raise AssertionError(f"{name} MCP error: {resp['error']}")
        for item in resp["result"].get("content", []):
            if item.get("type") == "text":
                return json.loads(item["text"])
        return resp["result"].get("structuredContent", {})


def main():
    stamp = datetime.datetime.now().strftime("%Y%m%d%H%M%S")
    name = f"Regression_{stamp}"
    client = McpClient({
        "EPLAN_MCP_ALLOWED_ROOTS": ROOT,
        "EPLAN_MCP_ALLOW_MOCK": "0",
        "EPLAN_MCP_TIMEOUT_SEC": "600",
    })
    client.initialize()
    tools = client.request("tools/list")["result"]["tools"]
    check("tools/list = 30", len(tools) == 30, f"count={len(tools)}")

    caps = client.call_tool("eplan_capabilities")
    result = caps.get("result", {})
    check("capabilities real", caps.get("ok") and result.get("mode") == "real",
          json.dumps(result.get("support", {}), ensure_ascii=False))

    created = client.call_tool("eplan_project_create",
                               {"name": name, "directory": ROOT})
    check("project_create ok", created.get("ok"),
          json.dumps(created.get("error", {}), ensure_ascii=False))
    project_path = created["result"]["projectPath"]

    circuit = client.call_tool("eplan_circuit_start_stop", {
        "project_path": project_path, "page_name": "+EAA/2"})
    check("circuit_start_stop ok", circuit.get("ok"),
          json.dumps(circuit.get("error", {}), ensure_ascii=False))

    validate = client.call_tool("eplan_drawing_validate",
                                {"project_path": project_path})
    v = validate.get("result", {})
    check("drawing_validate 0 error", validate.get("ok") and v.get("errorCount") == 0,
          f"errors={v.get('errorCount')} warnings={v.get('warningCount')} "
          f"partBinding={v.get('partBinding')}")

    checkrun = client.call_tool("eplan_check_run",
                                {"project_path": project_path})
    c = checkrun.get("result", {})
    check("check_run 0 error", checkrun.get("ok") and c.get("errorCount", 0) == 0,
          f"errors={c.get('errorCount')} warnings={c.get('warningCount')}")

    found = client.call_tool("eplan_function_find", {
        "project_path": project_path, "query": "KM1"})
    check("function_find KM1 >= 3",
          found.get("ok") and found["result"]["totalMatched"] >= 3)

    pdf = client.call_tool("eplan_export_pdf", {
        "project_path": project_path,
        "output_path": os.path.join(ROOT, name + ".pdf")})
    check("export_pdf ok", pdf.get("ok"),
          json.dumps(pdf.get("error", {}), ensure_ascii=False))

    bom = client.call_tool("eplan_export_bom", {
        "project_path": project_path,
        "output_path": os.path.join(ROOT, name + "-bom.csv")})
    check("export_bom ok 且有完整性汇总",
          bom.get("ok") and "bomIntegrity" in bom.get("result", {}),
          json.dumps(bom.get("result", {}).get("bomIntegrity", {}),
                     ensure_ascii=False))

    print(f"sandbox project: {project_path}")
    if FAILURES:
        print(f"REGRESSION FAILED: {FAILURES}")
        return 1
    print("REGRESSION PASSED: 全部通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
