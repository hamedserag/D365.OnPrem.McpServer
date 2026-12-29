"""Local end-to-end check of custom-screen steps, evaluate and ui_session against a fake CRM on 127.0.0.1 (Windows sign-in, no ADFS).

Usage: python scripts/smoke_live.py publish/D365.OnPrem.McpServer.exe
"""
import http.server, json, os, subprocess, sys, threading
import tempfile
exe, d = sys.argv[1], tempfile.mkdtemp(prefix='d365-smoke-')
PORT = 8973
os.makedirs(d, exist_ok=True)
json.dump({"ActiveProfile": "Local", "ManagerPort": 8958, "Profiles": [{"Name": "Local", "Url": f"http://127.0.0.1:{PORT}/", "AuthType": "AD",
           "UseWindowsLogin": True, "ReadOnly": False, "BackupMode": "off"}]}, open(os.path.join(d, "settings.json"), "w"))

FORM = """<html><body><h1>Account</h1><script>const values={name:'Contoso'};
window.Xrm={Page:{getAttribute:f=>f in values?{getValue:()=>values[f],setValue:v=>values[f]=v,getAttributeType:()=>'string',fireOnChange(){}}:null,
data:{entity:{getEntityName:()=>'account',getId:()=>'{22222222-2222-2222-2222-222222222222}'}}}};</script></body></html>"""
CUSTOM = """<html><body><h1>Escalation</h1><iframe name="inner" src="/WebResources/new_/inner.html"></iframe></body></html>"""
INNER = """<html><body><label for="r">Reason</label><input id="r" placeholder="Why">
<label for="lvl">Level</label><select id="lvl"><option value="1">Tier 1</option><option value="2">Tier 2</option></select>
<label><input type="checkbox" id="u"> Urgent</label><button onclick="go()">Escalate</button><div id="out" role="status"></div>
<div id="spin">Loading</div><script>setTimeout(()=>document.getElementById('spin').remove(),800);
function go(){document.getElementById('out').innerText='Sent '+r.value+' '+lvl.value+' '+u.checked}</script></body></html>"""

class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        path = self.path.split("?")[0]
        body = INNER if path.endswith("inner.html") else CUSTOM if path.endswith("custom.html") else FORM
        data = body.encode(); self.send_response(200); self.send_header("Content-Type", "text/html"); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)
srv = http.server.ThreadingHTTPServer(("127.0.0.1", PORT), H); threading.Thread(target=srv.serve_forever, daemon=True).start()

env = dict(os.environ, D365_SETTINGS_DIR=d)
p = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=open(os.path.join(d, "err.txt"), "w"), env=env, text=True, encoding="utf-8")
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
def tool(name, args):
    r = call("tools/call", {"name": name, "arguments": args})["result"]
    return r.get("isError"), r["content"][0]["text"]
fails = 0
def check(label, ok, detail):
    global fails
    print(("PASS " if ok else "FAIL ") + label + ("" if ok else " :: " + detail[:600])); fails += 0 if ok else 1

custom = [{"navigate": {"webResource": "new_/custom.html", "data": "x=1"}},
          {"expectElement": {"role": "heading", "name": "Escalation"}},
          {"waitFor": {"text": "Loading", "frame": "inner", "state": "hidden"}},
          {"type": {"label": "Reason", "frame": "inner", "value": "VIP caller"}},
          {"select": {"label": "Level", "frame": "inner", "option": "Tier 2"}},
          {"check": {"label": "Urgent", "frame": "inner"}},
          {"expectElement": {"placeholder": "Why", "frame": "inner", "value": "VIP caller"}},
          {"click": {"text": "Escalate", "frame": "inner"}},
          {"expectElement": {"role": "status", "frame": "inner", "text": "Sent VIP caller 2 true"}},
          {"evaluate": {"script": "document.getElementById('out').innerText", "frame": "inner", "equals": "Sent VIP caller 2 true", "saveAs": "sent"}},
          {"type": {"label": "Reason", "frame": "inner", "value": "again: {{sent}}"}},
          {"expectElement": {"label": "Reason", "frame": "inner", "value": "again: Sent VIP caller 2 true"}}]
e, t = tool("run_ui_test", {"test": {"suite": "Local", "steps": custom}, "name": "custom-screen", "timeoutSeconds": 15})
check("custom screen + evaluate + saveAs", not e and json.loads(t)["Passed"], t)
e, t = tool("run_ui_test", {"test": {"steps": [{"open": {"entity": "account"}}, {"evaluate": {"script": "return Xrm.Page.getAttribute('name').getValue();"}}]}, "timeoutSeconds": 15, "record": False})
check("evaluate in form returns value", not e and json.loads(t).get("Values", {}).get("2") == "Contoso", t)
e, t = tool("run_ui_test", {"test": {"steps": [{"navigate": {"webResource": "new_/custom.html"}}, {"click": {"text": "Escalate", "frame": "nope"}}]}, "timeoutSeconds": 5, "record": False})
check("unknown frame lists frames", "Frames on the page" in t and "inner" in t, t)
e, t = tool("run_ui_test", {"test": {"steps": [{"navigate": {"url": "https://example.com/"}}]}, "timeoutSeconds": 5, "record": False})
check("navigate refuses other sites", "only opens pages of the organization" in t, t)
e, t = tool("run_ui_test", {"test": {"steps": [{"open": {"entity": "account"}}, {"manual": {"instruction": "x"}}]}, "timeoutSeconds": 5, "record": False})
check("manual needs show", "needs the browser on screen" in t, t)

e, t = tool("ui_session", {"action": "start", "show": False}); check("session start", not e, t)
e, t = tool("ui_session", {"action": "do", "steps": [{"navigate": {"webResource": "new_/custom.html"}}]})
check("session do + outline", not e and "Escalate" in t and "frame inner" in t, t)
e, t = tool("ui_session", {"action": "do", "steps": [{"type": {"label": "Reason", "frame": "inner", "value": "live"}}, {"click": {"text": "Escalate", "frame": "inner"}}], "look": "none"})
check("session keeps the page between calls", not e and json.loads(t)["Passed"], t)
e, t = tool("ui_session", {"action": "look", "frame": "inner"}); check("look one frame", "Sent live" in t, t)
e, t = tool("ui_session", {"action": "look", "look": "screenshot"}); check("look screenshot", not e and os.path.exists(json.loads(t)["Screenshot"]), t)
e, t = tool("ui_session", {"action": "save", "name": "live-escalate", "suite": "Local"}); check("session save", not e and json.loads(t)["Steps"] == 3, t)
e, t = tool("ui_session", {"action": "end"}); check("session end", not e and json.loads(t)["Ended"], t)
e, t = tool("run_ui_test", {"name": "live-escalate", "timeoutSeconds": 15}); check("saved session reruns", not e and json.loads(t)["Passed"], t)
e, t = tool("ui_session", {"action": "do", "steps": []}); check("do without session", "No live session" in t, t)
p.stdin.close(); p.terminate(); srv.shutdown()
print("FAILURES", fails)
sys.exit(1 if fails else 0)
