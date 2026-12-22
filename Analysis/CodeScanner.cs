using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>
    /// Port of the toolkit's shared/code-scanner.js ("what does this web resource need?"). Never executes anything:
    /// JavaScript is tokenised so names in comments are ignored; HTML is read with patterns instead of a browser DOM.
    /// </summary>
    public static class CodeScanner
    {
        public sealed class Symbols
        {
            public HashSet<string> Declared = new HashSet<string>();
            public HashSet<string> DeclaredPaths = new HashSet<string>();
            public HashSet<string> Used = new HashSet<string>();
            public HashSet<string> UsedPaths = new HashSet<string>();
            public HashSet<string> Functions = new HashSet<string>();

            public void Merge(Symbols o)
            {
                if (o == null) return;
                Declared.UnionWith(o.Declared); DeclaredPaths.UnionWith(o.DeclaredPaths); Used.UnionWith(o.Used);
                UsedPaths.UnionWith(o.UsedPaths); Functions.UnionWith(o.Functions);
            }
        }

        private sealed class Literal { public string Value; public int Start; }

        private sealed class Hit
        {
            public string Raw; public WebResourceInfo Target; public bool Tracked; public string Match; public string Via;
            public string Confidence; public string Note; public int Line;
        }

        // ---------- JavaScript tokenizer ----------

        private static (List<Literal> Strings, string Blanked) Tokenize(string source)
        {
            var strings = new List<Literal>();
            var blanked = new StringBuilder(source.Length);
            var i = 0;
            var prev = '\0';
            void Blank(int from, int to) { for (var k = from; k < to; k++) blanked.Append(source[k] == '\n' ? '\n' : ' '); }

            while (i < source.Length)
            {
                var ch = source[i];
                var next = i + 1 < source.Length ? source[i + 1] : '\0';
                if (ch == '/' && next == '/')
                {
                    var start = i;
                    while (i < source.Length && source[i] != '\n') i++;
                    Blank(start, i);
                    continue;
                }
                if (ch == '/' && next == '*')
                {
                    var start = i;
                    var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end == -1 ? source.Length : end + 2;
                    Blank(start, i);
                    continue;
                }
                if (ch == '"' || ch == '\'')
                {
                    var start = i;
                    var sb = new StringBuilder();
                    i++;
                    while (i < source.Length)
                    {
                        if (source[i] == '\\') { if (i + 1 < source.Length) sb.Append(source[i + 1]); i += 2; continue; }
                        if (source[i] == '\n') break;
                        if (source[i] == ch) { i++; break; }
                        sb.Append(source[i]); i++;
                    }
                    if (i > source.Length) i = source.Length;
                    strings.Add(new Literal { Value = sb.ToString(), Start = start });
                    Blank(start, i);
                    prev = ch;
                    continue;
                }
                if (ch == '`')
                {
                    var start = i;
                    var sb = new StringBuilder();
                    var depth = 0;
                    i++;
                    while (i < source.Length)
                    {
                        if (source[i] == '\\') { if (depth == 0 && i + 1 < source.Length) sb.Append(source[i + 1]); i += 2; continue; }
                        if (source[i] == '$' && i + 1 < source.Length && source[i + 1] == '{') { depth++; i += 2; continue; }
                        if (source[i] == '}' && depth > 0) { depth--; i++; continue; }
                        if (source[i] == '`' && depth == 0) { i++; break; }
                        if (depth == 0) sb.Append(source[i]);
                        i++;
                    }
                    if (i > source.Length) i = source.Length;
                    if (depth == 0) strings.Add(new Literal { Value = sb.ToString(), Start = start });
                    Blank(start, i);
                    prev = '`';
                    continue;
                }
                if (ch == '/' && !(char.IsLetterOrDigit(prev) || prev == '_' || prev == '$' || prev == ')' || prev == ']'))
                {
                    var start = i;
                    var closed = false;
                    var inClass = false;
                    i++;
                    while (i < source.Length)
                    {
                        var c = source[i];
                        if (c == '\\') { i += 2; continue; }
                        if (c == '\n') break;
                        if (c == '[') inClass = true;
                        else if (c == ']') inClass = false;
                        else if (c == '/' && !inClass) { i++; closed = true; break; }
                        i++;
                    }
                    if (closed)
                    {
                        while (i < source.Length && char.IsLetter(source[i])) i++;
                        Blank(start, Math.Min(i, source.Length));
                        prev = '/';
                        continue;
                    }
                    i = start;
                }
                if (!char.IsWhiteSpace(ch)) prev = ch;
                blanked.Append(ch);
                i++;
            }
            return (strings, blanked.ToString());
        }

        private static int LineAt(string s, int index)
        {
            var line = 1;
            for (var k = 0; k < index && k < s.Length; k++) if (s[k] == '\n') line++;
            return line;
        }

        private static readonly HashSet<string> BuiltinRoots = new HashSet<string>
        {
            "Xrm", "Math", "JSON", "Object", "Array", "String", "Number", "Boolean", "Date", "RegExp", "Error", "TypeError", "RangeError", "SyntaxError",
            "Promise", "Map", "Set", "WeakMap", "WeakSet", "Symbol", "Proxy", "Reflect", "Intl", "BigInt", "ArrayBuffer", "SharedArrayBuffer", "DataView",
            "Atomics", "Uint8Array", "Uint16Array", "Uint32Array", "Int8Array", "Int16Array", "Int32Array", "Float32Array", "Float64Array", "TextDecoder",
            "TextEncoder", "URL", "URLSearchParams", "FormData", "Blob", "File", "FileReader", "Image", "Audio", "Function", "Infinity", "NaN", "Node",
            "Element", "HTMLElement", "Event", "CustomEvent", "MouseEvent", "KeyboardEvent", "DOMParser", "XMLSerializer", "XMLHttpRequest", "XPathResult",
            "AbortController", "Headers", "Request", "Response", "WebSocket", "Worker", "Notification", "MutationObserver", "IntersectionObserver",
            "ResizeObserver", "CSS", "SVGElement", "Option", "Text", "Range", "Selection", "Storage", "Window", "Document", "Navigator", "Location",
            "History", "Screen", "Android", "OData", "SDK", "Sys", "Type"
        };

        private static readonly HashSet<string> PlatformRoots = new HashSet<string> { "Xrm", "Mscrm", "Process", "ClientApiWrapper" };

        private static readonly (Regex Re, string Label)[] ApiPatterns =
        {
            (new Regex(@"Xrm\s*\.\s*Navigation\s*\.\s*openWebResource\s*\("), "Xrm.Navigation.openWebResource"),
            (new Regex(@"Xrm\s*\.\s*Utility\s*\.\s*openWebResource\s*\("), "Xrm.Utility.openWebResource (deprecated)"),
            (new Regex(@"getWebResourceUrl\s*\("), "getWebResourceUrl"),
            (new Regex(@"webr(?:esource|Resource)Name\s*:"), "navigateTo webresourceName")
        };

        private static readonly (Regex Re, string Label)[] DynamicLoad =
        {
            (new Regex(@"\bimport\s*\("), "dynamic import()"),
            (new Regex(@"\brequire\s*\("), "require()"),
            (new Regex(@"\.\s*src\s*="), "script.src assignment")
        };

        private static readonly Regex LooksLikeRef = new Regex(@"\.(js|css|html?|xml|xsl|resx|png|jpe?g|gif|ico|svg)$", RegexOptions.IgnoreCase);

        private static (List<Hit> Hits, Symbols Symbols) ScanJs(string source, string from, NameIndex index)
        {
            var (strings, blanked) = Tokenize(source);
            var hits = new List<Hit>();
            Literal StringAfter(int pos, int window) => strings.FirstOrDefault(s => s.Start >= pos && s.Start < pos + window);
            void Push(string raw, int pos, string via, string confidence, string note)
            {
                if (string.IsNullOrEmpty(raw) || raw.Length > 400) return;
                var r = index.Resolve(raw, from);
                if (r == null) return;
                hits.Add(new Hit { Raw = raw, Target = r.Resource, Tracked = r.Tracked, Match = r.Match, Via = via, Confidence = confidence, Note = note, Line = LineAt(source, pos) });
            }
            foreach (var (re, label) in ApiPatterns)
                foreach (Match m in re.Matches(blanked))
                {
                    var lit = StringAfter(m.Index + m.Length, 400);
                    if (lit != null) Push(lit.Value, lit.Start, "js-api", "certain", label);
                }
            foreach (var (re, label) in DynamicLoad)
                foreach (Match m in re.Matches(blanked))
                {
                    var lit = StringAfter(m.Index + m.Length, 200);
                    if (lit != null) Push(lit.Value, lit.Start, "js-string", "probable", label);
                }
            foreach (var lit in strings)
            {
                var v = lit.Value.Trim();
                if (v.Length < 4) continue;
                var isDirective = Regex.IsMatch(v, @"\$webresource:", RegexOptions.IgnoreCase);
                if (!(isDirective || LooksLikeRef.IsMatch(v.Split('?')[0]) || Regex.IsMatch(v, "webresources/", RegexOptions.IgnoreCase))) continue;
                Push(v, lit.Start, "js-string", "certain", isDirective ? "$webresource: directive" : "string literal");
            }
            return (Dedupe(hits), CollectSymbols(blanked));
        }

        private static IEnumerable<string> PrefixesOf(string path)
        {
            var seg = path.Split('.');
            for (var i = 1; i <= seg.Length; i++) yield return string.Join(".", seg.Take(i));
        }

        public static Symbols CollectSymbols(string blanked)
        {
            var s = new Symbols();
            var rootPatterns = new[]
            {
                new Regex(@"^[ \t]*(?:var|let|const)\s+([A-Za-z_$][\w$]*)\s*=", RegexOptions.Multiline),
                new Regex(@"^[ \t]*(?:window|globalThis|self|top|parent)\s*\.\s*([A-Za-z_$][\w$]*)\s*=", RegexOptions.Multiline),
                new Regex(@"^[ \t]*([A-Za-z_$][\w$]*)\s*=\s*\1\s*\|\|", RegexOptions.Multiline),
                new Regex(@"^[ \t]*function\s+([A-Za-z_$][\w$]*)\s*\(", RegexOptions.Multiline)
            };
            foreach (var p in rootPatterns)
                foreach (Match m in p.Matches(blanked)) { s.Declared.Add(m.Groups[1].Value); s.DeclaredPaths.Add(m.Groups[1].Value); }

            foreach (Match m in new Regex(@"^[ \t]*([A-Za-z_$][\w$]*(?:\s*\.\s*[A-Za-z_$][\w$]*)+)\s*=[^=]", RegexOptions.Multiline).Matches(blanked))
            {
                var path = Regex.Replace(m.Groups[1].Value, @"\s+", string.Empty);
                s.Declared.Add(path.Split('.')[0]);
                foreach (var p in PrefixesOf(path)) s.DeclaredPaths.Add(p);
            }
            foreach (Match m in new Regex(@"\b([A-Z][A-Za-z0-9_$]*(?:\s*\.\s*[A-Za-z_$][\w$]*)+)").Matches(blanked))
            {
                var path = Regex.Replace(m.Groups[1].Value, @"\s+", string.Empty);
                var root = path.Split('.')[0];
                if (BuiltinRoots.Contains(root) || PlatformRoots.Contains(root)) continue;
                s.Used.Add(root);
                foreach (var p in PrefixesOf(path)) if (p.Contains(".")) s.UsedPaths.Add(p);
            }
            var fnPatterns = new[]
            {
                new Regex(@"\bfunction\s+([A-Za-z_$][\w$]*)\s*\("),
                new Regex(@"^[ \t]*(?:var|let|const)\s+([A-Za-z_$][\w$]*)\s*=\s*(?:async\s+)?(?:function\b|\([^)]*\)\s*=>)", RegexOptions.Multiline),
                new Regex(@"([A-Za-z_$][\w$]*(?:\s*\.\s*[A-Za-z_$][\w$]*)+)\s*=\s*(?:async\s+)?(?:function\b|\([^)]*\)\s*=>)"),
                new Regex(@"^[ \t]*([A-Za-z_$][\w$]*)\s*:\s*(?:async\s+)?(?:function\b|\([^)]*\)\s*=>)", RegexOptions.Multiline)
            };
            foreach (var p in fnPatterns)
                foreach (Match m in p.Matches(blanked)) s.Functions.Add(Regex.Replace(m.Groups[1].Value, @"\s+", string.Empty));
            return s;
        }

        // ---------- HTML / CSS / XML ----------

        private static readonly Regex Tag = new Regex(@"<(script|link|img|iframe|embed|object)\b([^>]*)>", RegexOptions.IgnoreCase);
        private static readonly Regex Attr = new Regex(@"([\w:-]+)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase);
        private static readonly Regex StyleBlock = new Regex(@"<style\b[^>]*>(.*?)</style>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex ScriptBlock = new Regex(@"<script\b([^>]*)>(.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex HtmlComment = new Regex(@"<!--.*?-->", RegexOptions.Singleline);

        private static (List<Hit> Hits, Symbols Symbols) ScanHtml(string source, string from, NameIndex index)
        {
            var hits = new List<Hit>();
            var noComments = HtmlComment.Replace(source, m => new string(' ', m.Length));
            foreach (Match tag in Tag.Matches(noComments))
            {
                var name = tag.Groups[1].Value.ToLowerInvariant();
                var attrName = name == "link" ? "href" : name == "object" ? "data" : "src";
                var via = name == "script" ? "script-src" : name == "link" ? "link-href" : name == "img" ? "img-src" : "iframe-src";
                foreach (Match a in Attr.Matches(tag.Groups[2].Value))
                {
                    if (!string.Equals(a.Groups[1].Value, attrName, StringComparison.OrdinalIgnoreCase)) continue;
                    var raw = WebUtility.HtmlDecode(a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Success ? a.Groups[3].Value : a.Groups[4].Value);
                    var r = index.Resolve(raw, from);
                    if (r != null) hits.Add(new Hit { Raw = raw, Target = r.Resource, Tracked = r.Tracked, Match = r.Match, Via = via, Confidence = "certain", Note = $"<{name} {attrName}>", Line = LineAt(source, tag.Index) });
                }
            }
            foreach (Match st in StyleBlock.Matches(noComments)) hits.AddRange(ScanCss(st.Groups[1].Value, from, index, LineAt(source, st.Index) - 1));
            Symbols symbols = null;
            foreach (Match sc in ScriptBlock.Matches(noComments))
            {
                if (Regex.IsMatch(sc.Groups[1].Value, @"\bsrc\s*=", RegexOptions.IgnoreCase)) continue;
                var (h, s) = ScanJs(sc.Groups[2].Value, from, index);
                var offset = LineAt(source, sc.Index) - 1;
                foreach (var x in h) x.Line += offset;
                hits.AddRange(h);
                if (symbols == null) symbols = s; else symbols.Merge(s);
            }
            return (Dedupe(hits), symbols);
        }

        private static readonly Regex CssUrl = new Regex(@"url\(\s*(['""]?)([^'"")]+)\1\s*\)", RegexOptions.IgnoreCase);
        private static readonly Regex CssImport = new Regex(@"@import\s+(?:url\(\s*)?(['""])([^'""]+)\1", RegexOptions.IgnoreCase);

        private static List<Hit> ScanCss(string source, string from, NameIndex index, int lineOffset = 0)
        {
            var hits = new List<Hit>();
            foreach (var (re, via) in new[] { (CssImport, "css-import"), (CssUrl, "css-url") })
                foreach (Match m in re.Matches(source))
                {
                    var raw = m.Groups[2].Value;
                    var r = index.Resolve(raw, from);
                    if (r != null) hits.Add(new Hit { Raw = raw, Target = r.Resource, Tracked = r.Tracked, Match = r.Match, Via = via, Confidence = "certain", Note = via == "css-import" ? "@import" : "url()", Line = LineAt(source, m.Index) + lineOffset });
                }
            return Dedupe(hits);
        }

        private static readonly Regex XmlRef = new Regex(@"\$webresource:\s*([^\s""'<>)]+)|([\w./-]+\.(?:js|css|html?|xml|xsl|png|jpe?g|gif|ico|svg))", RegexOptions.IgnoreCase);

        private static List<Hit> ScanXml(string source, string from, NameIndex index)
        {
            var hits = new List<Hit>();
            foreach (Match m in XmlRef.Matches(source))
            {
                var raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                var r = index.Resolve(raw, from);
                if (r != null) hits.Add(new Hit { Raw = raw, Target = r.Resource, Tracked = r.Tracked, Match = r.Match, Via = "js-string", Confidence = "certain", Note = m.Groups[1].Success ? "$webresource: directive" : "reference", Line = LineAt(source, m.Index) });
            }
            return Dedupe(hits);
        }

        /// <summary>Outgoing references of one web resource, and its symbols (JavaScript / HTML only).</summary>
        public static (List<Edge> Edges, Symbols Symbols, string Error) ScanResource(WebResourceInfo resource, string text, NameIndex index)
        {
            List<Hit> hits;
            Symbols symbols = null;
            try
            {
                switch (resource.Type)
                {
                    case 3: (hits, symbols) = ScanJs(text, resource.Name, index); break;
                    case 1: (hits, symbols) = ScanHtml(text, resource.Name, index); break;
                    case 2: hits = ScanCss(text, resource.Name, index); break;
                    case 4: case 9: case 12: hits = ScanXml(text, resource.Name, index); break;
                    default: hits = new List<Hit>(); break;
                }
            }
            catch (Exception ex)
            {
                return (new List<Edge>(), null, ex.Message);
            }
            var self = WebResourceModel.RefOf(resource);
            var edges = hits.Where(h => h.Target != null && h.Target.Id != resource.Id).Select(h => new Edge
            {
                From = self,
                To = WebResourceModel.RefOf(h.Target),
                Via = h.Via,
                Confidence = h.Match == "basename" ? "probable" : h.Confidence,
                Tracked = h.Tracked,
                Raw = h.Raw,
                At = "line " + h.Line,
                Note = h.Match == "basename" ? h.Note + " · matched by file name only" : h.Note
            }).ToList();
            return (edges, symbols, null);
        }

        /// <summary>contoso_form.js calls Contoso.Common.x(), declared only in contoso_common.js: a dependency neither file names.</summary>
        public static List<Edge> InferNamespaceEdges(Dictionary<Guid, Symbols> symbolsById, NameIndex index)
        {
            var declaredBy = new Dictionary<string, List<Guid>>();
            foreach (var kv in symbolsById)
                foreach (var path in kv.Value?.DeclaredPaths ?? new HashSet<string>())
                {
                    if (!declaredBy.TryGetValue(path, out var l)) declaredBy[path] = l = new List<Guid>();
                    l.Add(kv.Key);
                }
            var edges = new List<Edge>();
            foreach (var kv in symbolsById)
            {
                if (kv.Value == null) continue;
                var source = index.Get(kv.Key);
                if (source == null) continue;
                var linked = new HashSet<Guid>();
                foreach (var path in kv.Value.UsedPaths.OrderByDescending(p => p.Split('.').Length))
                {
                    if (kv.Value.DeclaredPaths.Contains(path)) continue;
                    var providers = declaredBy.TryGetValue(path, out var l) ? l.Where(id => id != kv.Key).Distinct().ToList() : new List<Guid>();
                    if (providers.Count != 1 || !linked.Add(providers[0])) continue;
                    var target = index.Get(providers[0]);
                    if (target == null) continue;
                    edges.Add(new Edge
                    {
                        From = WebResourceModel.RefOf(source),
                        To = WebResourceModel.RefOf(target),
                        Via = "namespace",
                        Confidence = "heuristic",
                        Tracked = false,
                        Raw = path,
                        Note = $"Uses the \"{path}\" namespace, which is declared in {target.Name}"
                    });
                }
            }
            return edges;
        }

        /// <summary>Does the handler's function exist in the library? A namespace without the member is a warning (may be attached at runtime).</summary>
        public static string CheckFunction(Symbols symbols, string functionName)
        {
            if (symbols == null || string.IsNullOrWhiteSpace(functionName)) return null;
            var target = Regex.Replace(functionName, @"\s+", string.Empty);
            if (symbols.Functions.Contains(target) || symbols.DeclaredPaths.Contains(target)) return null;
            var seg = target.Split('.');
            if (seg.Length == 1) return "error";
            return symbols.Declared.Contains(seg[0]) ? "warning" : "error";
        }

        private static readonly Dictionary<string, int> ViaPriority = new Dictionary<string, int>
        {
            ["js-api"] = 0, ["script-src"] = 0, ["link-href"] = 0, ["img-src"] = 0, ["iframe-src"] = 0, ["css-import"] = 0, ["css-url"] = 0, ["js-string"] = 1
        };

        private static List<Hit> Dedupe(List<Hit> hits)
        {
            var best = new Dictionary<string, Hit>();
            int Rank(Hit h) => ViaPriority.TryGetValue(h.Via, out var r) ? r : 1;
            foreach (var h in hits)
            {
                var key = h.Target?.Id + "|" + h.Line;
                if (!best.TryGetValue(key, out var existing) || Rank(h) < Rank(existing)) best[key] = h;
            }
            var kept = new HashSet<Hit>(best.Values);
            return hits.Where(kept.Contains).ToList();
        }
    }
}
