using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Ports of the CRM Developer Toolkit's UML Explorer "Agent Context" export and Option Set Values view:
    /// compact, authoritative schema context for an AI.
    /// </summary>
    [McpServerToolType]
    public sealed class DataModelTools : CrmToolBase
    {
        private const int InlineLimit = 60_000;

        private static readonly HashSet<string> SystemNoise = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "createdby", "createdbyname", "createdon", "createdonbehalfby", "modifiedby", "modifiedbyname", "modifiedon", "modifiedonbehalfby",
            "versionnumber", "importsequencenumber", "overriddencreatedon", "timezoneruleversionnumber", "utcconversiontimezonecode",
            "processid", "stageid", "traversedpath", "exchangeitemid", "exchangerate", "transactioncurrencyid"
        };

        public DataModelTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "describe_data_model", ReadOnly = true, Idempotent = true)]
        [Description("Compact, authoritative description of part of the data model for writing queries, code and payloads: entities, columns (type, " +
                     "required, create/update, lookup targets), relationships inside the scope and those crossing it, and choice values in English and Arabic. " +
                     "Scope = a list of entities and/or every entity of a solution. Profiles: compact (key columns), developer (default: custom, " +
                     "required, lookups, choices), full (all columns). Prefer this over several get_entity calls. Large results are written to a .md file.")]
        public string DescribeDataModel(
            [Description("Entity logical names in scope, e.g. [\"incident\",\"contact\"].")] string[] entities = null,
            [Description("Add every entity of this solution (unique name) to the scope.")] string solution = null,
            [Description("compact, developer or full.")] string profile = "developer",
            [Description("Include choice values (English/Arabic).")] bool includeOptionSets = true,
            [Description("Include system columns (createdon, modifiedby, ...).")] bool includeSystemFields = false,
            [Description("List relationships to entities outside the scope.")] bool includeExternalRefs = true,
            [Description("Optional .md path to save to.")] string saveTo = null) => Run(() =>
        {
            profile = (profile ?? "developer").Trim().ToLowerInvariant();
            if (profile != "compact" && profile != "developer" && profile != "full") throw new ArgumentException("profile must be compact, developer or full.");

            var all = Conn.Execute<RetrieveAllEntitiesResponse>(new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Entity, RetrieveAsIfPublished = true }).EntityMetadata;
            var byName = all.ToDictionary(e => e.LogicalName, StringComparer.OrdinalIgnoreCase);
            var scope = new List<string>();
            var notFound = new List<string>();
            foreach (var e in entities ?? new string[0])
            {
                var n = e.Trim().ToLowerInvariant();
                if (byName.ContainsKey(n)) { if (!scope.Contains(n)) scope.Add(n); }
                else notFound.Add(e);
            }
            string scopeSource = null;
            if (!string.IsNullOrWhiteSpace(solution))
            {
                var ids = SolutionEntityIds(solution.Trim());
                var byId = all.Where(e => e.MetadataId.HasValue).ToDictionary(e => e.MetadataId.Value);
                var added = 0;
                foreach (var id in ids)
                    if (byId.TryGetValue(id, out var em) && !scope.Contains(em.LogicalName)) { scope.Add(em.LogicalName); added++; }
                scopeSource = $"solution {solution.Trim()} ({ids.Count} entity components, {added} added)";
            }
            if (scope.Count == 0) throw new ArgumentException("The scope is empty: pass entities and/or a solution." + (notFound.Count > 0 ? " Not found: " + string.Join(", ", notFound) : string.Empty));
            if (scope.Count > 150) throw new ArgumentException($"The scope has {scope.Count} entities; narrow it (150 at most) to keep the context useful.");

            var full = scope.ToDictionary(n => n, n => Conn.Execute<RetrieveEntityResponse>(new RetrieveEntityRequest
            {
                LogicalName = n,
                EntityFilters = EntityFilters.Entity | EntityFilters.Attributes | EntityFilters.Relationships,
                RetrieveAsIfPublished = true
            }).EntityMetadata);

            var inScope = new HashSet<string>(scope, StringComparer.OrdinalIgnoreCase);
            var rels = Dedupe(full.Values.SelectMany(Relationships)).ToList();
            var internalRels = rels.Where(r => inScope.Contains(r.From) && inScope.Contains(r.To)).ToList();
            var externalRels = includeExternalRefs ? rels.Where(r => inScope.Contains(r.From) != inScope.Contains(r.To)).ToList() : new List<Rel>();

            var md = BuildMarkdown(scope.Select(n => full[n]).ToList(), internalRels, externalRels, all.Length, profile, includeOptionSets, includeSystemFields, scopeSource);
            var result = new JObject
            {
                ["Entities"] = scope.Count,
                ["InternalRelationships"] = internalRels.Count,
                ["ExternalRelationships"] = externalRels.Count,
                ["ApproxTokens"] = md.Length / 4,
                ["NotFound"] = notFound.Count > 0 ? new JArray(notFound) : null
            };
            if (!string.IsNullOrWhiteSpace(saveTo) || md.Length > InlineLimit)
            {
                var path = string.IsNullOrWhiteSpace(saveTo)
                    ? Path.Combine(Conn.OutputDirectory, $"CRM_Agent_Context_{profile}_{DateTime.Now:yyyyMMdd-HHmmss}.md")
                    : Path.GetFullPath(Environment.ExpandEnvironmentVariables(saveTo));
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, md, new UTF8Encoding(false));
                result["File"] = path;
                if (md.Length > InlineLimit) result["Note"] = "Too large to return inline; read the file, or narrow the scope / use the compact profile.";
                else result["Context"] = md;
            }
            else result["Context"] = md;
            return result;
        });

        [McpServerTool(Name = "get_choices", ReadOnly = true, Idempotent = true)]
        [Description("All choice (option set), status, state and yes/no values of an entity with English (1033) and Arabic (1025) labels, " +
                     "in a compact Markdown format (default), JSON or CSV. Use the numeric values in queries and payloads, never the labels.")]
        public string GetChoices(
            [Description("Entity logical name.")] string entity,
            [Description("Only these columns (logical names).")] string[] attributes = null,
            [Description("md (token-efficient), json or csv.")] string format = "md",
            [Description("Only custom columns, plus statecode/statuscode.")] bool customOnly = false) => Run(() =>
        {
            var md = Conn.Execute<RetrieveEntityResponse>(new RetrieveEntityRequest
            {
                LogicalName = entity.Trim().ToLowerInvariant(),
                EntityFilters = EntityFilters.Attributes,
                RetrieveAsIfPublished = true
            }).EntityMetadata;
            var wanted = attributes != null && attributes.Length > 0 ? new HashSet<string>(attributes.Select(a => a.Trim().ToLowerInvariant())) : null;
            var list = md.Attributes
                .Where(a => a.AttributeOf == null && OptionsOf(a) != null)
                .Where(a => wanted == null || wanted.Contains(a.LogicalName))
                .Where(a => !customOnly || a.IsCustomAttribute == true || a.LogicalName == "statecode" || a.LogicalName == "statuscode")
                .OrderBy(a => a.LogicalName).ToList();

            format = (format ?? "md").Trim().ToLowerInvariant();
            if (format == "json")
                return new JObject
                {
                    ["Entity"] = md.LogicalName,
                    ["Choices"] = new JArray(list.Select(a => new JObject
                    {
                        ["Attribute"] = a.LogicalName,
                        ["DisplayName"] = LabelOf(a.DisplayName, 1033),
                        ["Type"] = TypeName(a),
                        ["GlobalOptionSet"] = (a as EnumAttributeMetadata)?.OptionSet?.IsGlobal == true ? (a as EnumAttributeMetadata).OptionSet.Name : null,
                        ["Options"] = new JArray(OptionsOf(a).Select(o => new JObject
                        {
                            ["Value"] = o.Value,
                            ["En"] = o.En,
                            ["Ar"] = o.Ar,
                            ["State"] = o.State
                        }))
                    }))
                };
            var sb = new StringBuilder();
            if (format == "csv")
            {
                sb.AppendLine("Attribute,Type,Value,English,Arabic");
                foreach (var a in list)
                    foreach (var o in OptionsOf(a))
                        sb.AppendLine($"{a.LogicalName},{TypeName(a)},{o.Value},{Csv(o.En)},{Csv(o.Ar)}");
                return sb.ToString();
            }
            sb.AppendLine($"# Choices · {md.LogicalName}").AppendLine();
            foreach (var a in list)
            {
                var global = (a as EnumAttributeMetadata)?.OptionSet?.IsGlobal == true ? $" · global {(a as EnumAttributeMetadata).OptionSet.Name}" : string.Empty;
                sb.AppendLine($"## {a.LogicalName} ({Md(LabelOf(a.DisplayName, 1033))}) · {TypeName(a)}{global}");
                foreach (var o in OptionsOf(a))
                    sb.AppendLine($"{o.Value} | {Md(o.En)} | {Md(o.Ar)}{(o.State.HasValue ? " | state " + o.State : string.Empty)}");
                sb.AppendLine();
            }
            if (list.Count == 0) sb.AppendLine("No choice columns found.");
            return sb.ToString();
        });

        // ---------- markdown (same structure as the toolkit's Agent Context) ----------

        private string BuildMarkdown(List<EntityMetadata> entities, List<Rel> internalRels, List<Rel> externalRels, int totalEntities,
            string profile, bool includeOptionSets, bool includeSystem, string scopeSource)
        {
            var version = Conn.Client.ConnectedOrgVersion?.ToString() ?? "9.x";
            var inScope = new HashSet<string>(entities.Select(e => e.LogicalName));
            var sb = new StringBuilder();
            void L(string s = "") => sb.Append(s).Append('\n');

            L("# Dynamics CRM Agent Context"); L();
            L("## Environment"); L();
            L($"- Organization: {Conn.Settings.ProfileName ?? "-"} ({Conn.Settings.Url})");
            L($"- CRM version: {version}");
            L($"- Generated: {DateTime.UtcNow:o}");
            L($"- Context profile: {profile}");
            L($"- Scope: {entities.Count} entities · {internalRels.Count} internal relationships · {totalEntities - entities.Count} entities intentionally excluded");
            if (scopeSource != null) L($"- Scope source: {Md(scopeSource)}");
            L();
            L("## Agent Rules"); L();
            L("1. Treat CRM logical names in this document as authoritative for API, FetchXML, JavaScript, and SDK operations.");
            L("2. Never derive or invent entity, attribute, relationship, option, state, or status logical values from display labels.");
            L("3. The Analysis Scope is intentional. Do not assume excluded entities or fields exist unless they are explicitly listed as external references.");
            L("4. If a required entity, field, relationship, or option value is absent, state exactly what metadata is missing instead of guessing.");
            L("5. Respect lookup target entities and relationship direction when generating queries or update payloads.");
            L($"6. This context was generated against Dynamics CRM {version}.");
            L();
            L("## Analysis Scope"); L();
            L("| Display name | Logical name | Schema name | Type | Primary ID | Primary name |");
            L("|---|---|---|---|---|---|");
            foreach (var e in entities)
                L($"| {Md(LabelOf(e.DisplayName, 1033))} | `{e.LogicalName}` | `{e.SchemaName}` | {EntityType(e)} | `{e.PrimaryIdAttribute ?? "-"}` | `{e.PrimaryNameAttribute ?? "-"}` |");
            L(); L("## Entity Dependency Map"); L();
            if (internalRels.Count > 0)
                foreach (var r in internalRels) L($"- `{r.From}` --{r.Type}--> `{r.To}` · {Md(r.Schema)} · keys: `{Key(r)}`");
            else L("- No relationships exist between entities inside the current scope.");
            L(); L("## Canonical Relationships"); L();
            if (internalRels.Count > 0)
            {
                L("| From | To | Type | From attribute | To attribute | Schema | Intersect |");
                L("|---|---|---|---|---|---|---|");
                foreach (var r in internalRels) L($"| `{r.From}` | `{r.To}` | {r.Type} | `{r.FromAttr ?? "-"}` | `{r.ToAttr ?? "-"}` | `{r.Schema}` | `{r.Intersect ?? "-"}` |");
            }
            else L("No in-scope relationships.");
            if (externalRels.Count > 0)
            {
                L(); L("## External Relationship References"); L();
                L("These relationships cross the current analysis boundary. The external entity is mentioned only as a dependency and is not part of the authoritative entity scope."); L();
                L("| In-scope entity | External entity | Type | Schema | Key |");
                L("|---|---|---|---|---|");
                foreach (var r in externalRels)
                {
                    var fromIn = inScope.Contains(r.From);
                    L($"| `{(fromIn ? r.From : r.To)}` | `{(fromIn ? r.To : r.From)}` | {r.Type} | `{r.Schema}` | `{Key(r)}` |");
                }
            }
            L(); L("## Entities"); L();
            foreach (var e in entities)
            {
                L($"### {Md(LabelOf(e.DisplayName, 1033))} (`{e.LogicalName}`)"); L();
                L($"- Schema: `{e.SchemaName}`");
                L($"- Type: {EntityType(e)}");
                L($"- Object Type Code: {e.ObjectTypeCode?.ToString() ?? "-"}");
                L($"- Primary ID: `{e.PrimaryIdAttribute ?? "-"}`");
                L($"- Primary name: `{e.PrimaryNameAttribute ?? "-"}`");
                var own = internalRels.Where(r => r.From == e.LogicalName || r.To == e.LogicalName).ToList();
                L($"- In-scope relationships: {own.Count}"); L();

                var targets = (e.ManyToOneRelationships ?? new OneToManyRelationshipMetadata[0])
                    .GroupBy(r => r.ReferencingAttribute).ToDictionary(g => g.Key, g => g.Select(r => r.ReferencedEntity).Distinct().OrderBy(x => x).ToList());
                var attrs = FilterForProfile(e, profile, includeSystem);
                foreach (var group in new[] { "Identity", "Lookup", "State / Status / Options", "Business fields", "System fields" })
                {
                    var rows = attrs.Where(a => Group(e, a) == group).OrderBy(a => a.LogicalName).ToList();
                    if (rows.Count == 0) continue;
                    L($"#### {group}"); L();
                    L("| Logical name | Display name | Type | Required | Custom | Create | Update | Lookup target |");
                    L("|---|---|---|---|---:|---:|---:|---|");
                    foreach (var a in rows)
                    {
                        var t = targets.TryGetValue(a.LogicalName, out var list) && list.Count > 0
                            ? string.Join(", ", list.Select(x => $"`{x}`"))
                            : (a as LookupAttributeMetadata)?.Targets?.Length > 0 ? string.Join(", ", ((LookupAttributeMetadata)a).Targets.Select(x => $"`{x}`")) : "-";
                        L($"| `{a.LogicalName}` | {Md(LabelOf(a.DisplayName, 1033) ?? "-")} | {TypeName(a)} | {a.RequiredLevel?.Value.ToString() ?? "-"} | {YesNo(a.IsCustomAttribute)} | {YesNo(a.IsValidForCreate)} | {YesNo(a.IsValidForUpdate)} | {t} |");
                    }
                    L();
                    if (includeOptionSets && group == "State / Status / Options")
                    {
                        foreach (var a in rows)
                        {
                            var opts = OptionsOf(a);
                            if (opts == null || opts.Count == 0) continue;
                            L($"##### Option values · `{a.LogicalName}`"); L();
                            L("| Value | English | Arabic |");
                            L("|---:|---|---|");
                            foreach (var o in opts) L($"| {o.Value} | {Md(o.En ?? "-")} | {Md(o.Ar ?? "-")} |");
                            L();
                        }
                    }
                }
                if (own.Count > 0)
                {
                    L("#### Relationships"); L();
                    foreach (var r in own)
                    {
                        var outgoing = r.From == e.LogicalName;
                        L($"- {r.Type} · {(outgoing ? "outgoing" : "incoming")} · `{(outgoing ? r.To : r.From)}` · schema `{r.Schema}` · `{r.FromAttr ?? "-"}` → `{r.ToAttr ?? "-"}`");
                    }
                    L();
                }
            }
            L("## Scope Boundary"); L();
            L($"- Included entities: {entities.Count}");
            L($"- Excluded entities: {totalEntities - entities.Count}");
            L($"- Included relationships: {internalRels.Count}");
            L($"- External relationship references included: {externalRels.Count}");
            L("- Absence from this document must not be interpreted as proof that a CRM component does not exist outside the selected analysis scope.");
            return sb.ToString();
        }

        private List<AttributeMetadata> FilterForProfile(EntityMetadata e, string profile, bool includeSystem)
        {
            var attrs = e.Attributes.Where(a => includeSystem || !IsSystemNoise(a)).ToList();
            if (profile == "full") return attrs;
            return attrs.Where(a =>
            {
                var g = Group(e, a);
                var req = a.RequiredLevel?.Value;
                return IsPrimary(e, a) || a.IsCustomAttribute == true || g == "Lookup" || g == "State / Status / Options"
                       || (profile == "developer" ? req != null && req != AttributeRequiredLevel.None
                                                  : req == AttributeRequiredLevel.ApplicationRequired || req == AttributeRequiredLevel.SystemRequired);
            }).ToList();
        }

        private static string Group(EntityMetadata e, AttributeMetadata a)
        {
            if (IsPrimary(e, a)) return "Identity";
            switch (a.AttributeType)
            {
                case AttributeTypeCode.Lookup:
                case AttributeTypeCode.Customer:
                case AttributeTypeCode.Owner: return "Lookup";
                case AttributeTypeCode.State:
                case AttributeTypeCode.Status:
                case AttributeTypeCode.Picklist:
                case AttributeTypeCode.Boolean: return "State / Status / Options";
            }
            if (a is MultiSelectPicklistAttributeMetadata) return "State / Status / Options";
            return IsSystemNoise(a) ? "System fields" : "Business fields";
        }

        private static bool IsPrimary(EntityMetadata e, AttributeMetadata a) =>
            a.IsPrimaryId == true || a.IsPrimaryName == true || a.LogicalName == e.PrimaryIdAttribute || a.LogicalName == e.PrimaryNameAttribute;

        private static bool IsSystemNoise(AttributeMetadata a) => SystemNoise.Contains(a.LogicalName) || a.AttributeOf != null;

        private sealed class Rel
        {
            public string From, To, Type, FromAttr, ToAttr, Schema, Intersect;
        }

        private static IEnumerable<Rel> Relationships(EntityMetadata e)
        {
            foreach (var r in (e.OneToManyRelationships ?? new OneToManyRelationshipMetadata[0]).Concat(e.ManyToOneRelationships ?? new OneToManyRelationshipMetadata[0]))
                yield return new Rel { From = r.ReferencedEntity, To = r.ReferencingEntity, Type = "1:N", FromAttr = r.ReferencedAttribute, ToAttr = r.ReferencingAttribute, Schema = r.SchemaName };
            foreach (var r in e.ManyToManyRelationships ?? new ManyToManyRelationshipMetadata[0])
                yield return new Rel { From = r.Entity1LogicalName, To = r.Entity2LogicalName, Type = "N:N", FromAttr = r.Entity1IntersectAttribute, ToAttr = r.Entity2IntersectAttribute, Schema = r.SchemaName, Intersect = r.IntersectEntityName };
        }

        private static IEnumerable<Rel> Dedupe(IEnumerable<Rel> rels) =>
            rels.GroupBy(r => string.Join("|", r.Schema, r.Type, r.From, r.To, r.FromAttr, r.ToAttr)).Select(g => g.First())
                .OrderBy(r => r.From).ThenBy(r => r.To).ThenBy(r => r.Schema);

        private static string Key(Rel r) => r.Type == "1:N" ? $"{r.FromAttr ?? "-"} → {r.ToAttr ?? "-"}" : $"{r.FromAttr ?? "-"} ↔ {r.ToAttr ?? "-"}";

        private sealed class Opt { public int? Value; public string En, Ar; public int? State; }

        private static List<Opt> OptionsOf(AttributeMetadata a)
        {
            if (a is BooleanAttributeMetadata b && b.OptionSet != null)
                return new[] { b.OptionSet.FalseOption, b.OptionSet.TrueOption }.Where(o => o != null).Select(ToOpt).ToList();
            if (a is EnumAttributeMetadata en && en.OptionSet?.Options != null)
                return en.OptionSet.Options.Select(ToOpt).ToList();
            return null;
        }

        private static Opt ToOpt(OptionMetadata o) => new Opt
        {
            Value = o.Value,
            En = LabelOf(o.Label, 1033),
            Ar = LabelOf(o.Label, 1025, fallback: false),
            State = (o as StatusOptionMetadata)?.State
        };

        private static string LabelOf(Label label, int lcid, bool fallback = true)
        {
            if (label == null) return null;
            var l = label.LocalizedLabels?.FirstOrDefault(x => x.LanguageCode == lcid)?.Label;
            return l ?? (fallback ? label.UserLocalizedLabel?.Label ?? label.LocalizedLabels?.FirstOrDefault()?.Label : null);
        }

        private static string TypeName(AttributeMetadata a)
        {
            if (a is MultiSelectPicklistAttributeMetadata) return "MultiSelectPicklist";
            return a.AttributeType?.ToString() ?? a.AttributeTypeName?.Value ?? "-";
        }

        private static string EntityType(EntityMetadata e) =>
            e.IsIntersect == true ? "Intersect" : e.IsActivity == true ? "Activity" : e.IsCustomEntity == true ? "Custom" : "System";

        private List<Guid> SolutionEntityIds(string uniqueName)
        {
            var q = new QueryExpression("solutioncomponent") { ColumnSet = new ColumnSet("objectid") };
            q.Criteria.AddCondition("componenttype", ConditionOperator.Equal, 1);
            var s = q.AddLink("solution", "solutionid", "solutionid");
            s.LinkCriteria.AddCondition("uniquename", ConditionOperator.Equal, uniqueName);
            var rows = Conn.RetrieveAll(q);
            if (rows.Count == 0)
            {
                var sq = new QueryExpression("solution") { ColumnSet = new ColumnSet(false), TopCount = 1 };
                sq.Criteria.AddCondition("uniquename", ConditionOperator.Equal, uniqueName);
                if (Conn.RetrieveMultiple(sq).Entities.Count == 0) throw new ArgumentException($"Solution '{uniqueName}' not found.");
            }
            return rows.Select(r => r.GetAttributeValue<Guid>("objectid")).Distinct().ToList();
        }

        private static string YesNo(bool? v) => v == true ? "Yes" : "No";
        private static string Md(string s) => (s ?? string.Empty).Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
        private static string Csv(string s) => "\"" + (s ?? string.Empty).Replace("\"", "\"\"") + "\"";
    }
}
