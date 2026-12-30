using System;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    [McpServerToolType]
    public sealed class RecordTools : CrmToolBase
    {
        public RecordTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "query_records", ReadOnly = true, Idempotent = true)]
        [Description("Query records with FetchXML (works for data and for customization tables such as systemform, savedquery, webresource, sdkmessageprocessingstep, plugintype, role, workflow). " +
                     "Returns attributes plus formatted values.")]
        public string QueryRecords(
            [Description("FetchXML query.")] string fetchXml,
            [Description("Page number (1-based) for paging; combine with pagingCookie from the previous page.")] int? page = null,
            [Description("Records per page (max 5000).")] int? pageSize = null,
            [Description("Paging cookie returned by the previous page.")] string pagingCookie = null, [Description(ProfileHelp)] string profile = null)
        {
            return Run(profile, () =>
            {
                var doc = XDocument.Parse(fetchXml);
                var fetch = doc.Root ?? throw new ArgumentException("Invalid FetchXML.");
                if (page.HasValue) fetch.SetAttributeValue("page", page.Value);
                if (pageSize.HasValue) fetch.SetAttributeValue("count", Math.Min(pageSize.Value, 5000));
                if (!string.IsNullOrEmpty(pagingCookie)) fetch.SetAttributeValue("paging-cookie", pagingCookie);
                return Conn.RetrieveMultiple(new FetchExpression(doc.ToString(SaveOptions.DisableFormatting)));
            });
        }

        [McpServerTool(Name = "retrieve_record", ReadOnly = true, Idempotent = true)]
        [Description("Retrieve a record by id.")]
        public string RetrieveRecord(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("Record GUID.")] string id,
            [Description("Columns to return; omit for all columns.")] string[] columns = null)
        {
            return Run(() => Conn.Retrieve(entityLogicalName.Trim().ToLowerInvariant(), ParseGuid(id, nameof(id)),
                columns == null || columns.Length == 0 ? new ColumnSet(true) : new ColumnSet(columns.Select(c => c.Trim().ToLowerInvariant()).ToArray())));
        }

        [McpServerTool(Name = "create_record")]
        [Description("Create a record. Attribute values: lookups as \"entity:guid\" or {\"LogicalName\":..,\"Id\":..}; option sets as int; money/decimal as number; dates as ISO strings. " +
                     "Values are coerced using the entity metadata.")]
        public string CreateRecord(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("Attributes JSON object, e.g. {\"name\":\"Contoso\",\"primarycontactid\":\"contact:00000000-0000-0000-0000-000000000000\",\"industrycode\":1}.")] JsonElement attributes,
            [Description("Optional record id.")] string id = null,
            [Description("Solution unique name, for solution-aware records (e.g. roles, connection roles).")] string solutionUniqueName = null)
        {
            return Write("create_record", () =>
            {
                var entity = ToEntity(entityLogicalName, attributes, id);
                var newId = Conn.Create(entity, string.IsNullOrWhiteSpace(solutionUniqueName) ? null : solutionUniqueName.Trim());
                return new JObject { ["Id"] = newId, ["LogicalName"] = entity.LogicalName };
            });
        }

        [McpServerTool(Name = "update_record")]
        [Description("Update a record's attributes (same value conventions as create_record).")]
        public string UpdateRecord(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("Record GUID.")] string id,
            [Description("Attributes JSON object to change.")] JsonElement attributes,
            [Description("Solution unique name, for solution-aware records.")] string solutionUniqueName = null)
        {
            return Write("update_record", () =>
            {
                var entity = ToEntity(entityLogicalName, attributes, id);
                Conn.Update(entity, string.IsNullOrWhiteSpace(solutionUniqueName) ? null : solutionUniqueName.Trim());
                return new JObject { ["Updated"] = entity.Id, ["LogicalName"] = entity.LogicalName };
            });
        }

        [McpServerTool(Name = "delete_record", Destructive = true)]
        [Description("Delete a record.")]
        public string DeleteRecord(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("Record GUID.")] string id)
        {
            return Write("delete_record", () =>
            {
                Conn.Delete(entityLogicalName.Trim().ToLowerInvariant(), ParseGuid(id, nameof(id)));
                return new JObject { ["Deleted"] = id, ["LogicalName"] = entityLogicalName };
            });
        }

        private Entity ToEntity(string logicalName, JsonElement attributes, string id)
        {
            var attrs = JsonArg.ToObject(attributes, nameof(attributes)) ?? throw new ArgumentException("attributes is required.");
            var o = new JObject { ["LogicalName"] = logicalName.Trim().ToLowerInvariant(), ["Attributes"] = attrs };
            if (!string.IsNullOrWhiteSpace(id)) o["Id"] = ParseGuid(id, nameof(id)).ToString();
            return Json.ToObject<Entity>(o);
        }
    }
}
