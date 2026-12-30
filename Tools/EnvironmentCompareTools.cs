using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Analysis;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Quick comparisons between profiles: which solution versions are where, and what differs inside one component.</summary>
    [McpServerToolType]
    public sealed class EnvironmentCompareTools : CrmToolBase
    {
        private static readonly Regex NotFound = new Regex("could not find|not found|could not be found|does not exist|doesn't exist", RegexOptions.IgnoreCase);
        private const int InlineLines = 300, InlineWidth = 400;
        private readonly SettingsStore _store;

        public EnvironmentCompareTools(CrmConnection conn, SdkJson json, SettingsStore store) : base(conn, json) { _store = store; }

        [McpServerTool(Name = "compare_environments", ReadOnly = true, Idempotent = true)]
        [Description("Compare environments (profiles) side by side: CRM version, languages, and the version and managed state of each solution in each environment. " +
                     "Use it first to see what is deployed where, then verify_deployment for the components of a solution. An environment that cannot be reached is reported and the others are still compared.")]
        public string CompareEnvironments(
            [Description("Profile names (default: all profiles).")] string[] profiles = null,
            [Description("Optional substring filter on the solution's unique or display name.")] string filter = null,
            [Description("Include Microsoft's own solutions (default false).")] bool includeMicrosoft = false,
            [Description("List only solutions that differ between the environments (default true).")] bool onlyDifferences = true) => Run(() =>
        {
            var names = (profiles != null && profiles.Length > 0 ? profiles.Select(p => p.Trim()) : _store.Current.Profiles.Select(p => p.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count < 2) throw new ArgumentException("Comparing needs at least two profiles. Add profiles in the manager page (open_manager).");

            var environments = new JArray();
            var found = new List<(string Name, Dictionary<string, Entity> Solutions)>();
            foreach (var name in names)
            {
                var info = new JObject { ["Profile"] = name };
                environments.Add(info);
                CrmConnection c = null;
                try
                {
                    c = ProfileConnections.Shared(Conn, name);
                    info["Environment"] = c.Settings.Environment;
                    info["Url"] = c.Settings.Url;
                    info["Version"] = c.Client.ConnectedOrgVersion?.ToString();
                    info["Languages"] = new JArray(((RetrieveProvisionedLanguagesResponse)c.Execute(new RetrieveProvisionedLanguagesRequest())).RetrieveProvisionedLanguages.OrderBy(x => x));
                    var solutions = Solutions(c, includeMicrosoft);
                    info["Solutions"] = solutions.Count;
                    found.Add((name, solutions));
                }
                catch (Exception ex)
                {
                    info["Error"] = c == null ? ex.Message : c.Scrub(c.Wrap(ex).Message);
                }
            }

            var rows = new JArray();
            var same = 0;
            foreach (var unique in found.SelectMany(f => f.Solutions.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var here = found.Select(f => (f.Name, Solution: f.Solutions.TryGetValue(unique, out var s) ? s : null)).ToList();
                var display = here.First(h => h.Solution != null).Solution.GetAttributeValue<string>("friendlyname");
                if (!string.IsNullOrWhiteSpace(filter) && !Contains(unique, filter) && !Contains(display, filter)) continue;
                var difference = Difference(here.Select(h => h.Solution == null ? (null, false) : (h.Solution.GetAttributeValue<string>("version"), h.Solution.GetAttributeValue<bool>("ismanaged"))).ToList());
                if (difference == null) { same++; if (onlyDifferences) continue; }
                var row = new JObject { ["Solution"] = unique, ["DisplayName"] = display, ["Difference"] = difference };
                foreach (var h in here)
                    row[h.Name] = h.Solution == null ? null : h.Solution.GetAttributeValue<string>("version") + (h.Solution.GetAttributeValue<bool>("ismanaged") ? " managed" : " unmanaged");
                rows.Add(row);
            }
            var result = new JObject { ["Environments"] = environments };
            if (found.Count < 2) { result["Note"] = "Fewer than two environments could be read, so nothing was compared."; return result; }
            result["SameEverywhere"] = same;
            result["Solutions"] = rows;
            return result;
        });

        [McpServerTool(Name = "diff_component", ReadOnly = true, Idempotent = true)]
        [Description("Show what differs in one component between two environments (profiles), as a line diff: the XML of a form, view, site map or ribbon, the XAML of a process, " +
                     "the text of a web resource, and the fields of any other component (columns, choices, role privileges, plug-in steps). '-' is the source, '+' the target. " +
                     "Finds the component in the target by GUID first, then by name.")]
        public string DiffComponent(
            [Description("Source profile name (or 'active').")] string sourceProfile,
            [Description("Target profile name (or 'active').")] string targetProfile,
            [Description("Component type: Entity, Attribute, OptionSet, Relationship, Role, Form, View, Process, WebResource, SiteMap, App, PluginType, PluginAssembly, PluginStep, PluginImage or a type code; or Ribbon.")] string componentType,
            [Description("Name or GUID in the source: 'account', 'account.name', 'account/Information' for forms and views, 'new_/script.js'. For Ribbon the table, or 'application'.")] string component,
            [Description("Name or GUID in the target, when it differs or the name is not unique there.")] string targetComponent = null) => Run(() =>
        {
            if (string.IsNullOrWhiteSpace(component)) throw new ArgumentException("component is required.");
            var source = ProfileConnections.Shared(Conn, sourceProfile);
            var target = ProfileConnections.Shared(Conn, targetProfile);
            if (ReferenceEquals(source, target)) throw new ArgumentException("Source and target are the same profile.");
            // Connection problems are reported here, not mistaken for a missing component.
            Connect(source);
            Connect(target);

            var sections = new List<(string Name, List<string> Source, List<string> Target)>();
            var result = new JObject { ["Source"] = source.Settings.Label, ["Target"] = target.Settings.Label, ["Component"] = component.Trim() };
            if (string.Equals(componentType?.Trim(), "ribbon", StringComparison.OrdinalIgnoreCase))
            {
                string Table(string name) => string.Equals(name.Trim(), "application", StringComparison.OrdinalIgnoreCase) ? null : name.Trim().ToLowerInvariant();
                sections.Add(("ribbon", ComponentDiff.Lines(ComponentDiff.Ribbon(source, Table(component))),
                    ComponentDiff.Lines(ComponentDiff.Ribbon(target, Table(string.IsNullOrWhiteSpace(targetComponent) ? component : targetComponent)))));
            }
            else
            {
                var type = ParseType(componentType);
                var id = SolutionComponents.ResolveId(source, type, component);
                var texts = ComponentDiff.Texts(source, type, id);
                var fields = ComponentDiff.Fields(source, type, id, texts);
                if (!TryFindTarget(source, target, type, id, targetComponent, out var targetId, out var missing))
                {
                    result["Status"] = "MISSING";
                    result["Message"] = missing;
                    return result;
                }
                var targetTexts = ComponentDiff.Texts(target, type, targetId);
                var targetFields = ComponentDiff.Fields(target, type, targetId, targetTexts);
                DeploymentSnapshot.DropLocalIds(fields, targetFields);
                if (targetId != id) result["TargetId"] = targetId;
                sections.Add(("fields", ComponentDiff.Lines(fields), ComponentDiff.Lines(targetFields)));
                foreach (var name in texts.Keys.Union(targetTexts.Keys))
                    sections.Add((name, ComponentDiff.Lines(texts.TryGetValue(name, out var a) ? a : null), ComponentDiff.Lines(targetTexts.TryGetValue(name, out var b) ? b : null)));
            }

            var diff = new List<string>();
            int added = 0, removed = 0;
            foreach (var s in sections)
            {
                var d = TextDiff.Unified(s.Source, s.Target);
                added += d.Added;
                removed += d.Removed;
                if (d.Lines.Count > 0) { diff.Add("=== " + s.Name + " ==="); diff.AddRange(d.Lines); }
            }
            result["Status"] = diff.Count == 0 ? "SAME" : "DIFFERENT";
            if (diff.Count == 0) return result;
            result["OnlyInSource"] = removed;
            result["OnlyInTarget"] = added;
            var cut = diff.Count > InlineLines || diff.Any(l => l.Length > InlineWidth);
            result["Diff"] = string.Join("\n", diff.Take(InlineLines).Select(l => l.Length > InlineWidth ? l.Substring(0, InlineWidth) + "…" : l));
            if (cut)
            {
                var path = Path.Combine(Conn.OutputDirectory, $"ComponentDiff_{DateTime.Now:yyyyMMdd-HHmmss-fff}.diff");
                File.WriteAllText(path, string.Join("\n", diff), new UTF8Encoding(false));
                result["Note"] = $"Shortened; the full diff has {diff.Count} lines.";
                result["File"] = path;
            }
            return result;
        });

        // ---------- helpers ----------

        /// <summary>Why the versions differ, or null when every environment has the same version in the same state.</summary>
        internal static string Difference(IList<(string Version, bool Managed)> solutions)
        {
            var reasons = new List<string>();
            var present = solutions.Where(s => s.Version != null).ToList();
            if (present.Count < solutions.Count) reasons.Add("missing");
            if (present.Select(s => s.Version).Distinct().Count() > 1) reasons.Add("version");
            if (present.Select(s => s.Managed).Distinct().Count() > 1) reasons.Add("managed state");
            return reasons.Count == 0 ? null : string.Join(", ", reasons);
        }

        private static bool Contains(string text, string part) => text != null && text.IndexOf(part.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;

        private static Dictionary<string, Entity> Solutions(CrmConnection c, bool includeMicrosoft)
        {
            var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("uniquename", "friendlyname", "version", "ismanaged") };
            q.Criteria.AddCondition("isvisible", ConditionOperator.Equal, true);
            // The default solution is in every organization and its version says nothing.
            q.Criteria.AddCondition("uniquename", ConditionOperator.NotIn, "Default", "Active", "Basic");
            var publisher = q.AddLink("publisher", "publisherid", "publisherid");
            if (!includeMicrosoft) publisher.LinkCriteria.AddCondition("uniquename", ConditionOperator.NotLike, "microsoft%");
            return c.RetrieveAll(q).GroupBy(s => s.GetAttributeValue<string>("uniquename"), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }

        private static void Connect(CrmConnection c)
        {
            try { _ = c.Client; }
            catch (Exception ex) { throw new InvalidOperationException($"{c.Settings.Label}: {c.Scrub(c.Wrap(ex).Message)}", ex); }
        }

        private static int ParseType(string componentType)
        {
            int type;
            switch (componentType?.Trim().ToLowerInvariant())
            {
                case "plugintype": type = 90; break;
                case "pluginassembly": case "assembly": type = 91; break;
                case "pluginimage": case "image": type = 93; break;
                default: type = SolutionComponents.ParseType(componentType); break;
            }
            if (type == 3) type = 10;
            if (!DeploymentSnapshot.Modules.ContainsKey(type)) throw new ArgumentException($"{SolutionComponents.TypeName(type)} components cannot be compared. Use one of: {string.Join(", ", DeploymentSnapshot.Modules.Values.Distinct())} or Ribbon.");
            return type;
        }

        private static bool TryFindTarget(CrmConnection source, CrmConnection target, int type, Guid id, string requested, out Guid targetId, out string missing)
        {
            missing = null;
            if (!string.IsNullOrWhiteSpace(requested)) { targetId = SolutionComponents.ResolveId(target, type, requested); return true; }
            targetId = id;
            if (Exists(target, type, id)) return true;
            if (!SolutionComponents.ResolveNames(source, type, new[] { id }).TryGetValue(id, out var name) || string.IsNullOrEmpty(name))
            {
                missing = "The target has no component with this GUID, and its name could not be read in the source. Pass targetComponent if it has another one there.";
                return false;
            }
            try { targetId = SolutionComponents.ResolveId(target, type, name); return true; }
            catch (Exception ex)
            {
                if (ex is ArgumentException && ex.Message.StartsWith("Multiple", StringComparison.Ordinal))
                    throw new ArgumentException("In the target: " + ex.Message.Replace("componentId", "its GUID as targetComponent"), ex);
                // Anything but "there is no such component" is a failed comparison, not a missing component.
                if (!(ex is ArgumentException) && !NotFound.IsMatch(ex.Message)) throw;
                missing = $"'{name}' was not found in the target: {target.Scrub(target.Wrap(ex).Message)}";
                return false;
            }
        }

        private static bool Exists(CrmConnection c, int type, Guid id)
        {
            if (DeploymentSnapshot.Specs.TryGetValue(type, out var spec) || type == 20)
            {
                var entity = type == 20 ? "role" : spec.Entity;
                var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(false), TopCount = 1 };
                q.Criteria.AddCondition(IdColumn(entity), ConditionOperator.Equal, id);
                return c.RetrieveMultiple(q).Entities.Count > 0;
            }
            // Metadata has no query by id; CRM answers with a fault when it does not exist.
            return SolutionComponents.ResolveNames(c, type, new[] { id }).ContainsKey(id);
        }

        private static string IdColumn(string entity) => entity == "systemform" ? "formid" : entity + "id";
    }
}
