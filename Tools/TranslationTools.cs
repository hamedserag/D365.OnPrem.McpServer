using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    [McpServerToolType]
    public sealed class TranslationTools : CrmToolBase
    {
        public TranslationTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "export_translations", ReadOnly = true)]
        [Description("Export a solution's translations (CrmTranslations.xml inside a .zip) to a local file, for editing in Excel or by Claude.")]
        public string ExportTranslations(
            [Description("Solution unique name.")] string solutionUniqueName,
            [Description("Output .zip path or folder. Defaults to the server output directory.")] string outputPath = null) => Run(() =>
        {
            var resp = Conn.Execute<ExportTranslationResponse>(new ExportTranslationRequest { SolutionName = solutionUniqueName });
            var fileName = $"CrmTranslations_{solutionUniqueName}.zip";
            string path;
            if (string.IsNullOrWhiteSpace(outputPath)) path = Path.Combine(Conn.OutputDirectory, fileName);
            else
            {
                path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputPath));
                if (Directory.Exists(path) || path.EndsWith("\\") || path.EndsWith("/")) path = Path.Combine(path, fileName);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, resp.ExportTranslationFile);
            return new JObject { ["Solution"] = solutionUniqueName, ["File"] = path, ["Bytes"] = resp.ExportTranslationFile.Length };
        });

        [McpServerTool(Name = "import_translations")]
        [Description("Import a translations .zip (as produced by export_translations) and publish. Track progress with get_import_job.")]
        public string ImportTranslations([Description("Path to the translations .zip.")] string filePath) => Write("import_translations", () =>
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(filePath));
            if (!File.Exists(path)) throw new FileNotFoundException("Translation file not found.", path);
            var jobId = Guid.NewGuid();
            Conn.Execute(new ImportTranslationRequest { TranslationFile = File.ReadAllBytes(path), ImportJobId = jobId });
            Conn.Execute(new PublishAllXmlRequest());
            Conn.InvalidateMetadata();
            return new JObject { ["ImportJobId"] = jobId, ["Published"] = true };
        });

        [McpServerTool(Name = "find_missing_labels", ReadOnly = true)]
        [Description("List an entity's display names and columns that have no label in a language (default Arabic, 1025), so they can be filled with SetLocLabels or a translation import.")]
        public string FindMissingLabels(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("Language code to check, e.g. 1025 Arabic, 1033 English.")] int languageCode = 1025,
            [Description("Only custom columns (default true).")] bool customOnly = true) => Run(() =>
        {
            var md = Conn.Execute<RetrieveEntityResponse>(new RetrieveEntityRequest
            {
                LogicalName = entityLogicalName.Trim().ToLowerInvariant(),
                EntityFilters = EntityFilters.Entity | EntityFilters.Attributes,
                RetrieveAsIfPublished = true
            }).EntityMetadata;

            var missing = new List<JObject>();
            void Check(string component, string name, Label label)
            {
                if (label == null || label.LocalizedLabels.Count == 0) return; // nothing to translate
                if (label.LocalizedLabels.Any(l => l.LanguageCode == languageCode && !string.IsNullOrWhiteSpace(l.Label))) return;
                missing.Add(new JObject
                {
                    ["Component"] = component,
                    ["Name"] = name,
                    ["Base"] = label.UserLocalizedLabel?.Label ?? label.LocalizedLabels[0].Label
                });
            }

            Check("Entity.DisplayName", md.LogicalName, md.DisplayName);
            Check("Entity.DisplayCollectionName", md.LogicalName, md.DisplayCollectionName);
            Check("Entity.Description", md.LogicalName, md.Description);
            foreach (var a in md.Attributes.Where(a => a.AttributeOf == null && (!customOnly || a.IsCustomAttribute == true)).OrderBy(a => a.LogicalName))
            {
                Check("Attribute.DisplayName", a.LogicalName, a.DisplayName);
                Check("Attribute.Description", a.LogicalName, a.Description);
            }
            return new JObject { ["Entity"] = md.LogicalName, ["LanguageCode"] = languageCode, ["MissingCount"] = missing.Count, ["Missing"] = new JArray(missing) };
        });
    }
}
