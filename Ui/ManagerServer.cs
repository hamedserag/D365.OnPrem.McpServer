using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Hosting;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Ui
{
    /// <summary>
    /// The manager page: http://localhost:&lt;port&gt;/?t=&lt;token&gt;, served only while the MCP server runs.
    /// Localhost only, Host header checked (DNS rebinding), and every API call needs the secret token.
    /// </summary>
    public sealed class ManagerServer : IHostedService, IDisposable
    {
        private readonly SettingsStore _store;
        private readonly CrmConnection _conn;
        private readonly BackupStore _backups;
        private readonly ActivityLog _activity;
        private readonly UiRunStore _runs;
        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private string _token;

        public ManagerServer(SettingsStore store, CrmConnection conn, BackupStore backups, ActivityLog activity, UiRunStore runs)
        {
            _runs = runs;
            _store = store;
            _conn = conn;
            _backups = backups;
            _activity = activity;
        }

        public int Port { get; private set; }
        public string Url => Port > 0 ? $"http://localhost:{Port}/?t={_token}" : null;
        public string StartError { get; private set; }

        /// <summary>Link into the test player; the fragment picks a suite, case, run or step. Null while the page is off.</summary>
        public string PlayerUrl(string fragment = null) =>
            Port > 0 ? $"http://localhost:{Port}/player?t={_token}" + (string.IsNullOrEmpty(fragment) ? "" : "#" + fragment) : null;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("D365_MANAGER_DISABLED"), "true", StringComparison.OrdinalIgnoreCase))
                return Task.CompletedTask;
            try
            {
                _token = LoadOrCreateToken();
                // 8765 was the old default and is also Local CodeBuddy's port; move off it. D365_MANAGER_PORT overrides.
                var first = int.TryParse(Environment.GetEnvironmentVariable("D365_MANAGER_PORT"), out var envPort) && envPort >= 1024 && envPort <= 65000
                    ? envPort : (_store.Current.ManagerPort == 8765 ? 8790 : _store.Current.ManagerPort);
                for (var port = first; port < first + 10 && _listener == null; port++)
                {
                    var l = new HttpListener();
                    l.Prefixes.Add($"http://localhost:{port}/");
                    try { l.Start(); _listener = l; Port = port; }
                    catch (HttpListenerException) { try { l.Close(); } catch { } }
                }
                if (_listener == null) { StartError = $"No free port between {first} and {first + 9}."; return Task.CompletedTask; }
                File.WriteAllText(Path.Combine(_store.Directory, "manager-url.txt"), Url);
                _cts = new CancellationTokenSource();
                Task.Run(() => Loop(_cts.Token));
            }
            catch (Exception ex)
            {
                StartError = ex.Message; // the MCP server keeps working without the page
            }
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Dispose();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); _listener?.Close(); } catch { }
            _listener = null;
        }

        private string LoadOrCreateToken()
        {
            var path = Path.Combine(_store.Directory, "manager-token");
            if (File.Exists(path))
            {
                var t = File.ReadAllText(path).Trim();
                if (t.Length >= 32) return t;
            }
            var bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var token = Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            File.WriteAllText(path, token);
            return token;
        }

        private async Task Loop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => Handle(ctx));
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            try
            {
                res.Headers["X-Frame-Options"] = "DENY";
                res.Headers["X-Content-Type-Options"] = "nosniff";
                res.Headers["Referrer-Policy"] = "no-referrer";
                res.Headers["Cache-Control"] = "no-store";

                var host = req.Headers["Host"] ?? string.Empty;
                if (!req.IsLocal || (host != $"localhost:{Port}" && host != $"127.0.0.1:{Port}"))
                {
                    Send(res, 403, "text/plain", "Forbidden");
                    return;
                }
                var origin = req.Headers["Origin"];
                if (origin != null && origin != $"http://localhost:{Port}" && origin != $"http://127.0.0.1:{Port}")
                {
                    Send(res, 403, "text/plain", "Forbidden origin");
                    return;
                }

                var path = req.Url.AbsolutePath.TrimEnd('/');
                if (req.HttpMethod == "GET" && (path == "" || path == "/index.html" || path == "/player"))
                {
                    if (!TokenEquals(req.QueryString["t"]))
                    {
                        Send(res, 403, "text/html; charset=utf-8",
                            "<p style='font-family:sans-serif'>Open the manager with the link Claude gives you (ask Claude to <b>open the manager</b>), or the link in %APPDATA%\\D365McpServer\\manager-url.txt.</p>");
                        return;
                    }
                    res.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src data: blob:; base-uri 'none'; form-action 'none'";
                    Send(res, 200, "text/html; charset=utf-8", path == "/player" ? Player.Value : Page.Value);
                    return;
                }

                if (!path.StartsWith("/api/", StringComparison.Ordinal)) { Send(res, 404, "text/plain", "Not found"); return; }
                if (!TokenEquals(req.Headers["X-Manager-Token"])) { Json(res, 401, new JObject { ["error"] = "Missing or wrong token." }); return; }
                if (req.HttpMethod != "GET" && !(req.ContentType ?? string.Empty).StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                {
                    Json(res, 415, new JObject { ["error"] = "JSON body required." });
                    return;
                }

                if (req.HttpMethod == "GET" && (path == "/api/run-image" || path == "/api/run-gif"))
                {
                    var gif = path == "/api/run-gif";
                    var picture = gif ? File.ReadAllBytes(GifExport.Write(_runs, req.QueryString["id"])) : _runs.Image(req.QueryString["id"], req.QueryString["file"]);
                    res.StatusCode = 200;
                    res.ContentType = gif ? "image/gif" : "image/png";
                    res.ContentLength64 = picture.Length;
                    res.OutputStream.Write(picture, 0, picture.Length);
                    res.OutputStream.Close();
                    return;
                }

                var body = req.HttpMethod == "GET" ? null : ReadBody(req);
                Json(res, 200, Route(req.HttpMethod, path, req, body));
            }
            catch (Exception ex)
            {
                var msg = _conn.Scrub(ex is ArgumentException || ex is InvalidOperationException ? ex.Message : ex.GetType().Name + ": " + ex.Message);
                try { Json(res, 400, new JObject { ["error"] = msg }); } catch { }
            }
        }

        private JToken Route(string method, string path, HttpListenerRequest req, JObject body)
        {
            switch (method + " " + path)
            {
                case "GET /api/state": return State();

                case "PUT /api/profiles": return SaveProfile(body);
                case "DELETE /api/profiles": return DeleteProfile(Str(body, "name"));
                case "POST /api/profiles/test": return TestProfile(body);
                case "GET /api/runs":
                    _runs.ExpireIfDue();
                    return new JObject { ["runs"] = _runs.List(), ["tests"] = _runs.Tests(), ["live"] = _runs.Live(), ["retention"] = _runs.Retention() };
                case "GET /api/run-status": return new JObject { ["live"] = _runs.Live() };
                case "PUT /api/run-retention":
                    return _runs.SetRetention((int?)body["keepDays"] ?? 30, (int?)body["keepPerCase"] ?? 10, (bool?)body["keepReviewed"] ?? true);
                case "GET /api/run": return _runs.Get(req.QueryString["id"]);
                case "POST /api/run-review":
                    _runs.SetReview(Str(body, "id"), (int?)body["step"] ?? 0, (string)body["verdict"] ?? "", (string)body["comment"]);
                    return new JObject { ["ok"] = true };
                case "DELETE /api/runs":
                    // One run ({"id"}) or several ({"ids":[...]}), for the player's bulk delete.
                    if (body["ids"] is JArray ids) return new JObject { ["ok"] = true, ["deleted"] = _runs.DeleteMany(ids.Select(i => (string)i)) };
                    _runs.Delete(Str(body, "id"));
                    return new JObject { ["ok"] = true, ["deleted"] = 1 };
                case "PUT /api/test-users": return SaveTestUser(body);
                case "POST /api/test-users/transfer":
                    return TestUserTransfer.Run(_store, Str(body, "from"), Str(body, "to"), (body["keys"] as JArray)?.Select(k => (string)k), (bool?)body["replace"] == true, (bool?)body["move"] == true);
                case "DELETE /api/test-users": return DeleteTestUser(Str(body, "profile"), Str(body, "key"));
                case "POST /api/active": return SetActive(Str(body, "name"));

                case "PUT /api/backup-settings":
                    var bs = body.ToObject<BackupSettings>();
                    _store.Update(s => s.Backup = bs);
                    _backups.Enforce();
                    return new JObject { ["ok"] = true, ["warnings"] = new JArray(_backups.DrainWarnings()) };
                case "GET /api/backups":
                    return new JObject { ["usage"] = _backups.Usage(), ["items"] = new JArray(_backups.List()), ["warnings"] = new JArray(_backups.DrainWarnings()) };
                case "POST /api/backups/pin":
                    _backups.Pin(Str(body, "id"), (bool?)body["pinned"] ?? true);
                    return new JObject { ["ok"] = true, ["warnings"] = new JArray(_backups.DrainWarnings()) };
                case "DELETE /api/backups":
                    _backups.Delete(Str(body, "id"));
                    return new JObject { ["ok"] = true };
                case "POST /api/backups/restore":
                    var r = _backups.Restore(Str(body, "id"), _conn);
                    r["warnings"] = new JArray(_backups.DrainWarnings());
                    return r;
                case "POST /api/backups/cleanup":
                    _backups.Enforce();
                    return new JObject { ["ok"] = true, ["warnings"] = new JArray(_backups.DrainWarnings()) };

                case "GET /api/activity":
                    int.TryParse(req.QueryString["count"], out var n);
                    return new JArray(_activity.Tail(n > 0 ? Math.Min(n, 1000) : 200));
            }
            throw new ArgumentException($"Unknown endpoint {method} {path}.");
        }

        private JObject State()
        {
            var s = _store.Current;
            var cur = _conn.Settings;
            var profiles = new JArray(s.Profiles.OrderBy(p => p.Name).Select(p =>
            {
                var o = JObject.FromObject(p);
                o["HasPassword"] = !p.UseWindowsLogin && CredentialStore.Exists(p.CredentialTarget);
                o["EffectiveReadOnly"] = p.EffectiveReadOnly;
                foreach (JObject t in (JArray)o["TestUsers"])
                    t["HasPassword"] = CredentialStore.Exists(p.TestCredentialTarget((string)t["Key"]));
                return o;
            }));
            return new JObject
            {
                ["profiles"] = profiles,
                ["activeProfile"] = s.ActiveProfile,
                ["connection"] = new JObject
                {
                    ["profile"] = cur.ProfileName,
                    ["url"] = cur.Url,
                    ["readOnly"] = _conn.ReadOnly,
                    ["environment"] = cur.Environment,
                    ["connected"] = _conn.IsConnected,
                    ["fromEnvironment"] = cur.ProfileName == null && !string.IsNullOrEmpty(cur.Url)
                },
                ["backup"] = JObject.FromObject(s.Backup),
                ["settingsFile"] = _store.FilePath,
                ["version"] = Assembly.GetExecutingAssembly().GetName().Version.ToString()
            };
        }

        private JObject SaveProfile(JObject body)
        {
            var original = Str(body, "originalName", required: false);
            var password = Str(body, "password", required: false);
            var clearPassword = (bool?)body["clearPassword"] == true;
            var p = body["profile"]?.ToObject<Profile>() ?? throw new ArgumentException("Missing profile.");
            p.Name = p.Name?.Trim();
            p.Url = p.Url?.Trim();
            p.Environment = EnvironmentTag.Parse(p.Environment);
            if (p.Production && p.ReadOnly == null) throw new ArgumentException("Choose the access for this PROD profile: Read-only, or Read and write.");

            // The profile form does not carry the test users; keep the ones already saved.
            var previous = _store.Current.Find(string.IsNullOrEmpty(original) ? p.Name : original);
            p.TestUsers = previous?.TestUsers ?? new System.Collections.Generic.List<TestUser>();

            string oldSecret = null;
            var renamed = !string.IsNullOrEmpty(original) && !string.Equals(original, p.Name, StringComparison.OrdinalIgnoreCase);
            if (renamed) oldSecret = CredentialStore.Read(CredentialStore.TargetFor(original));

            _store.Update(s =>
            {
                var idx = s.Profiles.FindIndex(x => string.Equals(x.Name, string.IsNullOrEmpty(original) ? p.Name : original, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) s.Profiles[idx] = p;
                else
                {
                    if (s.Find(p.Name) != null) throw new ArgumentException($"A profile named '{p.Name}' already exists.");
                    s.Profiles.Add(p);
                }
                if (renamed && string.Equals(s.ActiveProfile, original, StringComparison.OrdinalIgnoreCase)) s.ActiveProfile = p.Name;
            });

            if (renamed)
            {
                if (oldSecret != null) CredentialStore.Save(p.CredentialTarget, p.Username, oldSecret);
                CredentialStore.Delete(CredentialStore.TargetFor(original));
                var oldPrefix = CredentialStore.TargetFor(original) + ":test:";
                foreach (var t in p.TestUsers)
                {
                    var secret = CredentialStore.Read(oldPrefix + t.Key.ToLowerInvariant());
                    if (secret != null) CredentialStore.Save(p.TestCredentialTarget(t.Key), t.Account, secret);
                    CredentialStore.Delete(oldPrefix + t.Key.ToLowerInvariant());
                }
            }
            if (p.UseWindowsLogin || clearPassword) CredentialStore.Delete(p.CredentialTarget);
            else if (!string.IsNullOrEmpty(password)) CredentialStore.Save(p.CredentialTarget, p.Username, password);

            if (string.Equals(_store.Current.ActiveProfile, p.Name, StringComparison.OrdinalIgnoreCase))
                _conn.Reset(CrmSettings.Resolve(_store));
            return new JObject { ["ok"] = true };
        }

        private JObject DeleteProfile(string name)
        {
            var wasActive = false;
            var existing = _store.Current.Find(name);
            if (existing != null)
                foreach (var t in existing.TestUsers) CredentialStore.Delete(existing.TestCredentialTarget(t.Key));
            _store.Update(s =>
            {
                var p = s.Find(name) ?? throw new ArgumentException($"Profile '{name}' not found.");
                s.Profiles.Remove(p);
                if (string.Equals(s.ActiveProfile, p.Name, StringComparison.OrdinalIgnoreCase)) { s.ActiveProfile = null; wasActive = true; }
            });
            CredentialStore.Delete(CredentialStore.TargetFor(name));
            if (wasActive) _conn.Reset(CrmSettings.Resolve(_store));
            return new JObject { ["ok"] = true };
        }

        private JObject SaveTestUser(JObject body)
        {
            var profileName = Str(body, "profile");
            var password = (string)body["password"]; // not trimmed: spaces can be part of it
            var user = new TestUser { Key = Str(body, "key"), Domain = Str(body, "domain", required: false), Username = Str(body, "username") };
            Profile profile = null;
            _store.Update(s =>
            {
                profile = s.Find(profileName) ?? throw new ArgumentException($"Profile '{profileName}' not found.");
                var list = new System.Collections.Generic.List<TestUser>(profile.TestUsers);
                var idx = list.FindIndex(t => string.Equals(t.Key, user.Key, StringComparison.OrdinalIgnoreCase));
                if (idx < 0 && string.IsNullOrEmpty(password)) throw new ArgumentException("Enter the test user's password.");
                if (idx >= 0) list[idx] = user; else list.Add(user);
                var before = profile.TestUsers;
                profile.TestUsers = list;
                // The store validates after this returns; put the old list back if this entry would fail.
                if (!string.IsNullOrWhiteSpace(profile.Username) && TestUser.Bare(user.Username) == TestUser.Bare(profile.Username)
                    || !System.Text.RegularExpressions.Regex.IsMatch(user.Key, "^[A-Za-z0-9_-]{1,32}$") || string.Equals(user.Key, "admin", StringComparison.OrdinalIgnoreCase))
                {
                    profile.TestUsers = before;
                    throw new ArgumentException("Use a short name of letters, digits, '-' or '_' (not 'admin'), and an account other than the profile's own.");
                }
            });
            if (!string.IsNullOrEmpty(password)) CredentialStore.Save(profile.TestCredentialTarget(user.Key), user.Account, password);
            return new JObject { ["ok"] = true };
        }

        private JObject DeleteTestUser(string profileName, string key)
        {
            Profile profile = null;
            _store.Update(s =>
            {
                profile = s.Find(profileName) ?? throw new ArgumentException($"Profile '{profileName}' not found.");
                profile.TestUsers.RemoveAll(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
            });
            CredentialStore.Delete(profile.TestCredentialTarget(key));
            return new JObject { ["ok"] = true };
        }

        private JObject SetActive(string name)
        {
            _store.Update(s =>
            {
                if (string.IsNullOrEmpty(name)) { s.ActiveProfile = null; return; }
                s.ActiveProfile = (s.Find(name) ?? throw new ArgumentException($"Profile '{name}' not found.")).Name;
            });
            _conn.Reset(CrmSettings.Resolve(_store));
            return new JObject { ["ok"] = true };
        }

        private JObject TestProfile(JObject body)
        {
            var p = body["profile"]?.ToObject<Profile>() ?? _store.Current.Find(Str(body, "name")) ?? throw new ArgumentException("Profile not found.");
            var password = Str(body, "password", required: false);
            var settings = CrmSettings.FromProfile(p, null, string.IsNullOrEmpty(password) ? null : password);
            if (!p.UseWindowsLogin && string.IsNullOrEmpty(settings.Password))
                throw new ArgumentException("No password saved for this profile yet. Enter it and save, or switch to Windows login.");
            var started = DateTime.UtcNow;
            using (var client = CrmConnection.Open(settings))
            {
                var who = (WhoAmIResponse)client.Execute(new WhoAmIRequest());
                var user = client.Retrieve("systemuser", who.UserId, new ColumnSet("domainname", "fullname"));
                var org = client.Retrieve("organization", who.OrganizationId, new ColumnSet("name"));
                return new JObject
                {
                    ["ok"] = true,
                    ["organization"] = org.GetAttributeValue<string>("name"),
                    ["version"] = client.ConnectedOrgVersion?.ToString(),
                    ["user"] = user.GetAttributeValue<string>("domainname"),
                    ["fullName"] = user.GetAttributeValue<string>("fullname"),
                    ["milliseconds"] = (int)(DateTime.UtcNow - started).TotalMilliseconds
                };
            }
        }

        // ---------- helpers ----------

        private bool TokenEquals(string candidate)
        {
            if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(_token) || candidate.Length != _token.Length) return false;
            var diff = 0;
            for (var i = 0; i < _token.Length; i++) diff |= candidate[i] ^ _token[i];
            return diff == 0;
        }

        private static JObject ReadBody(HttpListenerRequest req)
        {
            if (req.ContentLength64 > 1024 * 1024) throw new ArgumentException("Body too large.");
            using (var r = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                var text = r.ReadToEnd();
                return string.IsNullOrWhiteSpace(text) ? new JObject() : JObject.Parse(text);
            }
        }

        private static string Str(JObject body, string name, bool required = true)
        {
            var v = (string)body?[name];
            if (required && string.IsNullOrWhiteSpace(v)) throw new ArgumentException($"'{name}' is required.");
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        private static void Json(HttpListenerResponse res, int status, JToken value) =>
            Send(res, status, "application/json; charset=utf-8", value.ToString(Formatting.None));

        private static void Send(HttpListenerResponse res, int status, string contentType, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
            res.StatusCode = status;
            res.ContentType = contentType;
            res.ContentLength64 = bytes.Length;
            res.OutputStream.Write(bytes, 0, bytes.Length);
            res.OutputStream.Close();
        }

        private static readonly Lazy<string> Page = new Lazy<string>(() => Compose("manager.html"));
        private static readonly Lazy<string> Player = new Lazy<string>(() => Compose("player.html"));

        // Both pages share one navbar (shell.html) and one stylesheet; the stylesheet is placed inline because the pages are served with style-src 'unsafe-inline' only.
        private static string Compose(string page) =>
            Resource(page).Replace("/*@theme*/", Resource("theme.css")).Replace("<!--@shell-->", Resource("shell.html"));

        private static string Resource(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var r = new StreamReader(s ?? throw new InvalidOperationException(name + " resource missing."), Encoding.UTF8))
                return r.ReadToEnd();
        }
    }
}
