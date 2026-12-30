using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace D365.OnPrem.McpServer.Deploy
{
    /// <summary>What an exported solution file says about itself, and which components it holds.</summary>
    public sealed class SolutionPackage
    {
        private static readonly Regex Guids = new Regex("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}");
        private readonly HashSet<Guid> _ids = new HashSet<Guid>();
        private readonly HashSet<string> _names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public string UniqueName { get; private set; }
        public Version Version { get; private set; }
        public bool Managed { get; private set; }
        /// <summary>The oldest CRM version (major.minor) that accepts the file; null when it does not say.</summary>
        public Version CrmVersion { get; private set; }

        public static SolutionPackage Read(byte[] zip)
        {
            var p = new SolutionPackage();
            using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
            {
                var solution = Load(archive, "solution.xml") ?? throw new ArgumentException("This is not a solution file: it has no solution.xml.");
                var manifest = solution.Element("SolutionManifest") ?? throw new ArgumentException("This is not a solution file: it has no manifest.");
                p.UniqueName = manifest.Element("UniqueName")?.Value;
                p.Version = ParseVersion(manifest.Element("Version")?.Value) ?? throw new ArgumentException("The solution file has no valid version.");
                p.Managed = manifest.Element("Managed")?.Value == "1";
                p.CrmVersion = ParseVersion((string)solution.Attribute("SolutionPackageVersion"));
                p.Collect(solution);
                var customizations = Load(archive, "customizations.xml");
                if (customizations != null) p.Collect(customizations);
            }
            return p;
        }

        /// <summary>Whether the component is in the file. CRM writes some kinds by id and others by name, so either one counts.</summary>
        public bool Holds(int type, Guid id, string name) => _ids.Contains(id) || (name != null && _names.Contains(Key(type, name)));

        public static Version ParseVersion(string text) => Version.TryParse(text, out var v) ? v : null;

        private static XElement Load(ZipArchive archive, string name)
        {
            var entry = archive.GetEntry(name);
            if (entry == null) return null;
            using (var s = entry.Open()) return XDocument.Load(s).Root;
        }

        private static string Key(int type, string name) => (type == 3 ? 10 : type) + "|" + name;

        private void Add(int type, string name) { if (!string.IsNullOrEmpty(name)) _names.Add(Key(type, name)); }

        private void Collect(XElement root)
        {
            foreach (var value in root.DescendantsAndSelf().SelectMany(e => e.Attributes().Select(a => a.Value).Concat(e.HasElements ? new string[0] : new[] { e.Value })))
                if (value.Length >= 36 && value.Length <= 38 && Guids.Match(value) is Match m && m.Success) _ids.Add(Guid.Parse(m.Value));
            foreach (var r in root.Descendants("RootComponent"))
                if (int.TryParse((string)r.Attribute("type"), out var type)) Add(type, (string)r.Attribute("schemaName"));
            foreach (var entity in root.Descendants("entity").Where(e => e.Parent?.Name.LocalName == "EntityInfo"))
            {
                var table = ((string)entity.Attribute("Name"))?.ToLowerInvariant();
                Add(1, table);
                foreach (var a in entity.Descendants("attribute"))
                    Add(2, table + "." + (a.Element("LogicalName")?.Value ?? a.Element("Name")?.Value ?? (string)a.Attribute("PhysicalName")));
                foreach (var k in entity.Descendants("EntityKey")) Add(14, table + "." + k.Element("LogicalName")?.Value);
            }
            foreach (var r in root.Descendants("EntityRelationship")) Add(10, (string)r.Attribute("Name"));
            foreach (var o in root.Descendants("optionset").Where(o => o.Parent?.Name.LocalName == "optionsets")) Add(9, (string)o.Attribute("Name"));
            foreach (var w in root.Descendants("WebResource")) Add(61, w.Element("Name")?.Value);
            foreach (var r in root.Descendants("Role")) Add(20, (string)r.Attribute("name"));
        }
    }
}
