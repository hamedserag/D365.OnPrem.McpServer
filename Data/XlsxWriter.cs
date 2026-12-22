using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;

namespace D365.OnPrem.McpServer.Data
{
    /// <summary>Minimal .xlsx writer: one or more sheets of text/number/bool cells, bold header, frozen first row, auto filter.</summary>
    public static class XlsxWriter
    {
        public sealed class Sheet
        {
            public string Name { get; set; }
            public IList<string> Columns { get; set; } = new List<string>();
            public IList<object[]> Rows { get; set; } = new List<object[]>();
        }

        public static void Write(string path, IList<Sheet> sheets)
        {
            if (sheets == null || sheets.Count == 0) throw new ArgumentException("No sheets.");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var fs = File.Create(path))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var names = sheets.Select((s, i) => SafeSheetName(s.Name, i)).ToList();
                Entry(zip, "[Content_Types].xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                    "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                    "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                    "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
                    string.Concat(names.Select((n, i) => $"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>")) +
                    "</Types>");
                Entry(zip, "_rels/.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
                Entry(zip, "xl/workbook.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>" +
                    string.Concat(names.Select((n, i) => $"<sheet name=\"{X(n)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>")) + "</sheets></workbook>");
                Entry(zip, "xl/_rels/workbook.xml.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    string.Concat(names.Select((n, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>")) +
                    $"<Relationship Id=\"rId{names.Count + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>");
                Entry(zip, "xl/styles.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                    "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
                    "<fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill><fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFE8EEF8\"/></patternFill></fill></fills>" +
                    "<borders count=\"1\"><border/></borders><cellStyleXfs count=\"1\"><xf/></cellStyleXfs>" +
                    "<cellXfs count=\"2\"><xf fontId=\"0\" fillId=\"0\"/><xf fontId=\"1\" fillId=\"2\" applyFont=\"1\" applyFill=\"1\"/></cellXfs></styleSheet>");
                for (var i = 0; i < sheets.Count; i++) Entry(zip, $"xl/worksheets/sheet{i + 1}.xml", SheetXml(sheets[i]));
            }
        }

        private static string SheetXml(Sheet sheet)
        {
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
            sb.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
            if (sheet.Columns.Count > 0)
            {
                sb.Append("<cols>");
                for (var c = 0; c < sheet.Columns.Count; c++)
                {
                    var width = Math.Min(60, Math.Max(10, Math.Max(sheet.Columns[c]?.Length ?? 0, sheet.Rows.Take(200).Select(r => c < r.Length ? Convert.ToString(r[c], CultureInfo.InvariantCulture)?.Length ?? 0 : 0).DefaultIfEmpty(0).Max()) + 2));
                    sb.Append($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{width}\" customWidth=\"1\"/>");
                }
                sb.Append("</cols>");
            }
            sb.Append("<sheetData>");
            sb.Append("<row r=\"1\">");
            for (var c = 0; c < sheet.Columns.Count; c++) sb.Append(Cell(c, 1, sheet.Columns[c], 1));
            sb.Append("</row>");
            for (var r = 0; r < sheet.Rows.Count; r++)
            {
                sb.Append($"<row r=\"{r + 2}\">");
                var row = sheet.Rows[r];
                for (var c = 0; c < row.Length; c++) sb.Append(Cell(c, r + 2, row[c], 0));
                sb.Append("</row>");
            }
            sb.Append("</sheetData>");
            if (sheet.Columns.Count > 0) sb.Append($"<autoFilter ref=\"A1:{Col(sheet.Columns.Count - 1)}{Math.Max(1, sheet.Rows.Count + 1)}\"/>");
            sb.Append("</worksheet>");
            return sb.ToString();
        }

        private static string Cell(int c, int r, object v, int style)
        {
            var refName = Col(c) + r;
            var s = style > 0 ? $" s=\"{style}\"" : string.Empty;
            switch (v)
            {
                case null: return string.Empty;
                case bool b: return $"<c r=\"{refName}\"{s} t=\"b\"><v>{(b ? 1 : 0)}</v></c>";
                case int _: case long _: case decimal _: case double _: case float _:
                    return $"<c r=\"{refName}\"{s}><v>{Convert.ToString(v, CultureInfo.InvariantCulture)}</v></c>";
                case DateTime dt: return $"<c r=\"{refName}\"{s} t=\"inlineStr\"><is><t>{X(dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))}</t></is></c>";
                default:
                    var text = Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty;
                    if (text.Length > 32000) text = text.Substring(0, 32000);
                    return $"<c r=\"{refName}\"{s} t=\"inlineStr\"><is><t xml:space=\"preserve\">{X(text)}</t></is></c>";
            }
        }

        private static string Col(int index)
        {
            var name = string.Empty;
            index++;
            while (index > 0) { var m = (index - 1) % 26; name = (char)('A' + m) + name; index = (index - 1) / 26; }
            return name;
        }

        private static string SafeSheetName(string name, int i)
        {
            var n = new string((name ?? "Sheet" + (i + 1)).Where(ch => ":\\/?*[]".IndexOf(ch) < 0).ToArray()).Trim();
            if (n.Length == 0) n = "Sheet" + (i + 1);
            return n.Length > 31 ? n.Substring(0, 31) : n;
        }

        private static string X(string s)
        {
            var clean = new string((s ?? string.Empty).Where(ch => ch == '\t' || ch == '\n' || ch == '\r' || ch >= 0x20).ToArray());
            return SecurityElement.Escape(clean);
        }

        private static void Entry(ZipArchive zip, string name, string content)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false))) w.Write(content);
        }
    }
}
