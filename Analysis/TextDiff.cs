using System;
using System.Collections.Generic;
using System.Linq;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>A unified line diff (Myers), without file headers.</summary>
    public static class TextDiff
    {
        public sealed class Result
        {
            public int Added, Removed;
            public List<string> Lines = new List<string>();
        }

        // Above this many edits the two texts have little in common; the rest is shown as one replaced block.
        private const int MaxEdits = 3000;

        public static Result Unified(IList<string> a, IList<string> b, int context = 3)
        {
            var ops = Edits(a, b);
            var result = new Result { Added = ops.Count(o => o.Kind == '+'), Removed = ops.Count(o => o.Kind == '-') };
            for (var i = 0; i < ops.Count;)
            {
                if (ops[i].Kind == ' ') { i++; continue; }
                var start = Math.Max(0, i - context);
                var end = i;
                // One hunk runs on while the next change is within two contexts.
                for (var j = i; j < ops.Count && j <= end + 2 * context + 1; j++) if (ops[j].Kind != ' ') end = j;
                var stop = Math.Min(ops.Count, end + context + 1);
                var hunk = ops.GetRange(start, stop - start);
                result.Lines.Add($"@@ -{hunk[0].A + 1},{hunk.Count(o => o.Kind != '+')} +{hunk[0].B + 1},{hunk.Count(o => o.Kind != '-')} @@");
                result.Lines.AddRange(hunk.Select(o => o.Kind + (o.Kind == '+' ? b[o.B] : a[o.A])));
                i = stop;
            }
            return result;
        }

        /// <summary>Kept (' '), removed ('-') and added ('+') lines in order; A and B are the positions in each text at that point.</summary>
        private static List<(char Kind, int A, int B)> Edits(IList<string> a, IList<string> b)
        {
            int head = 0, tail = 0;
            while (head < a.Count && head < b.Count && a[head] == b[head]) head++;
            while (tail < a.Count - head && tail < b.Count - head && a[a.Count - 1 - tail] == b[b.Count - 1 - tail]) tail++;
            int n = a.Count - head - tail, m = b.Count - head - tail;

            var ops = Enumerable.Range(0, head).Select(i => (' ', i, i)).ToList();
            ops.AddRange(Middle(a, b, head, n, m));
            ops.AddRange(Enumerable.Range(0, tail).Select(i => (' ', head + n + i, head + m + i)));
            return ops;
        }

        private static IEnumerable<(char, int, int)> Middle(IList<string> a, IList<string> b, int head, int n, int m)
        {
            var max = Math.Min(n + m, MaxEdits);
            var v = new int[2 * max + 3];
            var trace = new List<int[]>();
            var offset = max + 1;
            for (var d = 0; d <= max; d++)
            {
                trace.Add(v.Skip(offset - d).Take(2 * d + 1).ToArray());
                for (var k = -d; k <= d; k += 2)
                {
                    var x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
                    var y = x - k;
                    while (x < n && y < m && a[head + x] == b[head + y]) { x++; y++; }
                    v[offset + k] = x;
                    if (x >= n && y >= m) return Walk(trace, d, n, m, head);
                }
            }
            return Enumerable.Range(0, n).Select(i => ('-', head + i, head)).Concat(Enumerable.Range(0, m).Select(i => ('+', head + n, head + i)));
        }

        private static IEnumerable<(char, int, int)> Walk(List<int[]> trace, int edits, int n, int m, int head)
        {
            var ops = new List<(char, int, int)>();
            int x = n, y = m;
            for (var d = edits; d > 0; d--)
            {
                // trace[d] holds the furthest points after d-1 edits, for the diagonals -d..d.
                var v = trace[d];
                int At(int diagonal) => v[diagonal + d];
                var k = x - y;
                var down = k == -d || (k != d && At(k - 1) < At(k + 1));
                var previous = down ? k + 1 : k - 1;
                int px = At(previous), py = px - previous;
                while (x > px && y > py && x > 0 && y > 0 && (down ? y - 1 >= py + 1 : x - 1 >= px + 1)) { x--; y--; ops.Add((' ', head + x, head + y)); }
                if (down) { y--; ops.Add(('+', head + x, head + y)); }
                else { x--; ops.Add(('-', head + x, head + y)); }
            }
            while (x > 0 && y > 0) { x--; y--; ops.Add((' ', head + x, head + y)); }
            ops.Reverse();
            return ops;
        }
    }
}
