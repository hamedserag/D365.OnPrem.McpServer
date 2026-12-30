using System;
using System.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;

namespace D365.OnPrem.McpServer.Backup
{
    /// <summary>What a write request changes, and what to snapshot before it runs.</summary>
    public sealed class WriteInfo
    {
        public string Operation { get; set; }
        public string Target { get; set; }
        /// <summary>True for updates and deletes (something existing changes); creates need no snapshot.</summary>
        public bool ChangesExisting { get; set; }
        public SnapshotKind Kind { get; set; }
        public string EntityName { get; set; }
        public Guid RecordId { get; set; }
        public string ItemName { get; set; }
        public string SolutionZipName { get; set; }
        public byte[] SolutionZip { get; set; }
    }

    public enum SnapshotKind { None, Record, SolutionExport, Entity, Attribute, Relationship, GlobalOptionSet, ImportedSolution, BulkRecords }

    public static class WriteClassifier
    {
        /// <summary>Returns null for requests that do not change anything.</summary>
        public static WriteInfo Describe(OrganizationRequest request)
        {
            if (request == null) return null;
            if (request is ExecuteAsyncRequest ea) return Describe(ea.Request);
            if (request is ExecuteMultipleRequest em)
                return new WriteInfo { Operation = "ExecuteMultiple", Target = em.Requests?.Count + " requests (not snapshotted)", ChangesExisting = false };
            var name = request.RequestName ?? request.GetType().Name;
            if (Sdk.SdkMessageBuilder.IsReadOnlyMessage(name)) return null;
            if (name == "PublishXml" || name == "PublishAllXml")
                return new WriteInfo { Operation = name, Target = PublishTarget(request), ChangesExisting = false };

            switch (request)
            {
                case CreateRequest c:
                    return new WriteInfo { Operation = "Create", Target = c.Target?.LogicalName };
                case UpdateRequest u when u.Target != null:
                    return Record("Update", u.Target.LogicalName, u.Target.Id);
                case DeleteRequest d when d.Target != null:
                    if (d.Target.LogicalName == "solution")
                        return new WriteInfo { Operation = "Delete", Target = "solution " + d.Target.Id, ChangesExisting = true, Kind = SnapshotKind.SolutionExport, RecordId = d.Target.Id };
                    return Record("Delete", d.Target.LogicalName, d.Target.Id);
                case UpdateEntityRequest ue:
                    return Meta("UpdateEntity", SnapshotKind.Entity, ue.Entity?.LogicalName, null);
                case DeleteEntityRequest de:
                    return Meta("DeleteEntity", SnapshotKind.Entity, de.LogicalName, null);
                case UpdateAttributeRequest ua:
                    return Meta("UpdateAttribute", SnapshotKind.Attribute, ua.EntityName, ua.Attribute?.LogicalName ?? ua.Attribute?.SchemaName?.ToLowerInvariant());
                case DeleteAttributeRequest da:
                    return Meta("DeleteAttribute", SnapshotKind.Attribute, da.EntityLogicalName, da.LogicalName);
                case UpdateRelationshipRequest ur:
                    return Meta("UpdateRelationship", SnapshotKind.Relationship, null, ur.Relationship?.SchemaName);
                case DeleteRelationshipRequest dr:
                    return Meta("DeleteRelationship", SnapshotKind.Relationship, null, dr.Name);
                case UpdateOptionSetRequest uo:
                    return Meta("UpdateOptionSet", SnapshotKind.GlobalOptionSet, null, uo.OptionSet?.Name);
                case DeleteOptionSetRequest dos:
                    return Meta("DeleteOptionSet", SnapshotKind.GlobalOptionSet, null, dos.Name);
                case InsertOptionValueRequest io:
                    return OptionValue("InsertOptionValue", io.OptionSetName, io.EntityLogicalName, io.AttributeLogicalName);
                case UpdateOptionValueRequest uov:
                    return OptionValue("UpdateOptionValue", uov.OptionSetName, uov.EntityLogicalName, uov.AttributeLogicalName);
                case DeleteOptionValueRequest dov:
                    return OptionValue("DeleteOptionValue", dov.OptionSetName, dov.EntityLogicalName, dov.AttributeLogicalName);
                case OrderOptionRequest oo:
                    return OptionValue("OrderOption", oo.OptionSetName, oo.EntityLogicalName, oo.AttributeLogicalName);
                case ImportSolutionRequest isr:
                    return new WriteInfo { Operation = "ImportSolution", Target = "solution import", ChangesExisting = true, Kind = SnapshotKind.ImportedSolution, SolutionZip = isr.CustomizationFile };
            }

            // Generic messages that act on one record (SetState, Assign, AddPrivilegesRole, custom actions with a Target...).
            foreach (var key in new[] { "Target", "EntityMoniker", "RoleId" })
            {
                if (!request.Parameters.Contains(key)) continue;
                var v = request.Parameters[key];
                if (v is EntityReference er) return Record(name, er.LogicalName, er.Id);
                if (v is Entity e && e.Id != Guid.Empty) return Record(name, e.LogicalName, e.Id);
                if (v is Guid g && key == "RoleId") return Record(name, "role", g);
            }
            return new WriteInfo { Operation = name, Target = "(no single target)", ChangesExisting = false };
        }

        private static string PublishTarget(OrganizationRequest request)
        {
            var xml = request.Parameters.Contains("ParameterXml") ? request.Parameters["ParameterXml"] as string : null;
            if (string.IsNullOrEmpty(xml)) return "all customizations";
            try
            {
                var items = System.Xml.Linq.XElement.Parse(xml).Elements().SelectMany(g => g.Elements()).Select(e => e.Name.LocalName + " " + e.Value).ToList();
                return string.Join(", ", items.Take(10)) + (items.Count > 10 ? $" and {items.Count - 10} more" : string.Empty);
            }
            catch (System.Xml.XmlException) { return "selected components"; }
        }

        /// <summary>The changes inside an ExecuteMultiple or ExecuteTransaction request; empty for anything else.</summary>
        public static System.Collections.Generic.IList<WriteInfo> Batch(OrganizationRequest request)
        {
            if (request is ExecuteAsyncRequest ea) request = ea.Request;
            var inner = request is ExecuteMultipleRequest em ? em.Requests : request is ExecuteTransactionRequest et ? et.Requests : null;
            return inner == null ? new WriteInfo[0] : inner.Select(Describe).Where(w => w != null && w.ChangesExisting && w.Kind != SnapshotKind.None).ToArray();
        }

        private static WriteInfo Record(string op, string entity, Guid id) => new WriteInfo
        {
            Operation = op,
            Target = $"{entity} {id}",
            ChangesExisting = id != Guid.Empty,
            Kind = id != Guid.Empty ? SnapshotKind.Record : SnapshotKind.None,
            EntityName = entity,
            RecordId = id
        };

        private static WriteInfo Meta(string op, SnapshotKind kind, string entity, string item) => new WriteInfo
        {
            Operation = op,
            Target = string.Join(".", new[] { entity, item }.Where(s => !string.IsNullOrEmpty(s))),
            ChangesExisting = true,
            Kind = kind,
            EntityName = entity,
            ItemName = item
        };

        private static WriteInfo OptionValue(string op, string optionSetName, string entity, string attribute) =>
            !string.IsNullOrEmpty(optionSetName)
                ? Meta(op, SnapshotKind.GlobalOptionSet, null, optionSetName)
                : Meta(op, SnapshotKind.Attribute, entity, attribute);
    }
}
