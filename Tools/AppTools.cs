using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    /// <summary>Site maps and model-driven apps (app modules).</summary>
    [McpServerToolType]
    public sealed class AppTools : CrmToolBase
    {
        private static readonly Dictionary<string, string> ComponentEntities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["entity"] = "entity", ["table"] = "entity",
            ["view"] = "savedquery", ["savedquery"] = "savedquery",
            ["form"] = "systemform", ["dashboard"] = "systemform", ["systemform"] = "systemform",
            ["chart"] = "savedqueryvisualization", ["savedqueryvisualization"] = "savedqueryvisualization",
            ["sitemap"] = "sitemap",
            ["bpf"] = "workflow", ["businessprocessflow"] = "workflow", ["workflow"] = "workflow"
        };

        public AppTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        // ---------- Site maps ----------

        [McpServerTool(Name = "list_sitemaps", ReadOnly = true, Idempotent = true)]
        [Description("List site maps: the default (classic) site map and app site maps.")]
        public string ListSitemaps() => Run(() =>
        {
            var q = new QueryExpression("sitemap") { ColumnSet = new ColumnSet("sitemapname", "sitemapnameunique", "isappaware", "ismanaged", "modifiedon") };
            return new JArray(Conn.RetrieveMultiple(q).Entities.Select(s => new JObject
            {
                ["Id"] = s.Id,
                ["Name"] = s.GetAttributeValue<string>("sitemapname"),
                ["UniqueName"] = s.GetAttributeValue<string>("sitemapnameunique"),
                ["AppSiteMap"] = s.GetAttributeValue<bool>("isappaware"),
                ["Managed"] = s.GetAttributeValue<bool>("ismanaged"),
                ["ModifiedOn"] = s.GetAttributeValue<DateTime?>("modifiedon")
            }));
        });

        [McpServerTool(Name = "get_sitemap", ReadOnly = true, Idempotent = true)]
        [Description("Get a site map's XML (areas, groups, subareas). Omit the id for the default site map. Large XML is written to a file.")]
        public string GetSitemap(
            [Description("Site map id or unique name; omit for the default site map.")] string sitemap = null,
            [Description("Optional .xml path to save to.")] string saveTo = null) => Run(() =>
        {
            var s = FindSitemap(sitemap, new ColumnSet("sitemapname", "sitemapxml", "isappaware"));
            var xml = s.GetAttributeValue<string>("sitemapxml") ?? string.Empty;
            var doc = XDocument.Parse(xml);
            var result = new JObject
            {
                ["Id"] = s.Id,
                ["Name"] = s.GetAttributeValue<string>("sitemapname"),
                ["Areas"] = new JArray(doc.Descendants("Area").Select(a => (string)a.Attribute("Id"))),
                ["SubAreas"] = doc.Descendants("SubArea").Count()
            };
            if (!string.IsNullOrWhiteSpace(saveTo) || xml.Length > 100_000)
            {
                var path = string.IsNullOrWhiteSpace(saveTo) ? Path.Combine(Conn.OutputDirectory, $"sitemap-{s.Id}.xml") : Path.GetFullPath(Environment.ExpandEnvironmentVariables(saveTo));
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, xml);
                result["File"] = path;
            }
            else result["SiteMapXml"] = xml;
            return result;
        });

        [McpServerTool(Name = "update_sitemap")]
        [Description("Replace a site map's XML (inline or from a file) and publish it. Read it with get_sitemap first and send the whole edited <SiteMap>.")]
        public string UpdateSitemap(
            [Description("Site map id or unique name; omit for the default site map.")] string sitemap = null,
            [Description("The complete <SiteMap> XML.")] string sitemapXml = null,
            [Description("Path of a file with the <SiteMap> XML.")] string sitemapFile = null) => Write("update_sitemap", () =>
        {
            if (!string.IsNullOrWhiteSpace(sitemapFile))
            {
                var p = Path.GetFullPath(Environment.ExpandEnvironmentVariables(sitemapFile));
                if (!File.Exists(p)) throw new FileNotFoundException("Site map file not found.", p);
                sitemapXml = File.ReadAllText(p);
            }
            if (string.IsNullOrWhiteSpace(sitemapXml)) throw new ArgumentException("Pass sitemapXml or sitemapFile.");
            XDocument doc;
            try { doc = XDocument.Parse(sitemapXml); }
            catch (Exception ex) { throw new ArgumentException("The site map is not valid XML: " + ex.Message); }
            if (doc.Root?.Name.LocalName != "SiteMap") throw new ArgumentException("The root element must be <SiteMap>.");
            var dupes = doc.Descendants().Where(e => e.Attribute("Id") != null).GroupBy(e => e.Name.LocalName + ":" + (string)e.Attribute("Id")).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (dupes.Count > 0) throw new ArgumentException("Duplicate ids in the site map: " + string.Join(", ", dupes));

            var s = FindSitemap(sitemap, new ColumnSet("sitemapname"));
            Conn.Update(new Entity("sitemap", s.Id) { ["sitemapxml"] = doc.ToString(SaveOptions.DisableFormatting) });
            Conn.Execute(new PublishXmlRequest { ParameterXml = $"<importexportxml><sitemaps><sitemap>{{{s.Id}}}</sitemap></sitemaps></importexportxml>" });
            return new JObject { ["Id"] = s.Id, ["Updated"] = true, ["Published"] = true };
        });

        // ---------- Apps ----------

        [McpServerTool(Name = "list_apps", ReadOnly = true, Idempotent = true)]
        [Description("List model-driven apps (app modules): name, unique name, id, when published.")]
        public string ListApps() => Run(() =>
        {
            var q = new QueryExpression("appmodule") { ColumnSet = new ColumnSet("name", "uniquename", "description", "publishedon", "ismanaged", "appmoduleidunique") };
            q.Orders.Add(new OrderExpression("name", OrderType.Ascending));
            return new JArray(Conn.RetrieveMultiple(q).Entities.Select(a => new JObject
            {
                ["Id"] = a.Id,
                ["Name"] = a.GetAttributeValue<string>("name"),
                ["UniqueName"] = a.GetAttributeValue<string>("uniquename"),
                ["Description"] = a.GetAttributeValue<string>("description"),
                ["PublishedOn"] = a.GetAttributeValue<DateTime?>("publishedon"),
                ["Managed"] = a.GetAttributeValue<bool>("ismanaged")
            }));
        });

        [McpServerTool(Name = "get_app_components", ReadOnly = true, Idempotent = true)]
        [Description("List what an app contains: entities, views, forms, dashboards, charts, site map and business process flows.")]
        public string GetAppComponents([Description("App id or unique name.")] string app) => Run(() =>
        {
            var a = FindApp(app, new ColumnSet("name", "appmoduleidunique"));
            var q = new QueryExpression("appmodulecomponent") { ColumnSet = new ColumnSet("componenttype", "objectid", "rootcomponentbehavior") };
            q.Criteria.AddCondition("appmoduleidunique", ConditionOperator.Equal, a.GetAttributeValue<Guid>("appmoduleidunique"));
            var rows = Conn.RetrieveMultiple(q).Entities;
            return new JObject
            {
                ["App"] = a.GetAttributeValue<string>("name"),
                ["Components"] = new JArray(rows.Select(r => new JObject
                {
                    ["Type"] = ComponentTypeName(r.GetAttributeValue<OptionSetValue>("componenttype")?.Value),
                    ["ObjectId"] = r.GetAttributeValue<Guid>("objectid")
                }))
            };
        });

        [McpServerTool(Name = "add_app_components")]
        [Description("Add components to an app. Each item: {\"type\":\"entity|view|form|dashboard|chart|sitemap|bpf\", \"id\":\"guid\"} or, for entities, " +
                     "{\"type\":\"entity\",\"name\":\"account\"}. Run validate_app and publish_app afterwards.")]
        public string AddAppComponents(
            [Description("App id or unique name.")] string app,
            [Description("JSON array of components.")] JsonElement components) =>
            Write("add_app_components", () => ChangeComponents("AddAppComponents", app, components));

        [McpServerTool(Name = "remove_app_components")]
        [Description("Remove components from an app (same item format as add_app_components).")]
        public string RemoveAppComponents(
            [Description("App id or unique name.")] string app,
            [Description("JSON array of components.")] JsonElement components) =>
            Write("remove_app_components", () => ChangeComponents("RemoveAppComponents", app, components));

        [McpServerTool(Name = "validate_app", ReadOnly = true, Idempotent = true)]
        [Description("Validate an app before publishing: lists missing dependencies, errors and warnings (e.g. an entity without a form or view).")]
        public string ValidateApp([Description("App id or unique name.")] string app) => Run(() =>
        {
            var a = FindApp(app, new ColumnSet("name"));
            var req = new OrganizationRequest("ValidateApp") { ["AppModuleId"] = a.Id };
            var resp = Conn.Execute(req);
            return Json.Serialize(resp.Results.Values.FirstOrDefault());
        });

        [McpServerTool(Name = "publish_app")]
        [Description("Publish an app so users see its changes.")]
        public string PublishApp([Description("App id or unique name.")] string app) => Write("publish_app", () =>
        {
            var a = FindApp(app, new ColumnSet("name"));
            Conn.Execute(new PublishXmlRequest { ParameterXml = $"<importexportxml><appmodules><appmodule>{{{a.Id}}}</appmodule></appmodules></importexportxml>" });
            return new JObject { ["Published"] = a.GetAttributeValue<string>("name") };
        });

        // ---------- helpers ----------

        private JObject ChangeComponents(string message, string app, JsonElement components)
        {
            var a = FindApp(app, new ColumnSet("name"));
            var arr = JsonArg.ToToken(components) as JArray ?? throw new ArgumentException("components must be a JSON array.");
            var refs = new EntityReferenceCollection();
            foreach (var item in arr.OfType<JObject>())
            {
                var type = (string)item["type"] ?? throw new ArgumentException("Each component needs a type.");
                if (!ComponentEntities.TryGetValue(type.Trim(), out var logical)) throw new ArgumentException($"Unknown component type '{type}'.");
                Guid id;
                var idText = (string)item["id"];
                if (!string.IsNullOrWhiteSpace(idText)) id = ParseGuid(idText, "id");
                else if (logical == "entity" && (string)item["name"] != null)
                    id = Conn.GetEntityMetadata((string)item["name"]).MetadataId ?? throw new ArgumentException($"Entity '{item["name"]}' not found.");
                else throw new ArgumentException("Each component needs an id (entities can use name instead).");
                refs.Add(new EntityReference(logical, id));
            }
            if (refs.Count == 0) throw new ArgumentException("No components given.");
            Conn.Execute(new OrganizationRequest(message) { ["AppId"] = a.Id, ["Components"] = refs });
            return new JObject { ["App"] = a.GetAttributeValue<string>("name"), ["Message"] = message, ["Components"] = refs.Count, ["Next"] = "validate_app, then publish_app" };
        }

        private Entity FindSitemap(string sitemap, ColumnSet columns)
        {
            if (!string.IsNullOrWhiteSpace(sitemap) && Guid.TryParse(sitemap.Trim(), out var id)) return Conn.Retrieve("sitemap", id, columns);
            var q = new QueryExpression("sitemap") { ColumnSet = columns, TopCount = 2 };
            if (string.IsNullOrWhiteSpace(sitemap)) q.Criteria.AddCondition("isappaware", ConditionOperator.Equal, false);
            else q.Criteria.AddCondition("sitemapnameunique", ConditionOperator.Equal, sitemap.Trim());
            var found = Conn.RetrieveMultiple(q).Entities;
            if (found.Count == 0) throw new ArgumentException(string.IsNullOrWhiteSpace(sitemap) ? "Default site map not found." : $"Site map '{sitemap}' not found.");
            return found[0];
        }

        private Entity FindApp(string app, ColumnSet columns)
        {
            if (string.IsNullOrWhiteSpace(app)) throw new ArgumentException("App id or unique name is required.");
            if (Guid.TryParse(app.Trim(), out var id)) return Conn.Retrieve("appmodule", id, columns);
            var q = new QueryExpression("appmodule") { ColumnSet = columns, TopCount = 1 };
            q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, app.Trim());
            return Conn.RetrieveMultiple(q).Entities.FirstOrDefault() ?? throw new ArgumentException($"App '{app}' not found.");
        }

        private static string ComponentTypeName(int? v)
        {
            switch (v)
            {
                case 1: return "Entity";
                case 26: return "View";
                case 29: return "BusinessProcessFlow";
                case 59: return "Chart";
                case 60: return "Form/Dashboard";
                case 62: return "SiteMap";
                default: return v?.ToString();
            }
        }
    }
}
