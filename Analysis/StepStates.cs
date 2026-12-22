using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Crm;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>
    /// Port of the toolkit's Plugin Step State Sync (shared/plugin-step-states.js + inventory). Snapshot files use the same
    /// "crm-plugin-step-states/v1" format, so files from the extension and the console utility work here and vice versa.
    /// </summary>
    public static class StepStates
    {
        public const string Format = "crm-plugin-step-states/v1";
        private static readonly Regex Excluded = new Regex(@"^(microsoft(?:\.|$)|mscrm(?:\.|$)|system(?:\.|$))", RegexOptions.IgnoreCase);

        public sealed class Step
        {
            public string Id, Name, Assembly, PublicKeyToken, PluginType, Message, PrimaryEntity, SecondaryEntity, FilteringAttributes;
            public int Stage, Mode, Rank, Deployment, State, Status;

            public JObject ToJson() => new JObject
            {
                ["id"] = Id, ["name"] = Name, ["assembly"] = Assembly, ["publicKeyToken"] = PublicKeyToken, ["pluginType"] = PluginType,
                ["message"] = Message, ["primaryEntity"] = PrimaryEntity, ["secondaryEntity"] = SecondaryEntity, ["stage"] = Stage, ["mode"] = Mode,
                ["rank"] = Rank, ["deployment"] = Deployment, ["filteringAttributes"] = FilteringAttributes, ["state"] = State, ["status"] = Status
            };

            public static Step FromJson(JObject o) => new Step
            {
                Id = (string)o["id"], Name = (string)o["name"], Assembly = (string)o["assembly"], PublicKeyToken = (string)o["publicKeyToken"] ?? string.Empty,
                PluginType = (string)o["pluginType"], Message = (string)o["message"], PrimaryEntity = (string)o["primaryEntity"] ?? string.Empty,
                SecondaryEntity = (string)o["secondaryEntity"] ?? string.Empty, FilteringAttributes = (string)o["filteringAttributes"] ?? string.Empty,
                Stage = (int)o["stage"], Mode = (int)o["mode"], Rank = (int)o["rank"], Deployment = (int)o["deployment"], State = (int)o["state"], Status = (int)o["status"]
            };

            /// <summary>Registration identity: everything except the GUID and the state.</summary>
            public string Key => JsonConvert.SerializeObject(new object[]
            {
                L(Assembly), L(PublicKeyToken), L(PluginType), L(Name), L(Message), L(PrimaryEntity), L(SecondaryEntity), Stage, Mode, Rank, Deployment, Attrs(FilteringAttributes)
            });
        }

        public sealed class Inventory
        {
            public List<Step> Eligible = new List<Step>();
            public List<JObject> Skipped = new List<JObject>();
            public string Solution;
        }

        private static string L(string s) => (s ?? string.Empty).Trim().ToLowerInvariant();
        public static string Attrs(string s) => string.Join(",", (s ?? string.Empty).Split(',').Select(L).Where(x => x.Length > 0).Distinct().OrderBy(x => x, StringComparer.Ordinal));
        public static string StateName(int s) => s == 0 ? "Enabled" : s == 1 ? "Disabled" : "Unknown";

        public static Inventory Read(CrmConnection c, string solution = null, bool expand = false, string[] assemblyPrefixes = null)
        {
            var steps = c.RetrieveAll(new QueryExpression("sdkmessageprocessingstep")
            {
                ColumnSet = new ColumnSet("name", "stage", "mode", "rank", "supporteddeployment", "filteringattributes", "ishidden", "eventhandler", "sdkmessageid", "sdkmessagefilterid", "statecode", "statuscode")
            });
            var types = c.RetrieveAll(new QueryExpression("plugintype") { ColumnSet = new ColumnSet("typename", "pluginassemblyid") }).ToDictionary(t => t.Id);
            var assemblies = c.RetrieveAll(new QueryExpression("pluginassembly") { ColumnSet = new ColumnSet("name", "publickeytoken") }).ToDictionary(a => a.Id);
            var messages = c.RetrieveAll(new QueryExpression("sdkmessage") { ColumnSet = new ColumnSet("name") }).ToDictionary(m => m.Id, m => m.GetAttributeValue<string>("name"));
            var filters = c.RetrieveAll(new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet("primaryobjecttypecode", "secondaryobjecttypecode") }).ToDictionary(f => f.Id);

            HashSet<string> members = null;
            var inv = new Inventory();
            if (!string.IsNullOrWhiteSpace(solution))
            {
                var q = new QueryExpression("solutioncomponent") { ColumnSet = new ColumnSet("objectid", "componenttype") };
                q.AddLink("solution", "solutionid", "solutionid").LinkCriteria.AddCondition("uniquename", ConditionOperator.Equal, solution.Trim());
                members = new HashSet<string>(c.RetrieveAll(q).Select(r => (r.GetAttributeValue<OptionSetValue>("componenttype")?.Value ?? 0) + ":" + r.GetAttributeValue<Guid>("objectid").ToString().ToLowerInvariant()));
                if (members.Count == 0) throw new ArgumentException($"Solution '{solution}' has no components (or does not exist).");
                inv.Solution = solution.Trim();
            }
            var prefixes = (assemblyPrefixes ?? new string[0]).Select(L).Where(x => x.Length > 0).ToList();

            foreach (var r in steps)
            {
                var id = r.Id.ToString().ToLowerInvariant();
                var handler = r.GetAttributeValue<EntityReference>("eventhandler");
                types.TryGetValue(handler?.Id ?? Guid.Empty, out var t);
                Entity a = null;
                if (t != null) assemblies.TryGetValue(t.GetAttributeValue<EntityReference>("pluginassemblyid")?.Id ?? Guid.Empty, out a);
                if (members != null && !members.Contains("92:" + id) &&
                    !(expand && t != null && (members.Contains("90:" + t.Id.ToString().ToLowerInvariant()) || (a != null && members.Contains("91:" + a.Id.ToString().ToLowerInvariant())))))
                    continue;
                if (prefixes.Count > 0 && !prefixes.Any(p => L(a?.GetAttributeValue<string>("name")).StartsWith(p, StringComparison.Ordinal))) continue;

                var filterId = r.GetAttributeValue<EntityReference>("sdkmessagefilterid")?.Id;
                Entity f = null;
                if (filterId.HasValue) filters.TryGetValue(filterId.Value, out f);
                var msgId = r.GetAttributeValue<EntityReference>("sdkmessageid")?.Id ?? Guid.Empty;
                var s = new Step
                {
                    Id = id,
                    Name = r.GetAttributeValue<string>("name") ?? string.Empty,
                    Assembly = a?.GetAttributeValue<string>("name") ?? string.Empty,
                    PublicKeyToken = a?.GetAttributeValue<string>("publickeytoken") ?? string.Empty,
                    PluginType = t?.GetAttributeValue<string>("typename") ?? string.Empty,
                    Message = messages.TryGetValue(msgId, out var mn) ? mn : string.Empty,
                    PrimaryEntity = f?.GetAttributeValue<string>("primaryobjecttypecode") ?? string.Empty,
                    SecondaryEntity = f?.GetAttributeValue<string>("secondaryobjecttypecode") ?? string.Empty,
                    Stage = r.GetAttributeValue<OptionSetValue>("stage")?.Value ?? 0,
                    Mode = r.GetAttributeValue<OptionSetValue>("mode")?.Value ?? 0,
                    Rank = r.GetAttributeValue<int>("rank"),
                    Deployment = r.GetAttributeValue<OptionSetValue>("supporteddeployment")?.Value ?? 0,
                    FilteringAttributes = Attrs(r.GetAttributeValue<string>("filteringattributes")),
                    State = r.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? -1,
                    Status = r.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? -1
                };
                var hidden = r.GetAttributeValue<BooleanManagedProperty>("ishidden")?.Value == true;
                string reason = null;
                if (t == null || a == null) reason = "Not a resolved .NET plugin handler (or not accessible)";
                else if (hidden || !new[] { 10, 20, 40, 50 }.Contains(s.Stage)) reason = "Hidden/internal or unsupported stage";
                else if (s.Message.Length == 0 || (filterId.HasValue && f == null)) reason = "Unresolved registration metadata";
                else if (Excluded.IsMatch(s.Assembly)) reason = "Protected assembly-name prefix";
                else if (!((s.State == 0 && s.Status == 1) || (s.State == 1 && s.Status == 2))) reason = "Unexpected state or registration metadata";
                if (reason != null) inv.Skipped.Add(new JObject { ["id"] = id, ["name"] = s.Name, ["assembly"] = s.Assembly, ["reason"] = reason });
                else inv.Eligible.Add(s);
            }
            return inv;
        }

        public static JObject Snapshot(IEnumerable<Step> steps, CrmConnection c, JObject scope) => new JObject
        {
            ["format"] = Format,
            ["exportedAt"] = DateTime.UtcNow.ToString("o"),
            ["source"] = new JObject { ["url"] = c.Settings.Url, ["version"] = c.Client.ConnectedOrgVersion?.ToString(), ["profile"] = c.Settings.ProfileName },
            ["scope"] = scope ?? new JObject(),
            ["steps"] = new JArray(steps.Select(s => s.ToJson()))
        };

        public static List<Step> Validate(JObject data)
        {
            if ((string)data?["format"] != Format || !(data["steps"] is JArray arr)) throw new ArgumentException("Not a supported Plugin Step State Sync JSON file.");
            if (string.IsNullOrEmpty((string)data["source"]?["url"])) throw new ArgumentException("Missing source environment.");
            if (arr.Count == 0) throw new ArgumentException("Snapshot contains no steps.");
            var ids = new HashSet<string>();
            var list = new List<Step>();
            foreach (var o in arr.OfType<JObject>())
            {
                var s = Step.FromJson(o);
                if (!Guid.TryParse(s.Id, out _) || !ids.Add(L(s.Id))) throw new ArgumentException("Invalid or repeated step GUID in snapshot.");
                if (string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Assembly) || string.IsNullOrWhiteSpace(s.PluginType) || string.IsNullOrWhiteSpace(s.Message)
                    || Excluded.IsMatch(s.Assembly) || !new[] { 10, 20, 40, 50 }.Contains(s.Stage) || !((s.State == 0 && s.Status == 1) || (s.State == 1 && s.Status == 2)))
                    throw new ArgumentException("Invalid/protected step or state in snapshot: " + s.Name);
                list.Add(s);
            }
            return list;
        }

        public sealed class Row
        {
            public Step Source, Target;
            public string Method = string.Empty, Result, Reason = string.Empty;
        }

        public static (List<Row> Rows, List<Step> TargetOnly) Compare(List<Step> source, Inventory inv)
        {
            var targetById = inv.Eligible.ToDictionary(s => L(s.Id));
            var skippedById = inv.Skipped.ToDictionary(s => L((string)s["id"]), s => (string)s["reason"]);
            var sourceKeys = source.GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.Count());
            var targetKeys = inv.Eligible.GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.ToList());
            var rows = source.Select(s =>
            {
                var row = new Row { Source = s };
                if (targetById.TryGetValue(L(s.Id), out var exact))
                {
                    if (exact.Key == s.Key) { row.Target = exact; row.Method = "GUID"; }
                    else { row.Result = "Conflict"; row.Reason = "GUID exists but registration identity differs"; }
                }
                else if (skippedById.TryGetValue(L(s.Id), out var why)) { row.Result = "Conflict"; row.Reason = "Same GUID is excluded on target: " + why; }
                else if (!targetKeys.TryGetValue(s.Key, out var candidates)) { row.Result = "Missing"; row.Reason = "No exact registration identity on target"; }
                else if (candidates.Count != 1 || sourceKeys[s.Key] != 1) { row.Result = "Ambiguous"; row.Reason = "Registration identity is not unique"; }
                else { row.Target = candidates[0]; row.Method = "Registration identity"; }
                if (row.Target != null) row.Result = row.Target.State == s.State && row.Target.Status == s.Status ? "Unchanged" : "Change";
                return row;
            }).ToList();
            foreach (var g in rows.Where(r => r.Target != null).GroupBy(r => L(r.Target.Id)).Where(g => g.Count() > 1))
                foreach (var r in g) { r.Result = "Ambiguous"; r.Reason = "Multiple source steps claim the same target"; r.Target = null; }
            var matched = new HashSet<string>(rows.Where(r => r.Target != null).Select(r => L(r.Target.Id)));
            return (rows, inv.Eligible.Where(s => !matched.Contains(L(s.Id))).ToList());
        }

        public static string Fingerprint(List<Row> rows) => JsonConvert.SerializeObject(rows
            .Select(r => new object[] { L(r.Source.Id), r.Result, r.Reason, r.Method, r.Target == null ? null : L(r.Target.Id), r.Target?.Key, r.Target?.State, r.Target?.Status })
            .OrderBy(x => (string)x[0], StringComparer.Ordinal));
    }
}
