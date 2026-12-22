using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Port of the toolkit's Solution Dependency Resolver: recursive scan of required components that are not in an unmanaged
    /// solution, then (optionally) adding the selected ones in dependency order, verifying membership after each addition.
    /// </summary>
    [McpServerToolType]
    public sealed class SolutionDependencyTools : CrmToolBase
    {
        public SolutionDependencyTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        private sealed class Component
        {
            public Guid Id;
            public int Type;
            public Guid? ParentId;
            public Guid? BaseSolutionId;
            public int? Behavior;
            public string Name;
            public List<string> RequiredBy = new List<string>();
            public string Key => $"{Type}:{Id.ToString().ToLowerInvariant()}";
        }

        [McpServerTool(Name = "resolve_solution_dependencies")]
        [Description("Find components an unmanaged solution needs but doesn't contain (recursively, the same check as before an export), with names, " +
                     "types and which component requires each. Preview by default (read-only). With apply=true, adds the selected missing components " +
                     "(keys from the preview, or 'all') in dependency order, without their subcomponents, verifies each addition and stops at the first failure.")]
        public string ResolveSolutionDependencies(
            [Description("Solution unique name (unmanaged, visible, not Default/Active).")] string solution,
            [Description("false (default) = preview only; true = add the selected components.")] bool apply = false,
            [Description("Component keys from the preview ('type:id'), or ['all'] for every missing component. Required when apply=true.")] string[] select = null,
            [Description("Follow dependencies of missing components too (default true).")] bool recursive = true,
            [Description("Stop after this many components.")] int max = 5000) =>
            apply ? Write("resolve_solution_dependencies", () => Resolve(solution, true, select, recursive, max))
                  : Run(() => Resolve(solution, false, null, recursive, max));

        private JObject Resolve(string solution, bool apply, string[] select, bool recursive, int max)
        {
            var sol = FindSolution(solution);
            var original = Members(sol.Id);
            var known = new Dictionary<string, Component>();
            var queue = new List<Component>();
            foreach (var c in original) if (!known.ContainsKey(c.Key)) { known[c.Key] = c; queue.Add(c); }
            var missing = new Dictionary<string, Component>();
            var errors = new JArray();
            var seen = new HashSet<string>();

            for (var i = 0; i < queue.Count; i++)
            {
                if (seen.Count >= max || known.Count + missing.Count > max) { errors.Add($"Component scan limit ({max}) reached; the list is incomplete."); break; }
                var c = queue[i];
                if (!seen.Add(c.Key)) continue;
                try
                {
                    var rows = Conn.Execute<RetrieveRequiredComponentsResponse>(new RetrieveRequiredComponentsRequest { ObjectId = c.Id, ComponentType = c.Type }).EntityCollection.Entities;
                    foreach (var r in rows)
                    {
                        var d = new Component
                        {
                            Id = r.GetAttributeValue<Guid>("requiredcomponentobjectid"),
                            Type = r.GetAttributeValue<OptionSetValue>("requiredcomponenttype")?.Value ?? 0,
                            ParentId = NonEmpty(r.GetAttributeValue<Guid?>("requiredcomponentparentid")),
                            BaseSolutionId = NonEmpty(r.GetAttributeValue<Guid?>("requiredcomponentbasesolutionid"))
                        };
                        if (d.Type <= 0 || d.Id == Guid.Empty) continue;
                        if (known.ContainsKey(d.Key)) continue;
                        if (!missing.TryGetValue(d.Key, out var row))
                        {
                            missing[d.Key] = row = d;
                            if (recursive) queue.Add(d);
                        }
                        if (!row.RequiredBy.Contains(c.Key)) row.RequiredBy.Add(c.Key);
                    }
                }
                catch (Exception ex) { errors.Add($"{c.Key}: {Conn.Scrub(ex.Message)}"); }
            }

            // Best-effort names: ids stay authoritative.
            var nameErrors = 0;
            foreach (var group in missing.Values.Concat(original).GroupBy(c => c.Type))
            {
                try
                {
                    var names = SolutionComponents.ResolveNames(Conn, group.Key, group.Select(c => c.Id).Distinct().ToList());
                    foreach (var c in group) if (names.TryGetValue(c.Id, out var n)) c.Name = n;
                }
                catch { nameErrors++; }
            }
            var baseNames = BaseSolutionNames(missing.Values.Where(c => c.BaseSolutionId.HasValue).Select(c => c.BaseSolutionId.Value).Distinct().ToList());

            var report = new JObject
            {
                ["Solution"] = sol.GetAttributeValue<string>("uniquename"),
                ["Components"] = original.Count,
                ["Scanned"] = seen.Count,
                ["Complete"] = errors.Count == 0,
                ["MissingCount"] = missing.Count,
                ["Missing"] = new JArray(missing.Values.OrderBy(c => c.Type).ThenBy(c => c.Name).Select(c => new JObject
                {
                    ["Key"] = c.Key,
                    ["Type"] = SolutionComponents.TypeName(c.Type),
                    ["Name"] = c.Name,
                    ["FromSolution"] = c.BaseSolutionId.HasValue && baseNames.TryGetValue(c.BaseSolutionId.Value, out var bn) ? bn : null,
                    ["RequiredBy"] = new JArray(c.RequiredBy.Select(k => Label(k, known, missing)))
                })),
                ["ScanErrors"] = errors
            };
            if (nameErrors > 0) report["Note"] = "Some names could not be resolved; ids are authoritative.";
            if (!apply)
            {
                report["Mode"] = "preview";
                if (missing.Count > 0) report["Next"] = "Review with the user, then call again with apply=true and select = the keys to add (or ['all']). Components from managed solutions (FromSolution) are usually fine to leave out if the target org has that solution.";
                return report;
            }

            // ---- apply ----
            if (errors.Count > 0) throw new InvalidOperationException("The scan is incomplete; fix the scan errors before applying.");
            if (select == null || select.Length == 0) throw new ArgumentException("select is required with apply=true: keys from the preview, or ['all'].");
            var chosen = select.Length == 1 && string.Equals(select[0], "all", StringComparison.OrdinalIgnoreCase)
                ? new HashSet<string>(missing.Keys)
                : new HashSet<string>(select.Select(s => s.Trim().ToLowerInvariant()));
            var unknown = chosen.Where(k => !missing.ContainsKey(k)).ToList();
            if (unknown.Count > 0) throw new ArgumentException("Not in the scan: " + string.Join(", ", unknown));

            var ordered = Order(missing, chosen);
            var attempts = new JArray();
            var current = new HashSet<string>(original.Select(c => c.Key));
            string stopped = null;
            foreach (var c in ordered)
            {
                if (current.Contains(c.Key)) { attempts.Add(Attempt(c, "already-present")); continue; }
                try
                {
                    Conn.Execute(new AddSolutionComponentRequest
                    {
                        ComponentId = c.Id,
                        ComponentType = c.Type,
                        SolutionUniqueName = sol.GetAttributeValue<string>("uniquename"),
                        AddRequiredComponents = false,
                        DoNotIncludeSubcomponents = true
                    });
                }
                catch (Exception ex)
                {
                    var msg = Conn.Scrub(Conn.Wrap(ex).Message);
                    var root = Regex.Match(msg, @"Subcomponent\s+\{?([a-f0-9-]+)\}?\s+cannot be added to the solution because the root component\s+(.+?)\s+is missing", RegexOptions.IgnoreCase);
                    if (root.Success)
                    {
                        attempts.Add(Attempt(c, "missing-root", $"Its root component {root.Groups[2].Value} must be added first."));
                        continue;
                    }
                    attempts.Add(Attempt(c, "failed", msg));
                    stopped = $"Stopped at {c.Key}: {msg}";
                    break;
                }
                current = new HashSet<string>(Members(sol.Id).Select(x => x.Key));
                attempts.Add(Attempt(c, current.Contains(c.Key) ? "added" : "accepted-unverified",
                    current.Contains(c.Key) ? null : "CRM accepted the request but shows no explicit membership row (often a subcomponent of an entity added with all subcomponents). Check the export."));
            }
            var final = new HashSet<string>(Members(sol.Id).Select(x => x.Key));
            report["Mode"] = "apply";
            report["Attempts"] = attempts;
            report["Added"] = ordered.Count(c => final.Contains(c.Key));
            report["NotAdded"] = new JArray(ordered.Where(c => !final.Contains(c.Key)).Select(c => c.Key));
            report["RemovedOriginal"] = new JArray(original.Where(c => !final.Contains(c.Key)).Select(c => c.Key));
            if (stopped != null) report["Stopped"] = stopped;
            report["Next"] = "Run the preview again to confirm nothing is still missing.";
            return report;
        }

        /// <summary>Dependencies first (iterative DFS over the requiredBy graph, cycle-safe).</summary>
        private static List<Component> Order(Dictionary<string, Component> missing, HashSet<string> chosen)
        {
            var children = new Dictionary<string, List<string>>();
            foreach (var c in missing.Values)
                foreach (var parent in c.RequiredBy)
                {
                    if (!children.TryGetValue(parent, out var l)) children[parent] = l = new List<string>();
                    l.Add(c.Key);
                }
            var visited = new HashSet<string>();
            var visiting = new HashSet<string>();
            var ordered = new List<Component>();
            foreach (var root in chosen)
            {
                var stack = new Stack<(string Key, bool Leave)>();
                stack.Push((root, false));
                while (stack.Count > 0)
                {
                    var (k, leave) = stack.Pop();
                    if (leave) { visiting.Remove(k); if (visited.Add(k)) ordered.Add(missing[k]); continue; }
                    if (visited.Contains(k) || visiting.Contains(k)) continue;
                    visiting.Add(k);
                    stack.Push((k, true));
                    if (children.TryGetValue(k, out var kids))
                        foreach (var child in Enumerable.Reverse(kids))
                            if (chosen.Contains(child) && !visited.Contains(child)) stack.Push((child, false));
                }
            }
            return ordered;
        }

        private Entity FindSolution(string uniqueName)
        {
            if (string.IsNullOrWhiteSpace(uniqueName)) throw new ArgumentException("solution is required.");
            var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("uniquename", "ismanaged", "isvisible"), TopCount = 1 };
            q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, uniqueName.Trim());
            var s = Conn.RetrieveMultiple(q).Entities.FirstOrDefault() ?? throw new ArgumentException($"Solution '{uniqueName}' not found.");
            var u = s.GetAttributeValue<string>("uniquename").ToLowerInvariant();
            if (s.GetAttributeValue<bool>("ismanaged") || !s.GetAttributeValue<bool>("isvisible") || u == "default" || u == "active" || u == "system")
                throw new ArgumentException("Choose a visible, unmanaged, non-system solution.");
            return s;
        }

        private List<Component> Members(Guid solutionId)
        {
            var q = new QueryExpression("solutioncomponent") { ColumnSet = new ColumnSet("objectid", "componenttype", "rootcomponentbehavior") };
            q.Criteria.AddCondition("solutionid", ConditionOperator.Equal, solutionId);
            return Conn.RetrieveAll(q).Select(r => new Component
            {
                Id = r.GetAttributeValue<Guid>("objectid"),
                Type = r.GetAttributeValue<OptionSetValue>("componenttype")?.Value ?? 0,
                Behavior = r.GetAttributeValue<OptionSetValue>("rootcomponentbehavior")?.Value
            }).Where(c => c.Type > 0).ToList();
        }

        private Dictionary<Guid, string> BaseSolutionNames(List<Guid> ids)
        {
            var result = new Dictionary<Guid, string>();
            if (ids.Count == 0) return result;
            var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("uniquename", "friendlyname") };
            q.Criteria.AddCondition("solutionid", ConditionOperator.In, ids.Cast<object>().ToArray());
            foreach (var s in Conn.RetrieveMultiple(q).Entities) result[s.Id] = s.GetAttributeValue<string>("friendlyname") ?? s.GetAttributeValue<string>("uniquename");
            return result;
        }

        private static string Label(string key, Dictionary<string, Component> known, Dictionary<string, Component> missing)
        {
            var c = known.TryGetValue(key, out var k) ? k : missing.TryGetValue(key, out var m) ? m : null;
            return c == null ? key : $"{SolutionComponents.TypeName(c.Type)} {c.Name ?? key}";
        }

        private static JObject Attempt(Component c, string status, string note = null) =>
            new JObject { ["Key"] = c.Key, ["Type"] = SolutionComponents.TypeName(c.Type), ["Name"] = c.Name, ["Status"] = status, ["Note"] = note };

        private static Guid? NonEmpty(Guid? g) => g.HasValue && g.Value != Guid.Empty ? g : null;
    }
}
