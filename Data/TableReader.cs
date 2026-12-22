using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ExcelDataReader;

namespace D365.OnPrem.McpServer.Data
{
    /// <summary>Reads a CSV or Excel (.xlsx/.xls) file into a header row and data rows.</summary>
    public static class TableReader
    {
        public sealed class Table
        {
            public List<string> Headers { get; } = new List<string>();
            /// <summary>Cell values: strings for CSV; strings, numbers, booleans or DateTime for Excel.</summary>
            public List<object[]> Rows { get; } = new List<object[]>();
        }

        public static Table Read(string path, string sheet = null, char? delimiter = null, int maxRows = int.MaxValue)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".xlsx" || ext == ".xls" || ext == ".xlsm" ? ReadExcel(path, sheet, maxRows) : ReadCsv(path, delimiter, maxRows);
        }

        private static Table ReadExcel(string path, string sheet, int maxRows)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var table = new Table();
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = ExcelReaderFactory.CreateReader(stream))
            {
                if (!string.IsNullOrWhiteSpace(sheet))
                {
                    while (!string.Equals(reader.Name, sheet.Trim(), StringComparison.OrdinalIgnoreCase))
                        if (!reader.NextResult()) throw new ArgumentException($"Sheet '{sheet}' not found.");
                }
                var first = true;
                while (reader.Read())
                {
                    var values = new object[reader.FieldCount];
                    for (var i = 0; i < reader.FieldCount; i++) values[i] = reader.GetValue(i);
                    if (first)
                    {
                        table.Headers.AddRange(values.Select(v => Convert.ToString(v)?.Trim() ?? string.Empty));
                        first = false;
                        continue;
                    }
                    if (values.All(v => v == null || string.IsNullOrWhiteSpace(Convert.ToString(v)))) continue;
                    table.Rows.Add(values);
                    if (table.Rows.Count >= maxRows) break;
                }
            }
            return table;
        }

        private static Table ReadCsv(string path, char? delimiter, int maxRows)
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            var firstLine = text.Split('\n').FirstOrDefault() ?? string.Empty;
            var d = delimiter ?? new[] { ',', ';', '\t', '|' }.OrderByDescending(c => firstLine.Count(x => x == c)).First();
            var table = new Table();
            var rows = ParseCsv(text, d);
            if (rows.Count == 0) return table;
            table.Headers.AddRange(rows[0].Select(h => h.Trim().TrimStart('\uFEFF')));
            foreach (var r in rows.Skip(1))
            {
                if (r.All(string.IsNullOrWhiteSpace)) continue;
                table.Rows.Add(r.Cast<object>().ToArray());
                if (table.Rows.Count >= maxRows) break;
            }
            return table;
        }

        private static List<List<string>> ParseCsv(string text, char d)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var field = new StringBuilder();
            var inQuotes = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else field.Append(c);
                }
                else if (c == '"' && field.Length == 0) inQuotes = true;
                else if (c == d) { row.Add(field.ToString()); field.Clear(); }
                else if (c == '\r') { }
                else if (c == '\n') { row.Add(field.ToString()); field.Clear(); rows.Add(row); row = new List<string>(); }
                else field.Append(c);
            }
            if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
            return rows;
        }
    }
}
