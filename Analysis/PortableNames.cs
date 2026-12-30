using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Analysis
{
    /// <summary>
    /// Names for the references that can have another GUID in each organization (messages, message filters, privileges, parents),
    /// so two organizations are compared by what a component points at. Lookups are read once per snapshot.
    /// </summary>
    public sealed class PortableNames
    {
        private readonly Lazy<Dictionary<Guid, string>> _privileges, _filters;

        public PortableNames(CrmConnection c)
        {
            _privileges = new Lazy<Dictionary<Guid, string>>(() => c.RetrieveAll(new QueryExpression("privilege") { ColumnSet = new ColumnSet("name") })
                .ToDictionary(p => p.Id, p => p.GetAttributeValue<string>("name")));
            _filters = new Lazy<Dictionary<Guid, string>>(() => c.RetrieveAll(new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet("primaryobjecttypecode", "secondaryobjecttypecode") })
                .ToDictionary(f => f.Id, f => f.GetAttributeValue<string>("primaryobjecttypecode") + "/" + f.GetAttributeValue<string>("secondaryobjecttypecode")));
        }

        public string Privilege(Guid id) => _privileges.Value.TryGetValue(id, out var n) && n != null ? n : id.ToString().ToLowerInvariant();

        /// <summary>Adds the named references of a component record to its snapshot data.</summary>
        public void Describe(int type, Entity r, JObject data)
        {
            string Name(string column) => r.GetAttributeValue<EntityReference>(column)?.Name;
            switch (type)
            {
                case 26:
                    if (r.GetAttributeValue<string>("layoutxml") is string layout && layout.Length > 0)
                        data["layoutxmlPortableSha256"] = DeploymentSnapshot.Sha256(Encoding.UTF8.GetBytes(DeploymentSnapshot.NormalizeXml(PortableLayout(layout))));
                    break;
                case 90:
                    if (Name("pluginassemblyid") is string assembly) data["assembly"] = assembly;
                    break;
                case 92:
                    var filter = r.GetAttributeValue<EntityReference>("sdkmessagefilterid");
                    string tables = null;
                    if (Name("sdkmessageid") is string message && Name("eventhandler") is string handler && (filter == null || _filters.Value.TryGetValue(filter.Id, out tables)))
                        data["registration"] = $"{message} of {tables ?? "any table"} -> {handler}";
                    break;
                case 93:
                    if (Name("sdkmessageprocessingstepid") is string step) data["step"] = step;
                    break;
            }
        }

        /// <summary>A view's layout without the table's object type code, which CRM numbers differently in each organization for custom tables.</summary>
        public static string PortableLayout(string layoutXml)
        {
            try
            {
                var root = XElement.Parse(layoutXml);
                if (root.Name.LocalName == "grid") root.Attribute("object")?.Remove();
                return root.ToString(SaveOptions.DisableFormatting);
            }
            catch (System.Xml.XmlException) { return layoutXml; }
        }
    }
}
