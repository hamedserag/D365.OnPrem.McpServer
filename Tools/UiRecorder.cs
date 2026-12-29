using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using D365.OnPrem.McpServer.Ui;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Takes the pictures of one run and notes where on screen each step acted, so the player can draw the pointer.
    /// Recording never changes a test result: its own failures are ignored.
    /// </summary>
    internal sealed class UiRecorder
    {
        public const int Width = 1600, Height = 900;

        private readonly UiRunStore _store;
        private readonly DateTime _started = DateTime.UtcNow;
        private readonly JArray _steps = new JArray();
        private JObject _current;
        private DateTime _stepStarted;

        public UiRecorder(UiRunStore store, string suite, string name, string profile, string organization)
        {
            _store = store;
            Run = new JObject
            {
                ["id"] = UiRunStore.NewId(), ["suite"] = suite, ["case"] = name, ["profile"] = profile, ["organization"] = organization,
                ["startedAt"] = DateTime.Now.ToString("s"), ["viewport"] = new JObject { ["w"] = Width, ["h"] = Height }, ["steps"] = _steps
            };
        }

        public JObject Run { get; }

        /// <summary>Steps in the test, for the player's "running now" line.</summary>
        public int Total { get; set; }
        public string Id => (string)Run["id"];

        public void Begin(int number, string action, JObject args, string user)
        {
            _stepStarted = DateTime.UtcNow;
            _current = new JObject
            {
                ["n"] = number, ["action"] = action, ["user"] = user, ["caption"] = Describe(action, args),
                ["kind"] = action == "click" || action == "save" ? "click" : action == "set" ? "fill" : action.StartsWith("expect") ? "check" : "view"
            };
            _store.LiveStep(number, (string)_current["caption"], user);
            if (action == "set") _current["value"] = args["value"] == null ? "" : args["value"].ToString(Newtonsoft.Json.Formatting.None).Trim('"');
        }

        /// <summary>Note the element a step is about; with <paramref name="before"/>, also picture the screen before acting on it.</summary>
        public async Task Aim(IPage page, ILocator element, bool before)
        {
            if (_current == null) return;
            try
            {
                if (element != null)
                {
                    await element.ScrollIntoViewIfNeededAsync(new LocatorScrollIntoViewIfNeededOptions { Timeout = 2000 });
                    var box = await element.BoundingBoxAsync(new LocatorBoundingBoxOptions { Timeout = 2000 });
                    if (box != null) _current["box"] = new JObject { ["x"] = box.X, ["y"] = box.Y, ["w"] = box.Width, ["h"] = box.Height };
                }
                if (before) _current["before"] = await Picture(page, "a");
            }
            catch (PlaywrightException) { }
            catch (TimeoutException) { }
            catch (IOException) { }
        }

        public async Task End(IPage page, string error)
        {
            if (_current == null) return;
            try
            {
                if (page != null)
                {
                    await page.WaitForTimeoutAsync(800);   // let the form redraw
                    _current["after"] = await Picture(page, "b");
                }
            }
            catch (PlaywrightException) { }
            catch (IOException) { }
            _current["passed"] = error == null;
            if (error != null) _current["error"] = error;
            _current["ms"] = (int)(DateTime.UtcNow - _stepStarted).TotalMilliseconds;
            _steps.Add(_current);
            _current = null;
        }

        public void Save(int stepsTotal, string error)
        {
            Run["passed"] = error == null;
            if (error != null) Run["error"] = error;
            Run["stepsTotal"] = stepsTotal;
            Run["durationMs"] = (int)(DateTime.UtcNow - _started).TotalMilliseconds;
            _store.Save(Run);
        }

        private async Task<string> Picture(IPage page, string suffix)
        {
            var file = $"{(int)_current["n"]:00}{suffix}.png";
            var folder = _store.Folder(Id);
            Directory.CreateDirectory(folder);
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(folder, file) });
            return file;
        }

        /// <summary>The first visible match in any frame, or null.</summary>
        public static async Task<ILocator> Visible(IPage page, Func<IFrame, ILocator> find)
        {
            foreach (var frame in page.Frames)
            {
                try
                {
                    var element = find(frame).First;
                    if (await element.IsVisibleAsync()) return element;
                }
                catch (PlaywrightException) { }
            }
            return null;
        }

        /// <summary>The on-screen element of a form field, section or tab.</summary>
        public static Task<ILocator> FormElement(IPage page, JObject args)
        {
            var field = (string)args["field"];
            var section = ((string)args["section"])?.Split('.').Last();
            var tab = (string)args["tab"];
            var name = field ?? section ?? tab;
            if (name == null || !Regex.IsMatch(name, @"^[A-Za-z0-9_\-{}]+$")) return Task.FromResult<ILocator>(null);
            var selector = field != null ? $"[data-id='{name}'], [data-id^='{name}.fieldControl'], [id='{name}']"
                : section != null ? $"[data-id='{name}'], [name='{name}']"
                : $"[data-id='tablist-{name}'], [name='{name}']";
            return Visible(page, f => f.Locator(selector));
        }

        private static string Target(JObject a) =>
            (string)a["label"] ?? (string)a["text"] ?? (string)a["placeholder"] ?? (string)a["name"] ?? (string)a["role"] ?? (string)a["selector"] ?? "the page";

        private static string Describe(string action, JObject a)
        {
            string Show(JToken v) => v == null || v.Type == JTokenType.Null ? "empty" : v.ToString(Newtonsoft.Json.Formatting.None);
            var thing = (string)a["field"] ?? (string)a["section"] ?? (string)a["tab"];
            switch (action)
            {
                case "as": return "Switch to " + (string)a["user"];
                case "open": return "Open " + ((string)a["id"] == null ? "a new " + (string)a["entity"] : "the " + (string)a["entity"] + " record");
                case "set": return $"Set {thing} to {Show(a["value"])}";
                case "expectValue": return $"Check {thing} is {Show(a["equals"])}";
                case "expectVisible": return $"Check {thing} is {((bool?)a["visible"] == false ? "hidden" : "visible")}";
                case "expectRequired": return $"Check {thing} requirement is {(string)a["level"]}";
                case "expectDisabled": return $"Check {thing} is {((bool?)a["disabled"] == false ? "editable" : "locked")}";
                case "expectNotification": return $"Check the message \"{(string)a["contains"]}\" is {((bool?)a["present"] == false ? "not shown" : "shown")}";
                case "expectText": return $"Check the page shows \"{(string)a["contains"]}\"";
                case "click": return "Click " + Target(a);
                case "evaluate": return "Run a script" + ((string)a["saveAs"] != null ? " and keep the result as " + (string)a["saveAs"] : "");
                case "manual": return "Tester: " + (string)a["instruction"];
                case "navigate": return "Open " + ((string)a["webResource"] ?? (string)a["url"]);
                case "type": return $"Type \"{(string)a["value"]}\" in {Target(a)}";
                case "press": return "Press " + (string)a["key"] + (a["label"] != null || a["selector"] != null || a["text"] != null || a["role"] != null || a["placeholder"] != null ? " in " + Target(a) : "");
                case "select": return $"Choose {(string)a["option"]} in {Target(a)}";
                case "check": return ((bool?)a["checked"] == false ? "Untick " : "Tick ") + Target(a);
                case "hover": return "Point at " + Target(a);
                case "waitFor": return $"Wait for {Target(a)} to {((string)a["state"] == "hidden" ? "go" : "appear")}";
                case "expectElement": return $"Check {Target(a)} is " + ((bool?)a["visible"] == false ? "hidden" :
                    a["value"] != null ? $"\"{(string)a["value"]}\"" : a["count"] != null ? $"there {(int)a["count"]} times" : "shown");
                case "save": return "Save the record";
                case "wait": return $"Wait {(double?)a["seconds"] ?? 1} s";
                default: return action;
            }
        }
    }
}
