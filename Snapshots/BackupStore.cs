using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Backup
{
    /// <summary>Thrown when a profile is in "ask" backup mode and no decision was given for the next change.</summary>
    public sealed class BackupDecisionRequiredException : InvalidOperationException
    {
        public BackupDecisionRequiredException(string target, string profile)
            : base($"BACKUP_DECISION_REQUIRED: profile '{profile ?? "(environment)"}' asks before backing up. The next change modifies or deletes {target}. " +
                   "Ask the user whether to back it up first, call set_backup_decision with 'backup' or 'skip' (and this profile, if it is not the active one), then repeat the call.") { }
    }

    /// <summary>
    /// Snapshots taken before updates and deletes, with retention by age, count and total size.
    /// Layout: backups\&lt;profile&gt;\&lt;id&gt;\{meta.json, snapshot.json, snapshot.xml | solution.zip}.
    /// </summary>
    public sealed class BackupStore
    {
        private readonly object _sync = new object();
        private readonly SettingsStore _settings;
        private readonly ConcurrentQueue<string> _warnings = new ConcurrentQueue<string>();
        private readonly ConcurrentDictionary<string, (string Decision, DateTime Until)> _decisions =
            new ConcurrentDictionary<string, (string, DateTime)>(StringComparer.OrdinalIgnoreCase);
        private static readonly Lazy<Type[]> KnownTypes = new Lazy<Type[]>(LoadKnownTypes);

        public BackupStore(SettingsStore settings)
        {
            _settings = settings;
            Root = Path.Combine(settings.Directory, "backups");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        /// <summary>Serializer for the human-readable snapshot.json; set at startup.</summary>
        public Func<object, string> JsonSerializer { get; set; }

        // ---------- Ask mode ----------

        public void SetDecision(string profile, string decision)
        {
            decision = (decision ?? string.Empty).Trim().ToLowerInvariant();
            if (decision != "backup" && decision != "skip") throw new ArgumentException("Decision must be 'backup' or 'skip'.");
            _decisions[Key(profile)] = (decision, DateTime.UtcNow.AddMinutes(2));
        }

        private string TakeDecision(string profile)
        {
            if (_decisions.TryGetValue(Key(profile), out var d) && d.Until > DateTime.UtcNow) return d.Decision;
            return null;
        }

        // ---------- Before a write ----------

        /// <summary>Snapshot what <paramref name="info"/> is about to change, according to the profile's backup mode. Returns the backup id or null.</summary>
        public string BeforeWrite(WriteInfo info, CrmConnection conn)
        {
            var mode = (conn.Settings.BackupMode ?? "auto").ToLowerInvariant();
            if (mode == "off" || info == null || !info.ChangesExisting || info.Kind == SnapshotKind.None) return null;
            if (mode == "ask")
            {
                var decision = TakeDecision(conn.Settings.ProfileName);
                if (decision == null) throw new BackupDecisionRequiredException(info.Target, conn.Settings.ProfileName);
                if (decision == "skip") return null;
            }

            else if (SkipAllowed(conn)) return null;

            var b = _settings.Current.Backup;
            if (b.OnFull == "skipNew" && TotalBytes() >= (long)b.MaxTotalMB * 1024 * 1024)
            {
                if (conn.Settings.Production) throw NoBackup(info.Operation, info.Target, conn, $"backups have reached the {b.MaxTotalMB} MB limit");
                Warn($"Backup skipped for {info.Operation} {info.Target}: backups have reached the {b.MaxTotalMB} MB limit (setting: skip new backups).");
                return null;
            }

            try
            {
                var id = Snapshot(info, conn);
                Enforce();
                return id;
            }
            catch (Exception ex)
            {
                if (conn.Settings.Production) throw NoBackup(info.Operation, info.Target, conn, conn.Scrub(ex.Message));
                // Outside PROD backups are preferred, not required: report and let the change go ahead.
                Warn($"Backup failed for {info.Operation} {info.Target}, the change went ahead without one: {conn.Scrub(ex.Message)}");
                return null;
            }
        }

        /// <summary>On PROD the user can answer 'skip' to go ahead when a backup is not possible.</summary>
        private bool SkipAllowed(CrmConnection conn) => conn.Settings.Production && TakeDecision(conn.Settings.ProfileName) == "skip";

        private static InvalidOperationException NoBackup(string operation, string target, CrmConnection conn, string reason) =>
            new InvalidOperationException($"PROD_BACKUP_FAILED: {operation} of {target} was stopped and nothing changed in {conn.Settings.Label}, because it could not be backed up first: {reason}. " +
                "Tell the user. Only if they agree to go ahead without a backup, call set_backup_decision with 'skip' (and this profile, if it is not the active one) and repeat the call.");

        private const int MaxBatchSnapshots = 20;

        /// <summary>Snapshot what a batch request (ExecuteMultiple, ExecuteTransaction) changes, item by item.</summary>
        public void BeforeBatch(IList<WriteInfo> changes, CrmConnection conn)
        {
            if (changes.Count == 0 || (conn.Settings.BackupMode ?? "auto").ToLowerInvariant() == "off") return;
            if (changes.Count > MaxBatchSnapshots)
            {
                // One backup per item would push every older backup out of the retention limits.
                var target = $"{changes.Count} items";
                if (conn.Settings.Production && !SkipAllowed(conn)) throw NoBackup("a batch", target, conn, $"a batch is backed up only up to {MaxBatchSnapshots} changes; send smaller batches");
                Warn($"The batch changes {target} and was not backed up (limit {MaxBatchSnapshots}). Send smaller batches to have each change backed up.");
                return;
            }
            foreach (var change in changes) BeforeWrite(change, conn);
        }

        private string Snapshot(WriteInfo info, CrmConnection conn)
        {
            object snapshot = null;
            byte[] zip = null;
            string zipName = null;
            var restorable = false;

            switch (info.Kind)
            {
                case SnapshotKind.Record:
                {
                    var e = conn.Retrieve(info.EntityName, info.RecordId, new ColumnSet(true));
                    snapshot = e;
                    restorable = true;
                    break;
                }
                case SnapshotKind.SolutionExport:
                {
                    var sol = conn.Retrieve("solution", info.RecordId, new ColumnSet("uniquename", "ismanaged"));
                    if (sol.GetAttributeValue<bool>("ismanaged")) { Warn("Managed solutions are not backed up before deletion (export the unmanaged source instead)."); return null; }
                    zipName = sol.GetAttributeValue<string>("uniquename");
                    zip = conn.Execute<ExportSolutionResponse>(new ExportSolutionRequest { SolutionName = zipName, Managed = false }).ExportSolutionFile;
                    restorable = true;
                    break;
                }
                case SnapshotKind.ImportedSolution:
                {
                    zipName = ReadSolutionUniqueName(info.SolutionZip);
                    if (zipName == null) return null;
                    var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("ismanaged"), TopCount = 1 };
                    q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, zipName);
                    var existing = conn.RetrieveMultiple(q).Entities.FirstOrDefault();
                    if (existing == null) return null; // new here: nothing to keep
                    if (existing.GetAttributeValue<bool>("ismanaged"))
                    {
                        Warn($"No backup was made of solution {zipName}: it is managed here, and CRM cannot export an installed managed solution. Keep the package that was imported before.");
                        return null;
                    }
                    zip = conn.Execute<ExportSolutionResponse>(new ExportSolutionRequest { SolutionName = zipName, Managed = false }).ExportSolutionFile;
                    restorable = true;
                    break;
                }
                case SnapshotKind.Entity:
                {
                    var del = info.Operation.StartsWith("Delete", StringComparison.Ordinal);
                    snapshot = conn.Execute<RetrieveEntityResponse>(new RetrieveEntityRequest
                    {
                        LogicalName = info.EntityName,
                        EntityFilters = del ? EntityFilters.All : EntityFilters.Entity,
                        RetrieveAsIfPublished = true
                    }).EntityMetadata;
                    restorable = !del;
                    break;
                }
                case SnapshotKind.Attribute:
                    snapshot = conn.Execute<RetrieveAttributeResponse>(new RetrieveAttributeRequest
                    {
                        EntityLogicalName = info.EntityName, LogicalName = info.ItemName, RetrieveAsIfPublished = true
                    }).AttributeMetadata;
                    restorable = info.Operation == "UpdateAttribute" || info.Operation == "DeleteAttribute";
                    break;
                case SnapshotKind.Relationship:
                    snapshot = conn.Execute<RetrieveRelationshipResponse>(new RetrieveRelationshipRequest { Name = info.ItemName, RetrieveAsIfPublished = true }).RelationshipMetadata;
                    restorable = info.Operation == "UpdateRelationship";
                    break;
                case SnapshotKind.GlobalOptionSet:
                    snapshot = conn.Execute<RetrieveOptionSetResponse>(new RetrieveOptionSetRequest { Name = info.ItemName, RetrieveAsIfPublished = true }).OptionSetMetadata;
                    restorable = info.Operation == "UpdateOptionSet" || info.Operation == "DeleteOptionSet";
                    break;
                default:
                    return null;
            }

            var profile = SafeName(conn.Settings.ProfileName ?? "environment");
            var id = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{SafeName(info.Operation)}-{Guid.NewGuid().ToString("N").Substring(0, 6)}";
            var dir = Path.Combine(Root, profile, id);
            Directory.CreateDirectory(dir);

            if (zip != null) File.WriteAllBytes(Path.Combine(dir, "solution.zip"), zip);
            if (snapshot != null)
            {
                WriteDataContract(Path.Combine(dir, "snapshot.xml"), snapshot);
                try { File.WriteAllText(Path.Combine(dir, "snapshot.json"), JsonSerializer?.Invoke(snapshot) ?? string.Empty); }
                catch { /* the xml copy is the one restore uses */ }
            }

            var meta = new JObject
            {
                ["Id"] = id,
                ["Profile"] = conn.Settings.ProfileName ?? "(environment)",
                ["Organization"] = conn.Settings.Url,
                ["Operation"] = info.Operation,
                ["Target"] = zipName != null ? "solution " + zipName : info.Target,
                ["Kind"] = info.Kind.ToString(),
                ["EntityName"] = info.EntityName,
                ["RecordId"] = info.RecordId == Guid.Empty ? null : (JToken)info.RecordId,
                ["ItemName"] = info.ItemName,
                ["SolutionName"] = zipName,
                ["CreatedUtc"] = DateTime.UtcNow.ToString("o"),
                ["Pinned"] = false,
                ["Restorable"] = restorable
            };
            File.WriteAllText(Path.Combine(dir, "meta.json"), meta.ToString(Newtonsoft.Json.Formatting.Indented));
            return id;
        }

        /// <summary>
        /// Before a bulk update (e.g. a data import): keep the current values of <paramref name="columns"/> for the
        /// records about to change, so restore_backup can put them back. Honours the profile's backup mode.
        /// </summary>
        public string BeforeBulkUpdate(string operation, string entity, IList<Guid> ids, IList<string> columns, CrmConnection conn)
        {
            if (ids == null || ids.Count == 0) return null;
            var mode = (conn.Settings.BackupMode ?? "auto").ToLowerInvariant();
            if (mode == "off") return null;
            if (mode == "ask")
            {
                var decision = TakeDecision(conn.Settings.ProfileName);
                if (decision == null) throw new BackupDecisionRequiredException($"{ids.Count} {entity} records ({operation})", conn.Settings.ProfileName);
                if (decision == "skip") return null;
            }
            else if (SkipAllowed(conn)) return null;
            var b = _settings.Current.Backup;
            if (b.OnFull == "skipNew" && TotalBytes() >= (long)b.MaxTotalMB * 1024 * 1024)
            {
                if (conn.Settings.Production) throw NoBackup(operation, $"{ids.Count} {entity} records", conn, $"backups have reached the {b.MaxTotalMB} MB limit");
                Warn($"Backup skipped for {operation} of {ids.Count} {entity} records: backups have reached the {b.MaxTotalMB} MB limit.");
                return null;
            }
            try
            {
                var md = conn.GetEntityMetadata(entity);
                var cols = columns.Where(c => md.Attributes.Any(a => a.LogicalName == c)).Distinct().ToArray();
                var coll = new EntityCollection { EntityName = entity };
                foreach (var chunk in ids.Distinct().Select((id, i) => new { id, i }).GroupBy(x => x.i / 200, x => x.id))
                {
                    var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(cols) };
                    q.Criteria.AddCondition(md.PrimaryIdAttribute, ConditionOperator.In, chunk.Cast<object>().ToArray());
                    coll.Entities.AddRange(conn.RetrieveMultiple(q).Entities);
                }
                var profile = SafeName(conn.Settings.ProfileName ?? "environment");
                var id = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{SafeName(operation)}-{Guid.NewGuid().ToString("N").Substring(0, 6)}";
                var dir = Path.Combine(Root, profile, id);
                Directory.CreateDirectory(dir);
                WriteDataContract(Path.Combine(dir, "snapshot.xml"), coll);
                try { File.WriteAllText(Path.Combine(dir, "snapshot.json"), JsonSerializer?.Invoke(coll) ?? string.Empty); } catch { }
                var meta = new JObject
                {
                    ["Id"] = id,
                    ["Profile"] = conn.Settings.ProfileName ?? "(environment)",
                    ["Organization"] = conn.Settings.Url,
                    ["Operation"] = operation,
                    ["Target"] = $"{coll.Entities.Count} {entity} records ({string.Join(", ", cols.Take(8))}{(cols.Length > 8 ? ", ..." : string.Empty)})",
                    ["Kind"] = SnapshotKind.BulkRecords.ToString(),
                    ["Columns"] = new JArray(cols),
                    ["EntityName"] = entity,
                    ["CreatedUtc"] = DateTime.UtcNow.ToString("o"),
                    ["Pinned"] = false,
                    ["Restorable"] = true
                };
                File.WriteAllText(Path.Combine(dir, "meta.json"), meta.ToString(Newtonsoft.Json.Formatting.Indented));
                Enforce();
                return id;
            }
            catch (Exception ex) when (!(ex is BackupDecisionRequiredException))
            {
                if (conn.Settings.Production) throw NoBackup(operation, $"{ids.Count} {entity} records", conn, conn.Scrub(ex.Message));
                Warn($"Backup failed for {operation} of {ids.Count} {entity} records, the change went ahead without one: {conn.Scrub(ex.Message)}");
                return null;
            }
        }

        /// <summary>Manual backup: export an unmanaged solution now, whatever the backup mode.</summary>
        public string BackupSolution(string uniqueName, CrmConnection conn)
        {
            var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("solutionid", "ismanaged"), TopCount = 1 };
            q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, uniqueName);
            var sol = conn.RetrieveMultiple(q).Entities.FirstOrDefault() ?? throw new ArgumentException($"Solution '{uniqueName}' not found.");
            if (sol.GetAttributeValue<bool>("ismanaged")) throw new ArgumentException("Managed solutions can't be backed up this way; back up their unmanaged source.");
            var id = Snapshot(new WriteInfo { Operation = "ManualBackup", Target = "solution " + uniqueName, ChangesExisting = true, Kind = SnapshotKind.SolutionExport, RecordId = sol.Id }, conn);
            Enforce();
            return id;
        }

        // ---------- Listing, pin, delete ----------

        public IList<JObject> List(string profile = null)
        {
            var result = new List<JObject>();
            foreach (var dir in AllBackupDirs())
            {
                var meta = ReadMeta(dir);
                if (meta == null) continue;
                if (profile != null && !string.Equals((string)meta["Profile"], profile, StringComparison.OrdinalIgnoreCase)) continue;
                meta["Bytes"] = DirBytes(dir);
                result.Add(meta);
            }
            return result.OrderByDescending(m => (string)m["CreatedUtc"]).ToList();
        }

        public JObject Get(string id) => ReadMeta(FindDir(id));

        public void Pin(string id, bool pinned)
        {
            var dir = FindDir(id);
            var meta = ReadMeta(dir);
            meta["Pinned"] = pinned;
            File.WriteAllText(Path.Combine(dir, "meta.json"), meta.ToString(Newtonsoft.Json.Formatting.Indented));
            if (pinned) CheckUsageWarning();
        }

        public void Delete(string id)
        {
            var dir = FindDir(id);
            lock (_sync) Directory.Delete(dir, true);
        }

        public JObject Usage()
        {
            var b = _settings.Current.Backup;
            var total = TotalBytes();
            var limit = (long)b.MaxTotalMB * 1024 * 1024;
            var all = List();
            return new JObject
            {
                ["Count"] = all.Count,
                ["Pinned"] = all.Count(m => (bool?)m["Pinned"] == true),
                ["TotalBytes"] = total,
                ["LimitBytes"] = limit,
                ["Percent"] = limit > 0 ? Math.Round(100.0 * total / limit, 1) : 0,
                ["Settings"] = JObject.FromObject(b),
                ["Folder"] = Root
            };
        }

        /// <summary>Apply age, count and size limits. Pinned backups are never removed automatically.</summary>
        public void Enforce()
        {
            var b = _settings.Current.Backup;
            lock (_sync)
            {
                var items = AllBackupDirs()
                    .Select(d => new { Dir = d, Meta = ReadMeta(d) })
                    .Where(x => x.Meta != null)
                    .Select(x => new { x.Dir, x.Meta, Created = DateTime.Parse((string)x.Meta["CreatedUtc"]).ToUniversalTime(), Pinned = (bool?)x.Meta["Pinned"] == true, Bytes = DirBytes(x.Dir) })
                    .OrderBy(x => x.Created).ToList();

                var removed = 0;
                foreach (var x in items.Where(x => !x.Pinned && x.Created < DateTime.UtcNow.AddDays(-b.MaxAgeDays)).ToList())
                {
                    TryDelete(x.Dir); items.Remove(x); removed++;
                }
                while (items.Count > b.MaxCount && items.Any(x => !x.Pinned))
                {
                    var oldest = items.First(x => !x.Pinned);
                    TryDelete(oldest.Dir); items.Remove(oldest); removed++;
                }
                var limit = (long)b.MaxTotalMB * 1024 * 1024;
                if (b.OnFull == "deleteOldest")
                {
                    while (items.Sum(x => x.Bytes) > limit && items.Any(x => !x.Pinned))
                    {
                        var oldest = items.First(x => !x.Pinned);
                        TryDelete(oldest.Dir); items.Remove(oldest); removed++;
                    }
                }
                if (removed > 0) Warn($"Removed {removed} old backup(s) to stay within the limits ({b.MaxAgeDays} days, {b.MaxCount} backups, {b.MaxTotalMB} MB).");
                CleanEmptyProfileDirs();
            }
            CheckUsageWarning();
        }

        private void CheckUsageWarning()
        {
            var b = _settings.Current.Backup;
            var limit = (long)b.MaxTotalMB * 1024 * 1024;
            var total = TotalBytes();
            if (limit <= 0) return;
            var pct = 100.0 * total / limit;
            if (pct >= 100) Warn($"Backups use {Math.Round(total / 1048576.0)} MB, at or over the {b.MaxTotalMB} MB limit" + (b.OnFull == "skipNew" ? "; new backups will be skipped." : "; pinned backups can't be removed automatically."));
            else if (pct >= b.WarnPercent) Warn($"Backups use {Math.Round(pct)}% of the {b.MaxTotalMB} MB limit.");
        }

        // ---------- Restore ----------

        /// <summary>Put the snapshot back. The restore is itself a write, so it is backed up first like any other change.</summary>
        public JObject Restore(string id, CrmConnection conn)
        {
            var dir = FindDir(id);
            var meta = ReadMeta(dir);
            if ((bool?)meta["Restorable"] != true) throw new InvalidOperationException("This backup is kept for reference only and can't be restored automatically. Its snapshot.json shows the old definition.");
            var profile = (string)meta["Profile"];
            if (!string.Equals(profile, conn.Settings.ProfileName ?? "(environment)", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"This backup belongs to profile '{profile}', but this call is for '{conn.Settings.ProfileName ?? "(environment)"}'. Pass profile, or switch profiles first.");
            conn.EnsureWritable("restore_backup");

            var op = (string)meta["Operation"];
            var kind = (SnapshotKind)Enum.Parse(typeof(SnapshotKind), (string)meta["Kind"]);
            switch (kind)
            {
                case SnapshotKind.SolutionExport:
                case SnapshotKind.ImportedSolution:
                    conn.Execute(new ImportSolutionRequest
                    {
                        CustomizationFile = File.ReadAllBytes(Path.Combine(dir, "solution.zip")),
                        OverwriteUnmanagedCustomizations = true,
                        PublishWorkflows = true,
                        ImportJobId = Guid.NewGuid()
                    });
                    conn.InvalidateMetadata();
                    return Done(meta, "Re-imported solution " + meta["SolutionName"]);

                case SnapshotKind.Record:
                {
                    var e = (Entity)ReadDataContract(Path.Combine(dir, "snapshot.xml"), typeof(Entity));
                    var md = conn.GetEntityMetadata(e.LogicalName);
                    var isDelete = op == "Delete";
                    var restored = new Entity(e.LogicalName, e.Id);
                    foreach (var a in e.Attributes)
                    {
                        var am = md.Attributes.FirstOrDefault(x => x.LogicalName == a.Key);
                        if (am == null || a.Key == "statecode" || a.Key == "statuscode") continue;
                        var ok = isDelete ? am.IsValidForCreate == true : am.IsValidForUpdate == true;
                        if (ok && am.AttributeOf == null) restored[a.Key] = a.Value;
                    }
                    if (isDelete) conn.Create(restored); else conn.Update(restored);
                    return Done(meta, (isDelete ? "Re-created " : "Restored ") + e.LogicalName + " " + e.Id + " (status fields are not restored)");
                }
                case SnapshotKind.Entity:
                {
                    var em = (EntityMetadata)ReadDataContract(Path.Combine(dir, "snapshot.xml"), typeof(EntityMetadata));
                    conn.Execute(new UpdateEntityRequest { Entity = em, MergeLabels = false });
                    Publish(conn, $"<entities><entity>{em.LogicalName}</entity></entities>");
                    conn.InvalidateMetadata(em.LogicalName);
                    return Done(meta, "Restored entity settings of " + em.LogicalName);
                }
                case SnapshotKind.Attribute:
                {
                    var am = (AttributeMetadata)ReadDataContract(Path.Combine(dir, "snapshot.xml"), typeof(AttributeMetadata));
                    var entity = (string)meta["EntityName"];
                    if (op == "DeleteAttribute")
                    {
                        am.MetadataId = null;
                        conn.Execute(new CreateAttributeRequest { EntityName = entity, Attribute = am });
                    }
                    else conn.Execute(new UpdateAttributeRequest { EntityName = entity, Attribute = am, MergeLabels = false });
                    Publish(conn, $"<entities><entity>{entity}</entity></entities>");
                    conn.InvalidateMetadata(entity);
                    return Done(meta, (op == "DeleteAttribute" ? "Re-created column " : "Restored column ") + entity + "." + am.LogicalName + (op == "DeleteAttribute" ? " (its data was not restored)" : string.Empty));
                }
                case SnapshotKind.Relationship:
                {
                    var rm = (RelationshipMetadataBase)ReadDataContract(Path.Combine(dir, "snapshot.xml"), typeof(RelationshipMetadataBase));
                    conn.Execute(new UpdateRelationshipRequest { Relationship = rm, MergeLabels = false });
                    conn.InvalidateMetadata();
                    return Done(meta, "Restored relationship " + rm.SchemaName);
                }
                case SnapshotKind.GlobalOptionSet:
                {
                    var om = (OptionSetMetadataBase)ReadDataContract(Path.Combine(dir, "snapshot.xml"), typeof(OptionSetMetadataBase));
                    if (op == "DeleteOptionSet") { om.MetadataId = null; conn.Execute(new CreateOptionSetRequest { OptionSet = om }); }
                    else conn.Execute(new UpdateOptionSetRequest { OptionSet = om, MergeLabels = false });
                    Publish(conn, $"<optionsets><optionset>{om.Name}</optionset></optionsets>");
                    return Done(meta, (op == "DeleteOptionSet" ? "Re-created" : "Restored") + " option set " + om.Name);
                }
                case SnapshotKind.BulkRecords:
                {
                    var coll = (EntityCollection)ReadDataContract(Path.Combine(dir, "snapshot.xml"), typeof(EntityCollection));
                    var entityName = (string)meta["EntityName"];
                    var md = conn.GetEntityMetadata(entityName);
                    int ok = 0, failed = 0;
                    foreach (var e in coll.Entities)
                    {
                        var u = new Entity(e.LogicalName, e.Id);
                        foreach (var a in e.Attributes)
                        {
                            var am = md.Attributes.FirstOrDefault(x => x.LogicalName == a.Key);
                            if (am != null && am.IsValidForUpdate == true && am.AttributeOf == null && a.Key != md.PrimaryIdAttribute && a.Key != "statecode" && a.Key != "statuscode")
                                u[a.Key] = a.Value;
                        }
                        // Columns that were empty before the change are absent from the snapshot; clear them again.
                        foreach (var c in (meta["Columns"] as JArray)?.Select(t => (string)t) ?? Enumerable.Empty<string>())
                            if (!u.Contains(c) && md.Attributes.Any(x => x.LogicalName == c && x.IsValidForUpdate == true)) u[c] = null;
                        try { conn.Update(u); ok++; } catch { failed++; }
                    }
                    return Done(meta, $"Restored {ok} {entityName} records" + (failed > 0 ? $", {failed} failed (deleted or locked)" : string.Empty) + " (status fields are not restored)");
                }
                default:
                    throw new InvalidOperationException("Unknown backup kind.");
            }
        }

        private static void Publish(CrmConnection conn, string inner) =>
            conn.Execute(new PublishXmlRequest { ParameterXml = $"<importexportxml>{inner}</importexportxml>" });

        private static JObject Done(JObject meta, string message) =>
            new JObject { ["Restored"] = meta["Id"], ["Result"] = message };

        // ---------- Warnings ----------

        public void Warn(string message) => _warnings.Enqueue(message);

        public IList<string> DrainWarnings()
        {
            var list = new List<string>();
            while (_warnings.TryDequeue(out var w)) if (!list.Contains(w)) list.Add(w);
            return list;
        }

        // ---------- Helpers ----------

        private IEnumerable<string> AllBackupDirs() =>
            Directory.Exists(Root)
                ? Directory.GetDirectories(Root).SelectMany(p => Directory.GetDirectories(p)).Where(d => File.Exists(Path.Combine(d, "meta.json")))
                : Enumerable.Empty<string>();

        private string FindDir(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains(".."))
                throw new ArgumentException("Invalid backup id.");
            var dir = AllBackupDirs().FirstOrDefault(d => string.Equals(Path.GetFileName(d), id.Trim(), StringComparison.OrdinalIgnoreCase));
            return dir ?? throw new ArgumentException($"Backup '{id}' not found.");
        }

        private static JObject ReadMeta(string dir)
        {
            try { return JObject.Parse(File.ReadAllText(Path.Combine(dir, "meta.json"))); }
            catch { return null; }
        }

        private long TotalBytes() => AllBackupDirs().Sum(DirBytes);

        private static long DirBytes(string dir)
        {
            try { return new DirectoryInfo(dir).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
            catch { return 0; }
        }

        private static void TryDelete(string dir)
        {
            try { Directory.Delete(dir, true); } catch { /* in use; retried on the next cleanup */ }
        }

        private void CleanEmptyProfileDirs()
        {
            foreach (var p in Directory.GetDirectories(Root))
                if (!Directory.EnumerateFileSystemEntries(p).Any()) TryDelete(p);
        }

        private static string Key(string profile) => profile ?? "(environment)";

        private static string SafeName(string s)
        {
            var sb = new StringBuilder();
            foreach (var c in s ?? "x") sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.Length > 40 ? sb.ToString(0, 40) : sb.ToString();
        }

        private static string ReadSolutionUniqueName(byte[] zip)
        {
            if (zip == null) return null;
            try
            {
                using (var ms = new MemoryStream(zip))
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    var entry = archive.GetEntry("solution.xml");
                    if (entry == null) return null;
                    using (var s = entry.Open())
                        return XDocument.Load(s).Descendants("UniqueName").FirstOrDefault()?.Value;
                }
            }
            catch { return null; }
        }

        private static void WriteDataContract(string path, object value)
        {
            var dcs = new DataContractSerializer(value.GetType(), KnownTypes.Value);
            using (var w = XmlWriter.Create(path, new XmlWriterSettings { Indent = true }))
                dcs.WriteObject(w, value);
        }

        private static object ReadDataContract(string path, Type type)
        {
            var root = XDocument.Load(path).Root;
            // The file was written with the concrete type (e.g. StringAttributeMetadata); find it by its element name.
            var concrete = KnownTypes.Value.FirstOrDefault(t => GetContractName(t) == root.Name.LocalName && type.IsAssignableFrom(t)) ?? type;
            var dcs = new DataContractSerializer(concrete, KnownTypes.Value);
            using (var r = XmlReader.Create(path)) return dcs.ReadObject(r);
        }

        private static string GetContractName(Type t)
        {
            var dc = t.GetCustomAttribute<DataContractAttribute>();
            return string.IsNullOrEmpty(dc?.Name) ? t.Name : dc.Name;
        }

        private static Type[] LoadKnownTypes()
        {
            var types = new List<Type>();
            foreach (var asm in new[] { typeof(Entity).Assembly, typeof(WhoAmIRequest).Assembly })
            {
                Type[] all;
                try { all = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { all = ex.Types.Where(t => t != null).ToArray(); }
                types.AddRange(all.Where(t => t.IsPublic && !t.IsAbstract && !t.IsGenericTypeDefinition &&
                                              t.GetCustomAttribute<DataContractAttribute>() != null &&
                                              !typeof(OrganizationRequest).IsAssignableFrom(t) &&
                                              !typeof(OrganizationResponse).IsAssignableFrom(t)));
            }
            return types.Distinct().ToArray();
        }
    }
}
