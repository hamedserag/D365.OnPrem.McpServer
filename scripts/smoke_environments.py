"""Check environment tags and write access without CRM: old settings files, PROD writes on and off, D365_ENVIRONMENT.

Usage: python scripts/smoke_environments.py publish/D365.OnPrem.McpServer.exe
run_csharp with dryRun=false is the probe: it needs a writable profile, but a script that never uses Service needs no CRM.
"""
import json, os, subprocess, sys, tempfile, time, urllib.error, urllib.request

exe = os.path.abspath(sys.argv[1])
fails = 0


def check(label, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + label + ("" if ok else " :: " + str(detail)[:700]))
    fails += 0 if ok else 1


class Server:
    def __init__(self, folder, **extra):
        env = {k: v for k, v in os.environ.items() if not k.startswith("D365_")}
        env.update(D365_SETTINGS_DIR=folder, **extra)
        self.n = 0
        self.p = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, text=True, encoding="utf-8")
        self.rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}})
        self.send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def send(self, message):
        self.p.stdin.write(json.dumps(message) + "\n")
        self.p.stdin.flush()

    def rpc(self, method, params):
        self.n += 1
        self.send({"jsonrpc": "2.0", "id": self.n, "method": method, "params": params})
        while True:
            r = json.loads(self.p.stdout.readline())
            if r.get("id") == self.n:
                return r

    def tool(self, name, args=None):
        r = self.rpc("tools/call", {"name": name, "arguments": args or {}})["result"]
        return bool(r.get("isError")), r["content"][0]["text"]

    def write(self):
        return self.tool("run_csharp", {"code": "return 1;", "dryRun": False})

    def close(self):
        self.p.kill()
        self.p.wait()


def folder(settings=None):
    d = tempfile.mkdtemp(prefix="d365-smoke-")
    if settings:
        json.dump(settings, open(os.path.join(d, "settings.json"), "w"))
    return d


def profile(name, **more):
    return dict({"Name": name, "Url": "http://127.0.0.1:9/" + name, "AuthType": "AD", "UseWindowsLogin": True, "BackupMode": "off"}, **more)


# A file from before environment tags: nothing becomes writable by itself.
old = folder({"ActiveProfile": "OldProd", "ManagerPort": 8961, "Profiles": [
    profile("OldProd", Production=True, ReadOnly=False), profile("OldDev", ReadOnly=False), profile("OldUnset")]})
a = Server(old)
_, text = a.tool("list_profiles")
seen = {p["Name"]: (p["Environment"], p["ReadOnly"]) for p in json.loads(text)["Profiles"]}
check("old settings keep their access", seen == {"OldProd": ("PROD", True), "OldDev": (None, False), "OldUnset": (None, True)}, text)
error, text = a.write()
check("old production profile still refuses writes", error and "is blocked" in text and "PROD (OldProd)" in text, text)

# The manager page API.
url = open(os.path.join(old, "manager-url.txt")).read().strip()
base, token = url.split("/?t=")


def api(method, path, body=None):
    req = urllib.request.Request(base + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"X-Manager-Token": token, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            return r.status, json.load(r)
    except urllib.error.HTTPError as ex:
        return ex.code, json.load(ex)


def save(p, original=None):
    return api("PUT", "/api/profiles", {"originalName": original, "profile": p, "password": None})


status, reply = save(profile("NewProd", Environment="PROD", ReadOnly=None))
check("a PROD profile needs an explicit choice", status == 400 and "Choose the access" in reply["error"], reply)
status, reply = save(profile("NewDev", Environment="dev"))
check("an unknown tag is refused", save(profile("Bad", Environment="LIVE"))[0] == 400)
state = {p["Name"]: p for p in api("GET", "/api/state")[1]["profiles"]}
check("a new DEV profile is writable by default", status == 200 and state["NewDev"]["Environment"] == "DEV" and state["NewDev"]["EffectiveReadOnly"] is False, state)
check("a refused profile is not saved", "NewProd" not in state and "Bad" not in state, list(state))

b = Server(old, D365_MANAGER_DISABLED="true")  # a second running server, such as another Claude window
forced = Server(old, D365_MANAGER_DISABLED="true", D365_READ_ONLY="true")
status, reply = save(profile("OldProd", Environment="PROD", ReadOnly=False), "OldProd")
error, text = a.write()
check("PROD writes work once allowed, and the result names PROD", status == 200 and not error and json.loads(text).get("Environment") == "PROD (OldProd)", text)
error, text = b.write()
check("the other running server sees it too", not error, text)
error, text = forced.write()
check("D365_READ_ONLY=true still wins", error and "D365_READ_ONLY=true" in text, text)
error, text = a.tool("run_csharp", {"dryRun": False, "args": {"file": os.path.join(old, "settings.json")}, "code":
    "var f = (string)Args[\"file\"]; var j = JObject.Parse(System.IO.File.ReadAllText(f));"
    "foreach (var p in j[\"Profiles\"]) p[\"ReadOnly\"] = true; System.IO.File.WriteAllText(f, j.ToString());"
    "Service.Create(new Entity(\"account\"));"})
check("turning writes off stops a script that is already running", "is blocked" in text and '"Created":0' in text, text)
time.sleep(0.05)
save(profile("OldProd", Environment="PROD", ReadOnly=True), "OldProd")
for label, server in (("this server", a), ("the other running server", b)):
    error, text = server.write()
    check("turning PROD writes off stops " + label, error and "is blocked" in text, text)
saved = json.load(open(os.path.join(old, "settings.json")))
check("an older server would still see production", saved["SettingsVersion"] == 2 and next(p for p in saved["Profiles"] if p["Name"] == "OldProd")["Production"] is True, saved)
# Tools that name another profile: its own access applies, not the active profile's (which is read-only PROD here).
error, text = b.tool("publish_all_customizations", {"profile": "OldProd"})
check("a named read-only profile refuses writes", error and "PROD (OldProd)" in text and "is blocked" in text, text)
save(profile("NewDev", Environment="DEV", ReadOnly=False), "NewDev")  # the script above made every profile read-only
error, text = b.tool("publish_all_customizations", {"profile": "NewDev"})
check("a named writable profile is not blocked by the active one", error and "is blocked" not in text, text)
error, text = b.tool("query_records", {"fetchXml": "<fetch><entity name='account'/></fetch>", "profile": "Nope"})
check("an unknown profile is refused", error and "'Nope' not found" in text, text)
error, text = b.tool("compare_environments", {"profiles": ["NewDev", "OldProd"]})
r = json.loads(text) if not error else {}
check("unreachable environments are reported one by one", [bool(e.get("Error")) for e in r.get("Environments", [])] == [True, True] and "Solutions" not in r, text)
error, text = b.tool("diff_component", {"sourceProfile": "NewDev", "targetProfile": "OldProd", "componentType": "Form", "component": "account/Information"})
check("diff_component names the environment it cannot reach", error and "DEV (NewDev)" in text, text)
for s in (a, b, forced):
    s.close()

# Test users: copy, skip, move, and the read-only target. The passwords are throwaway entries in Windows Credential Manager.
users = [{"Key": "agent", "Domain": "DOM", "Username": "agent"}, {"Key": "boss", "Domain": "DOM", "Username": "boss"}, {"Key": "nopass", "Domain": "DOM", "Username": "nopass"}]
t = folder({"SettingsVersion": 2, "ActiveProfile": "TuDev", "ManagerPort": 8962, "Profiles": [
    profile("TuDev", Environment="DEV", ReadOnly=False, TestUsers=users), profile("TuQa", Environment="QA", ReadOnly=False), profile("TuProd", Environment="PROD", ReadOnly=True)]})
targets = ["D365McpServer:%s:test:%s" % (p, k) for p in ("TuDev", "TuQa") for k in ("agent", "boss")]


def stored(target):
    return "LegacyGeneric:target=" + target in subprocess.run(["cmdkey", "/list"], capture_output=True, text=True).stdout


def saved_users():
    return {p["Name"]: sorted(u["Key"] for u in p["TestUsers"]) for p in json.load(open(os.path.join(t, "settings.json")))["Profiles"]}


try:
    for target in targets[:2]:
        subprocess.run(["cmdkey", "/generic:" + target, "/user:DOM\\x", "/pass:smoke-pass-1"], stdout=subprocess.DEVNULL, check=True)
    s = Server(t, D365_MANAGER_DISABLED="true")
    error, text = s.tool("transfer_test_users", {"fromProfile": "TuDev", "toProfile": "TuQa"})
    r = json.loads(text) if not error else {}
    check("copy test users with passwords", r.get("Users") == ["agent", "boss"] and [x["User"] for x in r["Skipped"]] == ["nopass"]
          and saved_users()["TuQa"] == ["agent", "boss"] and saved_users()["TuDev"] == ["agent", "boss", "nopass"] and all(stored(x) for x in targets), text)
    check("test passwords are not in the result", "smoke-pass" not in text)
    error, text = s.tool("transfer_test_users", {"fromProfile": "TuDev", "toProfile": "TuQa", "users": ["agent"], "move": True})
    check("an existing short name is skipped and kept", not error and not json.loads(text)["Users"] and stored(targets[0]) and "agent" in saved_users()["TuDev"], text)
    error, text = s.tool("transfer_test_users", {"fromProfile": "TuDev", "toProfile": "TuQa", "users": ["agent"], "move": True, "replace": True})
    check("move removes it from the source", not error and saved_users()["TuDev"] == ["boss", "nopass"] and not stored(targets[0]) and stored(targets[2]), text)
    error, text = s.tool("transfer_test_users", {"fromProfile": "TuDev", "toProfile": "TuProd"})
    check("a read-only target is refused", error and "PROD (TuProd) is read-only" in text and saved_users()["TuProd"] == [], text)
    s.close()
finally:
    for target in targets:
        subprocess.call(["cmdkey", "/delete:" + target], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

# Without profiles.
for label, extra, writable in (("DEV", {"D365_ENVIRONMENT": "DEV"}, True), ("PROD without a choice", {"D365_ENVIRONMENT": "production"}, False),
                               ("PROD with D365_READ_ONLY=false", {"D365_ENVIRONMENT": "PROD", "D365_READ_ONLY": "false"}, True)):
    s = Server(folder(), D365_MANAGER_DISABLED="true", D365_URL="http://127.0.0.1:9/Org", **extra)
    error, text = s.write()
    check("D365_ENVIRONMENT " + label, error != writable, text)
    s.close()

print("FAILURES", fails)
sys.exit(1 if fails else 0)
