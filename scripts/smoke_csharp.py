"""Check run_csharp without CRM: compile, run, errors, timeout and dry-run counting.

Usage: python scripts/smoke_csharp.py publish/D365.OnPrem.McpServer.exe
"""
import json, os, subprocess, sys
import tempfile
exe, d = sys.argv[1], tempfile.mkdtemp(prefix='d365-smoke-')
os.makedirs(d, exist_ok=True)
json.dump({"ActiveProfile": "Local", "ManagerPort": 8959, "Profiles": [
    {"Name": "Local", "Url": "http://127.0.0.1:8974/", "AuthType": "AD", "UseWindowsLogin": True, "ReadOnly": False, "BackupMode": "off"}]},
    open(os.path.join(d, "settings.json"), "w"))
p = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=dict(os.environ, D365_SETTINGS_DIR=d), text=True, encoding="utf-8")
n = 0
def call(method, params=None, notify=False):
    global n
    m = {"jsonrpc": "2.0", "method": method}
    if params is not None: m["params"] = params
    if not notify: n += 1; m["id"] = n
    p.stdin.write(json.dumps(m) + "\n"); p.stdin.flush()
    if notify: return
    while True:
        r = json.loads(p.stdout.readline())
        if r.get("id") == n: return r
call("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}}); call("notifications/initialized", notify=True)
def tool(args):
    r = call("tools/call", {"name": "run_csharp", "arguments": args})["result"]
    return r.get("isError"), r["content"][0]["text"]
fails = 0
def check(label, ok, detail):
    global fails
    print(("PASS " if ok else "FAIL ") + label + ("" if ok else " :: " + detail[:700])); fails += 0 if ok else 1
e, t = tool({"code": "var ids = Args[\"ids\"].ToObject<List<int>>();\nLog(\"sum \" + ids.Sum());\nLog(new { DryRun });\nreturn ids.Count;", "args": {"ids": [1, 2, 3]}, "name": "calc"})
r = json.loads(t) if not e else {}
check("compiles, runs, Args, Log, ReturnValue", not e and r.get("Passed") and r.get("ReturnValue") == 3 and r["Log"][0] == "sum 6" and "Next" in r, t)
check("run folder kept", not e and os.path.exists(os.path.join(r.get("Folder", ""), "script.csx")) and os.path.exists(os.path.join(r["Folder"], "log.txt")), t)
e, t = tool({"code": "int x = \"text\";"})
check("compile errors reported", "does not compile" in t and "CS0029" in t, t)
e, t = tool({"code": "throw new InvalidOperationException(\"boom\");"})
check("runtime errors reported", "boom" in t and '"Passed":false' in t, t)
e, t = tool({"code": "while (true) { }", "timeoutSeconds": 10})
check("timeout stops the script", "stopped after 10 seconds" in t, t)
e, t = tool({"code": "Service.Create(new Entity(\"account\"));", "dryRun": True, "timeoutSeconds": 60})
r = json.loads(t) if t.startswith("{") else {}
check("dry run create counted without a connection", r.get("Passed") and r["Changes"]["Created"] == 1, t)
p.stdin.close(); p.terminate()
print("FAILURES", fails)
sys.exit(1 if fails else 0)
