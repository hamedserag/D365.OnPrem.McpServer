using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>SSRS reports stored in CRM (report, reportentity, reportcategory, reportvisibility).</summary>
    [McpServerToolType]
    public sealed class ReportTools : CrmToolBase
    {
        public ReportTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "list_reports", ReadOnly = true, Idempotent = true)]
        [Description("List reports: name, file name, type, language, related entities.")]
        public string ListReports([Description("Substring of the name.")] string nameContains = null) => Run(() =>
        {
            var q = new QueryExpression("report") { ColumnSet = new ColumnSet("name", "filename", "reporttypecode", "languagecode", "description", "ismanaged", "modifiedon", "iscustomreport") };
            if (!string.IsNullOrWhiteSpace(nameContains)) q.Criteria.AddCondition("name", ConditionOperator.Like, "%" + nameContains.Trim() + "%");
            q.Orders.Add(new OrderExpression("name", OrderType.Ascending));
            var reports = Conn.RetrieveMultiple(q).Entities;
            var links = new List<Entity>();
            if (reports.Count > 0)
            {
                var lq = new QueryExpression("reportentity") { ColumnSet = new ColumnSet("reportid", "objecttypecode") };
                lq.Criteria.AddCondition("reportid", ConditionOperator.In, reports.Select(r => (object)r.Id).ToArray());
                links = Conn.RetrieveMultiple(lq).Entities.ToList();
            }
            return new JArray(reports.Select(r => new JObject
            {
                ["Id"] = r.Id,
                ["Name"] = r.GetAttributeValue<string>("name"),
                ["FileName"] = r.GetAttributeValue<string>("filename"),
                ["Type"] = TypeName(r.GetAttributeValue<OptionSetValue>("reporttypecode")?.Value),
                ["Language"] = r.GetAttributeValue<int?>("languagecode"),
                ["Custom"] = r.GetAttributeValue<bool>("iscustomreport"),
                ["Managed"] = r.GetAttributeValue<bool>("ismanaged"),
                ["Entities"] = new JArray(links.Where(l => l.GetAttributeValue<EntityReference>("reportid")?.Id == r.Id).Select(l => l.GetAttributeValue<string>("objecttypecode")).Distinct())
            }));
        });

        [McpServerTool(Name = "download_report", ReadOnly = true, Idempotent = true)]
        [Description("Save a report's RDL to a local .rdl file, to edit it in Report Builder or by Claude.")]
        public string DownloadReport(
            [Description("Report id.")] string reportId,
            [Description("Output .rdl path (defaults to the server output directory).")] string outputPath = null) => Run(() =>
        {
            var r = Conn.Retrieve("report", ParseGuid(reportId, nameof(reportId)), new ColumnSet("name", "bodytext", "filename"));
            var body = r.GetAttributeValue<string>("bodytext") ?? throw new InvalidOperationException("This report has no RDL body (it may be a linked or file report).");
            var fileName = r.GetAttributeValue<string>("filename") ?? (r.GetAttributeValue<string>("name") + ".rdl");
            foreach (var c in Path.GetInvalidFileNameChars()) fileName = fileName.Replace(c, '_');
            string path;
            if (string.IsNullOrWhiteSpace(outputPath)) path = Path.Combine(Conn.OutputDirectory, fileName);
            else
            {
                path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputPath));
                if (Directory.Exists(path) || path.EndsWith("\\") || path.EndsWith("/")) path = Path.Combine(path, fileName);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, body);
            return new JObject { ["Id"] = r.Id, ["Name"] = r.GetAttributeValue<string>("name"), ["File"] = path };
        });

        [McpServerTool(Name = "upload_report")]
        [Description("Upload an SSRS report (.rdl) as a new report, or replace an existing report's RDL. Optionally set related entities, categories, " +
                     "where it shows (Reports area, forms, lists) and language. Fetch-based reports are the norm; SQL-based ones need the on-prem data source.")]
        public string UploadReport(
            [Description("Path to the .rdl file.")] string rdlFile,
            [Description("Report name (required for new reports).")] string name = null,
            [Description("Existing report id to replace (omit to create).")] string reportId = null,
            [Description("Description.")] string description = null,
            [Description("Related entity logical names, e.g. [\"incident\"].")] string[] entities = null,
            [Description("Category codes: 1 Sales, 2 Service, 3 Marketing, 4 Administrative.")] int[] categories = null,
            [Description("Where it appears: ReportsArea, Forms, Lists (default ReportsArea).")] string[] displayIn = null,
            [Description("Language code, or -1 for all languages (default -1).")] int languageCode = -1,
            [Description("Solution (defaults to the profile's default solution).")] string solutionUniqueName = null) => Write("upload_report", () =>
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(rdlFile));
            if (!File.Exists(path)) throw new FileNotFoundException("RDL file not found.", path);
            var body = File.ReadAllText(path);
            try { if (XDocument.Parse(body).Root?.Name.LocalName != "Report") throw new ArgumentException("The file is not an RDL report (root element must be <Report>)."); }
            catch (System.Xml.XmlException ex) { throw new ArgumentException("The RDL is not valid XML: " + ex.Message); }
            var solution = Conn.ResolveSolution(solutionUniqueName);

            Guid id;
            var created = false;
            if (!string.IsNullOrWhiteSpace(reportId))
            {
                id = ParseGuid(reportId, nameof(reportId));
                var u = new Entity("report", id) { ["bodytext"] = body, ["filename"] = Path.GetFileName(path) };
                if (name != null) u["name"] = name;
                if (description != null) u["description"] = description;
                Conn.Update(u);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name is required for a new report.");
                id = Conn.Create(new Entity("report")
                {
                    ["name"] = name,
                    ["description"] = description,
                    ["bodytext"] = body,
                    ["filename"] = Path.GetFileName(path),
                    ["reporttypecode"] = new OptionSetValue(1),
                    ["languagecode"] = languageCode,
                    ["ispersonal"] = false
                }, solution);
                created = true;
            }

            var added = new JObject();
            if (entities != null && entities.Length > 0)
            {
                var existing = Children("reportentity", id, "objecttypecode").Select(v => v.ToString()).ToList();
                var list = new JArray();
                foreach (var e in entities.Select(x => x.Trim().ToLowerInvariant()).Distinct().Where(e => !existing.Contains(e)))
                {
                    Conn.GetEntityMetadata(e); // validates the name
                    Conn.Create(new Entity("reportentity") { ["reportid"] = new EntityReference("report", id), ["objecttypecode"] = e, ["isfilterable"] = true });
                    list.Add(e);
                }
                added["Entities"] = list;
            }
            if (categories != null && categories.Length > 0)
            {
                var existing = Children("reportcategory", id, "categorycode").Select(v => ((OptionSetValue)v).Value).ToList();
                var list = new JArray();
                foreach (var c in categories.Distinct().Where(c => !existing.Contains(c)))
                {
                    Conn.Create(new Entity("reportcategory") { ["reportid"] = new EntityReference("report", id), ["categorycode"] = new OptionSetValue(c) });
                    list.Add(c);
                }
                added["Categories"] = list;
            }
            var shows = (displayIn == null || displayIn.Length == 0) && created ? new[] { "ReportsArea" } : displayIn ?? new string[0];
            if (shows.Length > 0)
            {
                var existing = Children("reportvisibility", id, "visibilitycode").Select(v => ((OptionSetValue)v).Value).ToList();
                var list = new JArray();
                foreach (var code in shows.Select(VisibilityCode).Distinct().Where(c => !existing.Contains(c)))
                {
                    Conn.Create(new Entity("reportvisibility") { ["reportid"] = new EntityReference("report", id), ["visibilitycode"] = new OptionSetValue(code) });
                    list.Add(code);
                }
                added["DisplayIn"] = list;
            }
            return new JObject { ["Id"] = id, ["Action"] = created ? "Created" : "Updated", ["Added"] = added };
        });

        private IEnumerable<object> Children(string entity, Guid reportId, string column)
        {
            var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(column) };
            q.Criteria.AddCondition("reportid", ConditionOperator.Equal, reportId);
            return Conn.RetrieveMultiple(q).Entities.Where(e => e.Contains(column)).Select(e => e[column]).ToList();
        }

        private static int VisibilityCode(string s)
        {
            switch ((s ?? string.Empty).Trim().ToLowerInvariant().Replace(" ", string.Empty))
            {
                case "reportsarea": case "reports": case "1": return 1;
                case "forms": case "form": case "2": return 2;
                case "lists": case "list": case "grid": case "3": return 3;
                default: throw new ArgumentException("displayIn values: ReportsArea, Forms, Lists.");
            }
        }

        private static string TypeName(int? v) => v == 1 ? "ReportingServices" : v == 2 ? "OtherFile" : v == 3 ? "Link" : v?.ToString();
    }
}
