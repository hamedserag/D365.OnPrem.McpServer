using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Data;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    [McpServerToolType]
    public sealed class DataImportTools : CrmToolBase
    {
        public DataImportTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "import_data")]
        [Description("Import rows from a local CSV or Excel file into an entity: create, update or upsert (match on key columns), in batches. " +
                     "Columns map to attributes by logical name or display name, or by an explicit mapping. Lookups accept a GUID, the target's primary name, " +
                     "or 'entity:value'; choices accept the number or the label; yes/no accepts true/false/yes/no/1/0. " +
                     "dryRun (default true) checks everything without writing; run it first and show the user the result. " +
                     "Updated records are backed up first (per the profile's backup mode) and failed rows are written to a CSV report.")]
        public string ImportData(
            [Description("Path to the .csv, .xlsx or .xls file.")] string filePath,
            [Description("Target entity logical name.")] string entity,
            [Description("create, update or upsert.")] string mode = "create",
            [Description("Attribute logical names that identify an existing record (required for update and upsert), e.g. [\"emailaddress1\"].")] string[] keyColumns = null,
            [Description("Optional mapping {\"File column\":\"attribute\"}. Unmapped columns are matched by name; columns that match nothing are reported and ignored.")]
            JsonElement? mapping = null,
            [Description("Check only, write nothing (default true).")] bool dryRun = true,
            [Description("Records per ExecuteMultiple batch (1-1000).")] int batchSize = 200,
            [Description("Excel sheet name (default: first sheet).")] string sheet = null,
            [Description("Maximum rows to read.")] int maxRows = 20000) =>
            dryRun ? Run(() => DoImport(filePath, entity, mode, keyColumns, mapping, true, batchSize, sheet, maxRows))
                   : Write("import_data", () => DoImport(filePath, entity, mode, keyColumns, mapping, false, batchSize, sheet, maxRows));

        private JObject DoImport(string filePath, string entity, string mode, string[] keyColumns, JsonElement? mapping, bool dryRun, int batchSize, string sheet, int maxRows)
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(filePath));
            if (!File.Exists(path)) throw new FileNotFoundException("File not found.", path);
            mode = (mode ?? "create").Trim().ToLowerInvariant();
            if (mode != "create" && mode != "update" && mode != "upsert") throw new ArgumentException("mode must be create, update or upsert.");
            var keys = (keyColumns ?? new string[0]).Select(k => k.Trim().ToLowerInvariant()).Where(k => k.Length > 0).ToArray();
            if (mode != "create" && keys.Length == 0) throw new ArgumentException("update and upsert need keyColumns.");
            batchSize = Math.Max(1, Math.Min(1000, batchSize));

            var md = Conn.GetEntityMetadata(entity);
            var table = TableReader.Read(path, sheet, null, maxRows);
            if (table.Headers.Count == 0) throw new ArgumentException("The file has no header row.");

            // ---- map columns ----
            var explicitMap = JsonArg.ToObject(mapping, nameof(mapping));
            var columns = new List<(int Index, AttributeMetadata Attr)>();
            var unmapped = new List<string>();
            for (var i = 0; i < table.Headers.Count; i++)
            {
                var header = table.Headers[i];
                if (string.IsNullOrWhiteSpace(header)) continue;
                var target = (string)explicitMap?.Properties().FirstOrDefault(p => string.Equals(p.Name, header, StringComparison.OrdinalIgnoreCase))?.Value;
                AttributeMetadata attr = null;
                if (target != null)
                {
                    if (target.Length == 0) continue; // explicitly ignored
                    attr = md.Attributes.FirstOrDefault(a => string.Equals(a.LogicalName, target.Trim(), StringComparison.OrdinalIgnoreCase))
                           ?? throw new ArgumentException($"Mapping for '{header}': attribute '{target}' does not exist on {md.LogicalName}.");
                }
                else
                {
                    attr = md.Attributes.FirstOrDefault(a => string.Equals(a.LogicalName, header, StringComparison.OrdinalIgnoreCase))
                           ?? md.Attributes.FirstOrDefault(a => a.AttributeOf == null && a.DisplayName?.LocalizedLabels.Any(l => string.Equals(l.Label?.Trim(), header, StringComparison.OrdinalIgnoreCase)) == true);
                }
                if (attr == null) { unmapped.Add(header); continue; }
                if (attr.IsValidForCreate != true && attr.IsValidForUpdate != true && !keys.Contains(attr.LogicalName)) { unmapped.Add(header + " (read-only attribute)"); continue; }
                columns.Add((i, attr));
            }
            if (columns.Count == 0) throw new ArgumentException("No file column matches an attribute of " + md.LogicalName + ".");
            foreach (var k in keys)
                if (columns.All(c => c.Attr.LogicalName != k)) throw new ArgumentException($"Key column '{k}' is not in the file (or not mapped).");

            // ---- convert rows ----
            var lookupCache = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
            var issues = new List<JObject>();
            var planned = new List<(int Row, Entity Record, string Action)>();
            var skipped = 0;
            for (var r = 0; r < table.Rows.Count; r++)
            {
                var rowNo = r + 2; // header is row 1
                var e = new Entity(md.LogicalName);
                var rowOk = true;
                foreach (var (index, attr) in columns)
                {
                    var raw = index < table.Rows[r].Length ? table.Rows[r][index] : null;
                    if (raw == null || (raw is string s0 && s0.Length == 0)) continue;
                    try { e[attr.LogicalName] = ConvertValue(attr, raw, lookupCache); }
                    catch (Exception ex) { rowOk = false; Issue(issues, rowNo, attr.LogicalName, ex.Message); }
                }
                if (!rowOk) continue;

                var action = "Create";
                if (mode != "create")
                {
                    var missingKey = keys.FirstOrDefault(k => !e.Contains(k) || e[k] == null);
                    if (missingKey != null) { Issue(issues, rowNo, missingKey, "Key value is empty."); continue; }
                    var q = new QueryExpression(md.LogicalName) { ColumnSet = new ColumnSet(false), TopCount = 2 };
                    foreach (var k in keys) q.Criteria.AddCondition(k, ConditionOperator.Equal, KeyValue(e[k]));
                    var found = Conn.RetrieveMultiple(q).Entities;
                    if (found.Count > 1) { Issue(issues, rowNo, string.Join("+", keys), "More than one record matches the key."); continue; }
                    if (found.Count == 1)
                    {
                        e.Id = found[0].Id;
                        foreach (var k in keys) e.Attributes.Remove(k); // keys identify, they don't change
                        action = "Update";
                    }
                    else if (mode == "update") { skipped++; continue; }
                }
                planned.Add((rowNo, e, action));
            }

            var result = new JObject
            {
                ["File"] = path,
                ["Entity"] = md.LogicalName,
                ["Mode"] = mode,
                ["RowsRead"] = table.Rows.Count,
                ["MappedColumns"] = new JArray(columns.Select(c => $"{table.Headers[c.Index]} -> {c.Attr.LogicalName}")),
                ["IgnoredColumns"] = new JArray(unmapped),
                ["ToCreate"] = planned.Count(p => p.Action == "Create"),
                ["ToUpdate"] = planned.Count(p => p.Action == "Update"),
                ["SkippedNoMatch"] = skipped,
                ["RowsWithErrors"] = issues.Select(i => (int)i["Row"]).Distinct().Count(),
                ["Issues"] = new JArray(issues.Take(50))
            };
            if (dryRun)
            {
                result["DryRun"] = true;
                result["Next"] = "If this looks right, run again with dryRun=false.";
                return result;
            }

            // ---- back up records that will change, then write in batches ----
            var updates = planned.Where(p => p.Action == "Update").ToList();
            if (updates.Count > 0)
            {
                var changedColumns = updates.SelectMany(u => u.Record.Attributes.Keys).Distinct().ToList();
                var backupId = Conn.Backups?.BeforeBulkUpdate("ImportData", md.LogicalName, updates.Select(u => u.Record.Id).ToList(), changedColumns, Conn);
                result["BackupId"] = backupId;
            }

            var failures = new List<(int Row, string Error)>();
            int created = 0, updated = 0;
            foreach (var batch in planned.Select((p, i) => new { p, i }).GroupBy(x => x.i / batchSize, x => x.p))
            {
                var items = batch.ToList();
                var req = new ExecuteMultipleRequest
                {
                    Settings = new ExecuteMultipleSettings { ContinueOnError = true, ReturnResponses = false },
                    Requests = new OrganizationRequestCollection()
                };
                foreach (var it in items)
                    req.Requests.Add(it.Action == "Create" ? (OrganizationRequest)new CreateRequest { Target = it.Record } : new UpdateRequest { Target = it.Record });
                var resp = Conn.Execute<ExecuteMultipleResponse>(req);
                var failedIdx = new HashSet<int>();
                foreach (var r in resp.Responses.Where(x => x.Fault != null))
                {
                    failedIdx.Add(r.RequestIndex);
                    failures.Add((items[r.RequestIndex].Row, Conn.Scrub(r.Fault.Message)));
                }
                for (var i = 0; i < items.Count; i++)
                    if (!failedIdx.Contains(i)) { if (items[i].Action == "Create") created++; else updated++; }
            }
            if (updates.Count > 0) Conn.InvalidateMetadata(md.LogicalName);

            result["Created"] = created;
            result["Updated"] = updated;
            result["Failed"] = failures.Count;
            if (failures.Count > 0 || issues.Count > 0)
            {
                var report = Path.Combine(Conn.OutputDirectory, $"import-{md.LogicalName}-{DateTime.Now:yyyyMMdd-HHmmss}-failures.csv");
                var sb = new StringBuilder("Row,Column,Error\r\n");
                foreach (var i in issues) sb.Append(i["Row"]).Append(',').Append(Csv((string)i["Column"])).Append(',').Append(Csv((string)i["Error"])).Append("\r\n");
                foreach (var f in failures) sb.Append(f.Row).Append(",,").Append(Csv(f.Error)).Append("\r\n");
                File.WriteAllText(report, sb.ToString(), new UTF8Encoding(true));
                result["FailureReport"] = report;
                result["FirstFailures"] = new JArray(failures.Take(10).Select(f => new JObject { ["Row"] = f.Row, ["Error"] = f.Error }));
            }
            return result;
        }

        // ---------- value conversion ----------

        private object ConvertValue(AttributeMetadata attr, object raw, Dictionary<string, Guid?> cache)
        {
            var text = raw is DateTime dt0 ? dt0.ToString("o") : Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim();
            switch (attr.AttributeType)
            {
                case AttributeTypeCode.String:
                case AttributeTypeCode.Memo:
                    var max = (attr as StringAttributeMetadata)?.MaxLength ?? (attr as MemoAttributeMetadata)?.MaxLength;
                    if (max.HasValue && text.Length > max.Value) throw new FormatException($"Text is {text.Length} characters; the column allows {max}.");
                    return text;
                case AttributeTypeCode.Integer:
                    return (int)ToDecimal(raw, text);
                case AttributeTypeCode.BigInt:
                    return (long)ToDecimal(raw, text);
                case AttributeTypeCode.Decimal:
                    return ToDecimal(raw, text);
                case AttributeTypeCode.Double:
                    return (double)ToDecimal(raw, text);
                case AttributeTypeCode.Money:
                    return new Money(ToDecimal(raw, text));
                case AttributeTypeCode.Boolean:
                    switch (text.ToLowerInvariant())
                    {
                        case "true": case "yes": case "1": case "y": case "نعم": return true;
                        case "false": case "no": case "0": case "n": case "لا": return false;
                    }
                    var bm = (BooleanAttributeMetadata)attr;
                    if (Matches(bm.OptionSet?.TrueOption?.Label, text)) return true;
                    if (Matches(bm.OptionSet?.FalseOption?.Label, text)) return false;
                    throw new FormatException($"'{text}' is not a yes/no value.");
                case AttributeTypeCode.DateTime:
                    if (raw is DateTime d) return d;
                    if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d1)) return d1;
                    if (DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var d2)) return d2;
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var oa)) return DateTime.FromOADate(oa);
                    throw new FormatException($"'{text}' is not a date.");
                case AttributeTypeCode.Picklist:
                case AttributeTypeCode.State:
                case AttributeTypeCode.Status:
                    return new OptionSetValue(OptionValue(((EnumAttributeMetadata)attr).OptionSet, text));
                case AttributeTypeCode.Virtual when attr is MultiSelectPicklistAttributeMetadata ms:
                    return new OptionSetValueCollection(text.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(t => new OptionSetValue(OptionValue(ms.OptionSet, t.Trim()))).ToList());
                case AttributeTypeCode.Lookup:
                case AttributeTypeCode.Customer:
                case AttributeTypeCode.Owner:
                    return ResolveLookup((LookupAttributeMetadata)attr, text, cache);
                case AttributeTypeCode.Uniqueidentifier:
                    return Guid.Parse(text);
                default:
                    throw new FormatException($"Columns of type {attr.AttributeType} can't be imported.");
            }
        }

        private EntityReference ResolveLookup(LookupAttributeMetadata attr, string text, Dictionary<string, Guid?> cache)
        {
            var targets = attr.Targets ?? new string[0];
            string target = targets.FirstOrDefault();
            var value = text;
            var colon = text.IndexOf(':');
            if (colon > 0 && targets.Contains(text.Substring(0, colon).Trim().ToLowerInvariant()))
            {
                target = text.Substring(0, colon).Trim().ToLowerInvariant();
                value = text.Substring(colon + 1).Trim();
            }
            if (target == null) throw new FormatException("The lookup has no target entity.");
            if (Guid.TryParse(value, out var g)) return new EntityReference(target, g);

            foreach (var t in colon > 0 && target != targets.FirstOrDefault() ? new[] { target } : targets)
            {
                var key = t + "|" + value;
                if (!cache.TryGetValue(key, out var id))
                {
                    var tmd = Conn.GetEntityMetadata(t);
                    var q = new QueryExpression(t) { ColumnSet = new ColumnSet(false), TopCount = 2 };
                    q.Criteria.AddCondition(tmd.PrimaryNameAttribute, ConditionOperator.Equal, value);
                    var found = Conn.RetrieveMultiple(q).Entities;
                    if (found.Count > 1) throw new FormatException($"More than one {t} is named '{value}'; use its GUID.");
                    id = found.Count == 1 ? found[0].Id : (Guid?)null;
                    cache[key] = id;
                }
                if (id.HasValue) return new EntityReference(t, id.Value);
            }
            throw new FormatException($"No {string.Join(" or ", targets)} named '{value}'.");
        }

        private static int OptionValue(OptionSetMetadata set, string text)
        {
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && set.Options.Any(o => o.Value == n)) return n;
            var match = set.Options.FirstOrDefault(o => Matches(o.Label, text));
            if (match?.Value != null) return match.Value.Value;
            throw new FormatException($"'{text}' is not one of the choices ({string.Join(", ", set.Options.Take(12).Select(o => o.Value + "=" + o.Label?.UserLocalizedLabel?.Label))}).");
        }

        private static bool Matches(Label label, string text) =>
            label != null && label.LocalizedLabels.Any(l => string.Equals(l.Label?.Trim(), text, StringComparison.OrdinalIgnoreCase));

        private static decimal ToDecimal(object raw, string text)
        {
            if (raw is double dbl) return (decimal)dbl;
            if (raw is int i) return i;
            if (raw is decimal dec) return dec;
            if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var v)) return v;
            if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out v)) return v;
            throw new FormatException($"'{text}' is not a number.");
        }

        private static object KeyValue(object v)
        {
            switch (v)
            {
                case EntityReference er: return er.Id;
                case OptionSetValue os: return os.Value;
                case Money m: return m.Value;
                default: return v;
            }
        }

        private static void Issue(List<JObject> issues, int row, string column, string error) =>
            issues.Add(new JObject { ["Row"] = row, ["Column"] = column, ["Error"] = error });

        private static string Csv(string s) => "\"" + (s ?? string.Empty).Replace("\"", "\"\"") + "\"";
    }
}
