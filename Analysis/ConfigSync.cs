using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.Xrm.Sdk;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>Pairs configuration records of two organizations by business key and works out what to create or update. No CRM access.</summary>
    public static class ConfigSync
    {
        public sealed class Record
        {
            public Guid Id;
            /// <summary>Column values. In a source record, lookups already point at the target's records.</summary>
            public Dictionary<string, object> Values = new Dictionary<string, object>();
            /// <summary>Why the record cannot be copied, such as a lookup that has no match in the target.</summary>
            public List<string> Problems = new List<string>();
        }

        public sealed class Row
        {
            public string Action; // Create, Update, Same, Conflict
            public string Key, Reason;
            public Guid SourceId, TargetId;
            public List<string> Fields = new List<string>();
            public Record Source, Target;
        }

        public static List<Row> Compare(IList<Record> source, IList<Record> target, string[] keys, string[] fields)
        {
            var there = target.Select(t => (Record: t, Key: KeyOf(t, keys))).Where(t => t.Key != null)
                .GroupBy(t => t.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(t => t.Record).ToList(), StringComparer.OrdinalIgnoreCase);
            var here = source.Select(KeyIn(keys)).Where(k => k != null).GroupBy(k => k, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<Guid>(target.Select(t => t.Id));
            var rows = new List<Row>();
            foreach (var s in source)
            {
                var key = KeyOf(s, keys);
                var row = new Row { Key = key ?? "(empty key) " + s.Id, SourceId = s.Id, Source = s };
                rows.Add(row);
                var matches = key != null && there.TryGetValue(key, out var found) ? found : new List<Record>();
                if (key == null) row.Reason = "A key column is empty in the source.";
                else if (here[key] > 1) row.Reason = $"{here[key]} source records have this key.";
                else if (matches.Count > 1) row.Reason = $"{matches.Count} target records have this key.";
                else if (s.Problems.Count > 0) row.Reason = string.Join(" ", s.Problems);
                if (row.Reason != null) { row.Action = "Conflict"; continue; }

                if (matches.Count == 0)
                {
                    row.Action = "Create";
                    // The same ID in both organizations keeps references by ID working. It can be taken by a record with another key.
                    row.TargetId = used.Add(s.Id) ? s.Id : Guid.NewGuid();
                    row.Fields = keys.Concat(fields).Distinct().Where(f => Text(Get(s, f)) != null).ToList();
                    continue;
                }
                row.Target = matches[0];
                row.TargetId = row.Target.Id;
                row.Fields = fields.Where(f => !keys.Contains(f) && Text(Get(s, f)) != Text(Get(row.Target, f))).ToList();
                row.Action = row.Fields.Count == 0 ? "Same" : "Update";
            }
            return rows;
        }

        /// <summary>Changes when anything that would be written, or what it would replace, changes.</summary>
        public static string Fingerprint(string scope, IEnumerable<Row> rows) => DeploymentSnapshot.Sha256(Encoding.UTF8.GetBytes(scope + "\n" + string.Join("\n",
            rows.Where(r => r.Action == "Create" || r.Action == "Update").OrderBy(r => r.SourceId).Select(r => JsonConvert.SerializeObject(new object[]
            {
                r.Action, r.SourceId, r.Action == "Update" ? r.TargetId : Guid.Empty,
                r.Fields.OrderBy(f => f, StringComparer.Ordinal).Select(f => new[] { f, Text(Get(r.Target, f)), Text(Get(r.Source, f)) }).ToArray()
            })))));

        public static object Get(Record r, string field) => r != null && r.Values.TryGetValue(field, out var v) ? v : null;

        /// <summary>A value as comparable text; null for no value. CRM stores an empty text as no value.</summary>
        public static string Text(object v)
        {
            switch (v)
            {
                case null: return null;
                case string s: return s.Length == 0 ? null : s.Replace("\r\n", "\n");
                case OptionSetValue o: return o.Value.ToString(CultureInfo.InvariantCulture);
                case OptionSetValueCollection c: return c.Count == 0 ? null : string.Join(",", c.Select(o => o.Value).OrderBy(x => x));
                case EntityReference r: return r.LogicalName + ":" + r.Id;
                case Money m: return Text(m.Value);
                case decimal d: return d.ToString("0.############################", CultureInfo.InvariantCulture);
                case double d: return d.ToString("R", CultureInfo.InvariantCulture);
                case DateTime t: return t.ToString("s", CultureInfo.InvariantCulture);
                default: return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
        }

        private static Func<Record, string> KeyIn(string[] keys) => r => KeyOf(r, keys);

        private static string KeyOf(Record r, string[] keys)
        {
            var parts = keys.Select(k => Text(Get(r, k))?.Trim()).ToArray();
            return parts.Any(string.IsNullOrEmpty) ? null : parts.Length == 1 ? parts[0] : JsonConvert.SerializeObject(parts);
        }
    }
}
