using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Data;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Port of the toolkit's Advanced Reporting: FetchXML with safe paging and file export.</summary>
    [McpServerToolType]
    public sealed class ReportingTools : CrmToolBase
    {
        public ReportingTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "run_report", ReadOnly = true)]
        [Description("Run a FetchXML query with safe paging (paging cookies; stops on repeated cookies or pages) and export every row to CSV, XLSX or " +
                     "JSON. Columns include formatted values (option labels, lookup names, currency) next to raw values, and link-entity aliases. " +
                     "Aggregate queries run as a single page. Returns the file path, row count and a short preview.")]
        public string RunReport(
            [Description("FetchXML query. A 'top' or 'count'/'page' attribute is managed by the tool (top is honoured as the row limit).")] string fetchXml,
            [Description("Export format: csv (default), xlsx or json.")] string format = "csv",
            [Description("Maximum rows (default 50,000; hard limit 500,000).")] int maxRecords = 50_000,
            [Description("Page size (default 5000).")] int pageSize = 5000,
            [Description("Include formatted-value columns (default true).")] bool formattedValues = true,
            [Description("Output path (defaults to the server output directory).")] string outputPath = null,
            [Description("Preview rows in the result (default 10, max 50).")] int previewRows = 10) => Run(() =>
        {
            if (string.IsNullOrWhiteSpace(fetchXml)) throw new ArgumentException("Pass a FetchXML query.");
            format = (format ?? "csv").Trim().ToLowerInvariant();
            if (format != "csv" && format != "xlsx" && format != "json") throw new ArgumentException("format must be csv, xlsx or json.");
            maxRecords = Math.Max(1, Math.Min(maxRecords, 500_000));
            pageSize = Math.Max(1, Math.Min(pageSize, 5000));

            XDocument doc;
            try { doc = XDocument.Parse(fetchXml); } catch (Exception ex) { throw new ArgumentException("Invalid FetchXML: " + ex.Message); }
            var fetch = doc.Root;
            if (fetch == null || fetch.Name.LocalName != "fetch") throw new ArgumentException("The root element must be <fetch>.");
            var entity = fetch.Element("entity")?.Attribute("name")?.Value ?? throw new ArgumentException("FetchXML needs an <entity name=...>.");
            var aggregate = string.Equals((string)fetch.Attribute("aggregate"), "true", StringComparison.OrdinalIgnoreCase);
            if (int.TryParse((string)fetch.Attribute("top"), out var top) && top > 0) maxRecords = Math.Min(maxRecords, top);
            fetch.Attribute("top")?.Remove();
            fetch.Attribute("paging-cookie")?.Remove();
            fetch.Attribute("page")?.Remove();
            fetch.Attribute("count")?.Remove();

            var rows = new List<Entity>();
            var cookies = new HashSet<string>(StringComparer.Ordinal);
            var firstIds = new HashSet<string>(StringComparer.Ordinal);
            string stopReason = null;
            var page = 1;
            string cookie = null;
            while (true)
            {
                if (!aggregate)
                {
                    fetch.SetAttributeValue("page", page);
                    fetch.SetAttributeValue("count", Math.Min(pageSize, maxRecords - rows.Count));
                    if (cookie != null) fetch.SetAttributeValue("paging-cookie", cookie);
                }
                var result = Conn.RetrieveMultiple(new FetchExpression(doc.ToString(SaveOptions.DisableFormatting)));
                var signature = result.Entities.Count == 0 ? string.Empty : result.Entities[0].Id + "|" + result.Entities[result.Entities.Count - 1].Id + "|" + result.Entities.Count;
                if (!aggregate && page > 1 && signature.Length > 0 && result.Entities[0].Id != Guid.Empty && !firstIds.Add(signature)) { stopReason = "Repeated page detected; stopped to avoid duplicates."; break; }
                if (page == 1) firstIds.Add(signature);
                rows.AddRange(result.Entities.Take(maxRecords - rows.Count));
                if (aggregate || !result.MoreRecords || result.Entities.Count == 0) break;
                if (rows.Count >= maxRecords) { stopReason = $"Row limit ({maxRecords}) reached; more rows exist."; break; }
                if (!string.IsNullOrEmpty(result.PagingCookie))
                {
                    if (!cookies.Add(result.PagingCookie)) { stopReason = "Repeated paging cookie; stopped to avoid an endless loop."; break; }
                    cookie = result.PagingCookie;
                }
                else cookie = null;
                page++;
                if (page > 10_000) { stopReason = "Page limit reached."; break; }
            }

            // Columns: in order of first appearance; formatted value columns follow their raw column.
            var columns = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void AddCol(string c) { if (seen.Add(c)) columns.Add(c); }
            foreach (var r in rows)
                foreach (var a in r.Attributes)
                {
                    AddCol(a.Key);
                    if (formattedValues && r.FormattedValues.Contains(a.Key) && Raw(a.Value)?.ToString() != r.FormattedValues[a.Key]) AddCol(a.Key + "@formatted");
                    if (Unwrap(a.Value) is EntityReference) AddCol(a.Key + "@logicalname");
                }

            object Cell(Entity r, string col)
            {
                if (col.EndsWith("@formatted", StringComparison.Ordinal)) { var k = col.Substring(0, col.Length - 10); return r.FormattedValues.Contains(k) ? r.FormattedValues[k] : null; }
                if (col.EndsWith("@logicalname", StringComparison.Ordinal)) { var k = col.Substring(0, col.Length - 12); return r.Contains(k) ? (Unwrap(r[k]) as EntityReference)?.LogicalName : null; }
                return r.Contains(col) ? Raw(r[col]) : null;
            }

            var name = $"Report_{entity}_{DateTime.Now:yyyyMMdd-HHmmss}.{format}";
            var path = string.IsNullOrWhiteSpace(outputPath) ? Path.Combine(Conn.OutputDirectory, name) : Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputPath));
            if (Directory.Exists(path)) path = Path.Combine(path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));

            if (format == "csv")
            {
                var sb = new StringBuilder();
                sb.Append(string.Join(",", columns.Select(Csv))).Append("\r\n");
                foreach (var r in rows) sb.Append(string.Join(",", columns.Select(c => Csv(Text(Cell(r, c)))))).Append("\r\n");
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true)); // BOM so Excel reads Arabic text correctly
            }
            else if (format == "xlsx")
            {
                if (rows.Count > 1_000_000) throw new ArgumentException("Too many rows for one worksheet; use csv.");
                XlsxWriter.Write(path, new List<XlsxWriter.Sheet>
                {
                    new XlsxWriter.Sheet { Name = entity.Length > 31 ? entity.Substring(0, 31) : entity, Columns = columns, Rows = rows.Select(r => columns.Select(c => Cell(r, c)).ToArray()).ToList() }
                });
            }
            else
            {
                var arr = new JArray(rows.Select(r => new JObject(columns.Where(c => Cell(r, c) != null).Select(c => new JProperty(c, JToken.FromObject(Cell(r, c)))))));
                File.WriteAllText(path, arr.ToString(Formatting.Indented), new UTF8Encoding(false));
            }

            previewRows = Math.Max(0, Math.Min(previewRows, 50));
            return new JObject
            {
                ["File"] = path,
                ["Entity"] = entity,
                ["Rows"] = rows.Count,
                ["Pages"] = aggregate ? 1 : page,
                ["Columns"] = new JArray(columns),
                ["Stopped"] = stopReason,
                ["Preview"] = new JArray(rows.Take(previewRows).Select(r => new JObject(columns.Where(c => Cell(r, c) != null).Select(c => new JProperty(c, Text(Cell(r, c)))))))
            };
        });

        private static object Unwrap(object v) => v is AliasedValue a ? a.Value : v;

        private static object Raw(object v)
        {
            switch (Unwrap(v))
            {
                case null: return null;
                case OptionSetValue o: return o.Value;
                case OptionSetValueCollection c: return string.Join(";", c.Select(x => x.Value));
                case EntityReference r: return r.Id.ToString();
                case Money m: return m.Value;
                case Guid g: return g.ToString();
                case DateTime d: return d.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                case EntityCollection ec: return string.Join(";", ec.Entities.Select(e => e.GetAttributeValue<EntityReference>("partyid")?.Name ?? e.Id.ToString()));
                case BooleanManagedProperty b: return b.Value;
                case byte[] bytes: return $"[{bytes.Length} bytes]";
                default: return Unwrap(v);
            }
        }

        private static string Text(object v) => v == null ? string.Empty : v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v.ToString();

        private static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if ((s[0] == '=' || s[0] == '+' || s[0] == '-' || s[0] == '@') && !decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out _)) s = "'" + s; // spreadsheet formula injection guard
            return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }
}
