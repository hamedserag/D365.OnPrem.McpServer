using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>
    /// Port of the toolkit's shared/deployment-verifier/engine.js: capture a snapshot of solution components (hashes of XML and
    /// binaries, key metadata) and compare two snapshots. Snapshots are portable JSON baselines.
    /// </summary>
    public static class DeploymentSnapshot
    {
        public const string Format = "mcp-deployment-snapshot/v1";

        public static readonly Dictionary<int, string> Modules = new Dictionary<int, string>
        {
            [1] = "Entities", [2] = "Attributes", [9] = "Global option sets", [10] = "Relationships", [20] = "Security roles", [62] = "Site maps",
            [80] = "Model-driven apps", [24] = "Forms", [26] = "Views", [29] = "Processes", [60] = "Forms", [61] = "Web resources",
            [90] = "Plugin types", [91] = "Assemblies", [92] = "Plugin steps", [93] = "Plugin images"
        };

        // entity, columns, xml columns (hashed after normalization), binary columns (hashed)
        internal static readonly Dictionary<int, (string Entity, string[] Columns, string[] Xml, string[] Binary)> Specs = new Dictionary<int, (string, string[], string[], string[])>
        {
            [62] = ("sitemap", new[] { "sitemapname", "sitemapxml" }, new[] { "sitemapxml" }, new string[0]),
            [80] = ("appmodule", new[] { "name", "uniquename" }, new string[0], new string[0]),
            [24] = ("systemform", new[] { "name", "type", "objecttypecode", "formxml", "formactivationstate" }, new[] { "formxml" }, new string[0]),
            [60] = ("systemform", new[] { "name", "type", "objecttypecode", "formxml", "formactivationstate" }, new[] { "formxml" }, new string[0]),
            [26] = ("savedquery", new[] { "name", "querytype", "returnedtypecode", "fetchxml", "layoutxml", "statecode" }, new[] { "fetchxml", "layoutxml" }, new string[0]),
            [29] = ("workflow", new[] { "name", "category", "type", "primaryentity", "statecode", "statuscode", "xaml" }, new[] { "xaml" }, new string[0]),
            [61] = ("webresource", new[] { "name", "webresourcetype", "content" }, new string[0], new[] { "content" }),
            [90] = ("plugintype", new[] { "typename", "name", "pluginassemblyid" }, new string[0], new string[0]),
            [91] = ("pluginassembly", new[] { "name", "version", "culture", "publickeytoken", "isolationmode", "sourcetype", "content" }, new string[0], new[] { "content" }),
            [92] = ("sdkmessageprocessingstep", new[] { "name", "stage", "mode", "rank", "filteringattributes", "statecode", "statuscode", "eventhandler", "sdkmessageid", "sdkmessagefilterid" }, new string[0], new string[0]),
            [93] = ("sdkmessageprocessingstepimage", new[] { "name", "entityalias", "imagetype", "attributes", "messagepropertyname", "sdkmessageprocessingstepid" }, new string[0], new string[0])
        };

        private static readonly Regex Ident = new Regex("^[a-zA-Z_][a-zA-Z0-9_]*$");
        public static readonly Regex Secret = new Regex("(password|secret|token|credential|connectionstring|apikey|authorization|secureconfig|privatekey)", RegexOptions.IgnoreCase);

        public static JObject DefaultProfile(IEnumerable<string> solutions) => new JObject
        {
            ["schema"] = 1,
            ["name"] = "Deployment verification",
            ["solutions"] = new JArray(solutions),
            ["types"] = new JArray(Modules.Keys.Distinct()),
            ["managed"] = true,
            ["extras"] = true,
            ["ribbons"] = true,
            ["currencies"] = true,
            ["configuration"] = new JArray()
        };

        public static void Validate(JObject p)
        {
            var sols = p?["solutions"] as JArray;
            var types = p?["types"] as JArray;
            if (p == null || (int?)p["schema"] != 1 || sols == null || sols.Count == 0 || sols.Any(s => string.IsNullOrWhiteSpace((string)s)) || types == null || types.Any(t => !Modules.ContainsKey((int)t)))
                throw new ArgumentException("Invalid profile or empty solution scope.");
            var config = p["configuration"] as JArray ?? throw new ArgumentException("Invalid configuration rules.");
            if (config.Count > 50) throw new ArgumentException("At most 50 configuration rules.");
            foreach (var r in config.OfType<JObject>())
            {
                var names = new[] { (string)r["entity"] }.Concat((r["keys"] as JArray ?? new JArray()).Select(x => (string)x)).Concat((r["fields"] as JArray ?? new JArray()).Select(x => (string)x)).ToList();
                if (!(r["keys"] is JArray k) || k.Count == 0 || !(r["fields"] is JArray f) || f.Count == 0 || names.Any(n => n == null || !Ident.IsMatch(n) || Secret.IsMatch(n)))
                    throw new ArgumentException("Configuration rules need an entity, keys and fields (logical names, no secrets).");
            }
        }

        // ---------- capture ----------

        public static JObject Capture(CrmConnection c, JObject p, Action<string> progress = null)
        {
            Validate(p);
            var items = new JArray();
            var scopes = new JObject();
            var ids = new Dictionary<string, (int Type, Guid Id, List<string> Solutions)>();
            var entities = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new PortableNames(c);
            var types = new HashSet<int>(((JArray)p["types"]).Select(t => (int)t));
            void Add(string id, string module, JToken data, string error) => items.Add(new JObject { ["id"] = id, ["module"] = module, ["data"] = data, ["error"] = error });
            void Guard(string id, string module, Func<JToken> fn)
            {
                try { Add(id, module, fn(), null); }
                catch (Exception ex) { Add(id, module, null, SafeError(ex)); }
            }

            foreach (var name in ((JArray)p["solutions"]).Select(s => (string)s))
            {
                var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("version", "ismanaged") };
                q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, name);
                var rows = c.RetrieveMultiple(q).Entities;
                if (rows.Count != 1) { scopes[name] = rows.Count > 0 ? "unverified" : "missing"; Add("solution:" + name, "Solutions", null, rows.Count > 0 ? "Ambiguous solution" : null); continue; }
                Add("solution:" + name, "Solutions", new JObject { ["version"] = rows[0].GetAttributeValue<string>("version"), ["managed"] = rows[0].GetAttributeValue<bool>("ismanaged") }, null);
                try
                {
                    var mq = new QueryExpression("solutioncomponent") { ColumnSet = new ColumnSet("objectid", "componenttype") };
                    mq.Criteria.AddCondition("solutionid", ConditionOperator.Equal, rows[0].Id);
                    foreach (var m in c.RetrieveAll(mq))
                    {
                        var t = m.GetAttributeValue<OptionSetValue>("componenttype")?.Value ?? 0;
                        var oid = m.GetAttributeValue<Guid>("objectid");
                        if (t <= 0 || oid == Guid.Empty) continue;
                        var k = Key(t, oid);
                        if (!ids.TryGetValue(k, out var entry)) ids[k] = entry = (t, oid, new List<string>());
                        entry.Solutions.Add(name);
                    }
                    scopes[name] = "complete";
                }
                catch (Exception ex) { scopes[name] = "unverified"; Add("scope:" + name, "Solutions", null, SafeError(ex)); }
            }
            progress?.Invoke($"{ids.Count} components in scope");

            foreach (var kv in ids)
            {
                var (t, id, _) = kv.Value;
                var module = Modules.TryGetValue(t, out var mod) ? mod : "Unsupported components";
                if (Modules.ContainsKey(t) && !types.Contains(t)) { Add(kv.Key, module, null, "Excluded by profile"); continue; }
                if (!Modules.ContainsKey(t)) { Add(kv.Key, module, null, $"Component type {t} is not supported"); continue; }
                Guard(kv.Key, module, () => ReadComponent(c, t, id, names, entities));
            }

            if ((bool?)p["ribbons"] == true)
            {
                progress?.Invoke($"Ribbons: application + {entities.Count} entities");
                foreach (var entity in new[] { string.Empty }.Concat(entities))
                    Guard("ribbon:" + entity, "Ribbons", () =>
                    {
                        var zip = entity.Length == 0
                            ? c.Execute<RetrieveApplicationRibbonResponse>(new RetrieveApplicationRibbonRequest()).CompressedApplicationRibbonXml
                            : c.Execute<RetrieveEntityRibbonResponse>(new RetrieveEntityRibbonRequest { EntityName = entity, RibbonLocationFilter = RibbonLocationFilters.All }).CompressedEntityXml;
                        return new JObject { ["sha256"] = Sha256(Encoding.UTF8.GetBytes(NormalizeXml(Unzip(zip)))) };
                    });
            }
            if ((bool?)p["currencies"] == true)
                Guard("currencies", "Configuration", () => new JArray(c.RetrieveAll(new QueryExpression("transactioncurrency") { ColumnSet = new ColumnSet("isocurrencycode", "currencyprecision", "statecode") })
                    .Select(r => new JObject { ["iso"] = r.GetAttributeValue<string>("isocurrencycode"), ["precision"] = r.GetAttributeValue<int?>("currencyprecision"), ["state"] = r.GetAttributeValue<OptionSetValue>("statecode")?.Value })
                    .OrderBy(x => (string)x["iso"], StringComparer.Ordinal)));
            var i = 0;
            foreach (var rule in ((JArray)p["configuration"]).OfType<JObject>())
            {
                var index = i++;
                Guard("config:" + index, "Configuration", () =>
                {
                    var keys = ((JArray)rule["keys"]).Select(x => (string)x).ToArray();
                    var fields = keys.Concat(((JArray)rule["fields"]).Select(x => (string)x)).Distinct().ToArray();
                    var data = new List<JObject>();
                    var seen = new HashSet<string>();
                    foreach (var row in c.RetrieveAll(new QueryExpression((string)rule["entity"]) { ColumnSet = new ColumnSet(fields) }))
                    {
                        var k = new JArray(keys.Select(f => Plain(row.Contains(f) ? row[f] : null))).ToString(Formatting.None);
                        if (keys.Any(f => !row.Contains(f) || row[f] == null) || !seen.Add(k)) throw new InvalidOperationException("Duplicate or null business key");
                        var values = new JObject();
                        foreach (var f in fields.OrderBy(x => x, StringComparer.Ordinal)) values[f] = Plain(row.Contains(f) ? row[f] : null);
                        data.Add(new JObject { ["key"] = Sha256(Encoding.UTF8.GetBytes(k)), ["hash"] = Sha256(Encoding.UTF8.GetBytes(values.ToString(Formatting.None))) });
                    }
                    return new JArray(data.OrderBy(d => (string)d["key"], StringComparer.Ordinal));
                });
            }
            foreach (var item in items.OfType<JObject>())
                if (ids.TryGetValue((string)item["id"], out var m) && item["data"] is JObject d) d["solutionMembership"] = new JArray(m.Solutions.Distinct().OrderBy(x => x));

            return new JObject
            {
                ["format"] = Format,
                ["schema"] = 1,
                ["createdAt"] = DateTime.UtcNow.ToString("o"),
                ["context"] = new JObject { ["url"] = c.Settings.Url, ["profile"] = c.Settings.ProfileName, ["version"] = c.Client.ConnectedOrgVersion?.ToString() },
                ["profile"] = p,
                ["scopes"] = scopes,
                ["items"] = items
            };
        }

        /// <summary>Reads what is compared for one component. <paramref name="entities"/> collects the tables whose ribbons belong to it.</summary>
        public static JToken ReadComponent(CrmConnection c, int t, Guid id, PortableNames names, ISet<string> entities = null)
        {
            switch (t)
            {
                case 1:
                    {
                        var e = c.Execute<RetrieveEntityResponse>(new RetrieveEntityRequest { MetadataId = id, EntityFilters = EntityFilters.Entity | EntityFilters.Attributes, RetrieveAsIfPublished = false }).EntityMetadata;
                        entities?.Add(e.LogicalName);
                        return new JObject
                        {
                            ["logicalName"] = e.LogicalName, ["schemaName"] = e.SchemaName, ["ownership"] = e.OwnershipType?.ToString(), ["activity"] = e.IsActivity,
                            ["attributes"] = new JArray(e.Attributes.OrderBy(a => a.LogicalName, StringComparer.Ordinal).Select(a => new JObject { ["name"] = a.LogicalName, ["type"] = a.AttributeType?.ToString(), ["required"] = a.RequiredLevel?.Value.ToString() }))
                        };
                    }
                case 2:
                    {
                        var a = c.Execute<RetrieveAttributeResponse>(new RetrieveAttributeRequest { MetadataId = id, RetrieveAsIfPublished = false }).AttributeMetadata;
                        return new JObject { ["entity"] = a.EntityLogicalName, ["name"] = a.LogicalName, ["type"] = a.AttributeType?.ToString(), ["required"] = a.RequiredLevel?.Value.ToString(), ["custom"] = a.IsCustomAttribute };
                    }
                case 9:
                    {
                        var o = c.Execute<RetrieveOptionSetResponse>(new RetrieveOptionSetRequest { MetadataId = id, RetrieveAsIfPublished = false }).OptionSetMetadata;
                        var opts = (o as OptionSetMetadata)?.Options ?? throw new InvalidOperationException("Missing metadata: options");
                        return new JObject
                        {
                            ["name"] = o.Name,
                            ["options"] = new JArray(opts.OrderBy(x => x.Value).Select(x => new JObject
                            {
                                ["value"] = x.Value,
                                ["labels"] = new JArray((x.Label?.LocalizedLabels ?? new LocalizedLabelCollection()).OrderBy(l => l.LanguageCode).Select(l => new JObject { ["language"] = l.LanguageCode, ["label"] = l.Label }))
                            }))
                        };
                    }
                case 10:
                    {
                        var r = c.Execute<RetrieveRelationshipResponse>(new RetrieveRelationshipRequest { MetadataId = id, RetrieveAsIfPublished = false }).RelationshipMetadata;
                        if (r is OneToManyRelationshipMetadata o)
                            return new JObject
                            {
                                ["name"] = o.SchemaName, ["type"] = "OneToManyRelationshipMetadata", ["referenced"] = o.ReferencedEntity, ["referencing"] = o.ReferencingEntity, ["attribute"] = o.ReferencingAttribute,
                                ["cascade"] = o.CascadeConfiguration == null ? null : new JObject
                                {
                                    ["Assign"] = o.CascadeConfiguration.Assign?.ToString(), ["Delete"] = o.CascadeConfiguration.Delete?.ToString(), ["Merge"] = o.CascadeConfiguration.Merge?.ToString(),
                                    ["Reparent"] = o.CascadeConfiguration.Reparent?.ToString(), ["Share"] = o.CascadeConfiguration.Share?.ToString(), ["Unshare"] = o.CascadeConfiguration.Unshare?.ToString()
                                }
                            };
                        var n = (ManyToManyRelationshipMetadata)r;
                        return new JObject { ["name"] = n.SchemaName, ["type"] = "ManyToManyRelationshipMetadata", ["entity1"] = n.Entity1LogicalName, ["entity2"] = n.Entity2LogicalName, ["intersect"] = n.IntersectEntityName };
                    }
                case 20:
                    {
                        var role = c.Retrieve("role", id, new ColumnSet("name"));
                        var privs = c.Execute<RetrieveRolePrivilegesRoleResponse>(new RetrieveRolePrivilegesRoleRequest { RoleId = id }).RolePrivileges;
                        return new JObject
                        {
                            ["name"] = role.GetAttributeValue<string>("name"),
                            ["privilegeNames"] = new JArray(privs.Select(x => names.Privilege(x.PrivilegeId) + ":" + (int)x.Depth).OrderBy(x => x, StringComparer.Ordinal)),
                            ["privileges"] = new JArray(privs.OrderBy(x => x.PrivilegeId.ToString()).Select(x => new JObject { ["id"] = x.PrivilegeId.ToString().ToLowerInvariant(), ["depth"] = (int)x.Depth }))
                        };
                    }
            }
            if (!Specs.TryGetValue(t, out var spec)) throw new ArgumentException($"Component type {t} is not supported");
            {
                var r = c.Retrieve(spec.Entity, id, new ColumnSet(spec.Columns));
                var data = new JObject();
                foreach (var col in spec.Columns)
                {
                    var v = r.Contains(col) ? r[col] : null;
                    // CRM returns no value for an empty web resource; an assembly always has content.
                    if (t == 61 && col == "content" && string.IsNullOrEmpty(v as string)) data[col + "Sha256"] = Sha256(new byte[0]);
                    else if (spec.Binary.Contains(col)) data[col + "Sha256"] = v is string b64 && b64.Length > 0 ? Sha256(Convert.FromBase64String(b64)) : throw new InvalidOperationException("Content unavailable");
                    else if (spec.Xml.Contains(col)) data[col + "Sha256"] = v is string x && x.Length > 0 ? Sha256(Encoding.UTF8.GetBytes(NormalizeXml(x))) : null;
                    else data[col] = Plain(v);
                }
                if ((t == 24 || t == 60) && r.GetAttributeValue<string>("objecttypecode") is string otc && Ident.IsMatch(otc) && otc != "none") entities?.Add(otc);
                if (t == 29 && r.GetAttributeValue<OptionSetValue>("category")?.Value == 4)
                {
                    var sq = new QueryExpression("processstage") { ColumnSet = new ColumnSet("stagename", "stagecategory") };
                    sq.Criteria.AddCondition("processid", ConditionOperator.Equal, id);
                    data["stages"] = new JArray(c.RetrieveAll(sq).OrderBy(s => s.Id.ToString()).Select(s => new JObject { ["id"] = s.Id.ToString().ToLowerInvariant(), ["name"] = s.GetAttributeValue<string>("stagename"), ["category"] = s.GetAttributeValue<OptionSetValue>("stagecategory")?.Value }));
                }
                names.Describe(t, r, data);
                return data;
            }
        }

        // ---------- compare (same statuses as the toolkit) ----------

        public static List<JObject> Compare(JObject source, JObject target)
        {
            var p = (JObject)source["profile"];
            Validate(p);
            if ((int?)source["schema"] != 1 || (int?)target["schema"] != 1) throw new ArgumentException("Invalid snapshot.");
            if (!JToken.DeepEquals(Stable(p), Stable(target["profile"]))) throw new ArgumentException("The two snapshots were captured with different profiles.");
            var a = ((JArray)source["items"]).OfType<JObject>().ToDictionary(x => (string)x["id"]);
            var b = ((JArray)target["items"]).OfType<JObject>().ToDictionary(x => (string)x["id"]);
            bool Incomplete(JObject s) => ((JArray)p["solutions"]).Any(n => (string)s["scopes"]?[(string)n] != "complete");
            string Err(JObject x) => x?["error"]?.Type == JTokenType.String ? (string)x["error"] : null;
            bool HasData(JObject x) => x?["data"] != null && x["data"].Type != JTokenType.Null;

            // Some components get another GUID in each organization. Those left over on both sides are paired by name.
            var paired = PairByName(a, b);
            var pairedTargets = new HashSet<string>(paired.Values);

            var output = new List<JObject>();
            foreach (var id in a.Keys.Union(b.Keys).Where(k => !pairedTargets.Contains(k)))
            {
                a.TryGetValue(id, out var x);
                b.TryGetValue(paired.TryGetValue(id, out var other) ? other : id, out var y);
                string status;
                var details = new List<string>();
                if (Err(x) == "Excluded by profile" && Err(y) == "Excluded by profile") status = "SKIPPED";
                else if (Err(x) != null || Err(y) != null) status = "UNVERIFIED";
                else if (id.StartsWith("solution:") && HasData(x) && (string)target["scopes"]?[id.Substring(9)] == "missing") status = "MISSING";
                else if (!HasData(x)) status = Incomplete(source) ? "UNVERIFIED" : HasData(y) ? "EXTRA" : "UNVERIFIED";
                else if (!HasData(y)) status = Incomplete(target) ? "UNVERIFIED" : "MISSING";
                else
                {
                    var left = (JObject)x["data"].DeepClone();
                    var right = (JObject)y["data"].DeepClone();
                    if (id.StartsWith("solution:"))
                    {
                        left.Remove("managed"); right.Remove("managed");
                        if ((bool?)p["managed"] == true && (bool?)y["data"]["managed"] != true) details.Add("Target solution must be managed");
                    }
                    DropLocalIds(left, right);
                    foreach (var k in left.Properties().Select(pp => pp.Name).Union(right.Properties().Select(pp => pp.Name)))
                        if (!JToken.DeepEquals(Stable(left[k]), Stable(right[k]))) details.Add(k);
                    status = details.Count > 0 ? "MISMATCH" : "PASS";
                }
                if (status == "EXTRA" && (bool?)p["extras"] != true) status = "SKIPPED";
                var d = (HasData(x) ? x["data"] : HasData(y) ? y["data"] : null) as JObject;
                output.Add(new JObject
                {
                    ["id"] = id,
                    ["targetId"] = other,
                    ["name"] = (string)d?["name"] ?? (string)d?["logicalName"] ?? (string)d?["typename"] ?? (string)d?["sitemapname"] ?? id,
                    ["module"] = (string)x?["module"] ?? (string)y?["module"],
                    ["status"] = status,
                    ["details"] = new JArray(details),
                    ["error"] = Err(x) ?? Err(y)
                });
            }
            return output;
        }

        /// <summary>Fields that name what a GUID points at. Where both snapshots have them, the GUID fields they replace are not compared.</summary>
        private static readonly Dictionary<string, string[]> Replaces = new Dictionary<string, string[]>
        {
            ["privilegeNames"] = new[] { "privileges" },
            ["registration"] = new[] { "eventhandler", "sdkmessageid", "sdkmessagefilterid" },
            ["step"] = new[] { "sdkmessageprocessingstepid" },
            ["assembly"] = new[] { "pluginassemblyid" },
            ["layoutxmlPortableSha256"] = new[] { "layoutxmlSha256" }
        };

        internal static void DropLocalIds(JObject left, JObject right)
        {
            foreach (var kv in Replaces)
            {
                var both = left[kv.Key] != null && right[kv.Key] != null;
                // Baselines from before these fields existed are still compared by GUID.
                foreach (var name in both ? kv.Value : new[] { kv.Key }) { left.Remove(name); right.Remove(name); }
            }
        }

        /// <summary>Source id to target id, for components that exist under one unique name on each side and share no GUID.</summary>
        private static Dictionary<string, string> PairByName(Dictionary<string, JObject> a, Dictionary<string, JObject> b)
        {
            Dictionary<string, string> Left(Dictionary<string, JObject> own, Dictionary<string, JObject> others) =>
                own.Where(kv => !others.ContainsKey(kv.Key)).Select(kv => (Id: kv.Key, Name: NameKey(kv.Key, kv.Value["data"] as JObject)))
                    .Where(x => x.Name != null).GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
                    .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
            var targets = Left(b, a);
            return Left(a, b).Where(kv => targets.ContainsKey(kv.Key)).ToDictionary(kv => kv.Value, kv => targets[kv.Key]);
        }

        private static string NameKey(string id, JObject d)
        {
            if (d == null || !int.TryParse(id.Split(':')[0], out var type)) return null;
            string[] fields;
            switch (type)
            {
                case 1: fields = new[] { "logicalName" }; break;
                case 2: fields = new[] { "entity", "name" }; break;
                case 9: case 10: case 20: case 61: case 91: fields = new[] { "name" }; break;
                case 24: case 60: type = 60; fields = new[] { "objecttypecode", "type", "name" }; break;
                case 26: fields = new[] { "returnedtypecode", "querytype", "name" }; break;
                case 29: fields = new[] { "primaryentity", "category", "type", "name" }; break;
                case 62: fields = new[] { "sitemapname" }; break;
                case 80: fields = new[] { "uniquename" }; break;
                case 90: fields = new[] { "typename" }; break;
                case 92: fields = new[] { "registration", "stage", "mode", "name" }; break;
                case 93: fields = new[] { "step", "imagetype", "entityalias", "name" }; break;
                default: return null;
            }
            // Every part must be known: a guess here would hide a missing component.
            if (fields.Any(f => d[f] == null || d[f].Type == JTokenType.Null || d[f].ToString().Length == 0)) return null;
            return type + "|" + string.Join("|", fields.Select(f => Stable(d[f]).ToString(Formatting.None)));
        }

        // ---------- helpers ----------

        public static string Key(int type, Guid id) => type + ":" + id.ToString().ToLowerInvariant();

        private static string SafeError(Exception ex)
        {
            var msg = ex.Message ?? string.Empty;
            if (Regex.IsMatch(msg, "^(Unavailable field|Missing metadata|Invalid XML|Content unavailable|Duplicate or null business key|Missing configured attribute)")) return msg.Length > 200 ? msg.Substring(0, 200) : msg;
            return "CRM retrieval failed: " + (msg.Length > 160 ? msg.Substring(0, 160) : msg);
        }

        internal static JToken Plain(object v)
        {
            switch (v)
            {
                case null: return JValue.CreateNull();
                case OptionSetValue o: return o.Value;
                case EntityReference r: return r.Id.ToString().ToLowerInvariant();
                case Money m: return m.Value;
                case Guid g: return g.ToString().ToLowerInvariant();
                case BooleanManagedProperty b: return b.Value;
                default: return JToken.FromObject(v);
            }
        }

        public static JToken Stable(JToken t)
        {
            if (t is JObject o) return new JObject(o.Properties().OrderBy(pp => pp.Name, StringComparer.Ordinal).Select(pp => new JProperty(pp.Name, Stable(pp.Value))));
            if (t is JArray a) return new JArray(a.Select(Stable));
            return t?.DeepClone() ?? JValue.CreateNull();
        }

        /// <summary>Order-insensitive attributes, element and non-blank text structure — insignificant whitespace and attribute order don't count.</summary>
        public static string NormalizeXml(string xml)
        {
            XElement root;
            try { root = XDocument.Parse(xml).Root; }
            catch { throw new InvalidOperationException("Invalid XML"); }
            return Node(root).ToString(Formatting.None);
        }

        private static JToken Node(XNode n)
        {
            if (n is XElement e)
                return new JArray(
                    string.IsNullOrEmpty(e.Name.NamespaceName) ? (object)JValue.CreateNull() : e.Name.NamespaceName,
                    e.Name.LocalName,
                    new JArray(e.Attributes().Where(a => !a.IsNamespaceDeclaration)
                        .Select(a => new JArray(string.IsNullOrEmpty(a.Name.NamespaceName) ? (object)JValue.CreateNull() : a.Name.NamespaceName, a.Name.LocalName, a.Value))
                        .OrderBy(a => a.ToString(Formatting.None), StringComparer.Ordinal)),
                    new JArray(e.Nodes().Where(c => c is XElement || (c is XText tx && tx.Value.Trim().Length > 0)).Select(Node)));
            return ((XText)n).Value;
        }

        internal static string Unzip(byte[] zip)
        {
            using (var ms = new MemoryStream(zip))
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
            using (var r = new StreamReader(archive.Entries.First().Open())) return r.ReadToEnd();
        }

        public static string Sha256(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(bytes).Select(x => x.ToString("x2")));
        }
    }
}
