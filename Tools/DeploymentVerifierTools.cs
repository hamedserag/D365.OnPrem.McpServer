using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using D365.OnPrem.McpServer.Analysis;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Port of the toolkit's Deployment Verifier: compare two organizations (profiles) or one against a portable baseline.</summary>
    [McpServerToolType]
    public sealed class DeploymentVerifierTools : CrmToolBase
    {
        private readonly SettingsStore _store;

        public DeploymentVerifierTools(CrmConnection conn, SdkJson json, SettingsStore store) : base(conn, json) { _store = store; }

        [McpServerTool(Name = "verify_deployment", ReadOnly = true)]
        [Description("Check that a deployment arrived intact: compare the components of one or more solutions between two profiles (e.g. DEV and UAT). " +
                     "Compares entities, columns, option sets, relationships, security role privileges, forms, views, processes (XAML), web resources and " +
                     "plugin assemblies (content hashes), plugin types, steps and images, site maps, apps, effective ribbons, currencies and optional " +
                     "configuration data. Statuses: PASS, MISMATCH (with the differing fields), MISSING, EXTRA, UNVERIFIED, SKIPPED. Components whose GUIDs differ between the organizations are matched by name. See the actual differences of one component with diff_component. Read-only on both sides.")]
        public string VerifyDeployment(
            [Description("Source profile name (or 'active').")] string sourceProfile,
            [Description("Target profile name (or 'active').")] string targetProfile,
            [Description("Solution unique names to verify.")] string[] solutions,
            [Description("Component type codes to include (default all supported): 1 entity, 2 attribute, 9 option set, 10 relationship, 20 role, 24/60 form, 26 view, 29 process, 61 web resource, 62 site map, 80 app, 90 plugin type, 91 assembly, 92 step, 93 image.")] int[] types = null,
            [Description("Require the target solution to be managed (default true).")] bool requireManagedTarget = true,
            [Description("Report components only in the target (default true).")] bool includeExtras = true,
            [Description("Compare effective ribbons (default true; slower).")] bool includeRibbons = true,
            [Description("Compare currencies (default true).")] bool includeCurrencies = true,
            [Description("Optional configuration data rules: [{\"entity\":\"new_setting\",\"keys\":[\"new_name\"],\"fields\":[\"new_value\"]}]. No secrets.")] JsonElement? configuration = null,
            [Description("Optional report path (.md; a .json with full details is written next to it).")] string reportPath = null) => Run(() =>
        {
            var profile = BuildProfile(solutions, types, requireManagedTarget, includeExtras, includeRibbons, includeCurrencies, configuration);
            JObject source, target;
            var sc = ProfileConnections.OpenReadOnly(_store, Conn, sourceProfile);
            try { source = DeploymentSnapshot.Capture(sc, profile); } finally { sc.Dispose(); }
            var tc = ProfileConnections.OpenReadOnly(_store, Conn, targetProfile);
            try { target = DeploymentSnapshot.Capture(tc, profile); } finally { tc.Dispose(); }
            return Report(source, target, reportPath);
        });

        [McpServerTool(Name = "create_deployment_baseline", ReadOnly = true)]
        [Description("Capture a portable baseline (JSON) of one or more solutions in a profile, to verify another organization against it later " +
                     "(verify_against_baseline) when both can't be reached from this computer. Contains hashes and metadata, not data records.")]
        public string CreateDeploymentBaseline(
            [Description("Solution unique names.")] string[] solutions,
            [Description("Profile to capture (default: active).")] string profile = null,
            [Description("Output .json path (defaults to the server output directory).")] string outputPath = null,
            [Description("Component type codes (default all supported).")] int[] types = null,
            [Description("Require the target solution to be managed when verifying (default true).")] bool requireManagedTarget = true,
            [Description("Report extra components in the target (default true).")] bool includeExtras = true,
            [Description("Include effective ribbons (default true).")] bool includeRibbons = true,
            [Description("Include currencies (default true).")] bool includeCurrencies = true,
            [Description("Optional configuration data rules (see verify_deployment).")] JsonElement? configuration = null) => Run(() =>
        {
            var p = BuildProfile(solutions, types, requireManagedTarget, includeExtras, includeRibbons, includeCurrencies, configuration);
            var c = ProfileConnections.OpenReadOnly(_store, Conn, profile);
            JObject snap;
            try { snap = DeploymentSnapshot.Capture(c, p); } finally { c.Dispose(); }
            var path = OutPath(outputPath, $"DeploymentBaseline_{string.Join("+", solutions)}_{DateTime.Now:yyyyMMdd-HHmm}.json");
            File.WriteAllText(path, snap.ToString(Formatting.Indented), new UTF8Encoding(false));
            var items = (JArray)snap["items"];
            return new JObject { ["File"] = path, ["Components"] = items.Count, ["Errors"] = items.Count(i => i["error"]?.Type == JTokenType.String && (string)i["error"] != "Excluded by profile") };
        });

        [McpServerTool(Name = "verify_against_baseline", ReadOnly = true)]
        [Description("Verify a profile (default: active) against a baseline file from create_deployment_baseline, with the same statuses as verify_deployment.")]
        public string VerifyAgainstBaseline(
            [Description("Path to the baseline .json.")] string baselineFile,
            [Description("Profile to verify (default: active).")] string profile = null,
            [Description("Optional report path (.md).")] string reportPath = null) => Run(() =>
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(baselineFile));
            if (!File.Exists(path)) throw new FileNotFoundException("Baseline not found.", path);
            var source = JObject.Parse(File.ReadAllText(path));
            if ((string)source["format"] != DeploymentSnapshot.Format) throw new ArgumentException("Not a baseline made by create_deployment_baseline (format " + DeploymentSnapshot.Format + ").");
            var c = ProfileConnections.OpenReadOnly(_store, Conn, profile);
            JObject target;
            try { target = DeploymentSnapshot.Capture(c, (JObject)source["profile"]); } finally { c.Dispose(); }
            return Report(source, target, reportPath);
        });

        // ---------- helpers ----------

        private static JObject BuildProfile(string[] solutions, int[] types, bool managed, bool extras, bool ribbons, bool currencies, JsonElement? configuration)
        {
            if (solutions == null || solutions.Length == 0) throw new ArgumentException("Pass at least one solution.");
            var p = DeploymentSnapshot.DefaultProfile(solutions.Select(s => s.Trim()));
            if (types != null && types.Length > 0) p["types"] = new JArray(types.Distinct().OrderBy(t => t));
            p["managed"] = managed;
            p["extras"] = extras;
            p["ribbons"] = ribbons;
            p["currencies"] = currencies;
            var cfg = JsonArg.ToToken(configuration);
            if (cfg != null) p["configuration"] = cfg as JArray ?? throw new ArgumentException("configuration must be a JSON array.");
            DeploymentSnapshot.Validate(p);
            return p;
        }

        private string Report(JObject source, JObject target, string reportPath)
        {
            var rows = DeploymentSnapshot.Compare(source, target);
            var counts = rows.GroupBy(r => (string)r["status"]).ToDictionary(g => g.Key, g => g.Count());
            var byModule = rows.GroupBy(r => (string)r["module"]).OrderBy(g => g.Key).Select(g => new JObject
            {
                ["Module"] = g.Key,
                ["Pass"] = g.Count(r => (string)r["status"] == "PASS"),
                ["Problems"] = g.Count(r => (string)r["status"] == "MISMATCH" || (string)r["status"] == "MISSING" || (string)r["status"] == "EXTRA"),
                ["Unverified"] = g.Count(r => (string)r["status"] == "UNVERIFIED")
            });
            var findings = rows.Where(r => (string)r["status"] != "PASS" && (string)r["status"] != "SKIPPED")
                .OrderBy(r => Order((string)r["status"])).ThenBy(r => (string)r["module"]).ThenBy(r => (string)r["name"]).ToList();

            var md = new StringBuilder();
            md.Append("# Deployment verification\n\n");
            md.Append($"- Source: {source["context"]?["profile"] ?? source["context"]?["url"]} ({source["context"]?["url"]}), captured {source["createdAt"]}\n");
            md.Append($"- Target: {target["context"]?["profile"] ?? target["context"]?["url"]} ({target["context"]?["url"]}), captured {target["createdAt"]}\n");
            md.Append($"- Solutions: {string.Join(", ", ((JArray)source["profile"]["solutions"]).Select(x => (string)x))}\n");
            md.Append("- Result: " + string.Join(" · ", new[] { "PASS", "MISMATCH", "MISSING", "EXTRA", "UNVERIFIED", "SKIPPED" }.Where(counts.ContainsKey).Select(k => $"{k} {counts[k]}")) + "\n\n");
            md.Append("| Module | Pass | Problems | Unverified |\n|---|---:|---:|---:|\n");
            foreach (var m in byModule) md.Append($"| {m["Module"]} | {m["Pass"]} | {m["Problems"]} | {m["Unverified"]} |\n");
            md.Append("\n## Findings\n\n");
            if (findings.Count == 0) md.Append("No differences found in the verified scope.\n");
            foreach (var f in findings.Take(300))
            {
                var detail = ((JArray)f["details"]).Count > 0 ? " · differs: " + string.Join(", ", ((JArray)f["details"]).Select(x => (string)x)) : string.Empty;
                var err = f["error"]?.Type == JTokenType.String ? " · " + f["error"] : string.Empty;
                md.Append($"- **{f["status"]}** {f["module"]} · {f["name"]}{detail}{err}\n");
            }
            if (findings.Count > 300) md.Append($"- … {findings.Count - 300} more in the JSON report.\n");
            var byName = rows.Count(r => r["targetId"]?.Type == JTokenType.String);
            if (byName > 0) md.Append($"\n{byName} components have another GUID in the target and were matched by name.\n");
            md.Append("\nNotes: use diff_component to see what differs inside a form, view, process, web resource or ribbon. XML and binary content are compared by normalized hash. Matching solution membership does not prove identical runtime behaviour; secure configuration, data and server settings are not compared.\n");

            var path = OutPath(reportPath, $"DeploymentVerification_{DateTime.Now:yyyyMMdd-HHmm}.md");
            File.WriteAllText(path, md.ToString(), new UTF8Encoding(false));
            var jsonPath = Path.ChangeExtension(path, ".json");
            File.WriteAllText(jsonPath, new JObject { ["source"] = source["context"], ["target"] = target["context"], ["profile"] = source["profile"], ["summary"] = JObject.FromObject(counts), ["results"] = new JArray(rows) }.ToString(Formatting.Indented), new UTF8Encoding(false));

            return md.Length <= 40_000 ? md.ToString() + $"\nReport files: {path} and {jsonPath}\n"
                : new JObject { ["Summary"] = JObject.FromObject(counts), ["Modules"] = new JArray(byModule), ["Report"] = path, ["Json"] = jsonPath, ["TopFindings"] = new JArray(findings.Take(40)) }.ToString(Formatting.None);
        }

        private static int Order(string s) => s == "MISSING" ? 0 : s == "MISMATCH" ? 1 : s == "EXTRA" ? 2 : 3;

        private string OutPath(string requested, string fileName)
        {
            var path = string.IsNullOrWhiteSpace(requested) ? Path.Combine(Conn.OutputDirectory, fileName) : Path.GetFullPath(Environment.ExpandEnvironmentVariables(requested));
            if (Directory.Exists(path)) path = Path.Combine(path, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            return path;
        }
    }
}
