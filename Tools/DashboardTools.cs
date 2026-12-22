using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>System dashboards (systemform type 0) and system charts (savedqueryvisualization).</summary>
    [McpServerToolType]
    public sealed class DashboardTools : CrmToolBase
    {
        public DashboardTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        // ---------- Dashboards ----------

        [McpServerTool(Name = "list_dashboards", ReadOnly = true, Idempotent = true)]
        [Description("List system dashboards (name, id, default, managed).")]
        public string ListDashboards([Description("Substring of the name.")] string nameContains = null) => Run(() =>
        {
            var q = new QueryExpression("systemform") { ColumnSet = new ColumnSet("name", "description", "isdefault", "ismanaged", "objecttypecode", "publishedon") };
            q.Criteria.AddCondition("type", ConditionOperator.Equal, 0);
            if (!string.IsNullOrWhiteSpace(nameContains)) q.Criteria.AddCondition("name", ConditionOperator.Like, "%" + nameContains.Trim() + "%");
            q.Orders.Add(new OrderExpression("name", OrderType.Ascending));
            return new JArray(Conn.RetrieveMultiple(q).Entities.Select(d => new JObject
            {
                ["Id"] = d.Id,
                ["Name"] = d.GetAttributeValue<string>("name"),
                ["Description"] = d.GetAttributeValue<string>("description"),
                ["Default"] = d.GetAttributeValue<bool>("isdefault"),
                ["Managed"] = d.GetAttributeValue<bool>("ismanaged"),
                ["PublishedOn"] = d.GetAttributeValue<DateTime?>("publishedon")
            }));
        });

        [McpServerTool(Name = "get_dashboard", ReadOnly = true, Idempotent = true)]
        [Description("Get a dashboard's FormXML (layout, charts, lists, iframes). Large XML is written to a file.")]
        public string GetDashboard(
            [Description("Dashboard id.")] string dashboardId,
            [Description("Optional .xml path to save to.")] string saveTo = null) => Run(() =>
        {
            var d = Conn.Retrieve("systemform", ParseGuid(dashboardId, nameof(dashboardId)), new ColumnSet("name", "formxml", "type"));
            if (d.GetAttributeValue<OptionSetValue>("type")?.Value != 0) throw new ArgumentException("That form is not a dashboard (use get_form_xml for entity forms).");
            return XmlResult(d.Id, d.GetAttributeValue<string>("name"), d.GetAttributeValue<string>("formxml"), "FormXml", saveTo, "dashboard");
        });

        [McpServerTool(Name = "create_dashboard")]
        [Description("Create a system dashboard from FormXML (inline or file) and publish it. Tip: get_dashboard on an existing one gives a layout to start from.")]
        public string CreateDashboard(
            [Description("Dashboard name.")] string name,
            [Description("FormXML.")] string formXml = null,
            [Description("Path of a file with the FormXML.")] string formXmlFile = null,
            [Description("Description.")] string description = null,
            [Description("Solution (defaults to the profile's default solution).")] string solutionUniqueName = null) => Write("create_dashboard", () =>
        {
            var xml = ReadXml(formXml, formXmlFile, "form");
            var id = Conn.Create(new Entity("systemform")
            {
                ["name"] = name,
                ["description"] = description,
                ["type"] = new OptionSetValue(0),
                ["objecttypecode"] = "none",
                ["formxml"] = xml
            }, Conn.ResolveSolution(solutionUniqueName));
            PublishDashboard(id);
            return new JObject { ["Id"] = id, ["Name"] = name, ["Published"] = true };
        });

        [McpServerTool(Name = "update_dashboard")]
        [Description("Replace a dashboard's FormXML and/or rename it, then publish.")]
        public string UpdateDashboard(
            [Description("Dashboard id.")] string dashboardId,
            [Description("New FormXML.")] string formXml = null,
            [Description("Path of a file with the FormXML.")] string formXmlFile = null,
            [Description("New name.")] string name = null,
            [Description("New description.")] string description = null) => Write("update_dashboard", () =>
        {
            var id = ParseGuid(dashboardId, nameof(dashboardId));
            var u = new Entity("systemform", id);
            if (formXml != null || formXmlFile != null) u["formxml"] = ReadXml(formXml, formXmlFile, "form");
            if (name != null) u["name"] = name;
            if (description != null) u["description"] = description;
            if (u.Attributes.Count == 0) throw new ArgumentException("Nothing to change.");
            Conn.Update(u);
            PublishDashboard(id);
            return new JObject { ["Id"] = id, ["Changed"] = new JArray(u.Attributes.Keys), ["Published"] = true };
        });

        // ---------- Charts ----------

        [McpServerTool(Name = "list_charts", ReadOnly = true, Idempotent = true)]
        [Description("List system charts, optionally for one entity.")]
        public string ListCharts([Description("Entity logical name.")] string entity = null) => Run(() =>
        {
            var q = new QueryExpression("savedqueryvisualization") { ColumnSet = new ColumnSet("name", "primaryentitytypecode", "isdefault", "ismanaged", "description") };
            if (!string.IsNullOrWhiteSpace(entity)) q.Criteria.AddCondition("primaryentitytypecode", ConditionOperator.Equal, entity.Trim().ToLowerInvariant());
            q.Orders.Add(new OrderExpression("name", OrderType.Ascending));
            return new JArray(Conn.RetrieveMultiple(q).Entities.Select(c => new JObject
            {
                ["Id"] = c.Id,
                ["Name"] = c.GetAttributeValue<string>("name"),
                ["Entity"] = c.GetAttributeValue<string>("primaryentitytypecode"),
                ["Default"] = c.GetAttributeValue<bool>("isdefault"),
                ["Managed"] = c.GetAttributeValue<bool>("ismanaged")
            }));
        });

        [McpServerTool(Name = "get_chart", ReadOnly = true, Idempotent = true)]
        [Description("Get a system chart's data description (fetch with grouping/aggregation) and presentation description (chart type, series, colors).")]
        public string GetChart([Description("Chart id.")] string chartId) => Run(() =>
        {
            var c = Conn.Retrieve("savedqueryvisualization", ParseGuid(chartId, nameof(chartId)), new ColumnSet("name", "primaryentitytypecode", "datadescription", "presentationdescription", "description"));
            return new JObject
            {
                ["Id"] = c.Id,
                ["Name"] = c.GetAttributeValue<string>("name"),
                ["Entity"] = c.GetAttributeValue<string>("primaryentitytypecode"),
                ["Description"] = c.GetAttributeValue<string>("description"),
                ["DataDescription"] = c.GetAttributeValue<string>("datadescription"),
                ["PresentationDescription"] = c.GetAttributeValue<string>("presentationdescription")
            };
        });

        [McpServerTool(Name = "create_chart")]
        [Description("Create a system chart for an entity from its data description (<datadefinition> with fetch and category/measure) and presentation " +
                     "description (<Chart> XML). Tip: copy an existing chart with get_chart and change it.")]
        public string CreateChart(
            [Description("Entity logical name.")] string entity,
            [Description("Chart name.")] string name,
            [Description("Data description XML.")] string dataDescription,
            [Description("Presentation description XML.")] string presentationDescription,
            [Description("Description.")] string description = null,
            [Description("Solution (defaults to the profile's default solution).")] string solutionUniqueName = null) => Write("create_chart", () =>
        {
            CheckXml(dataDescription, "dataDescription");
            CheckXml(presentationDescription, "presentationDescription");
            var e = entity.Trim().ToLowerInvariant();
            var id = Conn.Create(new Entity("savedqueryvisualization")
            {
                ["primaryentitytypecode"] = e,
                ["name"] = name,
                ["description"] = description,
                ["datadescription"] = dataDescription,
                ["presentationdescription"] = presentationDescription
            }, Conn.ResolveSolution(solutionUniqueName));
            PublishEntity(e);
            return new JObject { ["Id"] = id, ["Name"] = name, ["Entity"] = e, ["Published"] = true };
        });

        [McpServerTool(Name = "update_chart")]
        [Description("Change a system chart's name, description, data description or presentation description, then publish its entity.")]
        public string UpdateChart(
            [Description("Chart id.")] string chartId,
            [Description("New name.")] string name = null,
            [Description("New data description XML.")] string dataDescription = null,
            [Description("New presentation description XML.")] string presentationDescription = null,
            [Description("New description.")] string description = null) => Write("update_chart", () =>
        {
            var id = ParseGuid(chartId, nameof(chartId));
            var u = new Entity("savedqueryvisualization", id);
            if (name != null) u["name"] = name;
            if (description != null) u["description"] = description;
            if (dataDescription != null) { CheckXml(dataDescription, "dataDescription"); u["datadescription"] = dataDescription; }
            if (presentationDescription != null) { CheckXml(presentationDescription, "presentationDescription"); u["presentationdescription"] = presentationDescription; }
            if (u.Attributes.Count == 0) throw new ArgumentException("Nothing to change.");
            Conn.Update(u);
            var e = Conn.Retrieve("savedqueryvisualization", id, new ColumnSet("primaryentitytypecode")).GetAttributeValue<string>("primaryentitytypecode");
            PublishEntity(e);
            return new JObject { ["Id"] = id, ["Changed"] = new JArray(u.Attributes.Keys), ["Published"] = true };
        });

        // ---------- helpers ----------

        private void PublishDashboard(Guid id) =>
            Conn.Execute(new PublishXmlRequest { ParameterXml = $"<importexportxml><dashboards><dashboard>{{{id}}}</dashboard></dashboards></importexportxml>" });

        private void PublishEntity(string entity) =>
            Conn.Execute(new PublishXmlRequest { ParameterXml = $"<importexportxml><entities><entity>{entity}</entity></entities></importexportxml>" });

        private static string ReadXml(string xml, string file, string rootName)
        {
            if (!string.IsNullOrWhiteSpace(file))
            {
                var p = Path.GetFullPath(Environment.ExpandEnvironmentVariables(file));
                if (!File.Exists(p)) throw new FileNotFoundException("File not found.", p);
                xml = File.ReadAllText(p);
            }
            if (string.IsNullOrWhiteSpace(xml)) throw new ArgumentException("XML is required (inline or file).");
            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch (Exception ex) { throw new ArgumentException("The XML is not valid: " + ex.Message); }
            if (doc.Root?.Name.LocalName != rootName) throw new ArgumentException($"The root element must be <{rootName}>.");
            return doc.ToString(SaveOptions.DisableFormatting);
        }

        private static void CheckXml(string xml, string name)
        {
            try { XDocument.Parse(xml); }
            catch (Exception ex) { throw new ArgumentException($"{name} is not valid XML: {ex.Message}"); }
        }

        private JObject XmlResult(Guid id, string name, string xml, string key, string saveTo, string prefix)
        {
            var r = new JObject { ["Id"] = id, ["Name"] = name };
            if (!string.IsNullOrWhiteSpace(saveTo) || (xml?.Length ?? 0) > 100_000)
            {
                var path = string.IsNullOrWhiteSpace(saveTo) ? Path.Combine(Conn.OutputDirectory, $"{prefix}-{id}.xml") : Path.GetFullPath(Environment.ExpandEnvironmentVariables(saveTo));
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, xml ?? string.Empty);
                r["File"] = path;
            }
            else r[key] = xml;
            return r;
        }
    }
}
