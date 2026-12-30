using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using D365.OnPrem.McpServer.Analysis;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Port of the toolkit's Plugin Step State Sync. Snapshot files are compatible with the extension ("crm-plugin-step-states/v1").</summary>
    [McpServerToolType]
    public sealed class StepStateSyncTools : CrmToolBase
    {
        private readonly SettingsStore _store;

        public StepStateSyncTools(CrmConnection conn, SdkJson json, SettingsStore store) : base(conn, json) { _store = store; }

        [McpServerTool(Name = "export_step_states", ReadOnly = true)]
        [Description("Save the enabled/disabled state of custom plugin steps to a JSON snapshot (crm-plugin-step-states/v1, the same format as the " +
                     "CRM Developer Toolkit extension). Microsoft/system assemblies, hidden steps and unresolved registrations are skipped and listed.")]
        public string ExportStepStates(
            [Description("Profile to read (default: active).")] string profile = null,
            [Description("Only steps in this solution (optional).")] string solution = null,
            [Description("With a solution: also include steps of plugin types/assemblies that are in it (default false).")] bool expandSolution = false,
            [Description("Only assemblies whose name starts with one of these (optional).")] string[] assemblyPrefixes = null,
            [Description("Output .json path (defaults to the server output directory).")] string outputPath = null) => Run(() =>
        {
            var c = ProfileConnections.OpenReadOnly(_store, Conn, profile);
            try
            {
                var inv = StepStates.Read(c, solution, expandSolution, assemblyPrefixes);
                if (inv.Eligible.Count == 0) throw new InvalidOperationException("No eligible custom plugin steps in scope.");
                var scope = new JObject { ["solution"] = inv.Solution, ["expandSolution"] = expandSolution, ["assemblyPrefixes"] = new JArray(assemblyPrefixes ?? new string[0]) };
                var snap = StepStates.Snapshot(inv.Eligible, c, scope);
                var path = OutPath(outputPath, $"PluginStepStates_{c.Settings.ProfileName ?? "org"}_{DateTime.Now:yyyyMMdd-HHmm}.json");
                File.WriteAllText(path, snap.ToString(Formatting.Indented), new UTF8Encoding(false));
                return new JObject
                {
                    ["File"] = path, ["Steps"] = inv.Eligible.Count,
                    ["Enabled"] = inv.Eligible.Count(s => s.State == 0), ["Disabled"] = inv.Eligible.Count(s => s.State == 1),
                    ["Skipped"] = inv.Skipped.Count,
                    ["SkippedByReason"] = JObject.FromObject(inv.Skipped.GroupBy(s => (string)s["reason"]).ToDictionary(g => g.Key, g => g.Count()))
                };
            }
            finally { c.Dispose(); }
        });

        [McpServerTool(Name = "compare_step_states", ReadOnly = true)]
        [Description("Compare plugin step states from a source (a snapshot file or another profile) with a target profile (default: active). " +
                     "Steps match by GUID first, then by exact registration identity (assembly, token, type, name, message, entities, stage, mode, rank, " +
                     "deployment, filtering attributes). Results: Change, Unchanged, Missing, Conflict, Ambiguous, plus target-only steps. " +
                     "Returns a planFingerprint to pass to apply_step_states.")]
        public string CompareStepStates(
            [Description("Source: path to a crm-plugin-step-states/v1 .json file, or a profile name.")] string source,
            [Description("Target profile (default: active).")] string targetProfile = null,
            [Description("Include Unchanged rows in the output (default false).")] bool includeUnchanged = false) => Run(() =>
        {
            var plan = BuildPlan(source, targetProfile);
            return Describe(plan, includeUnchanged);
        });

        [McpServerTool(Name = "apply_step_states")]
        [Description("Apply the 'Change' rows of a step-state comparison to the target profile: enable or disable each step to match the source. " +
                     "Re-checks the plan against planFingerprint (from compare_step_states) and refuses if anything changed, backs up the affected " +
                     "steps first (per the profile's backup mode), applies one step at a time, stops at the first error and reads each state back. " +
                     "Needs a writable target. Only Change rows are touched; Missing/Conflict/Ambiguous rows never are.")]
        public string ApplyStepStates(
            [Description("Same source as compare_step_states (snapshot file path or profile name).")] string source,
            [Description("planFingerprint returned by compare_step_states.")] string planFingerprint,
            [Description("Target profile (default: active). Must match the profile that was compared.")] string targetProfile = null) => Run(() =>
        {
            var target = ResolveTarget(targetProfile);
            target.EnsureWritable("apply_step_states");
            try
            {
                var plan = BuildPlan(source, targetProfile, target);
                var fp = StepStates.Fingerprint(plan.Rows);
                if (!string.Equals(fp, planFingerprint, StringComparison.Ordinal))
                    throw new InvalidOperationException("The target or source changed since the comparison (fingerprint mismatch). Run compare_step_states again.");
                var changes = plan.Rows.Where(r => r.Result == "Change").ToList();
                if (changes.Count == 0) return new JObject { ["Applied"] = 0, ["Message"] = "Nothing to change." };

                var backupId = Conn.Backups?.BeforeBulkUpdate("ApplyStepStates", "sdkmessageprocessingstep",
                    changes.Select(r => Guid.Parse(r.Target.Id)).ToList(), new[] { "statecode", "statuscode" }, target);

                var done = new JArray();
                foreach (var r in changes)
                {
                    var id = Guid.Parse(r.Target.Id);
                    try
                    {
                        // Wrapped in ExecuteMultiple so the per-record snapshot isn't repeated: the bulk backup above covers these steps.
                        var resp = target.Execute<ExecuteMultipleResponse>(new ExecuteMultipleRequest
                        {
                            Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = true },
                            Requests = new OrganizationRequestCollection
                            {
                                new SetStateRequest { EntityMoniker = new EntityReference("sdkmessageprocessingstep", id), State = new OptionSetValue(r.Source.State), Status = new OptionSetValue(r.Source.Status) }
                            }
                        });
                        var fault = resp.Responses.FirstOrDefault(x => x.Fault != null)?.Fault;
                        if (fault != null) throw new InvalidOperationException(fault.Message);
                        var back = target.Retrieve("sdkmessageprocessingstep", id, new ColumnSet("statecode", "statuscode"));
                        var state = back.GetAttributeValue<OptionSetValue>("statecode")?.Value;
                        var status = back.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
                        if (state != r.Source.State || status != r.Source.Status) throw new InvalidOperationException($"Read-back shows state {state}/{status}.");
                        done.Add(new JObject { ["step"] = r.Target.Name, ["id"] = r.Target.Id, ["now"] = StepStates.StateName(r.Source.State) });
                    }
                    catch (Exception ex)
                    {
                        return new JObject
                        {
                            ["Applied"] = done.Count, ["Remaining"] = changes.Count - done.Count, ["StoppedAt"] = r.Target.Name,
                            ["Error"] = target.Scrub(target.Wrap(ex).Message), ["BackupId"] = backupId, ["Done"] = done
                        };
                    }
                }
                target.Activity?.Write(target.Settings.ProfileName, "ApplyStepStates", $"{done.Count} plugin steps", true, null, backupId);
                return new JObject { ["Applied"] = done.Count, ["BackupId"] = backupId, ["Done"] = done };
            }
            finally { if (!ReferenceEquals(target, Conn)) target.Dispose(); }
        });

        // ---------- helpers ----------

        private sealed class Plan
        {
            public JObject Source;
            public string TargetUrl, TargetProfile;
            public List<StepStates.Row> Rows;
            public List<StepStates.Step> TargetOnly;
            public int TargetSkipped;
        }

        private CrmConnection ResolveTarget(string targetProfile)
        {
            if (string.IsNullOrWhiteSpace(targetProfile) || string.Equals(targetProfile, "active", StringComparison.OrdinalIgnoreCase) || string.Equals(targetProfile, Conn.Settings.ProfileName, StringComparison.OrdinalIgnoreCase))
                return Conn;
            var p = _store.Current.Find(targetProfile) ?? throw new ArgumentException($"Profile '{targetProfile}' not found.");
            var c = new CrmConnection(CrmSettings.FromProfile(p, Conn.OutputDirectory)) { Backups = Conn.Backups, Activity = Conn.Activity, Store = _store };
            return c;
        }

        private Plan BuildPlan(string source, string targetProfile, CrmConnection target = null)
        {
            if (string.IsNullOrWhiteSpace(source)) throw new ArgumentException("Pass a snapshot file path or a profile name as the source.");
            JObject snap;
            var file = Path.GetFullPath(Environment.ExpandEnvironmentVariables(source.Trim()));
            if (source.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || File.Exists(file))
            {
                if (!File.Exists(file)) throw new FileNotFoundException("Snapshot not found.", file);
                if (new FileInfo(file).Length > 25 * 1024 * 1024) throw new ArgumentException("Snapshot is larger than 25 MB.");
                snap = JObject.Parse(File.ReadAllText(file));
            }
            else
            {
                var sc = ProfileConnections.OpenReadOnly(_store, Conn, source);
                try
                {
                    var inv = StepStates.Read(sc);
                    snap = StepStates.Snapshot(inv.Eligible, sc, new JObject());
                }
                finally { sc.Dispose(); }
            }
            var steps = StepStates.Validate(snap);

            var ownsTarget = target == null;
            var t = target ?? ProfileConnections.OpenReadOnly(_store, Conn, targetProfile);
            try
            {
                var scope = snap["scope"] as JObject;
                var targetInv = StepStates.Read(t, null, false, (scope?["assemblyPrefixes"] as JArray)?.Select(x => (string)x).ToArray());
                var (rows, targetOnly) = StepStates.Compare(steps, targetInv);
                return new Plan { Source = snap, TargetUrl = t.Settings.Url, TargetProfile = t.Settings.ProfileName, Rows = rows, TargetOnly = targetOnly, TargetSkipped = targetInv.Skipped.Count };
            }
            finally { if (ownsTarget) t.Dispose(); }
        }

        private static string Describe(Plan plan, bool includeUnchanged)
        {
            JObject Row(StepStates.Row r) => new JObject
            {
                ["result"] = r.Result, ["step"] = r.Source.Name, ["assembly"] = r.Source.Assembly, ["message"] = r.Source.Message, ["entity"] = r.Source.PrimaryEntity,
                ["stage"] = r.Source.Stage, ["source"] = StepStates.StateName(r.Source.State), ["target"] = r.Target == null ? null : StepStates.StateName(r.Target.State),
                ["matchedBy"] = r.Method, ["reason"] = r.Reason
            };
            var counts = plan.Rows.GroupBy(r => r.Result).ToDictionary(g => g.Key, g => g.Count());
            return new JObject
            {
                ["Source"] = new JObject { ["url"] = plan.Source["source"]["url"], ["profile"] = plan.Source["source"]["profile"], ["exportedAt"] = plan.Source["exportedAt"] },
                ["Target"] = new JObject { ["url"] = plan.TargetUrl, ["profile"] = plan.TargetProfile },
                ["Summary"] = JObject.FromObject(counts),
                ["TargetOnly"] = plan.TargetOnly.Count,
                ["TargetSkipped"] = plan.TargetSkipped,
                ["Rows"] = new JArray(plan.Rows.Where(r => includeUnchanged || r.Result != "Unchanged").OrderBy(r => r.Result).ThenBy(r => r.Source.Assembly).ThenBy(r => r.Source.Name).Select(Row)),
                ["TargetOnlySteps"] = new JArray(plan.TargetOnly.Take(200).Select(s => new JObject { ["step"] = s.Name, ["assembly"] = s.Assembly, ["state"] = StepStates.StateName(s.State) })),
                ["PlanFingerprint"] = StepStates.Fingerprint(plan.Rows),
                ["Next"] = counts.ContainsKey("Change") ? "Review the Change rows, then call apply_step_states with the same source and this PlanFingerprint." : "No changes to apply."
            }.ToString(Formatting.None);
        }

        private string OutPath(string requested, string fileName)
        {
            var path = string.IsNullOrWhiteSpace(requested) ? Path.Combine(Conn.OutputDirectory, fileName) : Path.GetFullPath(Environment.ExpandEnvironmentVariables(requested));
            if (Directory.Exists(path)) path = Path.Combine(path, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            return path;
        }
    }
}
