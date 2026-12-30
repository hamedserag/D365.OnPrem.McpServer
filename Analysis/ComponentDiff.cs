using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>One component as readable text: a list of its fields, and its XML, XAML or script in full.</summary>
    public static class ComponentDiff
    {
        // Web resource types stored as text: HTML, CSS, script, XML, XSL, SVG, RESX.
        private static readonly HashSet<int> TextTypes = new HashSet<int> { 1, 2, 3, 4, 9, 11, 12 };

        /// <summary>The fields that verify_deployment compares, without the hashes of texts that are shown in full.</summary>
        public static JObject Fields(CrmConnection c, int type, Guid id, IDictionary<string, string> texts) =>
            WithoutShown((JObject)DeploymentSnapshot.ReadComponent(c, type, id, new PortableNames(c)), texts);

        public static JObject WithoutShown(JObject fields, IDictionary<string, string> texts)
        {
            foreach (var name in texts.Keys) { fields.Remove(name + "Sha256"); fields.Remove(name + "PortableSha256"); }
            return fields;
        }

        public static Dictionary<string, string> Texts(CrmConnection c, int type, Guid id)
        {
            var texts = new Dictionary<string, string>();
            if (!DeploymentSnapshot.Specs.TryGetValue(type, out var spec)) return texts;
            var columns = type == 61 ? new[] { "content", "webresourcetype" } : spec.Xml;
            if (columns.Length == 0) return texts;
            var r = c.Retrieve(spec.Entity, id, new ColumnSet(columns));
            if (type == 61)
            {
                if (TextTypes.Contains(r.GetAttributeValue<OptionSetValue>("webresourcetype")?.Value ?? 0))
                    texts["content"] = Encoding.UTF8.GetString(Convert.FromBase64String(r.GetAttributeValue<string>("content") ?? string.Empty)).TrimStart('\uFEFF');
                return texts;
            }
            foreach (var col in columns)
            {
                var xml = r.GetAttributeValue<string>(col) ?? string.Empty;
                texts[col] = Readable(col == "layoutxml" ? PortableNames.PortableLayout(xml) : xml);
            }
            return texts;
        }

        /// <summary>The effective ribbon of a table, or of the application when <paramref name="entity"/> is empty.</summary>
        public static string Ribbon(CrmConnection c, string entity) => Readable(DeploymentSnapshot.Unzip(string.IsNullOrEmpty(entity)
            ? c.Execute<RetrieveApplicationRibbonResponse>(new RetrieveApplicationRibbonRequest()).CompressedApplicationRibbonXml
            : c.Execute<RetrieveEntityRibbonResponse>(new RetrieveEntityRibbonRequest { EntityName = entity, RibbonLocationFilter = RibbonLocationFilters.All }).CompressedEntityXml));

        /// <summary>Indented XML with sorted attributes, so formatting and attribute order do not show as differences.</summary>
        public static string Readable(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml)) return string.Empty;
            XElement root;
            try { root = XDocument.Parse(xml).Root; }
            catch (System.Xml.XmlException) { return xml; }
            root.DescendantNodes().OfType<XComment>().ToList().ForEach(x => x.Remove());
            foreach (var e in root.DescendantsAndSelf())
            {
                if (!e.Nodes().Any()) e.RemoveNodes(); // <a></a> and <a/> are the same
                e.ReplaceAttributes(e.Attributes().OrderBy(a => a.IsNamespaceDeclaration ? 0 : 1).ThenBy(a => a.Name.ToString(), StringComparer.Ordinal).ToArray());
            }
            return root.ToString();
        }

        /// <summary>One line per field, and one per item of a list, so a changed privilege or choice is one changed line.</summary>
        public static List<string> Lines(JObject fields)
        {
            var lines = new List<string>();
            foreach (var p in fields.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (p.Value is JArray list)
                {
                    lines.Add(p.Name + ":");
                    lines.AddRange(list.Select(x => "  " + (x is JValue v ? v.ToString() : x.ToString(Formatting.None))));
                }
                else lines.Add(p.Name + ": " + (p.Value is JValue s ? s.ToString() : p.Value.ToString(Formatting.None)));
            }
            return lines;
        }

        public static List<string> Lines(string text) =>
            string.IsNullOrEmpty(text) ? new List<string>() : text.Replace("\r\n", "\n").Split('\n').ToList();
    }
}
