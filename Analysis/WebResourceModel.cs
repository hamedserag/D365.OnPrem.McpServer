using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>Port of the toolkit's shared/webresource-model.js: reference normalization, name index, edge shape.</summary>
    public sealed class WebResourceInfo
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public int Type { get; set; }
        public bool Managed { get; set; }
        public string DependencyXml { get; set; }
    }

    public sealed class Ref
    {
        public string Kind { get; set; }          // webresource, form, dashboard, sitemap, ribbon, appmodule
        public string Id { get; set; }
        public string Name { get; set; }
        public string Entity { get; set; }
        public string Detail { get; set; }        // form type, ribbon location...
    }

    public sealed class Handler
    {
        public string FunctionName { get; set; }
        public string Parameters { get; set; }
        public bool Enabled { get; set; } = true;
        public bool PassExecutionContext { get; set; }
        public bool Internal { get; set; }
    }

    public sealed class Edge
    {
        public Ref From { get; set; }
        public Ref To { get; set; }
        public string Via { get; set; }
        public string Event { get; set; }
        public string Attribute { get; set; }
        public string Scope { get; set; }
        public string CommandId { get; set; }
        public Handler Handler { get; set; }
        public string Confidence { get; set; } = "certain";
        public bool Tracked { get; set; }
        public string Raw { get; set; }
        public string At { get; set; }
        public string Note { get; set; }

        public string Key => $"{From.Kind}:{From.Id}|{Via}|{To.Kind}:{To.Id}|{Handler?.FunctionName}|{Event}|{Attribute}";
    }

    public sealed class Problem
    {
        public string Level { get; set; }          // error, warning, note
        public string Kind { get; set; }
        public string Where { get; set; }
        public string LibraryName { get; set; }
        public string FunctionName { get; set; }
        public string Message { get; set; }
    }

    public static class WebResourceModel
    {
        public static readonly Dictionary<int, string> TypeNames = new Dictionary<int, string>
        {
            [1] = "HTML", [2] = "CSS", [3] = "JavaScript", [4] = "XML", [5] = "PNG", [6] = "JPG", [7] = "GIF",
            [8] = "Silverlight", [9] = "XSL", [10] = "ICO", [11] = "SVG", [12] = "RESX"
        };

        /// <summary>Types worth downloading and parsing for outgoing references.</summary>
        public static readonly int[] ScannableTypes = { 1, 2, 3, 4, 9 };

        public static readonly Dictionary<int, string> FormTypes = new Dictionary<int, string>
        {
            [0] = "Dashboard", [1] = "Appointment Book", [2] = "Main", [3] = "Mini", [4] = "Preview", [5] = "Quick View", [6] = "Quick Create",
            [7] = "Dialog", [8] = "Task Flow", [9] = "InteractionCentricDashboard", [10] = "Card", [11] = "Main - Interactive experience",
            [12] = "Contextual Dashboard", [100] = "Other", [101] = "MainBackup", [102] = "AppointmentBookBackup", [103] = "Power BI Dashboard"
        };

        public static readonly Dictionary<string, string> ControlClassIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["{fd2a7985-3187-444e-908d-6624b21f69c0}"] = "IFRAME",
            ["{9fdf5f91-88b1-47f4-ad53-c11efc01a01d}"] = "HTML web resource",
            ["{587cdf98-c1d5-4bde-8473-14a0bc7644a7}"] = "Image web resource",
            ["{080677db-86ec-4544-ac42-f927e74b491f}"] = "Silverlight web resource"
        };

        public static readonly Dictionary<string, string> ViaLabels = new Dictionary<string, string>
        {
            ["script-src"] = "HTML <script src>", ["link-href"] = "HTML <link href>", ["img-src"] = "HTML <img src>", ["iframe-src"] = "HTML <iframe src>",
            ["css-url"] = "CSS url()", ["css-import"] = "CSS @import", ["js-string"] = "JavaScript reference", ["js-api"] = "Xrm client API call",
            ["namespace"] = "Shared namespace", ["form-handler"] = "Form event handler", ["form-library"] = "Form library",
            ["form-clientinclude"] = "Form client include", ["form-control"] = "Form control", ["ribbon-action"] = "Ribbon command action",
            ["ribbon-enablerule"] = "Ribbon enable rule", ["ribbon-image"] = "Ribbon image", ["sitemap-url"] = "Sitemap subarea",
            ["sitemap-icon"] = "Sitemap icon", ["appmodule-icon"] = "App icon", ["dependencyxml"] = "Declared dependency"
        };

        private static readonly Regex Directive = new Regex(@"^\s*\$webresource:\s*", RegexOptions.IgnoreCase);
        private static readonly Regex CacheToken = new Regex(@"/%7b[^/]*%7d/", RegexOptions.IgnoreCase);
        private static readonly Regex CacheTokenRaw = new Regex(@"/\{[^/]*\}/");
        private static readonly Regex WebResourcesSegment = new Regex(@"^web ?resources/", RegexOptions.IgnoreCase);

        public sealed class Normalized { public string Name; public bool Tracked; public bool Relative; }

        /// <summary>$webresource:x, /WebResources/x, /%7b..%7d/webresources/x, ../x, absolute URLs ... → the web resource name.</summary>
        public static Normalized Normalize(string raw, string from = "")
        {
            var value = (raw ?? string.Empty).Trim();
            if (value.Length == 0) return null;
            var tracked = Directive.IsMatch(value);
            value = Directive.Replace(value, string.Empty);
            if (Regex.IsMatch(value, @"^[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase))
            {
                if (!Regex.IsMatch(value, "^https?:", RegexOptions.IgnoreCase)) return null;
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
                value = uri.AbsolutePath;
            }
            value = value.Split('#')[0].Split('?')[0];
            if (value.Length == 0) return null;
            try { value = Uri.UnescapeDataString(value); } catch { /* keep raw */ }
            value = CacheTokenRaw.Replace(CacheToken.Replace(value, "/"), "/");
            var wasAbsolute = value.StartsWith("/", StringComparison.Ordinal);
            value = value.TrimStart('/');
            value = WebResourcesSegment.Replace(value, string.Empty);
            if (value.Length == 0) return null;
            var relative = !wasAbsolute && Regex.IsMatch(raw.Trim(), @"^\.{1,2}/");
            if (!string.IsNullOrEmpty(from) && (relative || (!wasAbsolute && !LooksPrefixed(value))))
            {
                var resolved = ResolveRelative(from, value);
                if (!string.IsNullOrEmpty(resolved)) value = resolved;
            }
            else value = CollapseDots(value);
            return value.Length == 0 ? null : new Normalized { Name = value, Tracked = tracked, Relative = relative };
        }

        private static bool LooksPrefixed(string value) => Regex.IsMatch(value, "^[a-z0-9]+_", RegexOptions.IgnoreCase);

        private static string ResolveRelative(string fromName, string reference)
        {
            var stack = fromName.Split('/').ToList();
            stack.RemoveAt(stack.Count - 1);
            foreach (var part in reference.Split('/'))
            {
                if (part.Length == 0 || part == ".") continue;
                if (part == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
                stack.Add(part);
            }
            return string.Join("/", stack);
        }

        private static string CollapseDots(string value)
        {
            var stack = new List<string>();
            foreach (var part in value.Split('/'))
            {
                if (part.Length == 0 || part == ".") continue;
                if (part == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
                stack.Add(part);
            }
            return string.Join("/", stack);
        }

        public static Ref RefOf(WebResourceInfo w) =>
            new Ref { Kind = "webresource", Id = w.Id.ToString().ToLowerInvariant(), Name = w.Name, Detail = TypeNames.TryGetValue(w.Type, out var t) ? t : "Type " + w.Type };
    }

    /// <summary>Case-insensitive lookup of web resources by name, with relative and file-name fallbacks.</summary>
    public sealed class NameIndex
    {
        private readonly Dictionary<string, WebResourceInfo> _byId = new Dictionary<string, WebResourceInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, WebResourceInfo> _byName = new Dictionary<string, WebResourceInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<WebResourceInfo>> _byBase = new Dictionary<string, List<WebResourceInfo>>(StringComparer.OrdinalIgnoreCase);

        public NameIndex(IEnumerable<WebResourceInfo> resources)
        {
            foreach (var r in resources)
            {
                _byId[r.Id.ToString()] = r;
                if (string.IsNullOrEmpty(r.Name)) continue;
                _byName[r.Name] = r;
                var b = r.Name.Split('/').Last();
                if (!_byBase.TryGetValue(b, out var list)) _byBase[b] = list = new List<WebResourceInfo>();
                list.Add(r);
            }
        }

        public IEnumerable<WebResourceInfo> All => _byId.Values;
        public WebResourceInfo Get(Guid id) => _byId.TryGetValue(id.ToString(), out var r) ? r : null;
        public WebResourceInfo GetByName(string name) => name != null && _byName.TryGetValue(name, out var r) ? r : null;

        public sealed class Resolved { public WebResourceInfo Resource; public bool Tracked; public string Match; }

        public Resolved Resolve(string raw, string from = "")
        {
            var direct = WebResourceModel.Normalize(raw, from);
            if (direct != null)
            {
                var hit = GetByName(direct.Name);
                if (hit != null) return new Resolved { Resource = hit, Tracked = direct.Tracked, Match = "exact" };
            }
            var plain = WebResourceModel.Normalize(raw);
            if (plain != null && plain.Name != direct?.Name)
            {
                var hit = GetByName(plain.Name);
                if (hit != null) return new Resolved { Resource = hit, Tracked = plain.Tracked, Match = "exact" };
            }
            var candidate = direct ?? plain;
            if (candidate != null && _byBase.TryGetValue(candidate.Name.Split('/').Last(), out var hits) && hits.Count == 1)
                return new Resolved { Resource = hits[0], Tracked = candidate.Tracked, Match = "basename" };
            return null;
        }
    }
}
