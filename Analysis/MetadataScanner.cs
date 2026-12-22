using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>
    /// Port of the toolkit's shared/metadata-scanner.js ("where is this web resource used?"): FormXml (libraries, event handlers,
    /// client includes, web resource and IFRAME controls, form ribbons), SiteMap XML, ribbon XML and app icons.
    /// </summary>
    public static class MetadataScanner
    {
        public sealed class Result
        {
            public List<Edge> Edges = new List<Edge>();
            public List<Problem> Problems = new List<Problem>();
        }

        private static bool Truthy(string v) => v == "true" || v == "1";

        private static XDocument Parse(string text, string label, Result result)
        {
            try { return XDocument.Parse(text); }
            catch (Exception ex)
            {
                result.Problems.Add(new Problem { Level = "error", Kind = "parse", Where = label, Message = $"{label} could not be parsed: {ex.Message}" });
                return null;
            }
        }

        private static IEnumerable<XElement> All(XContainer root, string name) => root.Descendants().Where(e => e.Name.LocalName == name);
        private static string A(XElement e, string name) => e?.Attribute(name)?.Value;

        /// <summary>events appear at form, tab, section and cell level; the scope is derived from the ancestors.</summary>
        private static (string Label, string Field) Scope(XElement node)
        {
            var parts = new List<string>();
            var field = string.Empty;
            for (var n = node.Parent; n != null; n = n.Parent)
            {
                var tag = n.Name.LocalName;
                if (tag == "cell")
                {
                    var control = n.Descendants().FirstOrDefault(d => d.Name.LocalName == "control");
                    field = A(control, "datafieldname") ?? A(control, "id") ?? string.Empty;
                    if (field.Length > 0) parts.Insert(0, "field " + field);
                }
                else if (tag == "section") { var l = A(n, "name") ?? A(n, "id"); if (!string.IsNullOrEmpty(l)) parts.Insert(0, "section " + l); }
                else if (tag == "tab") { var l = A(n, "name") ?? A(n, "id"); if (!string.IsNullOrEmpty(l)) parts.Insert(0, "tab " + l); }
                else if (tag == "tabheader") parts.Insert(0, "tab header");
                else if (tag == "form") break;
            }
            return (parts.Count > 0 ? string.Join(" › ", parts) : "form", field);
        }

        public static Ref FormRef(Guid id, string name, int type, string entity)
        {
            var isDashboard = type == 0 || type == 9 || type == 12 || type == 103;
            return new Ref
            {
                Kind = isDashboard ? "dashboard" : "form",
                Id = id.ToString().ToLowerInvariant(),
                Name = string.IsNullOrEmpty(name) ? "(unnamed)" : name,
                Entity = entity,
                Detail = WebResourceModel.FormTypes.TryGetValue(type, out var t) ? t : "Type " + type
            };
        }

        public static void ScanForm(Ref self, string formXml, NameIndex index, Result result)
        {
            if (string.IsNullOrEmpty(formXml)) return;
            var where = $"{self.Entity}/{self.Name} ({self.Detail})";
            var doc = Parse(formXml, "FormXml of " + where, result);
            if (doc == null) return;
            var declared = new Dictionary<string, (string Name, bool Used)>(StringComparer.OrdinalIgnoreCase);

            foreach (var lib in All(doc, "Library"))
            {
                var name = A(lib, "name");
                if (string.IsNullOrEmpty(name)) continue;
                declared[name] = (name, false);
                var r = index.Resolve(name);
                if (r == null)
                {
                    result.Problems.Add(new Problem { Level = "error", Kind = "missing-library", Where = where, LibraryName = name, Message = $"Form library \"{name}\" does not match any web resource." });
                    continue;
                }
                result.Edges.Add(new Edge { From = self, To = WebResourceModel.RefOf(r.Resource), Via = "form-library", Event = "library", Scope = "form", Tracked = true, Raw = name, At = "formLibraries/Library" });
            }

            foreach (var ev in All(doc, "event"))
            {
                var eventName = A(ev, "name") ?? string.Empty;
                var attribute = A(ev, "attribute") ?? string.Empty;
                var scope = Scope(ev);
                foreach (var (container, isInternal) in new[] { ("Handlers", false), ("InternalHandlers", true) })
                    foreach (var holder in ev.Elements().Where(e => e.Name.LocalName == container))
                        foreach (var h in holder.Elements().Where(e => e.Name.LocalName == "Handler"))
                        {
                            var fn = A(h, "functionName") ?? string.Empty;
                            var libName = A(h, "libraryName") ?? string.Empty;
                            if (libName.Length == 0) continue;
                            if (declared.TryGetValue(libName, out var known)) declared[libName] = (known.Name, true);
                            else if (!isInternal)
                                result.Problems.Add(new Problem { Level = "error", Kind = "handler-library-not-declared", Where = where, LibraryName = libName, FunctionName = fn, Message = $"Handler \"{fn}\" uses library \"{libName}\", which is not in this form's libraries." });
                            var r = index.Resolve(libName);
                            if (r == null)
                            {
                                if (!isInternal)
                                    result.Problems.Add(new Problem { Level = "error", Kind = "missing-library", Where = where, LibraryName = libName, FunctionName = fn, Message = $"Handler \"{fn}\" references library \"{libName}\", which does not exist." });
                                continue;
                            }
                            result.Edges.Add(new Edge
                            {
                                From = self,
                                To = WebResourceModel.RefOf(r.Resource),
                                Via = "form-handler",
                                Event = eventName,
                                Attribute = attribute,
                                Scope = scope.Label,
                                Handler = new Handler
                                {
                                    FunctionName = fn,
                                    Parameters = A(h, "parameters") ?? string.Empty,
                                    Enabled = Truthy(A(h, "enabled") ?? "true"),
                                    PassExecutionContext = Truthy(A(h, "passExecutionContext") ?? "false"),
                                    Internal = isInternal
                                },
                                Tracked = true,
                                Raw = libName,
                                At = $"{scope.Label} · {eventName}{(attribute.Length > 0 ? $" ({attribute})" : string.Empty)}",
                                Note = isInternal ? "Microsoft internal handler" : null
                            });
                        }
            }

            foreach (var inc in All(doc, "webresource"))
            {
                var path = A(inc, "path");
                if (string.IsNullOrEmpty(path)) continue;
                var r = index.Resolve(path);
                if (r == null) continue;
                result.Edges.Add(new Edge { From = self, To = WebResourceModel.RefOf(r.Resource), Via = "form-clientinclude", Event = "load", Scope = "form", Tracked = r.Tracked, Raw = path, At = "clientresources/isvresources" });
            }

            foreach (var control in All(doc, "control"))
            {
                var classid = A(control, "classid") ?? string.Empty;
                if (!WebResourceModel.ControlClassIds.TryGetValue(classid, out var kind)) continue;
                var parameters = control.Elements().FirstOrDefault(e => e.Name.LocalName == "parameters");
                var url = parameters?.Elements().FirstOrDefault(e => e.Name.LocalName == "Url")?.Value;
                if (string.IsNullOrEmpty(url)) continue;
                var r = index.Resolve(url);
                if (r == null) continue;
                var scope = Scope(control);
                var data = parameters.Elements().FirstOrDefault(e => e.Name.LocalName == "Data")?.Value;
                var pass = parameters.Elements().FirstOrDefault(e => e.Name.LocalName == "PassParameters")?.Value;
                result.Edges.Add(new Edge
                {
                    From = self, To = WebResourceModel.RefOf(r.Resource), Via = "form-control", Event = "render", Scope = scope.Label,
                    Tracked = r.Tracked, Raw = url, At = $"{kind} · {A(control, "id")}",
                    Note = string.Join(" · ", new[] { string.IsNullOrEmpty(data) ? null : "data: " + data, Truthy(pass) ? "passes record context" : null }.Where(x => x != null))
                });
            }

            foreach (var ribbon in All(doc, "RibbonDiffXml"))
                ScanRibbon(new Ref { Kind = "form-ribbon", Id = self.Id, Name = self.Name + " (form ribbon)", Entity = self.Entity, Detail = self.Detail }, ribbon, index, result);

            foreach (var lib in declared.Values.Where(l => !l.Used))
                result.Problems.Add(new Problem { Level = "note", Kind = "dead-library", Where = where, LibraryName = lib.Name, Message = $"Library \"{lib.Name}\" is attached to this form but no declared handler uses it." });
        }

        public static void ScanSiteMap(Ref self, string xml, NameIndex index, Result result)
        {
            if (string.IsNullOrEmpty(xml)) return;
            var doc = Parse(xml, "SiteMap " + self.Name, result);
            if (doc == null) return;
            void Add(string raw, string via, XElement node, string note)
            {
                if (string.IsNullOrEmpty(raw)) return;
                var r = index.Resolve(raw);
                if (r == null) return;
                result.Edges.Add(new Edge
                {
                    From = self, To = WebResourceModel.RefOf(r.Resource), Via = via, Event = "navigate", Scope = A(node, "Id") ?? node.Name.LocalName,
                    Tracked = r.Tracked, Raw = raw, At = $"{node.Name.LocalName} {A(node, "Id")}".Trim(),
                    Note = r.Tracked ? note : note + " · not using $webresource:, so CRM tracks no dependency"
                });
            }
            foreach (var s in All(doc, "SubArea"))
            {
                Add(A(s, "Url"), "sitemap-url", s, "SubArea URL");
                Add(A(s, "Icon"), "sitemap-icon", s, "SubArea icon");
                Add(A(s, "VectorIcon"), "sitemap-icon", s, "SubArea vector icon");
            }
            foreach (var a in All(doc, "Area"))
            {
                Add(A(a, "Icon"), "sitemap-icon", a, "Area icon");
                Add(A(a, "VectorIcon"), "sitemap-icon", a, "Area vector icon");
            }
        }

        private static readonly string[] ImageAttributes = { "Image16by16", "Image32by32", "ToolTipImage32by32", "ModernImage" };

        /// <summary>Ribbon XML fragment (RibbonDiffXml, CommandDefinition, EnableRule, ...). CustomRule lives under EnableRule.</summary>
        public static void ScanRibbonXml(Ref self, string xml, NameIndex index, Result result)
        {
            if (string.IsNullOrWhiteSpace(xml)) return;
            XElement root;
            try { root = XElement.Parse("<root>" + xml + "</root>"); }
            catch (Exception ex)
            {
                result.Problems.Add(new Problem { Level = "note", Kind = "parse", Where = self.Name, Message = "Ribbon XML could not be parsed: " + ex.Message });
                return;
            }
            ScanRibbon(self, root, index, result);
        }

        private static void ScanRibbon(Ref self, XElement root, NameIndex index, Result result)
        {
            void Add(string raw, string via, string evt, string commandId, Handler handler, string at, string note)
            {
                if (string.IsNullOrEmpty(raw)) return;
                var r = index.Resolve(raw);
                if (r == null) return;
                result.Edges.Add(new Edge
                {
                    From = self, To = WebResourceModel.RefOf(r.Resource), Via = via, Event = evt, CommandId = commandId, Handler = handler,
                    Tracked = r.Tracked, Raw = raw, At = at, Note = r.Tracked ? note : note + " · not using $webresource:, so CRM tracks no dependency"
                });
            }
            XElement Ancestor(XElement n, string name) => n.Ancestors().FirstOrDefault(a => a.Name.LocalName == name);
            string Params(XElement n) => string.Join(", ", n.Elements().Where(e => e.Name.LocalName.EndsWith("Parameter", StringComparison.Ordinal))
                .Select(p => p.Name.LocalName.Replace("Parameter", string.Empty) + ":" + (A(p, "Value") ?? A(p, "Name") ?? string.Empty)));

            foreach (var fn in root.Descendants().Where(e => e.Name.LocalName == "JavaScriptFunction"))
            {
                var commandId = A(Ancestor(fn, "CommandDefinition"), "Id") ?? string.Empty;
                Add(A(fn, "Library"), "ribbon-action", "command", commandId,
                    new Handler { FunctionName = A(fn, "FunctionName") ?? string.Empty, Parameters = Params(fn) },
                    commandId.Length > 0 ? commandId : "CommandDefinition", "Command action");
            }
            foreach (var rule in root.Descendants().Where(e => e.Name.LocalName == "CustomRule"))
            {
                var ruleId = A(Ancestor(rule, "EnableRule"), "Id") ?? A(Ancestor(rule, "DisplayRule"), "Id") ?? string.Empty;
                Add(A(rule, "Library"), "ribbon-enablerule", "enable rule", ruleId,
                    new Handler { FunctionName = A(rule, "FunctionName") ?? string.Empty, Parameters = Params(rule) },
                    ruleId.Length > 0 ? ruleId : "EnableRule", "Enable rule");
            }
            foreach (var node in root.DescendantsAndSelf())
                foreach (var attr in ImageAttributes)
                {
                    var v = A(node, attr);
                    if (!string.IsNullOrEmpty(v)) Add(v, "ribbon-image", "render", null, null, $"{node.Name.LocalName} {A(node, "Id")}".Trim(), attr);
                }
        }

        public static void ScanDependencyXml(WebResourceInfo resource, NameIndex index, Result result)
        {
            if (string.IsNullOrWhiteSpace(resource.DependencyXml)) return;
            XDocument doc;
            try { doc = XDocument.Parse(resource.DependencyXml); }
            catch { return; }
            var self = WebResourceModel.RefOf(resource);
            var seen = new HashSet<string>();
            foreach (var node in doc.Descendants())
                foreach (var attr in new[] { "name", "libraryName", "displayName" })
                {
                    var v = A(node, attr);
                    if (string.IsNullOrEmpty(v) || !seen.Add(v)) continue;
                    var r = index.Resolve(v, resource.Name);
                    if (r == null || r.Resource.Id == resource.Id) continue;
                    result.Edges.Add(new Edge { From = self, To = WebResourceModel.RefOf(r.Resource), Via = "dependencyxml", Event = "declared", Scope = "dependencyxml", Tracked = true, Raw = v, At = $"{node.Name.LocalName}/@{attr}", Note = "Declared on the Dependencies tab" });
                }
        }
    }
}
