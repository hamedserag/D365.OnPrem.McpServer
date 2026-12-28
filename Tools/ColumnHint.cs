using System;
using System.Linq;
using System.Text.RegularExpressions;
using D365.OnPrem.McpServer.Crm;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Turns CRM's "entity doesn't contain attribute" fault into one short line with the closest real column names,
    /// so the model can fix the call at once instead of reading entity metadata or guessing again.
    /// </summary>
    public static class ColumnHint
    {
        private static readonly Regex Missing = new Regex(
            @"'(?<entity>[a-z0-9_]+)' entity doesn't contain attribute with Name = '(?<column>[A-Za-z0-9_]+)'",
            RegexOptions.CultureInvariant);

        /// <summary>A replacement message, or null when the message is not a missing-column fault.</summary>
        public static string Explain(CrmConnection conn, string message)
        {
            if (string.IsNullOrEmpty(message)) return null;
            var m = Missing.Match(message);
            if (!m.Success) return null;
            var entity = m.Groups["entity"].Value;
            var column = m.Groups["column"].Value.ToLowerInvariant();
            var text = $"Entity '{entity}' has no column '{column}'.";

            var meta = conn?.TryGetEntityMetadata(entity);
            if (meta?.Attributes == null) return text + " Use get_entity to list its columns.";

            var close = Suggest(meta.Attributes.Where(a => a.AttributeOf == null && !string.IsNullOrEmpty(a.LogicalName)).Select(a => a.LogicalName), column);
            return close.Length == 0
                ? text + " No similar column exists; use get_entity to list its columns."
                : text + " Closest columns: " + string.Join(", ", close) + ".";
        }

        /// <summary>Up to six real column names closest to the wanted one, best first.</summary>
        public static string[] Suggest(System.Collections.Generic.IEnumerable<string> columns, string wanted)
        {
            var column = (wanted ?? string.Empty).Trim().ToLowerInvariant();
            var names = columns.Distinct().ToList();
            var stem = Stem(column);
            var close = names
                .Select(n => new { n, score = Score(column, stem, n) })
                .Where(x => x.score < 100)
                .OrderBy(x => x.score).ThenBy(x => x.n, StringComparer.Ordinal)
                .Take(6).Select(x => x.n).ToArray();
            return close;
        }

        // The column name without the publisher prefix and a trailing "id", which is how most wrong guesses differ.
        private static string Stem(string name)
        {
            var s = name.Contains("_") ? name.Substring(name.IndexOf('_') + 1) : name;
            return s.EndsWith("id", StringComparison.Ordinal) && s.Length > 3 ? s.Substring(0, s.Length - 2) : s;
        }

        private static int Score(string wanted, string stem, string candidate)
        {
            if (candidate == wanted) return 0;
            var cStem = Stem(candidate);
            if (cStem == stem) return 1;
            if (stem.Length >= 3 && (candidate.Contains(stem) || stem.Contains(cStem) && cStem.Length >= 3)) return 2 + Math.Abs(candidate.Length - wanted.Length) / 4;
            var d = Distance(stem, cStem);
            return d <= Math.Max(2, stem.Length / 3) ? 10 + d : 100;
        }

        private static int Distance(string a, string b)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) prev[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (var j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                var t = prev; prev = cur; cur = t;
            }
            return prev[b.Length];
        }
    }
}
