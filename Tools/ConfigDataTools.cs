using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Analysis;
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
    /// <summary>Copies configuration records (settings, reference lists) between profiles; solutions do not carry records.</summary>
    [McpServerToolType]
    public sealed class ConfigDataTools : CrmToolBase
    {
        private const int MaxSource = 5000, MaxTarget = 50_000, Listed = 100, Batch = 100;

        // Customizations, security and users: these travel in solutions or belong to one organization.
        private static readonly HashSet<string> Refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "systemuser", "team", "businessunit", "role", "organization", "solution", "solutioncomponent", "publisher", "systemform", "savedquery", "savedqueryvisualization",
            "webresource", "workflow", "sitemap", "appmodule", "pluginassembly", "plugintype", "sdkmessageprocessingstep", "sdkmessageprocessingstepimage", "sdkmessageprocessingstepsecureconfig",
            "serviceendpoint", "customapi", "customapirequestparameter", "customapiresponseproperty", "fieldsecurityprofile", "fieldpermission", "asyncoperation", "importjob", "mailbox", "emailserverprofile"
        };
        private static readonly HashSet<string> NotCopied = new HashSet<string>
        {
            "ownerid", "statecode", "statuscode", "importsequencenumber", "overriddencreatedon", "timezoneruleversionnumber", "utcconversiontimezonecode", "processid", "stageid", "traversedpath"
        };

        public ConfigDataTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "sync_config_data", Destructive = true)]
        [Description("Compare configuration records of one table (settings, reference lists) between two environments (profiles) by business key, and copy the differences to the target. " +
                     "Without apply it is a preview and changes nothing: show it to the user, then call again with apply=true and the planFingerprint. " +
                     "Creates and updates only; never deletes. Lookups are matched by GUID, then by name. Owner and status are not copied. Not for users, security or customizations: use plan_deployment for solutions.")]
        public string SyncConfigData(
            [Description("Source profile name.")] string sourceProfile,
            [Description("Target profile name.")] string targetProfile,
            [Description("Table logical name, e.g. 'new_setting'.")] string entityLogicalName,
            [Description("Columns that identify a record in both environments, e.g. ['new_name'].")] string[] keys,
            [Description("Columns to compare and copy (default: all writable ones).")] string[] fields = null,
            [Description("Optional FetchXML <filter> that limits the source records, e.g. <filter><condition attribute='statecode' operator='eq' value='0'/></filter>.")] string filter = null,
            [Description("Create records that the target does not have (default true).")] bool createMissing = true,
            [Description("Write the changes to the target (default false: preview).")] bool apply = false,
            [Description("The planFingerprint of the preview; required with apply.")] string planFingerprint = null) => Run(() =>
        {
            var entity = entityLogicalName?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(entity)) throw new ArgumentException("entityLogicalName is required.");
            if (Refused.Contains(entity)) throw new ArgumentException($"'{entity}' is not configuration data. Customizations go with a solution (plan_deployment); users and security belong to each environment.");
            keys = Names(keys);
            if (keys.Length == 0) throw new ArgumentException("keys is required: the columns that identify a record in both environments.");
            if (apply && string.IsNullOrWhiteSpace(planFingerprint)) throw new ArgumentException("apply needs the planFingerprint of a preview. Call without apply first and show the result to the user.");
            var condition = ParseFilter(filter);
            var source = ProfileConnections.Shared(Conn, sourceProfile);
            var target = ProfileConnections.Shared(Conn, targetProfile);
            if (ReferenceEquals(source, target)) throw new ArgumentException("Source and target are the same profile.");
            if (apply) target.EnsureWritable("sync_config_data");
            Connect(source);
            Connect(target);
            if (source.Client.ConnectedOrgId == target.Client.ConnectedOrgId) throw new ArgumentException("Source and target are the same organization.");

            var notes = new List<string>();
            var md = source.GetEntityMetadata(entity);
            var targetMd = target.GetEntityMetadata(entity);
            var copied = Columns(md, targetMd, keys, Names(fields), notes);
            var columns = keys.Concat(copied).Distinct().ToArray();

            var from = ReadSource(source, entity, columns, condition);
            var there = target.RetrieveAll(new QueryExpression(entity) { ColumnSet = new ColumnSet(columns) }, MaxTarget + 1);
            if (there.Count > MaxTarget) throw new InvalidOperationException($"The target has more than {MaxTarget} {entity} records. This tool is for configuration data.");
            var targetRecords = there.Select(e => ToRecord(e, columns)).ToList();
            var sourceRecords = MapLookups(target, entity, md.PrimaryIdAttribute, from, columns, keys, targetRecords);

            var rows = ConfigSync.Compare(sourceRecords, targetRecords, keys, copied);
            // A record can point at another one of the same table that is created in this run, possibly under another ID.
            var created = rows.Where(r => r.Action == "Create").ToDictionary(r => r.SourceId, r => r.TargetId);
            foreach (var r in rows.Where(r => r.Action == "Create" || r.Action == "Update"))
                foreach (var f in r.Fields.Where(f => SelfReference(r, f, entity) is EntityReference e && e.Name == Pending).ToList())
                {
                    var id = ((EntityReference)r.Source.Values[f]).Id;
                    if (createMissing && created.ContainsKey(id)) continue;
                    r.Action = "Conflict";
                    r.Reason = $"{f} points at record {id}, which is not in the target and is not created in this run.";
                }
            var changes = rows.Where(r => r.Action == "Update" || (r.Action == "Create" && createMissing)).ToList();
            // A conflict found above can take away the record that another one points at.
            for (var again = true; again;)
            {
                again = false;
                foreach (var r in changes.ToList())
                    if (r.Fields.Any(f => SelfReference(r, f, entity) is EntityReference e && e.Name == Pending && !changes.Any(c => c.Action == "Create" && c.SourceId == e.Id)))
                    {
                        r.Action = "Conflict";
                        r.Reason = "It points at a record that cannot be created in this run.";
                        changes.Remove(r);
                        again = true;
                    }
            }

            var fingerprint = ConfigSync.Fingerprint(string.Join("|", source.Client.ConnectedOrgId, target.Client.ConnectedOrgId, entity, string.Join(",", keys)), changes);
            var result = new JObject
            {
                ["Source"] = source.Settings.Label, ["Target"] = target.Settings.Label, ["Entity"] = entity,
                ["Create"] = changes.Count(r => r.Action == "Create"), ["Update"] = changes.Count(r => r.Action == "Update"), ["Same"] = rows.Count(r => r.Action == "Same"), ["Conflicts"] = rows.Count(r => r.Action == "Conflict")
            };
            if (!createMissing) result["MissingInTarget"] = rows.Count(r => r.Action == "Create");
            if (condition == null)
            {
                var matched = new HashSet<Guid>(rows.Where(r => r.Target != null).Select(r => r.TargetId));
                result["OnlyInTarget"] = targetRecords.Count(t => !matched.Contains(t.Id));
            }
            if (notes.Count > 0) result["Notes"] = new JArray(notes);
            var conflicts = new JArray(rows.Where(r => r.Action == "Conflict").Take(Listed).Select(r => new JObject { ["Key"] = r.Key, ["Reason"] = r.Reason }));
            if (conflicts.Count > 0) result["ConflictRows"] = conflicts;

            if (apply)
            {
                if (!string.Equals(fingerprint, planFingerprint.Trim(), StringComparison.Ordinal)) throw new InvalidOperationException("The source or target changed since the preview, or the options differ from it. Make a new preview and show it to the user.");
                Apply(target, entity, columns, changes, created, result);
                return result;
            }
            var all = new JArray(changes.Select(Describe));
            result["Changes"] = new JArray(all.Take(Listed));
            if (all.Count > Listed)
            {
                var path = Path.Combine(Conn.OutputDirectory, $"ConfigData_{entity}_{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.WriteAllText(path, all.ToString(), new UTF8Encoding(false));
                result["AllChanges"] = path;
            }
            result["PlanFingerprint"] = fingerprint;
            result["Preview"] = changes.Count == 0 ? "Nothing to change." : "Nothing was changed yet. Show this to the user. After they agree, call again with apply=true and this fingerprint.";
            return result;
        });

        // ---------- reading ----------

        private static string[] Columns(EntityMetadata source, EntityMetadata target, string[] keys, string[] requested, List<string> notes)
        {
            var here = source.Attributes.ToDictionary(a => a.LogicalName);
            var there = target.Attributes.ToDictionary(a => a.LogicalName);
            foreach (var name in keys.Concat(requested))
            {
                if (!here.ContainsKey(name)) throw new ArgumentException($"Column '{name}' is not in {source.LogicalName} in the source.");
                if (!there.ContainsKey(name)) throw new ArgumentException($"Column '{name}' is not in {source.LogicalName} in the target. Deploy the solution first.");
                if (DeploymentSnapshot.Secret.IsMatch(name)) throw new ArgumentException($"Column '{name}' looks like a secret, and secrets are not copied between environments.");
            }
            foreach (var name in requested)
                if (NotCopied.Contains(name) || !Writable(there[name])) throw new ArgumentException($"Column '{name}' cannot be copied.");
            if (requested.Length > 0) return requested;

            var all = here.Values.Where(a => Writable(a) && !NotCopied.Contains(a.LogicalName) && a.LogicalName != source.PrimaryIdAttribute).Select(a => a.LogicalName).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var absent = all.Where(n => !there.TryGetValue(n, out var t) || !Writable(t)).ToList();
            var secret = all.Where(n => DeploymentSnapshot.Secret.IsMatch(n)).ToList();
            if (absent.Count > 0) notes.Add("Not in the target, so not compared: " + string.Join(", ", absent));
            if (secret.Count > 0) notes.Add("Look like secrets, so not compared or copied: " + string.Join(", ", secret));
            return all.Except(absent).Except(secret).ToArray();
        }

        private static bool Writable(AttributeMetadata a) => a.AttributeOf == null && a.IsValidForCreate == true && a.IsValidForUpdate == true && a.IsValidForRead != false
            && (a is MultiSelectPicklistAttributeMetadata || (a.AttributeType != AttributeTypeCode.Virtual && a.AttributeType != AttributeTypeCode.PartyList && a.AttributeType != AttributeTypeCode.EntityName
                && a.AttributeType != AttributeTypeCode.ManagedProperty && a.AttributeType != AttributeTypeCode.CalendarRules));

        private static List<Entity> ReadSource(CrmConnection source, string entity, string[] columns, XElement filter)
        {
            var fetch = new XElement("fetch", new XAttribute("count", MaxSource), new XElement("entity", new XAttribute("name", entity), columns.Select(c => new XElement("attribute", new XAttribute("name", c))), filter));
            var page = source.RetrieveMultiple(new FetchExpression(fetch.ToString(SaveOptions.DisableFormatting)));
            if (page.MoreRecords) throw new InvalidOperationException($"The source has more than {MaxSource} matching {entity} records. Narrow it with filter; this tool is for configuration data.");
            return page.Entities.ToList();
        }

        private static ConfigSync.Record ToRecord(Entity e, string[] columns) =>
            new ConfigSync.Record { Id = e.Id, Values = columns.Where(e.Contains).ToDictionary(c => c, c => e[c]) };

        /// <summary>Marks a lookup to a record of the same table that the target does not have yet; it then holds the source's ID.</summary>
        private const string Pending = "\u0001pending";

        private static EntityReference SelfReference(ConfigSync.Row r, string field, string entity) =>
            ConfigSync.Get(r.Source, field) is EntityReference e && e.LogicalName == entity ? e : null;

        /// <summary>The source records with lookups pointing at the target's records: the same GUID there, otherwise the one record with the same name.</summary>
        private static List<ConfigSync.Record> MapLookups(CrmConnection target, string entity, string primaryId, List<Entity> source, string[] columns, string[] keys, List<ConfigSync.Record> targetRecords)
        {
            var records = source.Select(e => ToRecord(e, columns)).ToList();
            // Records of this table are paired by their key, unless the key itself is such a lookup.
            var self = new Dictionary<Guid, Guid>();
            if (!records.Any(r => keys.Any(k => ConfigSync.Get(r, k) is EntityReference)))
                foreach (var r in ConfigSync.Compare(records, targetRecords, keys, new string[0]).Where(r => r.Target != null)) self[r.SourceId] = r.TargetId;
            var inSource = new HashSet<Guid>(records.Select(r => r.Id));
            var targetIds = new HashSet<Guid>(targetRecords.Select(r => r.Id));

            var references = records.SelectMany(r => r.Values.Values.OfType<EntityReference>()).ToList();
            var found = new Dictionary<(string, Guid), Guid>();
            var reasons = new Dictionary<(string, Guid), string>();
            foreach (var table in references.Where(r => r.LogicalName != entity).GroupBy(r => r.LogicalName))
            {
                var md = target.TryGetEntityMetadata(table.Key);
                var wanted = table.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First().Name);
                if (md == null) { foreach (var id in wanted.Keys) reasons[(table.Key, id)] = $"table {table.Key} is not in the target"; continue; }
                foreach (var id in Query(target, table.Key, md.PrimaryIdAttribute, wanted.Keys.Cast<object>(), md.PrimaryIdAttribute).Select(e => e.Id)) found[(table.Key, id)] = id;
                var byName = wanted.Where(w => !found.ContainsKey((table.Key, w.Key))).ToList();
                var names = byName.Select(w => w.Value).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var hits = md.PrimaryNameAttribute == null || names.Count == 0 ? new List<Entity>() : Query(target, table.Key, md.PrimaryNameAttribute, names, md.PrimaryNameAttribute);
                foreach (var w in byName)
                {
                    var same = hits.Where(h => string.Equals(h.GetAttributeValue<string>(md.PrimaryNameAttribute), w.Value, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (same.Count == 1) found[(table.Key, w.Key)] = same[0].Id;
                    else reasons[(table.Key, w.Key)] = $"{table.Key} '{w.Value ?? w.Key.ToString()}' " + (same.Count == 0 ? "is not in the target" : $"exists {same.Count} times in the target");
                }
            }

            foreach (var r in records)
                foreach (var column in r.Values.Keys.ToList())
                {
                    if (!(r.Values[column] is EntityReference e)) continue;
                    if (e.LogicalName == entity)
                    {
                        if (self.TryGetValue(e.Id, out var id)) r.Values[column] = new EntityReference(entity, id);
                        else if (inSource.Contains(e.Id)) r.Values[column] = new EntityReference(entity, e.Id) { Name = Pending };
                        else if (targetIds.Contains(e.Id)) r.Values[column] = new EntityReference(entity, e.Id);
                        else r.Problems.Add($"{column}: the {entity} record '{e.Name}' is not in the target, and not among the source records that were read.");
                    }
                    else if (found.TryGetValue((e.LogicalName, e.Id), out var other)) r.Values[column] = new EntityReference(e.LogicalName, other);
                    else r.Problems.Add($"{column}: {reasons[(e.LogicalName, e.Id)]}.");
                }
            return records;
        }

        private static List<Entity> Query(CrmConnection c, string entity, string column, IEnumerable<object> values, string returned)
        {
            var rows = new List<Entity>();
            foreach (var chunk in values.Select((v, i) => (v, i)).GroupBy(x => x.i / 200, x => x.v))
            {
                var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(returned) };
                q.Criteria.AddCondition(column, ConditionOperator.In, chunk.ToArray());
                rows.AddRange(c.RetrieveAll(q));
            }
            return rows;
        }

        // ---------- writing ----------

        private void Apply(CrmConnection target, string entity, string[] columns, List<ConfigSync.Row> changes, Dictionary<Guid, Guid> created, JObject result)
        {
            if (changes.Count == 0) { result["Applied"] = 0; return; }
            var updates = changes.Where(r => r.Action == "Update").Select(r => r.TargetId).ToList();
            var backup = target.Backups?.BeforeBulkUpdate("SyncConfigData", entity, updates, columns, target);

            // Records first, then the lookups between new records, so their order does not matter.
            var first = new List<(ConfigSync.Row Row, OrganizationRequest Request)>();
            var second = new List<(ConfigSync.Row Row, OrganizationRequest Request)>();
            foreach (var r in changes)
            {
                var e = new Entity(entity, r.TargetId);
                var later = new Entity(entity, r.TargetId);
                foreach (var f in r.Fields)
                {
                    var value = ConfigSync.Get(r.Source, f);
                    if (value is EntityReference p && p.Name == Pending) later[f] = new EntityReference(entity, created[p.Id]);
                    else e[f] = value;
                }
                if (r.Action == "Create") first.Add((r, new CreateRequest { Target = e }));
                else if (e.Attributes.Count > 0) first.Add((r, new UpdateRequest { Target = e }));
                if (later.Attributes.Count > 0) second.Add((r, new UpdateRequest { Target = later }));
            }
            var failed = new Dictionary<ConfigSync.Row, string>();
            Send(target, first, failed);
            Send(target, second.Where(s => !failed.ContainsKey(s.Row)).ToList(), failed);

            result["Applied"] = changes.Count - failed.Count;
            result["Failed"] = failed.Count;
            if (failed.Count > 0) result["Failures"] = new JArray(failed.Take(Listed).Select(f => new JObject { ["Key"] = f.Key.Key, ["Action"] = f.Key.Action, ["Error"] = f.Value }));
            result["BackupId"] = backup;
            var createdCount = changes.Count(r => r.Action == "Create" && !failed.ContainsKey(r));
            if (createdCount > 0) result["Undo"] = "restore_backup puts updated records back. Created records are not removed by it.";
            target.Activity?.Write(target.Settings.ProfileName, "SyncConfigData", $"{changes.Count - failed.Count} {entity} records", failed.Count == 0, failed.Count == 0 ? null : failed.Count + " failed", backup);
        }

        /// <summary>Batches, so the backup made above is not repeated for each record. A record that fails does not stop the others.</summary>
        private static void Send(CrmConnection target, List<(ConfigSync.Row Row, OrganizationRequest Request)> items, Dictionary<ConfigSync.Row, string> failed)
        {
            for (var start = 0; start < items.Count; start += Batch)
            {
                var part = items.Skip(start).Take(Batch).ToList();
                var request = new ExecuteMultipleRequest { Settings = new ExecuteMultipleSettings { ContinueOnError = true, ReturnResponses = false }, Requests = new OrganizationRequestCollection() };
                request.Requests.AddRange(part.Select(p => p.Request));
                try
                {
                    foreach (var r in target.Execute<ExecuteMultipleResponse>(request).Responses.Where(r => r.Fault != null)) failed[part[r.RequestIndex].Row] = target.Scrub(r.Fault.Message);
                }
                catch (Exception ex)
                {
                    // Say what happened to every record: this batch may be partly written, and the rest was not sent.
                    var message = target.Scrub(target.Wrap(ex).Message);
                    foreach (var p in part) failed[p.Row] = "Unknown, the batch got no answer: " + message;
                    foreach (var p in items.Skip(start + Batch)) failed[p.Row] = "Not sent, because an earlier batch failed.";
                    return;
                }
            }
        }

        // ---------- helpers ----------

        private static JObject Describe(ConfigSync.Row r)
        {
            string Show(object v)
            {
                var text = v is EntityReference e && e.Name == Pending ? "(record created in this run)" : ConfigSync.Text(v);
                return text != null && text.Length > 200 ? text.Substring(0, 200) + "…" : text;
            }
            var fields = new JObject();
            foreach (var f in r.Fields)
                fields[f] = r.Action == "Create" ? (JToken)Show(ConfigSync.Get(r.Source, f)) : new JObject { ["From"] = Show(ConfigSync.Get(r.Target, f)), ["To"] = Show(ConfigSync.Get(r.Source, f)) };
            return new JObject { ["Action"] = r.Action, ["Key"] = r.Key, ["Fields"] = fields };
        }

        private static string[] Names(string[] names) => (names ?? new string[0]).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim().ToLowerInvariant()).Distinct().ToArray();

        private static XElement ParseFilter(string filter)
        {
            if (string.IsNullOrWhiteSpace(filter)) return null;
            XElement x;
            try { x = XElement.Parse(filter); }
            catch (System.Xml.XmlException ex) { throw new ArgumentException("filter is not valid XML: " + ex.Message); }
            return x.Name.LocalName == "filter" ? x : throw new ArgumentException("filter must be a FetchXML <filter> element.");
        }

        private static void Connect(CrmConnection c)
        {
            try { _ = c.Client; }
            catch (Exception ex) { throw new InvalidOperationException($"{c.Settings.Label}: {c.Scrub(c.Wrap(ex).Message)}", ex); }
        }
    }
}
