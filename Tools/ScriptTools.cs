using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Runs C# scripts for data patches in a separate process, dry run first, keeping each script, its log and the records as they were.</summary>
    [McpServerToolType]
    public sealed class ScriptTools : CrmToolBase
    {
        private readonly SettingsStore _store;

        public ScriptTools(CrmConnection conn, SdkJson json, SettingsStore store) : base(conn, json) { _store = store; }

        private string Root => Path.Combine(_store.Directory, "scripts");

        [McpServerTool(Name = "run_csharp", Destructive = true)]
        [Description("Compile and run a C# script against the active profile's organization, for data patches and checks too big for single record calls. " +
                     "The script sees: Service (IOrganizationService), DryRun, Args (the 'args' object, a JObject), Log(anything) and Fetch(fetchXml) (all pages). " +
                     "Usings for System.Linq, Microsoft.Xrm.Sdk(.Query/.Messages), Microsoft.Crm.Sdk.Messages and Newtonsoft.Json.Linq are in place; a final " +
                     "expression or 'return' gives ReturnValue. dryRun=true (default) sends no changes: creates, updates, deletes and non-read requests are logged and counted. " +
                     "Run a dry run, show the user the counts and log, and only then run with dryRun=false. Every run keeps script.csx, log.txt and changes.jsonl " +
                     "(each change with the record as it was before) in a folder named in the result. A real run needs a writable profile and is not covered by backups.")]
        public string RunCsharp(
            [Description("The C# script, or a path to a .csx file.")] string code,
            [Description("true (default): send no changes, only count and log them.")] bool dryRun = true,
            [Description("A JSON object the script reads as Args, e.g. {\"ids\":[...]}.")] JsonElement? args = null,
            [Description("Short name for the run folder, e.g. fix-missing-region.")] string name = null,
            [Description("Seconds before the script is stopped (10 to 3600, default 300).")] int timeoutSeconds = 300) => Run(() =>
        {
            if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("'code' is required.");
            if (!dryRun) Conn.EnsureWritable("run_csharp");
            var source = code.Trim().EndsWith(".csx", StringComparison.OrdinalIgnoreCase) && File.Exists(code.Trim()) ? File.ReadAllText(code.Trim()) : code;
            var label = Regex.Replace(string.IsNullOrWhiteSpace(name) ? "script" : name.Trim(), @"[^A-Za-z0-9_.\-]+", "-");
            if (label.Length > 40) label = label.Substring(0, 40);
            var folder = Path.Combine(Root, $"{DateTime.Now:yyyyMMdd-HHmmss}-{label}{(dryRun ? "-dry" : "")}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "script.csx"), source, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(folder, "args.json"), (JsonArg.ToObject(args, "args") ?? new JObject()).ToString(), new UTF8Encoding(false));

            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var arguments = $"--run-script \"{folder}\"" + (Conn.Settings?.ProfileName != null ? $" --profile \"{Conn.Settings.ProfileName}\"" : "") + (dryRun ? " --dry-run" : "");
            var start = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using (var p = Process.Start(start))
            {
                var output = p.StandardOutput.ReadToEndAsync();
                var errors = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(Math.Max(10, Math.Min(3600, timeoutSeconds)) * 1000))
                {
                    try { p.Kill(); } catch (InvalidOperationException) { }
                    throw new TimeoutException($"The script was stopped after {timeoutSeconds} seconds. Changes made so far are listed in {Path.Combine(folder, "changes.jsonl")}.");
                }
                var text = output.Result.Trim();
                JObject result;
                try { result = JObject.Parse(text); }
                catch (Newtonsoft.Json.JsonException) { throw new InvalidOperationException("The script runner failed: " + Last(errors.Result + " " + text)); }
                if (dryRun && (bool?)result["Passed"] == true)
                    result["Next"] = "Show the user the changes and log; to apply them, run the same code with dryRun=false.";
                return result;
            }
        });

        private static string Last(string s) { s = (s ?? "").Trim(); return s.Length > 1500 ? s.Substring(s.Length - 1500) : s; }
    }
}
