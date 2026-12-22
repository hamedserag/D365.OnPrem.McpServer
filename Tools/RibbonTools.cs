using System;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Ribbon / command bar editing the Ribbon Workbench way: a temporary solution holds the entity (without subcomponents),
    /// it is exported, its RibbonDiffXml edited, re-imported and published, and the temporary solution record is removed.
    /// </summary>
    [McpServerToolType]
    public sealed class RibbonTools : CrmToolBase
    {
        private const string Application = "application";

        public RibbonTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "get_ribbon", ReadOnly = true, Idempotent = true)]
        [Description("Download the full, merged ribbon definition (all buttons, commands, enable/display rules, including Microsoft's) of an entity or of the " +
                     "application ribbon to an XML file. Use it to find ids to hide or customize. Read-only.")]
        public string GetRibbon(
            [Description("Entity logical name, or 'application' for the application ribbon.")] string entity,
            [Description("Output .xml path (defaults to the server output directory).")] string outputPath = null) => Run(() =>
        {
            byte[] zip;
            var isApp = IsApplication(entity);
            if (isApp) zip = Conn.Execute<RetrieveApplicationRibbonResponse>(new RetrieveApplicationRibbonRequest()).CompressedApplicationRibbonXml;
            else zip = Conn.Execute<RetrieveEntityRibbonResponse>(new RetrieveEntityRibbonRequest
            {
                EntityName = entity.Trim().ToLowerInvariant(),
                RibbonLocationFilter = RibbonLocationFilters.All
            }).CompressedEntityXml;
            var xml = Unzip(zip);
            var path = OutputFile(outputPath, $"ribbon-{(isApp ? Application : entity.Trim().ToLowerInvariant())}.xml");
            File.WriteAllText(path, xml);
            var doc = XDocument.Parse(xml);
            return new JObject
            {
                ["File"] = path,
                ["Length"] = xml.Length,
                ["Buttons"] = doc.Descendants("Button").Count(),
                ["Commands"] = doc.Descendants("CommandDefinition").Count()
            };
        });

        [McpServerTool(Name = "get_ribbon_diff")]
        [Description("Read the customizations (RibbonDiffXml) of an entity's ribbon or the application ribbon: custom actions, hide actions, commands and rules. " +
                     "Needs write access: it briefly creates and removes a temporary solution.")]
        public string GetRibbonDiff(
            [Description("Entity logical name, or 'application'.")] string entity,
            [Description("Publisher unique name for the temporary solution (defaults to the default solution's publisher).")] string publisherUniqueName = null) =>
            Write("get_ribbon_diff", () =>
        {
            string diff = null;
            WithTempSolution(entity, publisherUniqueName, (zip, doc, element) => { diff = element?.ToString() ?? "<RibbonDiffXml />"; return null; });
            return new JObject { ["Entity"] = entity, ["RibbonDiffXml"] = diff };
        });

        [McpServerTool(Name = "set_ribbon_diff")]
        [Description("Replace the RibbonDiffXml of an entity or the application ribbon, import and publish it. Read it first with get_ribbon_diff and send the full, " +
                     "edited <RibbonDiffXml> element (inline or from a file). The previous version is backed up as part of the import (if backups are on).")]
        public string SetRibbonDiff(
            [Description("Entity logical name, or 'application'.")] string entity,
            [Description("The complete <RibbonDiffXml> element.")] string ribbonDiffXml = null,
            [Description("Path of a file with the <RibbonDiffXml> element.")] string ribbonDiffFile = null,
            [Description("Publisher unique name for the temporary solution (defaults to the default solution's publisher).")] string publisherUniqueName = null) =>
            Write("set_ribbon_diff", () =>
        {
            if (!string.IsNullOrWhiteSpace(ribbonDiffFile))
            {
                var p = Path.GetFullPath(Environment.ExpandEnvironmentVariables(ribbonDiffFile));
                if (!File.Exists(p)) throw new FileNotFoundException("Ribbon file not found.", p);
                ribbonDiffXml = File.ReadAllText(p);
            }
            if (string.IsNullOrWhiteSpace(ribbonDiffXml)) throw new ArgumentException("Pass ribbonDiffXml or ribbonDiffFile.");
            XElement replacement;
            try { replacement = XElement.Parse(ribbonDiffXml); }
            catch (Exception ex) { throw new ArgumentException("ribbonDiffXml is not valid XML: " + ex.Message); }
            if (replacement.Name.LocalName != "RibbonDiffXml") throw new ArgumentException("The root element must be <RibbonDiffXml>.");

            WithTempSolution(entity, publisherUniqueName, (zip, doc, element) =>
            {
                if (element != null) element.ReplaceWith(replacement);
                else if (IsApplication(entity)) doc.Root.Add(replacement);
                else throw new InvalidOperationException("The exported entity has no RibbonDiffXml element to replace.");
                var newZip = ReplaceCustomizations(zip, doc);
                Conn.Execute(new ImportSolutionRequest
                {
                    CustomizationFile = newZip,
                    OverwriteUnmanagedCustomizations = true,
                    PublishWorkflows = false,
                    ImportJobId = Guid.NewGuid()
                });
                if (IsApplication(entity)) Conn.Execute(new PublishAllXmlRequest());
                else Conn.Execute(new PublishXmlRequest { ParameterXml = $"<importexportxml><entities><entity>{entity.Trim().ToLowerInvariant()}</entity></entities></importexportxml>" });
                return null;
            });
            return new JObject { ["Entity"] = entity, ["Imported"] = true, ["Published"] = true };
        });

        // ---------- temporary solution ----------

        private void WithTempSolution(string entity, string publisherUniqueName, Func<byte[], XDocument, XElement, object> work)
        {
            var isApp = IsApplication(entity);
            var publisherId = ResolvePublisher(publisherUniqueName);
            var uniqueName = "McpRibbon" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            var solutionId = Conn.Create(new Entity("solution")
            {
                ["uniquename"] = uniqueName,
                ["friendlyname"] = "MCP ribbon edit (temporary)",
                ["publisherid"] = new EntityReference("publisher", publisherId),
                ["version"] = "1.0.0.0",
                ["description"] = "Created by the D365 MCP server to edit a ribbon; removed automatically."
            });
            try
            {
                int componentType;
                Guid componentId;
                if (isApp)
                {
                    componentType = 50; // RibbonCustomization
                    var q = new QueryExpression("ribboncustomization") { ColumnSet = new ColumnSet("entity"), TopCount = 1 };
                    q.Criteria.AddCondition("entity", ConditionOperator.Null);
                    componentId = Conn.RetrieveMultiple(q).Entities.FirstOrDefault()?.Id
                                  ?? throw new InvalidOperationException("The application ribbon customization record was not found.");
                }
                else
                {
                    componentType = 1; // Entity
                    componentId = Conn.GetEntityMetadata(entity).MetadataId ?? throw new ArgumentException($"Entity '{entity}' not found.");
                }
                Conn.Execute(new AddSolutionComponentRequest
                {
                    SolutionUniqueName = uniqueName,
                    ComponentType = componentType,
                    ComponentId = componentId,
                    DoNotIncludeSubcomponents = true,
                    AddRequiredComponents = false
                });
                var zip = Conn.Execute<ExportSolutionResponse>(new ExportSolutionRequest { SolutionName = uniqueName, Managed = false }).ExportSolutionFile;
                var doc = ReadCustomizations(zip);
                XElement element;
                if (isApp) element = doc.Root.Element("RibbonDiffXml");
                else
                {
                    var name = entity.Trim();
                    var ent = doc.Root.Element("Entities")?.Elements("Entity")
                        .FirstOrDefault(e => string.Equals((string)e.Element("Name"), name, StringComparison.OrdinalIgnoreCase)
                                             || string.Equals((string)e.Element("Name")?.Attribute("OriginalName"), name, StringComparison.OrdinalIgnoreCase))
                        ?? doc.Root.Element("Entities")?.Elements("Entity").FirstOrDefault();
                    element = ent?.Element("RibbonDiffXml");
                }
                work(zip, doc, element);
            }
            finally
            {
                // Removing the solution record leaves its components in place. Sent directly: this cleanup needs no backup.
                try { Conn.Client.Delete("solution", solutionId); } catch { /* leave it; it is harmless and clearly named */ }
            }
        }

        private Guid ResolvePublisher(string publisherUniqueName)
        {
            if (!string.IsNullOrWhiteSpace(publisherUniqueName))
            {
                var q = new QueryExpression("publisher") { ColumnSet = new ColumnSet(false), TopCount = 1 };
                q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, publisherUniqueName.Trim());
                return Conn.RetrieveMultiple(q).Entities.FirstOrDefault()?.Id ?? throw new ArgumentException($"Publisher '{publisherUniqueName}' not found.");
            }
            var sol = Conn.Settings.DefaultSolution;
            if (!string.IsNullOrWhiteSpace(sol))
            {
                var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("publisherid"), TopCount = 1 };
                q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, sol);
                var pub = Conn.RetrieveMultiple(q).Entities.FirstOrDefault()?.GetAttributeValue<EntityReference>("publisherid");
                if (pub != null) return pub.Id;
            }
            var dq = new QueryExpression("publisher") { ColumnSet = new ColumnSet(false), TopCount = 1 };
            dq.Criteria.AddCondition("uniquename", ConditionOperator.BeginsWith, "DefaultPublisher");
            return Conn.RetrieveMultiple(dq).Entities.FirstOrDefault()?.Id ?? throw new InvalidOperationException("No publisher found; pass publisherUniqueName.");
        }

        private static XDocument ReadCustomizations(byte[] zip)
        {
            using (var ms = new MemoryStream(zip))
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
            using (var s = (archive.GetEntry("customizations.xml") ?? throw new InvalidOperationException("customizations.xml missing from the export.")).Open())
                return XDocument.Load(s, LoadOptions.PreserveWhitespace);
        }

        private static byte[] ReplaceCustomizations(byte[] zip, XDocument doc)
        {
            using (var ms = new MemoryStream())
            {
                ms.Write(zip, 0, zip.Length);
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
                {
                    archive.GetEntry("customizations.xml")?.Delete();
                    var entry = archive.CreateEntry("customizations.xml", CompressionLevel.Optimal);
                    using (var s = entry.Open()) doc.Save(s, SaveOptions.DisableFormatting);
                }
                return ms.ToArray();
            }
        }

        private static string Unzip(byte[] zip)
        {
            using (var ms = new MemoryStream(zip))
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
            using (var r = new StreamReader(archive.Entries.First().Open()))
                return r.ReadToEnd();
        }

        private string OutputFile(string outputPath, string fileName)
        {
            string path;
            if (string.IsNullOrWhiteSpace(outputPath)) path = Path.Combine(Conn.OutputDirectory, fileName);
            else
            {
                path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputPath));
                if (Directory.Exists(path) || path.EndsWith("\\") || path.EndsWith("/")) path = Path.Combine(path, fileName);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            return path;
        }

        private static bool IsApplication(string entity) =>
            string.IsNullOrWhiteSpace(entity) || string.Equals(entity.Trim(), Application, StringComparison.OrdinalIgnoreCase);
    }
}
