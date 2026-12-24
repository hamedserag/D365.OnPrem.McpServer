using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Config;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Ui
{
    /// <summary>
    /// Recorded UI test runs for the player: &lt;settings&gt;\ui-runs\&lt;id&gt;\ with run.json, the step pictures and,
    /// once someone has judged a step, review.json.
    /// </summary>
    public sealed class UiRunStore
    {
        private const int KeepPerCase = 10;
        private const int KeepTotal = 200;
        private static readonly Regex Id = new Regex(@"^\d{8}-\d{6}-[0-9a-f]{4}$");
        private static readonly Regex Picture = new Regex(@"^\d{2,3}[ab]\.png$");
        private readonly SettingsStore _store;
        private readonly object _sync = new object();

        public UiRunStore(SettingsStore store) { _store = store; }

        public string Root => Path.Combine(_store.Directory, "ui-runs");
        public string TestsFolder => Path.Combine(_store.Directory, "ui-tests");

        public string Folder(string id)
        {
            if (id == null || !Id.IsMatch(id)) throw new ArgumentException("Unknown run.");
            return Path.Combine(Root, id);
        }

        public static string NewId() => $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N").Substring(0, 4)}";

        public void Save(JObject run)
        {
            var folder = Folder((string)run["id"]);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "run.json"), run.ToString(), new UTF8Encoding(false));
            Prune();
        }

        public byte[] Image(string id, string file)
        {
            if (file == null || !Picture.IsMatch(file)) throw new ArgumentException("Unknown picture.");
            return File.ReadAllBytes(Path.Combine(Folder(id), file));
        }

        /// <summary>A run with the reviewer's verdicts merged into its steps.</summary>
        public JObject Get(string id)
        {
            var file = Path.Combine(Folder(id), "run.json");
            if (!File.Exists(file)) throw new ArgumentException("That run no longer exists.");
            var run = JObject.Parse(File.ReadAllText(file));
            var review = Review(id);
            foreach (JObject step in (JArray)run["steps"])
                if (review[(string)step["n"]] is JObject judged) step["review"] = judged;
            return run;
        }

        /// <summary>One line per run, newest first.</summary>
        public JArray List()
        {
            var list = new JArray();
            if (!Directory.Exists(Root)) return list;
            foreach (var folder in Directory.GetDirectories(Root).OrderByDescending(f => f, StringComparer.Ordinal))
            {
                var id = Path.GetFileName(folder);
                if (!Id.IsMatch(id)) continue;
                try
                {
                    var run = Get(id);
                    var reviews = ((JArray)run["steps"]).Select(s => (string)s["review"]?["verdict"]).ToList();
                    list.Add(new JObject
                    {
                        ["id"] = id, ["suite"] = run["suite"], ["case"] = run["case"], ["startedAt"] = run["startedAt"], ["passed"] = run["passed"],
                        ["steps"] = run["stepsTotal"], ["durationMs"] = run["durationMs"], ["organization"] = run["organization"], ["profile"] = run["profile"],
                        ["reviewedOk"] = reviews.Count(v => v == "ok"), ["reviewedWrong"] = reviews.Count(v => v == "wrong")
                    });
                }
                catch (Exception ex) when (ex is IOException || ex is Newtonsoft.Json.JsonException) { /* half written or damaged */ }
            }
            return list;
        }

        /// <summary>Saved test cases, so the player can also show those not run yet.</summary>
        public JArray Tests()
        {
            var list = new JArray();
            if (!Directory.Exists(TestsFolder)) return list;
            foreach (var file in Directory.GetFiles(TestsFolder, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try { list.Add(new JObject { ["case"] = Path.GetFileNameWithoutExtension(file), ["suite"] = SuiteOf(JObject.Parse(File.ReadAllText(file))) }); }
                catch (Exception ex) when (ex is IOException || ex is Newtonsoft.Json.JsonException) { }
            }
            return list;
        }

        public static string SuiteOf(JObject definition)
        {
            var suite = ((string)definition["suite"])?.Trim();
            return string.IsNullOrEmpty(suite) ? "General" : suite;
        }

        public void SetReview(string id, int step, string verdict, string comment)
        {
            if (verdict != "ok" && verdict != "wrong" && verdict != "") throw new ArgumentException("A verdict is 'ok', 'wrong' or empty.");
            comment = (comment ?? string.Empty).Trim();
            if (comment.Length > 2000) throw new ArgumentException("The comment is too long.");
            lock (_sync)
            {
                if (!File.Exists(Path.Combine(Folder(id), "run.json"))) throw new ArgumentException("That run no longer exists.");
                var review = Review(id);
                if (verdict == "" && comment == "") review.Remove(step.ToString());
                else review[step.ToString()] = new JObject { ["verdict"] = verdict, ["comment"] = comment };
                File.WriteAllText(Path.Combine(Folder(id), "review.json"), review.ToString(), new UTF8Encoding(false));
            }
        }

        public void Delete(string id)
        {
            var folder = Folder(id);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        private JObject Review(string id)
        {
            var file = Path.Combine(Folder(id), "review.json");
            return File.Exists(file) ? JObject.Parse(File.ReadAllText(file)) : new JObject();
        }

        // Old runs go so the pictures do not fill the disk; runs someone reviewed are kept.
        private void Prune()
        {
            try
            {
                var runs = List().Cast<JObject>().ToList();
                var old = runs.GroupBy(r => (string)r["suite"] + "\n" + (string)r["case"]).SelectMany(g => g.Skip(KeepPerCase))
                    .Concat(runs.Skip(KeepTotal))
                    .Where(r => (int)r["reviewedOk"] + (int)r["reviewedWrong"] == 0)
                    .Select(r => (string)r["id"]).Distinct().ToList();
                foreach (var id in old) Delete(id);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }
}
