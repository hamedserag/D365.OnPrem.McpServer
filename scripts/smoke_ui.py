"""Run run_ui_test end to end against a fake CRM and ADFS in the installed Edge (no CRM needed).

Usage: python scripts/smoke_ui.py publish/D365.OnPrem.McpServer.exe
Needs org.fake.test and sts.fake.test pointing at 127.0.0.1 (hosts file) and openssl on PATH.
"""
import html, http.server, json, os, shutil, ssl, subprocess, sys, tempfile, threading, urllib.parse as u

EXE = sys.argv[1]
PORT = 8443
PASSWORD = 'p&ss w"rd'
logins = []

FORM = """<html><body><div id="note"></div><button onclick="document.getElementById('note').innerText='Approved now'">Approve</button><script>
const values = {name: null}, level = {name: 'none'}, shown = {name: true, extra: false};
const attribute = f => f in values ? {getValue: () => values[f], setValue: v => values[f] = v, getAttributeType: () => 'string',
  getRequiredLevel: () => level[f] || 'none', fireOnChange: () => { if (values.name === 'vip') { level.name = 'required'; shown.extra = true; } }} : null;
setTimeout(() => window.Xrm = {Page: {getAttribute: attribute,
  getControl: f => f in shown ? {getVisible: () => shown[f], getDisabled: () => false} : null,
  ui: {tabs: {get: () => null}},
  data: {save: () => Promise.resolve(), entity: {getEntityName: () => 'account', getId: () => '{11111111-1111-1111-1111-111111111111}'}}}}, 300);
</script></body></html>"""


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        print("fake:", self.headers.get("Host"), self.command, self.path.split("?")[0], file=sys.stderr, flush=True)

    def reply(self, code, body="", headers=None):
        data = body.encode()
        self.send_response(code)
        for k, v in (headers or {}).items():
            self.send_header(k, v)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        host = self.headers["Host"].split(":")[0]
        cookies = self.headers.get("Cookie") or ""
        if host == "org.fake.test":
            if "session=good" in cookies:
                return self.reply(200, FORM)
            return self.reply(302, headers={"Location": "https://sts.fake.test:%d/adfs/ls/?wa=wsignin1.0" % PORT})
        if "token=good" in cookies:
            return self.reply(200, '<form method="post" action="https://org.fake.test:%d/token"><input type="hidden" name="wresult" value="t"/></form>'
                              "<script>document.forms[0].submit()</script>" % PORT)
        self.reply(200, '<form method="post"><input name="UserName" type="email"/><input name="Password" type="password"/></form>'
                   "<script>document.querySelector('[name=Password]').onkeydown = e => { if (e.key === 'Enter') document.forms[0].submit(); };</script>")

    def do_POST(self):
        fields = dict(u.parse_qsl(self.rfile.read(int(self.headers.get("Content-Length") or 0)).decode()))
        if self.headers["Host"].startswith("org."):
            return self.reply(302, headers={"Location": "/main.aspx", "Set-Cookie": "session=good; path=/; secure"})
        logins.append(fields)
        if (fields.get("UserName"), fields.get("Password")) not in (("DOM\\user", PASSWORD), ("DOM\\agent", "agent-pass-1"), ("DOM\\user", "admin-pass-2")):
            return self.reply(200, '<span id="errorText">Incorrect user ID or password.</span><form><input name="UserName"/><input type="password"/></form>')
        self.reply(302, headers={"Location": "/adfs/ls/?wa=wsignin1.0", "Set-Cookie": "token=good; path=/; secure"})


work = tempfile.mkdtemp()
subprocess.check_call(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", os.path.join(work, "k.pem"),
                       "-out", os.path.join(work, "c.pem"), "-days", "2", "-subj", "/CN=fake.test"],
                      stderr=subprocess.DEVNULL, env=dict(os.environ, MSYS_NO_PATHCONV="1"))
server = http.server.ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
tls.load_cert_chain(os.path.join(work, "c.pem"), os.path.join(work, "k.pem"))
server.socket = tls.wrap_socket(server.socket, server_side=True)
threading.Thread(target=server.serve_forever, daemon=True).start()


def call(arguments, extra=None):
    env = dict(os.environ, D365_MANAGER_DISABLED="true", D365_SETTINGS_DIR=work, D365_OUTPUT_DIR=work,
               D365_URL="https://org.fake.test:%d" % PORT, D365_AUTH_TYPE="IFD", D365_USERNAME="DOM\\user",
               D365_PASSWORD=PASSWORD, D365_IGNORE_SSL_ERRORS="true", NO_PROXY="*")
    env.pop("D365_TOOLS", None)
    env.pop("D365_PROFILE", None)
    env.pop("D365_READ_ONLY", None)
    env.update(extra or {})
    p = subprocess.Popen([EXE], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=None, env=env, text=True, encoding="utf-8")
    def send(obj):
        p.stdin.write(json.dumps(obj) + "\n")
        p.stdin.flush()
    def read(want):
        while True:
            line = p.stdout.readline()
            if not line:
                raise RuntimeError("server exited")
            message = json.loads(line)
            if message.get("id") == want:
                return message
    timer = threading.Timer(120, p.kill)
    timer.start()
    try:
        send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "1"}}})
        read(1)
        send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        send({"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "run_ui_test", "arguments": arguments}})
        result = read(2)["result"]
        return result.get("isError", False), result["content"][0]["text"]
    finally:
        timer.cancel()
        p.kill()


def check(label, ok, detail):
    print(("PASS " if ok else "FAIL ") + label + ("" if ok else " :: " + detail))
    if not ok:
        sys.exit(1)


steps = [{"open": {"entity": "account"}},
         {"expectRequired": {"field": "name", "level": "none"}},
         {"expectVisible": {"field": "extra", "visible": False}},
         {"set": {"field": "name", "value": "vip"}},
         {"expectValue": {"field": "name", "equals": "vip"}},
         {"expectRequired": {"field": "name", "level": "required"}},
         {"expectVisible": {"field": "extra", "visible": True}},
         {"expectDisabled": {"field": "name", "disabled": False}},
         {"click": {"text": "Approve"}},
         {"expectNotification": {"contains": "Approved now"}},
         {"expectText": {"contains": "Approved now"}},
         {"save": {}}]
error, text = call({"name": "smoke", "save": True, "test": {"steps": steps}})
check("sign-in and all steps", not error and json.loads(text)["Passed"] and json.loads(text)["SavedRecordId"].startswith("1111"), text)
check("password not in result", PASSWORD not in text, "leaked")
error, text = call({"name": "smoke"})
check("saved test reruns", not error and json.loads(text)["Passed"], text)
error, text = call({"test": {"steps": [{"open": {"entity": "account"}}, {"expectValue": {"field": "name", "equals": "other"}}]}, "timeoutSeconds": 10})
result = json.loads(text)
check("failure is reported with a screenshot", not result["Passed"] and "value is" in result["Error"] and os.path.exists(result["Screenshot"]), text)
error, text = call({"name": "smoke", "record": True})
report = json.loads(text).get("Report", "")
page = open(report, encoding="utf-8").read() if os.path.exists(report) else ""
check("recording: a picture per step and a report", page.count("<figure") == len(steps) and "PASSED" in page
      and len([f for f in os.listdir(os.path.dirname(report)) if f.endswith(".png")]) == len(steps), text)
del logins[:]
error, text = call({"name": "smoke", "timeoutSeconds": 10}, {"D365_PASSWORD": "wrong"})
check("wrong password tried once", "Incorrect user ID" in text and len(logins) == 1, text + " logins=%d" % len(logins))
error, text = call({"name": "smoke"}, {"D365_READ_ONLY": "true"})
check("read-only refuses", error and "read-only" in text, text)
# test users: a profile in settings.json, passwords in Windows Credential Manager
json.dump({"ActiveProfile": "ci", "Profiles": [{"Name": "ci", "Url": "https://org.fake.test:%d" % PORT, "AuthType": "IFD", "Username": "DOM\\user",
           "ReadOnly": False, "IgnoreSslErrors": True, "TestUsers": [{"Key": "agent", "Domain": "DOM", "Username": "agent"}]}]},
          open(os.path.join(work, "settings.json"), "w"))
targets = {"D365McpServer:ci": ("DOM\\user", "admin-pass-2"), "D365McpServer:ci:test:agent": ("DOM\\agent", "agent-pass-1")}
for target, (user, secret) in targets.items():
    done = subprocess.run(["cmdkey", "/generic:" + target, "/user:" + user, "/pass:" + secret], capture_output=True, text=True)
    check("credential saved " + target, done.returncode == 0, done.stdout + done.stderr)
try:
    del logins[:]
    error, text = call({"record": True, "test": {"steps": [
        {"as": {"user": "agent"}}, {"open": {"entity": "account"}}, {"save": {}},
        {"as": {"user": "admin"}}, {"open": {"entity": "account", "id": "$saved"}},
        {"as": {"user": "agent"}}, {"expectValue": {"field": "name", "equals": None}}]}})
    result = json.loads(text)
    check("two users in one test", not error and result["Passed"], text)
    check("each user signs in once, in turn", [l["UserName"] for l in logins] == ["DOM\\agent", "DOM\\user"], str(logins))
    check("report names the user", "[agent] 2. open" in open(result["Report"], encoding="utf-8").read(), text)
    check("test passwords not in result", "agent-pass" not in text, "leaked")
    error, text = call({"test": {"steps": [{"as": {"user": "nobody"}}]}})
    check("unknown test user is refused", error and "not a test user" in text, text)
finally:
    for target in targets:
        subprocess.call(["cmdkey", "/delete:" + target], stdout=subprocess.DEVNULL)
shutil.rmtree(work, ignore_errors=True)
print("UI smoke PASS")
