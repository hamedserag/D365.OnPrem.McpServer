using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using D365.OnPrem.McpServer.Ui;
using Microsoft.Playwright;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Scripted UI tests of CRM forms in the installed Microsoft Edge, returning a short pass/fail result.
    /// Clicks and saves change data through the UI, outside the backup layer, so the profile must be writable.
    /// </summary>
    [McpServerToolType]
    public sealed class UiTestTools : CrmToolBase
    {
        private const string StepHelp =
            "A test is {\"suite\":\"optional suite name\",\"appId\":\"optional model-driven app id\",\"steps\":[...]}. Each step is one object with one key: " +
            "{\"open\":{\"entity\":\"account\",\"id\":\"optional record id\",\"formId\":\"optional\"}} | {\"set\":{\"field\":\"name\",\"value\":\"x\"}} " +
            "(option sets take the number, lookups {\"id\",\"entityType\",\"name\"}, dates an ISO string) | {\"expectValue\":{\"field\",\"equals\"}} | " +
            "{\"expectVisible\":{\"field\" or \"section\":\"tab.section\" or \"tab\",\"visible\":true}} | {\"expectRequired\":{\"field\",\"level\":\"required|recommended|none\"}} | " +
            "{\"expectDisabled\":{\"field\",\"disabled\":true}} | {\"expectNotification\":{\"contains\":\"text\",\"present\":true}} | " +
            "{\"click\":{\"text\":\"button label\"} or {\"selector\":\"css\"}} | {\"save\":{}} | {\"expectText\":{\"contains\":\"text\"}} | {\"wait\":{\"seconds\":2}}. " +
            "Custom screens (HTML web resources, iframes, any CRM page): {\"navigate\":{\"webResource\":\"new_/page.html\",\"data\":\"optional\"} or {\"url\":\"main.aspx?...\"}} | " +
            "{\"type\":{target,\"value\":\"text\",\"enter\":false}} | {\"press\":{\"key\":\"Enter\",target optional}} | {\"select\":{target,\"option\":\"label or value\"}} | " +
            "{\"check\":{target,\"checked\":true}} | {\"hover\":{target}} | {\"expectElement\":{target,\"visible\":true,\"text\":\"contains\",\"value\":\"exact\",\"count\":2}} | " +
            "{\"waitFor\":{target,\"state\":\"visible|hidden\"}}. A target is one of \"label\" (the field's label), \"text\", \"role\"+\"name\" (button, link, textbox, " +
            "combobox, checkbox, tab...), \"placeholder\" or \"selector\" (CSS), plus \"frame\" (iframe name, id or part of its address, e.g. the web resource name) to look " +
            "only inside that frame; click takes the same targets. Prefer label, role or text over CSS so tests survive markup changes. " +
            "{\"as\":{\"user\":\"agent\"}} switches to a test user of the profile (\"admin\" is the profile's own account), each in its own browser session. " +
            "{\"open\":{\"entity\":\"incident\",\"id\":\"$saved\"}} opens the last saved record, so another user can take it over. " +
            "Expectations are retried for a few seconds, so form scripts have time to run.";

        private static readonly string[] Actions =
        {
            "as", "open", "set", "expectValue", "expectVisible", "expectRequired", "expectDisabled", "expectNotification", "click", "save", "expectText", "wait",
            "navigate", "type", "press", "select", "check", "hover", "expectElement", "waitFor"
        };

        private static readonly object SignInSync = new object();
        private static readonly Dictionary<string, (string Reason, DateTime Until)> Rejected = new Dictionary<string, (string, DateTime)>(StringComparer.OrdinalIgnoreCase);

        private readonly SettingsStore _store;
        private readonly UiRunStore _runs;
        private readonly ManagerServer _manager;

        public UiTestTools(CrmConnection conn, SdkJson json, SettingsStore store, UiRunStore runs, ManagerServer manager) : base(conn, json)
        {
            _store = store;
            _runs = runs;
            _manager = manager;
        }

        private string Folder => Path.Combine(_store.Directory, "ui-tests");

        [McpServerTool(Name = "list_ui_tests", ReadOnly = true, Idempotent = true)]
        [Description("List saved UI test cases by suite, or show one case's steps.")]
        public string ListUiTests([Description("Test name, to show its steps.")] string name = null) => Run(() =>
            string.IsNullOrWhiteSpace(name) ? (object)_runs.Tests() : JObject.Parse(File.ReadAllText(TestFile(name, mustExist: true))));

        [McpServerTool(Name = "list_ui_runs", ReadOnly = true, Idempotent = true)]
        [Description("List recorded UI test runs with links into the test player, or one run's steps with a link to each step and the user's review " +
                     "verdicts and comments. Give the user these links to point at a suite, case or exact step.")]
        public string ListUiRuns(
            [Description("Run id, to list its steps and reviews.")] string runId = null,
            [Description("Only this suite.")] string suite = null,
            [Description("Only this test case.")] string name = null) => Run(() =>
        {
            if (!string.IsNullOrWhiteSpace(runId))
            {
                var run = _runs.Get(runId.Trim());
                return new JObject
                {
                    ["Run"] = run["id"], ["Suite"] = run["suite"], ["Case"] = run["case"], ["Passed"] = run["passed"],
                    ["Player"] = _manager.PlayerUrl("run=" + (string)run["id"]),
                    ["Steps"] = new JArray(run["steps"].Select(s => new JObject
                    {
                        ["Step"] = s["n"], ["Did"] = s["caption"], ["User"] = s["user"], ["Passed"] = s["passed"], ["Error"] = s["error"],
                        ["Review"] = s["review"], ["Link"] = _manager.PlayerUrl($"run={(string)run["id"]}&step={(int)s["n"]}&zoom=1")
                    }))
                };
            }
            var runs = _runs.List().Where(r => (string.IsNullOrWhiteSpace(suite) || string.Equals((string)r["suite"], suite.Trim(), StringComparison.OrdinalIgnoreCase))
                                               && (string.IsNullOrWhiteSpace(name) || string.Equals((string)r["case"], name.Trim(), StringComparison.OrdinalIgnoreCase)))
                .Take(30).Cast<JObject>().ToList();
            foreach (var r in runs) r["link"] = _manager.PlayerUrl("run=" + (string)r["id"]);
            return new JObject { ["Player"] = _manager.PlayerUrl(), ["Runs"] = new JArray(runs) };
        });

        [McpServerTool(Name = "export_ui_run", Idempotent = true)]
        [Description("Export a recorded UI test run as an animated GIF (markers, captions, pass/fail) and return the file path. " +
                     "When the user wants it on an Azure DevOps bug, pass that path to create_work_item_attachment. The pictures show real record data.")]
        public string ExportUiRun(
            [Description("Run id from run_ui_test or list_ui_runs.")] string runId,
            [Description("Seconds each step stays on screen (0.5 to 10).")] double secondsPerStep = 2,
            [Description("Picture width in pixels (640 to 1600). Lower it if the file is too large to attach.")] int width = 1280) => Run(() =>
        {
            var path = GifExport.Write(_runs, runId?.Trim(), width, secondsPerStep);
            return new JObject { ["Gif"] = path, ["SizeKB"] = new FileInfo(path).Length / 1024 };
        });

        [McpServerTool(Name = "run_ui_test", Destructive = true)]
        [Description("Run UI tests of CRM forms in Microsoft Edge on this computer, signed in with the active profile, and return pass/fail per step. " +
                     "Every run is recorded for the test player (Player link in the result) unless record=false. Pass 'test' to run new steps (with 'name' and save=true to keep them), " +
                     "only 'name' to rerun a saved case, or only 'suite' to run all saved cases of that suite in name order. " +
                     "Needs a writable profile; records changed through the UI are not backed up.")]
        public string RunUiTest(
            [Description("Name of a saved test case, or the name to save this one under.")] string name = null,
            [Description(StepHelp)] JsonElement? test = null,
            [Description("Save 'test' under 'name'.")] bool save = false,
            [Description("Show the browser window while the test runs.")] bool show = false,
            [Description("Seconds to wait for each page or expectation (default 30).")] int timeoutSeconds = 30,
            [Description("Record pictures of each step for the test player (default true).")] bool record = true,
            [Description("Suite of the case; alone, runs that suite.")] string suite = null) => Write("run_ui_test", () =>
        {
            var given = JsonArg.ToObject(test, "test");
            var timeout = Math.Max(5, Math.Min(120, timeoutSeconds)) * 1000;
            if (given == null && string.IsNullOrWhiteSpace(name))
            {
                if (string.IsNullOrWhiteSpace(suite)) throw new ArgumentException("Pass 'name' of a saved test, 'test', or 'suite'.");
                var cases = _runs.Tests().Where(t => string.Equals((string)t["suite"], suite.Trim(), StringComparison.OrdinalIgnoreCase))
                    .Select(t => (string)t["case"]).ToList();
                if (cases.Count == 0) throw new ArgumentException($"Suite '{suite}' has no saved cases.");
                JArray outcomes;
                try
                {
                outcomes = new JArray(cases.Select((c, index) =>
                {
                    _runs.LiveSuite(suite.Trim(), index + 1, cases.Count);
                    try
                    {
                        var one = RunOne(c, JObject.Parse(File.ReadAllText(TestFile(c, mustExist: true))), show, timeout, record);
                        return new JObject { ["Case"] = c, ["Passed"] = one["Passed"], ["Error"] = one["Error"], ["Link"] = one["Player"] };
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return new JObject { ["Case"] = c, ["Passed"] = false, ["Error"] = ex.Message }; }
                }));
                }
                finally { _runs.LiveSuite(null, 0, 0); }
                return new JObject
                {
                    ["Suite"] = suite.Trim(), ["Passed"] = outcomes.Count(o => (bool)o["Passed"]), ["Total"] = outcomes.Count,
                    ["Player"] = _manager.PlayerUrl("suite=" + Uri.EscapeDataString(suite.Trim())), ["Cases"] = outcomes
                };
            }

            var definition = given ?? JObject.Parse(File.ReadAllText(TestFile(name, mustExist: true)));
            if (!string.IsNullOrWhiteSpace(suite)) definition["suite"] = suite.Trim();
            Validate(definition);
            if (save)
            {
                if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("'name' is required to save a test.");
                var file = TestFile(name, mustExist: false);
                Directory.CreateDirectory(Folder);
                File.WriteAllText(file, definition.ToString());
            }
            return RunOne(name, definition, show, timeout, record);
        });

        private JObject RunOne(string name, JObject definition, bool show, int timeout, bool record)
        {
            var steps = Validate(definition);
            var settings = Conn.Settings;
            var users = TestUsers(settings, steps);
            var recorder = record ? new UiRecorder(_runs, UiRunStore.SuiteOf(definition), string.IsNullOrWhiteSpace(name) ? "Unsaved test" : name.Trim(),
                settings.ProfileName, Uri.TryCreate(settings.Url, UriKind.Absolute, out var u) ? u.Host : null) : null;
            if (recorder != null) recorder.Total = steps.Count;
            // The player shows this as "Running now" until the run ends, however it ends.
            _runs.LiveCase(new JObject
            {
                ["suite"] = UiRunStore.SuiteOf(definition), ["case"] = string.IsNullOrWhiteSpace(name) ? "Unsaved test" : name.Trim(),
                ["step"] = 0, ["total"] = steps.Count, ["startedAt"] = DateTime.Now.ToString("s"), ["profile"] = settings.ProfileName
            });
            try
            {
                var result = Execute(settings, users, (string)definition["appId"], steps, show, timeout, recorder).GetAwaiter().GetResult();
                Conn.Activity?.Write(settings.ProfileName, "UI test", name ?? "(unsaved)", (bool)result["Passed"], (string)result["Error"], null);
                return result;
            }
            finally { _runs.LiveCase(null); }
        }

        /// <summary>Sign-in settings of each test user the steps name; fails before the browser starts if one is missing.</summary>
        private Dictionary<string, CrmSettings> TestUsers(CrmSettings settings, List<(string Action, JObject Args)> steps)
        {
            var users = new Dictionary<string, CrmSettings>(StringComparer.OrdinalIgnoreCase) { ["admin"] = settings };
            foreach (var step in steps.Where(s => s.Action == "as"))
            {
                var key = Required(step.Args, "user").Trim();
                if (users.ContainsKey(key)) continue;
                var profile = _store.Current.Find(settings.ProfileName);
                var test = profile?.TestUsers.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase))
                           ?? throw new ArgumentException($"'{key}' is not a test user of the active profile. Add it in the manager page under 'Test users'.");
                var password = CredentialStore.Read(profile.TestCredentialTarget(test.Key));
                if (string.IsNullOrEmpty(password)) throw new ArgumentException($"Test user '{key}' has no saved password.");
                users[key] = new CrmSettings
                {
                    ProfileName = settings.ProfileName, Url = settings.Url, AuthType = settings.AuthType, IgnoreSslErrors = settings.IgnoreSslErrors,
                    Domain = test.Domain, Username = test.Username, Password = password
                };
            }
            return users;
        }

        private sealed class Session
        {
            public IPage Page;
            public bool SignedIn;
        }

        // ---------- definition ----------

        private string TestFile(string name, bool mustExist)
        {
            var clean = CleanName(name);
            var file = Path.Combine(Folder, clean + ".json");
            if (mustExist && !File.Exists(file)) throw new ArgumentException($"There is no saved UI test '{clean}'.");
            return file;
        }

        /// <summary>
        /// A safe file name for a test: characters other than letters, digits, spaces, '.', '-' and '_' become '-',
        /// at most 80 long. The same name always maps to the same file, so saving and rerunning agree.
        /// </summary>
        internal static string CleanName(string name)
        {
            var clean = Regex.Replace((name ?? string.Empty).Trim(), @"[^A-Za-z0-9 _.\-]+", "-");
            clean = Regex.Replace(clean, "-{2,}", "-").Trim(' ', '.', '-');
            if (clean.Length > 80) clean = clean.Substring(0, 80).TrimEnd(' ', '.', '-');
            if (clean.Length == 0) throw new ArgumentException("Give the test a name with at least one letter or digit.");
            return clean;
        }

        /// <summary>
        /// A smaller copy of a failure screenshot (JPEG, at most 1000 px wide) next to the full one. A model reading it
        /// pays for far fewer image tokens, and the full PNG stays for people.
        /// </summary>
        private static string Small(string png)
        {
            try
            {
                using (var full = System.Drawing.Image.FromFile(png))
                {
                    var scale = Math.Min(1.0, 1000.0 / full.Width);
                    var w = (int)(full.Width * scale); var h = (int)(full.Height * scale);
                    var path = Path.ChangeExtension(png, ".small.jpg");
                    using (var bmp = new System.Drawing.Bitmap(w, h))
                    using (var g = System.Drawing.Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(full, 0, 0, w, h);
                        var jpeg = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                        using (var p = new System.Drawing.Imaging.EncoderParameters(1))
                        {
                            p.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 70L);
                            bmp.Save(path, jpeg, p);
                        }
                    }
                    return path;
                }
            }
            catch { return null; }
        }

        private static List<(string Action, JObject Args)> Validate(JObject definition)
        {
            if (!(definition["steps"] is JArray array) || array.Count == 0) throw new ArgumentException("A test needs a 'steps' array.");
            var steps = new List<(string, JObject)>();
            foreach (var item in array)
            {
                var property = (item as JObject)?.Properties().SingleOrDefaultSafe();
                if (property == null || !Actions.Contains(property.Name) || !(property.Value is JObject args))
                    throw new ArgumentException($"Step {steps.Count + 1} must be one of: {string.Join(", ", Actions)}, each with an object value.");
                steps.Add((property.Name, args));
            }
            return steps;
        }

        // ---------- run ----------

        private async Task<JObject> Execute(CrmSettings settings, Dictionary<string, CrmSettings> users, string appId, List<(string Action, JObject Args)> steps, bool show, int timeout, UiRecorder recorder)
        {
            if (!Uri.TryCreate(settings.Url?.Trim(), UriKind.Absolute, out var url)) throw new InvalidOperationException("UI tests need a profile with an organization URL.");
            var organization = new Uri(url.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
            var claims = !string.Equals(string.IsNullOrWhiteSpace(settings.AuthType) ? "AD" : settings.AuthType.Trim(), "AD", StringComparison.OrdinalIgnoreCase);

            var results = new JArray();
            var pageErrors = new List<string>();
            string error = null, screenshot = null, recordId = null;
            string Clean(string text)
            {
                foreach (var u in users.Values)
                    if (!string.IsNullOrEmpty(u.Password)) text = text.Replace(u.Password, "********");
                return text;
            }

            Trace("starting Playwright (console input code page " + Console.InputEncoding.CodePage + ")");
            // .NET Framework prefixes a redirected child's input with the console encoding's byte order mark,
            // which corrupts the Playwright driver protocol and hangs it. Use UTF-8 without one.
            try { if (Console.InputEncoding.GetPreamble().Length > 0) Console.InputEncoding = new System.Text.UTF8Encoding(false); }
            catch (IOException) { /* no console */ }
            var starting = Playwright.CreateAsync();
            if (await Task.WhenAny(starting, Task.Delay(30000)) != starting)
                throw new TimeoutException("The browser driver did not start within 30 seconds.");
            using (var playwright = await starting)
            await using (var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = "msedge", Headless = !show }))
            {
                Trace("Edge " + browser.Version + " started");
                var sessions = new Dictionary<string, Session>(StringComparer.OrdinalIgnoreCase);
                var who = "admin";
                IPage page = null;
                var current = "sign-in";
                var number = 0;
                var signingIn = false;
                try
                {
                    // Each user has a separate browser context, so their sign-ins do not mix.
                    async Task<IPage> As(string key)
                    {
                        if (!sessions.TryGetValue(key, out var session))
                        {
                            sessions[key] = session = new Session();
                            var user = users[key];
                            signingIn = true;
                            session.Page = page = await NewPage(browser, user, organization, claims, timeout, pageErrors, key == "admin" ? null : key, out var signInHost);
                            await page.GotoAsync(Address(organization, appId, null));
                            Trace("at " + new Uri(page.Url).Host);
                            if (claims) await SignIn(page, user, organization, signInHost, timeout);
                            session.SignedIn = true;
                            signingIn = false;
                        }
                        return session.Page;
                    }

                    for (var i = 0; i < steps.Count; i++)
                    {
                        var (action, args) = steps[i];
                        current = $"step {i + 1} ({action})";
                        number = i + 1;
                        if (action == "as") who = Required(args, "user").Trim();
                        Trace(current);
                        page = await As(who);
                        recorder?.Begin(number, action, args, who);
                        if (action != "as")
                        {
                            if (action == "open" && (string)args["id"] == "$saved")
                            {
                                if (recordId == null) throw new InvalidOperationException("No record has been saved yet in this test.");
                                args = new JObject(args.Properties()) { ["id"] = recordId };
                            }
                            var note = await Step(page, organization, appId, action, args, timeout, recorder);
                            if (action == "save") recordId = note;
                        }
                        results.Add(new JObject { ["Step"] = i + 1, ["Action"] = action, ["Passed"] = true });
                        if (recorder != null) await recorder.End(page, null);
                    }
                }
                catch (Exception ex)
                {
                    // Playwright's call log can repeat typed values, so keep the first lines and remove passwords.
                    var message = string.Join(" ", ex.Message.Split('\n').Take(3)).Trim();
                    error = Clean($"Failed at {current}{(who == "admin" ? "" : " as " + who)}{(signingIn ? " while signing in" : "")}: {message}");
                    Trace(error);
                    if (page != null)
                    {
                        try
                        {
                            screenshot = Path.Combine(Conn.OutputDirectory, $"ui-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N").Substring(0, 4)}.png");
                            await page.ScreenshotAsync(new PageScreenshotOptions { Path = screenshot });
                        }
                        catch { screenshot = null; }
                    }
                    // No picture of a failed sign-in: the page can show the user name.
                    if (recorder != null && number > 0)
                    {
                        if (signingIn) recorder.Begin(number, "as", new JObject { ["user"] = who }, who);
                        await recorder.End(signingIn ? null : page, error);
                    }
                }
            }

            var result = new JObject { ["Passed"] = error == null, ["StepsRun"] = results.Count, ["StepsTotal"] = steps.Count };
            if (recordId != null) result["SavedRecordId"] = recordId;
            if (recorder != null)
            {
                recorder.Save(steps.Count, error);
                result["Run"] = recorder.Id;
                result["Player"] = _manager.PlayerUrl("run=" + recorder.Id);
            }
            if (error != null)
            {
                result["Error"] = error;
                // The small copy is what to look at; the full PNG is kept for people and for bug attachments.
                if (screenshot != null) { result["Screenshot"] = Small(screenshot) ?? screenshot; result["FullScreenshot"] = screenshot; }
                result["FailedStep"] = results.Count + 1;
            }
            if (pageErrors.Count > 0) result["PageErrors"] = new JArray(pageErrors.Select(Clean));
            return result;
        }

        private static Task<IPage> NewPage(IBrowser browser, CrmSettings settings, Uri organization, bool claims, int timeout, List<string> pageErrors, string label, out Func<string> signInHostOf)
        {
            var options = new BrowserNewContextOptions
            {
                IgnoreHTTPSErrors = settings.IgnoreSslErrors,
                ViewportSize = new ViewportSize { Width = UiRecorder.Width, Height = UiRecorder.Height }
            };
            if (!claims && !string.IsNullOrEmpty(settings.Username))
                options.HttpCredentials = new HttpCredentials
                {
                    Username = string.IsNullOrWhiteSpace(settings.Domain) || settings.Username.Contains("\\") ? settings.Username : settings.Domain + "\\" + settings.Username,
                    Password = settings.Password,
                    Origin = organization.GetLeftPart(UriPartial.Authority)
                };

            // The sign-in server is the one the organization itself redirects to; the password is typed nowhere else.
            string signInHost = null;
            signInHostOf = () => signInHost;

            async Task<IPage> Open()
            {
                var context = await browser.NewContextAsync(options);
                context.SetDefaultTimeout(timeout);
                var page = await context.NewPageAsync();
                var prefix = label == null ? "" : "[" + label + "] ";
                page.PageError += (s, message) => Note(pageErrors, prefix + message);
                page.Console += (s, message) => { if (message.Type == "error") Note(pageErrors, prefix + message.Text); };
                page.Dialog += async (s, dialog) => { Note(pageErrors, prefix + "Dialog dismissed: " + dialog.Message); await dialog.DismissAsync(); };
                page.Request += (s, request) =>
                {
                    if (signInHost != null || !request.IsNavigationRequest || request.RedirectedFrom == null) return;
                    if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var to) || to.Scheme != Uri.UriSchemeHttps) return;
                    if (!to.Query.Contains("wa=wsignin1.0")) return;
                    var from = new Uri(request.RedirectedFrom.Url);
                    if (string.Equals(from.Host, organization.Host, StringComparison.OrdinalIgnoreCase)) signInHost = to.Host;
                };
                return page;
            }
            return Open();
        }

        private static void Trace(string message) => Console.Error.WriteLine("ui-test: " + message);

        private static void Note(List<string> list, string message)
        {
            lock (list)
                if (list.Count < 10 && !string.IsNullOrWhiteSpace(message))
                    list.Add(message.Length > 300 ? message.Substring(0, 300) + "..." : message);
        }

        private static string Address(Uri organization, string appId, JObject open)
        {
            var query = new List<string>();
            if (!string.IsNullOrWhiteSpace(appId)) query.Add("appid=" + Uri.EscapeDataString(appId.Trim()));
            if (open != null)
            {
                var entity = (string)open["entity"];
                if (string.IsNullOrWhiteSpace(entity)) throw new ArgumentException("'open' needs an 'entity'.");
                query.Add("etn=" + Uri.EscapeDataString(entity.Trim()));
                query.Add("pagetype=entityrecord");
                if (!string.IsNullOrWhiteSpace((string)open["id"])) query.Add("id=" + Uri.EscapeDataString(((string)open["id"]).Trim().Trim('{', '}')));
                if (!string.IsNullOrWhiteSpace((string)open["formId"])) query.Add("extraqs=" + Uri.EscapeDataString("formid=" + ((string)open["formId"]).Trim()));
            }
            return new Uri(organization, "main.aspx").AbsoluteUri + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        }

        private static async Task SignIn(IPage page, CrmSettings settings, Uri organization, Func<string> signInHost, int timeout)
        {
            var account = organization.Host + "|" + settings.Username;
            lock (SignInSync)
                if (Rejected.TryGetValue(account, out var earlier) && DateTime.UtcNow < earlier.Until)
                    throw new InvalidOperationException(earlier.Reason + " Not trying again for a few minutes, so the account is not locked out.");

            var password = page.Locator("input[type=password]").First;
            var sent = false;
            var until = DateTime.UtcNow.AddMilliseconds(timeout);
            while (DateTime.UtcNow < until)
            {
                var at = new Uri(page.Url);
                var onSignIn = signInHost() != null && string.Equals(at.Host, signInHost(), StringComparison.OrdinalIgnoreCase) && at.Scheme == Uri.UriSchemeHttps;
                var asking = false;
                try { asking = await password.IsVisibleAsync(); } catch (PlaywrightException) { /* navigating */ }

                if (asking && !sent)
                {
                    if (!onSignIn) throw new InvalidOperationException($"A password box appeared on {at.Host}, which is not the organization's sign-in server.");
                    await page.Locator("input[name$=UserName i]").First.FillAsync(settings.Username.Contains("\\") || settings.Username.Contains("@") || string.IsNullOrWhiteSpace(settings.Domain)
                        ? settings.Username : settings.Domain + "\\" + settings.Username);
                    await password.FillAsync(settings.Password);
                    await password.PressAsync("Enter");
                    sent = true;
                    await page.WaitForTimeoutAsync(1500);
                    continue;
                }
                if (asking && sent && onSignIn && await page.Locator("#errorText").First.IsVisibleAsync())
                {
                    var reason = (await page.Locator("#errorText").First.InnerTextAsync()).Trim();
                    if (reason.Length > 0)
                    {
                        var refused = "ADFS did not accept the sign-in: " + reason;
                        lock (SignInSync) Rejected[account] = (refused, DateTime.UtcNow.AddMinutes(5));
                        throw new InvalidOperationException(refused);
                    }
                }
                if (!asking && string.Equals(at.Host, organization.Host, StringComparison.OrdinalIgnoreCase))
                {
                    await page.WaitForLoadStateAsync(LoadState.Load);
                    // Still on the organization after loading: signed in (an ADFS redirect would have changed the host).
                    await page.WaitForTimeoutAsync(1000);
                    if (string.Equals(new Uri(page.Url).Host, organization.Host, StringComparison.OrdinalIgnoreCase)) return;
                }
                await page.WaitForTimeoutAsync(300);
            }
            throw new InvalidOperationException($"Sign-in did not finish; the browser stopped on {new Uri(page.Url).Host}.");
        }

        // The form lives in the top window (Unified Interface) or in a content frame (classic web client).
        private const string FormReady = "() => !!(window.Xrm && Xrm.Page && Xrm.Page.data && Xrm.Page.data.entity)";

        private static async Task<IFrame> FormFrame(IPage page, string entity, int timeout)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeout);
            while (DateTime.UtcNow < until)
            {
                foreach (var frame in page.Frames.Reverse())
                {
                    try
                    {
                        if (await frame.EvaluateAsync<bool>(FormReady) &&
                            (entity == null || await frame.EvaluateAsync<string>("() => Xrm.Page.data.entity.getEntityName()") == entity))
                            return frame;
                    }
                    catch (PlaywrightException) { /* frame navigated or closed */ }
                }
                await page.WaitForTimeoutAsync(300);
            }
            throw new TimeoutException(entity == null ? "No CRM form is open (start with an 'open' step)." : $"The {entity} form did not load.");
        }

        private static async Task<string> Step(IPage page, Uri organization, string appId, string action, JObject args, int timeout, UiRecorder recorder)
        {
            var json = args.ToString(Newtonsoft.Json.Formatting.None);
            switch (action)
            {
                case "open":
                    await page.GotoAsync(Address(organization, appId, args));
                    await FormFrame(page, ((string)args["entity"]).Trim().ToLowerInvariant(), timeout);
                    return null;

                case "wait":
                    await page.WaitForTimeoutAsync((float)(Math.Max(0, Math.Min(60, (double?)args["seconds"] ?? 1)) * 1000));
                    return null;

                case "expectText":
                {
                    var text = Required(args, "contains");
                    var until = DateTime.UtcNow.AddMilliseconds(timeout);
                    while (DateTime.UtcNow < until)
                    {
                        foreach (var frame in page.Frames)
                        {
                            try
                            {
                                if (await frame.EvaluateAsync<bool>("t => !!document.body && document.body.innerText.includes(t)", text))
                                {
                                    if (recorder != null) await recorder.Aim(page, await UiRecorder.Visible(page, f => f.GetByText(text)), false);
                                    return null;
                                }
                            }
                            catch (PlaywrightException) { }
                        }
                        await page.WaitForTimeoutAsync(300);
                    }
                    throw new TimeoutException($"The text '{text}' did not appear.");
                }

                case "click":
                {
                    var target = await Find(page, args, timeout, "click");
                    if (recorder != null) await recorder.Aim(page, target, true);
                    await target.ClickAsync();
                    return null;
                }

                case "navigate":
                {
                    await page.GotoAsync(NavigateAddress(organization, args));
                    await page.WaitForLoadStateAsync(LoadState.Load);
                    return null;
                }

                case "type":
                {
                    var target = await Find(page, args, timeout, "type");
                    if (recorder != null) await recorder.Aim(page, target, true);
                    var value = (string)args["value"] ?? string.Empty;
                    if ((bool?)args["clear"] == false) await target.PressSequentiallyAsync(value);
                    else await target.FillAsync(value);
                    if ((bool?)args["enter"] == true) await target.PressAsync("Enter");
                    return null;
                }

                case "press":
                {
                    var key = Required(args, "key");
                    if (HasTarget(args))
                    {
                        var target = await Find(page, args, timeout, "press");
                        if (recorder != null) await recorder.Aim(page, target, true);
                        await target.PressAsync(key);
                    }
                    else await page.Keyboard.PressAsync(key);
                    return null;
                }

                case "select":
                {
                    var option = Required(args, "option");
                    var target = await Find(page, args, timeout, "select");
                    if (recorder != null) await recorder.Aim(page, target, true);
                    // A <select>: match the option's label, then its value. Anything else (a custom dropdown): open it and click the option text.
                    if (await target.EvaluateAsync<bool>("e => e.tagName === 'SELECT'"))
                    {
                        var picked = await target.SelectOptionAsync(new SelectOptionValue { Label = option });
                        if (picked.Count == 0) picked = await target.SelectOptionAsync(new SelectOptionValue { Value = option });
                        if (picked.Count == 0) throw new InvalidOperationException($"The list has no option '{option}'.");
                    }
                    else
                    {
                        await target.ClickAsync();
                        await (await Find(page, new JObject { ["text"] = option, ["frame"] = args["frame"] }, timeout, "select")).ClickAsync();
                    }
                    return null;
                }

                case "check":
                {
                    var target = await Find(page, args, timeout, "check");
                    if (recorder != null) await recorder.Aim(page, target, true);
                    await target.SetCheckedAsync((bool?)args["checked"] != false);
                    return null;
                }

                case "hover":
                {
                    var target = await Find(page, args, timeout, "hover");
                    if (recorder != null) await recorder.Aim(page, target, false);
                    await target.HoverAsync();
                    return null;
                }

                case "waitFor":
                {
                    if (string.Equals((string)args["state"], "hidden", StringComparison.OrdinalIgnoreCase))
                    {
                        await Gone(page, args, timeout);
                        return null;
                    }
                    var target = await Find(page, args, timeout, "waitFor");
                    if (recorder != null) await recorder.Aim(page, target, false);
                    return null;
                }

                case "expectElement":
                {
                    if ((bool?)args["visible"] == false) { await Gone(page, args, Math.Min(timeout, 8000)); return null; }
                    var target = await Find(page, args, timeout, "expectElement");
                    if (recorder != null) await recorder.Aim(page, target, false);
                    var until = DateTime.UtcNow.AddMilliseconds(Math.Min(timeout, 8000));
                    string found;
                    do
                    {
                        found = await Mismatch(page, target, args);
                        if (found == null) return null;
                        await page.WaitForTimeoutAsync(300);
                    } while (DateTime.UtcNow < until);
                    throw new InvalidOperationException($"Expected {json}, but {found}.");
                }
            }

            var form = await FormFrame(page, null, timeout);
            switch (action)
            {
                case "set":
                {
                    Required(args, "field");
                    if (recorder != null) await recorder.Aim(page, await UiRecorder.FormElement(page, args), true);
                    var problem = await form.EvaluateAsync<string>(@"json => {
                        const a = JSON.parse(json), at = Xrm.Page.getAttribute(a.field);
                        if (!at) return 'The form has no field ' + a.field;
                        let v = a.value === undefined ? null : a.value;
                        if (v !== null && at.getAttributeType() === 'datetime') v = new Date(v);
                        if (v !== null && at.getAttributeType() === 'lookup' && !Array.isArray(v)) v = [v];
                        at.setValue(v); at.fireOnChange(); return null; }", json);
                    if (problem != null) throw new InvalidOperationException(problem);
                    return null;
                }

                case "save":
                    if (recorder != null)
                        await recorder.Aim(page, await UiRecorder.Visible(page, f => f.GetByRole(AriaRole.Menuitem, new FrameGetByRoleOptions { NameRegex = new Regex("^Save( \\(.*)?$") })), true);
                    await form.EvaluateAsync("() => new Promise((ok, no) => Xrm.Page.data.save().then(ok, e => no(new Error((e && e.message) || 'Save failed'))))")
                        .WaitAsyncSafe(timeout);
                    await page.WaitForTimeoutAsync(1000);
                    form = await FormFrame(page, null, timeout);
                    return (await form.EvaluateAsync<string>("() => Xrm.Page.data.entity.getId()"))?.Trim('{', '}');

                default:
                {
                    // Returns null when the expectation holds, else what was found instead.
                    const string Check = @"json => {
                        const [kind, a] = JSON.parse(json);
                        const at = a.field ? Xrm.Page.getAttribute(a.field) : null;
                        const control = a.field ? Xrm.Page.getControl(a.field) : null;
                        const say = v => JSON.stringify(v === undefined ? null : v);
                        if (kind === 'expectNotification') {
                            const text = document.body.innerText, found = text.includes(a.contains);
                            return found === (a.present !== false) ? null : (found ? 'it is shown' : 'it is not shown');
                        }
                        if (kind === 'expectVisible') {
                            let item = control;
                            if (a.tab) item = Xrm.Page.ui.tabs.get(a.tab);
                            if (a.section) { const p = a.section.split('.'), t = Xrm.Page.ui.tabs.get(p[0]); item = t && t.sections.get(p[1]); }
                            if (!item) return 'it is not on the form';
                            const v = item.getVisible(); return v === (a.visible !== false) ? null : 'visible is ' + v;
                        }
                        if (!at) return 'the form has no field ' + a.field;
                        if (kind === 'expectRequired') { const l = at.getRequiredLevel(); return l === a.level ? null : 'level is ' + l; }
                        if (kind === 'expectDisabled') { if (!control) return 'it is not on the form'; const d = control.getDisabled(); return d === (a.disabled !== false) ? null : 'disabled is ' + d; }
                        let v = at.getValue();
                        if (v instanceof Date) v = v.toISOString();
                        let want = a.equals === undefined ? null : a.equals;
                        if (at.getAttributeType() === 'lookup' && v) {
                            const x = v[0], id = x.id.replace(/[{}]/g, '').toLowerCase(), w = want && typeof want === 'object' ? want.id : want;
                            return String(w).replace(/[{}]/g, '').toLowerCase() === id || w === x.name ? null : 'value is ' + say(x.name) + ' (' + id + ')';
                        }
                        if (at.getAttributeType() === 'datetime' && v && want) return v.startsWith(want) ? null : 'value is ' + say(v);
                        return say(v) === say(want) ? null : 'value is ' + say(v); }";
                    if (action == "expectNotification") Required(args, "contains");
                    else if (action != "expectVisible") Required(args, "field");
                    var payload = new JArray(action, args).ToString(Newtonsoft.Json.Formatting.None);
                    if (recorder != null)
                    {
                        var element = action == "expectNotification"
                            ? await UiRecorder.Visible(page, f => f.GetByText((string)args["contains"]))
                            : await UiRecorder.FormElement(page, args);
                        await recorder.Aim(page, element, false);
                    }
                    var until = DateTime.UtcNow.AddMilliseconds(Math.Min(timeout, 8000));
                    string found;
                    do
                    {
                        form = await FormFrame(page, null, timeout);
                        found = await form.EvaluateAsync<string>(Check, payload);
                        if (found == null) return null;
                        await page.WaitForTimeoutAsync(300);
                    } while (DateTime.UtcNow < until);
                    throw new InvalidOperationException($"Expected {json}, but {found}.");
                }
            }
        }

        // ---------- finding elements on any page or frame ----------

        private static bool HasTarget(JObject a) =>
            new[] { "selector", "label", "text", "role", "placeholder" }.Any(k => !string.IsNullOrWhiteSpace((string)a[k]));

        private static string TargetText(JObject a) =>
            (string)a["label"] ?? (string)a["text"] ?? (string)a["placeholder"] ?? (string)a["selector"] ??
            ((string)a["role"] + ((string)a["name"] != null ? " " + (string)a["name"] : ""));

        private static IEnumerable<IFrame> Frames(IPage page, JObject a)
        {
            var want = ((string)a["frame"])?.Trim();
            if (string.IsNullOrEmpty(want)) return page.Frames;
            return page.Frames.Where(f =>
            {
                if (string.Equals(f.Name, want, StringComparison.OrdinalIgnoreCase)) return true;
                try { return Uri.UnescapeDataString(f.Url).IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0; } catch (UriFormatException) { return false; }
            });
        }

        // Every way the target could match in one frame, most specific first.
        private static IEnumerable<ILocator> Candidates(IFrame f, JObject a, string action)
        {
            var exact = (bool?)a["exact"] != false;
            if (!string.IsNullOrWhiteSpace((string)a["selector"])) { yield return f.Locator((string)a["selector"]); yield break; }
            if (!string.IsNullOrWhiteSpace((string)a["role"]))
            {
                if (!Enum.TryParse((string)a["role"], true, out AriaRole role)) throw new ArgumentException($"Unknown role '{(string)a["role"]}'. Use button, link, textbox, combobox, checkbox, tab, menuitem, option, row, cell...");
                yield return f.GetByRole(role, new FrameGetByRoleOptions { Name = (string)a["name"], Exact = (string)a["name"] != null && exact });
                yield break;
            }
            if (!string.IsNullOrWhiteSpace((string)a["label"]))
            {
                yield return f.GetByLabel((string)a["label"], new FrameGetByLabelOptions { Exact = exact });
                yield return f.GetByRole(AriaRole.Textbox, new FrameGetByRoleOptions { Name = (string)a["label"], Exact = exact });
                yield return f.GetByRole(AriaRole.Combobox, new FrameGetByRoleOptions { Name = (string)a["label"], Exact = exact });
                yield break;
            }
            if (!string.IsNullOrWhiteSpace((string)a["placeholder"])) { yield return f.GetByPlaceholder((string)a["placeholder"], new FrameGetByPlaceholderOptions { Exact = exact }); yield break; }
            var text = (string)a["text"];
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException($"'{action}' needs a target: label, text, role, placeholder or selector.");
            if (action == "click")
            {
                yield return f.GetByRole(AriaRole.Button, new FrameGetByRoleOptions { Name = text, Exact = exact });
                yield return f.GetByRole(AriaRole.Menuitem, new FrameGetByRoleOptions { Name = text, Exact = exact });
                yield return f.GetByRole(AriaRole.Link, new FrameGetByRoleOptions { Name = text, Exact = exact });
                yield return f.GetByRole(AriaRole.Tab, new FrameGetByRoleOptions { Name = text, Exact = exact });
            }
            yield return f.GetByText(text, new FrameGetByTextOptions { Exact = exact });
        }

        /// <summary>The first visible element matching the target, waiting up to the timeout (pages and frames load late).</summary>
        private static async Task<ILocator> Find(IPage page, JObject a, int timeout, string action)
        {
            var index = (int?)a["index"] ?? 0;
            var until = DateTime.UtcNow.AddMilliseconds(timeout);
            var framesSeen = false;
            do
            {
                foreach (var frame in Frames(page, a))
                {
                    framesSeen = true;
                    foreach (var candidate in Candidates(frame, a, action))
                    {
                        try
                        {
                            var item = index > 0 ? candidate.Nth(index) : candidate.First;
                            if (await item.IsVisibleAsync()) return item;
                        }
                        catch (PlaywrightException) { /* frame navigated or element replaced */ }
                    }
                }
                await page.WaitForTimeoutAsync(300);
            } while (DateTime.UtcNow < until);
            if (!framesSeen) throw new TimeoutException($"No frame matched '{(string)a["frame"]}'. Frames on the page: " +
                string.Join(", ", page.Frames.Select(f => string.IsNullOrEmpty(f.Name) ? Short(f.Url) : f.Name).Distinct().Take(12)));
            throw new TimeoutException($"Nothing visible matched {TargetText(a)}{((string)a["frame"] != null ? " in frame " + (string)a["frame"] : "")}.");
        }

        private static async Task Gone(IPage page, JObject a, int timeout)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeout);
            do
            {
                var any = false;
                foreach (var frame in Frames(page, a))
                    foreach (var candidate in Candidates(frame, a, "expectElement"))
                        try { if (await candidate.First.IsVisibleAsync()) any = true; } catch (PlaywrightException) { }
                if (!any) return;
                await page.WaitForTimeoutAsync(300);
            } while (DateTime.UtcNow < until);
            throw new InvalidOperationException($"{TargetText(a)} is still visible.");
        }

        // Null when text, value and count hold; else what was found.
        private static async Task<string> Mismatch(IPage page, ILocator target, JObject a)
        {
            if (a["count"] != null)
            {
                var n = 0;
                foreach (var frame in Frames(page, a))
                    foreach (var c in Candidates(frame, a, "expectElement").Take(1))
                        try { n += await c.CountAsync(); } catch (PlaywrightException) { }
                if (n != (int)a["count"]) return $"{n} matched";
            }
            if (a["text"] != null && (a["label"] != null || a["role"] != null || a["selector"] != null || a["placeholder"] != null))
            {
                var t = await target.InnerTextAsync();
                if (t.IndexOf((string)a["text"], StringComparison.OrdinalIgnoreCase) < 0) return "its text is " + JsonText(t);
            }
            if (a["value"] != null)
            {
                var v = await target.InputValueAsync();
                if (v != (string)a["value"]) return "its value is " + JsonText(v);
            }
            return null;
        }

        private static string JsonText(string s) => Newtonsoft.Json.JsonConvert.ToString(s == null ? null : s.Length > 120 ? s.Substring(0, 120) + "..." : s);

        private static string Short(string url) => url == null ? "" : url.Length > 60 ? url.Substring(0, 60) + "..." : url;

        // Web resources and CRM pages of this organization only, so a test cannot be pointed at another site with the profile's sign-in.
        private static string NavigateAddress(Uri organization, JObject a)
        {
            var resource = ((string)a["webResource"])?.Trim();
            Uri address;
            if (!string.IsNullOrEmpty(resource))
            {
                address = new Uri(organization, "WebResources/" + resource.TrimStart('/'));
                var data = (string)a["data"];
                if (!string.IsNullOrEmpty(data)) address = new Uri(address.AbsoluteUri + "?data=" + Uri.EscapeDataString(data));
            }
            else
            {
                var url = Required(a, "url");
                address = Uri.TryCreate(url, UriKind.Absolute, out var abs) ? abs : new Uri(organization, url.TrimStart('/'));
            }
            if (!string.Equals(address.Host, organization.Host, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"'navigate' only opens pages of the organization ({organization.Host}).");
            return address.AbsoluteUri;
        }

        private static string Required(JObject args, string key)
        {
            var value = (string)args[key];
            return string.IsNullOrWhiteSpace(value) ? throw new ArgumentException($"The step needs '{key}'.") : value;
        }
    }

    internal static class UiTestExtensions
    {
        public static T SingleOrDefaultSafe<T>(this IEnumerable<T> items) where T : class
        {
            var list = items.Take(2).ToList();
            return list.Count == 1 ? list[0] : null;
        }

        public static async Task WaitAsyncSafe(this Task task, int milliseconds)
        {
            if (await Task.WhenAny(task, Task.Delay(milliseconds)) != task) throw new TimeoutException("Timed out.");
            await task;
        }
    }
}
