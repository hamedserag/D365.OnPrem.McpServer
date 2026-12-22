using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using D365.OnPrem.McpServer.Analysis;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Port of the toolkit's Web Resource Dependencies view: code scan + metadata scan + namespace inference + findings.</summary>
    [McpServerToolType]
    public sealed class WebResourceAnalysisTools : CrmToolBase
    {
        private const int InlineLimit = 60_000;

        public WebResourceAnalysisTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "analyze_webresource", ReadOnly = true, Idempotent = true)]
        [Description("Impact analysis for web resources before editing, renaming or deleting them. For a web resource (or every one in a solution): " +
                     "where it is used (form libraries, OnLoad/OnSave/OnChange handlers with function names, client includes, web resource/IFRAME controls, " +
                     "ribbon commands and enable rules, site map, app icons), what it references (other scripts, HTML/CSS includes, Xrm.openWebResource, " +
                     "namespaces it uses from other libraries), and findings: handler functions that don't exist in the library, libraries attached but unused, " +
                     "namespace dependencies forms don't load, and references CRM does not track. Reads every form and script, so it takes a moment.")]
        public string AnalyzeWebResource(
            [Description("Web resource name, e.g. 'new_/js/case.js'.")] string name = null,
            [Description("Analyze every web resource of this solution instead.")] string solution = null,
            [Description("Also scan all other scripts, to find who references the target and namespace providers (default true).")] bool scanAllCode = true,
            [Description("md (default) or json.")] string format = "md",
            [Description("Optional output path.")] string saveTo = null) => Run(() =>
        {
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(solution)) throw new ArgumentException("Pass a web resource name or a solution.");
            var notes = new List<string>();

            // ---- web resources and the name index ----
            var wrMd = Conn.GetEntityMetadata("webresource");
            var hasDependencyXml = wrMd.Attributes.Any(a => a.LogicalName == "dependencyxml");
            var cols = new List<string> { "name", "webresourcetype", "ismanaged" };
            if (hasDependencyXml) cols.Add("dependencyxml");
            var resources = Conn.RetrieveAll(new QueryExpression("webresource") { ColumnSet = new ColumnSet(cols.ToArray()) })
                .Select(e => new WebResourceInfo
                {
                    Id = e.Id,
                    Name = e.GetAttributeValue<string>("name"),
                    Type = e.GetAttributeValue<OptionSetValue>("webresourcetype")?.Value ?? 0,
                    Managed = e.GetAttributeValue<bool>("ismanaged"),
                    DependencyXml = hasDependencyXml ? e.GetAttributeValue<string>("dependencyxml") : null
                }).ToList();
            var index = new NameIndex(resources);

            // ---- targets ----
            var targets = new List<WebResourceInfo>();
            if (!string.IsNullOrWhiteSpace(name))
            {
                var t = index.GetByName(name.Trim()) ?? index.Resolve(name.Trim())?.Resource;
                if (t == null)
                {
                    var close = resources.Where(r => r.Name != null && r.Name.IndexOf(name.Trim().Split('/').Last(), StringComparison.OrdinalIgnoreCase) >= 0).Take(10).Select(r => r.Name);
                    throw new ArgumentException($"Web resource '{name}' not found." + (close.Any() ? " Similar: " + string.Join(", ", close) : string.Empty));
                }
                targets.Add(t);
            }
            if (!string.IsNullOrWhiteSpace(solution))
            {
                var q = new QueryExpression("solutioncomponent") { ColumnSet = new ColumnSet("objectid") };
                q.Criteria.AddCondition("componenttype", ConditionOperator.Equal, 61);
                q.AddLink("solution", "solutionid", "solutionid").LinkCriteria.AddCondition("uniquename", ConditionOperator.Equal, solution.Trim());
                foreach (var row in Conn.RetrieveAll(q))
                {
                    var t = index.Get(row.GetAttributeValue<Guid>("objectid"));
                    if (t != null && !targets.Contains(t)) targets.Add(t);
                }
                if (targets.Count == 0) throw new ArgumentException($"Solution '{solution}' has no web resources (or does not exist).");
            }
            var targetIds = new HashSet<Guid>(targets.Select(t => t.Id));

            // ---- code scan ----
            var edges = new List<Edge>();
            var problems = new List<Problem>();
            var symbols = new Dictionary<Guid, CodeScanner.Symbols>();
            var scanSet = scanAllCode ? resources.Where(r => WebResourceModel.ScannableTypes.Contains(r.Type)).ToList()
                                      : targets.Where(r => WebResourceModel.ScannableTypes.Contains(r.Type)).ToList();
            foreach (var chunk in scanSet.Select((r, i) => new { r, i }).GroupBy(x => x.i / 100, x => x.r))
            {
                var q = new QueryExpression("webresource") { ColumnSet = new ColumnSet("content") };
                q.Criteria.AddCondition("webresourceid", ConditionOperator.In, chunk.Select(r => (object)r.Id).ToArray());
                foreach (var row in Conn.RetrieveMultiple(q).Entities)
                {
                    var res = index.Get(row.Id);
                    var content = Decode(row.GetAttributeValue<string>("content"));
                    if (res == null || content == null) continue;
                    var (e, s, err) = CodeScanner.ScanResource(res, content, index);
                    edges.AddRange(e);
                    if (s != null) symbols[res.Id] = s;
                    if (err != null) problems.Add(new Problem { Level = "note", Kind = "scan", Where = res.Name, Message = "Could not scan: " + err });
                }
            }
            edges.AddRange(CodeScanner.InferNamespaceEdges(symbols, index));
            if (!scanAllCode) notes.Add("Only the target scripts were scanned: references from other scripts and namespace providers outside the targets are not shown.");

            // ---- metadata scan ----
            var meta = new MetadataScanner.Result();
            foreach (var f in Conn.RetrieveAll(new QueryExpression("systemform") { ColumnSet = new ColumnSet("name", "type", "objecttypecode", "formxml") }))
                MetadataScanner.ScanForm(MetadataScanner.FormRef(f.Id, f.GetAttributeValue<string>("name"), f.GetAttributeValue<OptionSetValue>("type")?.Value ?? -1, f.GetAttributeValue<string>("objecttypecode")),
                    f.GetAttributeValue<string>("formxml"), index, meta);
            foreach (var s in Conn.RetrieveAll(new QueryExpression("sitemap") { ColumnSet = new ColumnSet("sitemapname", "sitemapxml") }))
                MetadataScanner.ScanSiteMap(new Ref { Kind = "sitemap", Id = s.Id.Lower(), Name = s.GetAttributeValue<string>("sitemapname") ?? "(site map)" }, s.GetAttributeValue<string>("sitemapxml"), index, meta);
            foreach (var (entity, column, label) in new[] { ("ribboncommand", "commanddefinition", "command"), ("ribbonrule", "ruledefinition", "rule"), ("ribbondiff", "rdx", "customization") })
            {
                try
                {
                    foreach (var r in Conn.RetrieveAll(new QueryExpression(entity) { ColumnSet = new ColumnSet(true) }))
                    {
                        var ent = r.GetAttributeValue<string>("entity");
                        MetadataScanner.ScanRibbonXml(new Ref { Kind = "ribbon", Id = r.Id.Lower(), Name = $"{(string.IsNullOrEmpty(ent) ? "application" : ent)} ribbon {label}", Entity = ent },
                            r.GetAttributeValue<string>(column), index, meta);
                    }
                }
                catch (Exception ex) { notes.Add($"Ribbon table {entity} could not be read ({Conn.Scrub(ex.Message)}); ribbon usages may be incomplete."); }
            }
            try
            {
                foreach (var a in Conn.RetrieveAll(new QueryExpression("appmodule") { ColumnSet = new ColumnSet("name", "webresourceid") }))
                {
                    var iconId = a.GetAttributeValue<Guid?>("webresourceid");
                    var icon = iconId.HasValue ? index.Get(iconId.Value) : null;
                    if (icon != null)
                        meta.Edges.Add(new Edge { From = new Ref { Kind = "appmodule", Id = a.Id.Lower(), Name = a.GetAttributeValue<string>("name") }, To = WebResourceModel.RefOf(icon), Via = "appmodule-icon", Event = "render", Scope = "app", Tracked = true, Raw = icon.Name, At = "App icon" });
                }
            }
            catch { /* app icons are optional */ }
            foreach (var r in resources.Where(x => x.DependencyXml != null)) MetadataScanner.ScanDependencyXml(r, index, meta);
            edges.AddRange(meta.Edges);
            problems.AddRange(meta.Problems);
            edges = edges.GroupBy(e => e.Key).Select(g => g.First()).ToList();

            // ---- findings per target ----
            var reports = new List<JObject>();
            foreach (var t in targets.OrderBy(x => x.Name))
            {
                var tid = t.Id.Lower();
                var usedBy = edges.Where(e => e.To.Id == tid && e.From.Id != tid).ToList();
                var references = edges.Where(e => e.From.Id == tid && e.From.Kind == "webresource").ToList();
                var findings = new List<JObject>();
                symbols.TryGetValue(t.Id, out var sym);

                foreach (var e in usedBy.Where(e => e.Handler != null && !e.Handler.Internal && !string.IsNullOrEmpty(e.Handler.FunctionName)))
                {
                    var level = CodeScanner.CheckFunction(sym, e.Handler.FunctionName);
                    if (level == null) continue;
                    findings.Add(Finding(level, "missing-function", $"{e.Handler.FunctionName} was not found in {t.Name}", Where(e),
                        level == "error" ? "The handler will throw when the event fires: the function was renamed or deleted, or the wrong library is attached."
                                         : "The namespace exists but this member was not found by static analysis. It may be attached at runtime; verify before acting."));
                }
                foreach (var p in problems.Where(p => p.Kind == "dead-library" && string.Equals(p.LibraryName, t.Name, StringComparison.OrdinalIgnoreCase)))
                    findings.Add(Finding("note", "dead-library", p.Message, p.Where, "Remove it from the form if nothing calls it from code."));
                foreach (var e in usedBy.Where(e => !e.Tracked && e.Confidence == "certain" && e.Via != "namespace"))
                    findings.Add(Finding("note", "untracked-reference", $"{Describe(e.From)} uses {t.Name} without $webresource:", Where(e),
                        "CRM does not track this dependency: deleting or renaming the web resource will not be blocked, and solutions will not include it automatically."));
                // Namespace providers this script needs, but forms that load it don't load.
                var providers = references.Where(r => r.Via == "namespace").ToList();
                if (providers.Count > 0)
                {
                    var formsLoading = usedBy.Where(e => e.Via == "form-library").Select(e => e.From).ToList();
                    foreach (var p in providers)
                        foreach (var f in formsLoading)
                        {
                            var formLoadsProvider = edges.Any(e => e.From.Id == f.Id && e.Via == "form-library" && e.To.Id == p.To.Id);
                            var declared = edges.Any(e => e.From.Id == tid && e.Via == "dependencyxml" && e.To.Id == p.To.Id);
                            if (!formLoadsProvider && !declared)
                                findings.Add(Finding("warning", "undeclared-dependency", $"{t.Name} uses {p.Raw} from {p.To.Name}, which {Describe(f)} does not load", $"{f.Entity}/{f.Name}",
                                    "Add the library to the form, or declare it on the script's Dependencies tab, or the call fails when that form opens."));
                        }
                }
                reports.Add(new JObject
                {
                    ["Name"] = t.Name,
                    ["Type"] = WebResourceModel.TypeNames.TryGetValue(t.Type, out var tn) ? tn : "Type " + t.Type,
                    ["Managed"] = t.Managed,
                    ["UsedBy"] = new JArray(usedBy.OrderBy(e => e.From.Kind).ThenBy(e => e.From.Entity).ThenBy(e => e.From.Name).Select(UsageJson)),
                    ["References"] = new JArray(references.OrderBy(e => e.To.Name).Select(RefJson)),
                    ["Findings"] = new JArray(findings)
                });
            }

            var summary = new JObject
            {
                ["Targets"] = targets.Count,
                ["WebResourcesIndexed"] = resources.Count,
                ["ScriptsScanned"] = symbols.Count,
                ["Errors"] = reports.Sum(r => ((JArray)r["Findings"]).Count(f => (string)f["Severity"] == "error")),
                ["Warnings"] = reports.Sum(r => ((JArray)r["Findings"]).Count(f => (string)f["Severity"] == "warning")),
                ["Notes"] = new JArray(notes)
            };

            string text;
            if ((format ?? "md").Trim().ToLowerInvariant() == "json")
                text = new JObject { ["Summary"] = summary, ["WebResources"] = new JArray(reports) }.ToString(Newtonsoft.Json.Formatting.None);
            else text = Markdown(reports, summary, targets.Count > 5);

            if (!string.IsNullOrWhiteSpace(saveTo) || text.Length > InlineLimit)
            {
                var path = string.IsNullOrWhiteSpace(saveTo)
                    ? Path.Combine(Conn.OutputDirectory, $"webresource-analysis-{DateTime.Now:yyyyMMdd-HHmmss}.{(format == "json" ? "json" : "md")}")
                    : Path.GetFullPath(Environment.ExpandEnvironmentVariables(saveTo));
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, text, new UTF8Encoding(false));
                summary["File"] = path;
                if (text.Length > InlineLimit) return summary;
            }
            return text;
        });

        // ---------- output ----------

        private static JObject Finding(string severity, string kind, string title, string where, string body) =>
            new JObject { ["Severity"] = severity, ["Kind"] = kind, ["Title"] = title, ["Where"] = where, ["Advice"] = body };

        private static string Describe(Ref r) => r.Kind == "form" || r.Kind == "dashboard"
            ? $"{r.Detail} form '{r.Name}' ({r.Entity})" : $"{r.Kind} '{r.Name}'";

        private static string Where(Edge e) => $"{Describe(e.From)} · {e.At}";

        private static JObject UsageJson(Edge e) => new JObject
        {
            ["From"] = Describe(e.From),
            ["Via"] = WebResourceModel.ViaLabels.TryGetValue(e.Via, out var v) ? v : e.Via,
            ["Event"] = string.IsNullOrEmpty(e.Event) ? null : e.Event + (string.IsNullOrEmpty(e.Attribute) ? string.Empty : $" ({e.Attribute})"),
            ["Scope"] = e.Scope,
            ["Function"] = e.Handler?.FunctionName,
            ["Enabled"] = e.Handler == null ? null : (JToken)e.Handler.Enabled,
            ["PassContext"] = e.Handler == null ? null : (JToken)e.Handler.PassExecutionContext,
            ["Command"] = e.CommandId,
            ["Tracked"] = e.Tracked,
            ["Confidence"] = e.Confidence,
            ["At"] = e.At,
            ["Note"] = string.IsNullOrEmpty(e.Note) ? null : e.Note
        };

        private static JObject RefJson(Edge e) => new JObject
        {
            ["To"] = e.To.Name,
            ["Via"] = WebResourceModel.ViaLabels.TryGetValue(e.Via, out var v) ? v : e.Via,
            ["Confidence"] = e.Confidence,
            ["Tracked"] = e.Tracked,
            ["At"] = e.At,
            ["Note"] = string.IsNullOrEmpty(e.Note) ? null : e.Note
        };

        private static string Markdown(List<JObject> reports, JObject summary, bool condensed)
        {
            var sb = new StringBuilder();
            sb.Append("# Web resource analysis\n\n");
            sb.Append($"{summary["Targets"]} analyzed · {summary["ScriptsScanned"]} scripts scanned · {summary["Errors"]} errors · {summary["Warnings"]} warnings\n");
            foreach (var n in (JArray)summary["Notes"]) sb.Append($"- Note: {n}\n");
            foreach (var r in reports)
            {
                var used = (JArray)r["UsedBy"];
                var refs = (JArray)r["References"];
                var findings = (JArray)r["Findings"];
                sb.Append($"\n## {r["Name"]} · {r["Type"]}{((bool)r["Managed"] ? " · managed" : string.Empty)}\n");
                if (condensed)
                {
                    sb.Append($"Used by {used.Count} · references {refs.Count} · findings {findings.Count}\n");
                    foreach (var f in findings) sb.Append($"- **{f["Severity"]}** {f["Title"]} ({f["Where"]})\n");
                    continue;
                }
                sb.Append($"\n### Used by ({used.Count})\n");
                if (used.Count == 0) sb.Append("- Nothing found that uses it (forms, ribbons, site map, apps or other scripts).\n");
                foreach (var u in used)
                {
                    var bits = new List<string> { (string)u["Via"] };
                    if (u["Event"] != null && u["Event"].Type != JTokenType.Null) bits.Add((string)u["Event"]);
                    if (u["Function"] != null && u["Function"].Type != JTokenType.Null) bits.Add("`" + u["Function"] + "`" + ((bool?)u["Enabled"] == false ? " (disabled)" : string.Empty));
                    if (u["Command"] != null && u["Command"].Type != JTokenType.Null && (string)u["Command"] != string.Empty) bits.Add("command " + u["Command"]);
                    if ((string)u["Confidence"] != "certain") bits.Add((string)u["Confidence"]);
                    if (!(bool)u["Tracked"]) bits.Add("untracked");
                    sb.Append($"- {u["From"]} · {string.Join(" · ", bits)}{(u["At"] != null && u["At"].Type != JTokenType.Null ? " · " + u["At"] : string.Empty)}\n");
                }
                sb.Append($"\n### References ({refs.Count})\n");
                if (refs.Count == 0) sb.Append("- None found.\n");
                foreach (var x in refs)
                    sb.Append($"- `{x["To"]}` · {x["Via"]}{((string)x["Confidence"] != "certain" ? " · " + x["Confidence"] : string.Empty)}{(x["At"] != null && x["At"].Type != JTokenType.Null && (string)x["At"] != string.Empty ? " · " + x["At"] : string.Empty)}{(x["Note"] != null && x["Note"].Type != JTokenType.Null ? " · " + x["Note"] : string.Empty)}\n");
                sb.Append($"\n### Findings ({findings.Count})\n");
                if (findings.Count == 0) sb.Append("- None.\n");
                foreach (var f in findings) sb.Append($"- **{f["Severity"]}** {f["Title"]} · {f["Where"]}. {f["Advice"]}\n");
            }
            return sb.ToString();
        }

        private static string Decode(string base64)
        {
            if (string.IsNullOrEmpty(base64)) return null;
            try
            {
                var text = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
                return text.Length > 0 && text[0] == '\uFEFF' ? text.Substring(1) : text;
            }
            catch { return null; }
        }
    }
}
