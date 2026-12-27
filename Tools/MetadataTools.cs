using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Metadata.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    [McpServerToolType]
    public sealed class MetadataTools : CrmToolBase
    {
        public MetadataTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        // ---------------- Entities ----------------

        [McpServerTool(Name = "list_entities", ReadOnly = true, Idempotent = true)]
        [Description("List entities (tables): logical/schema/display name, object type code, custom/managed flags, ownership and primary attributes.")]
        public string ListEntities(
            [Description("Optional substring filter on logical, schema or display name.")] string filter = null,
            [Description("Only custom entities.")] bool customOnly = false,
            [Description("Include intersect (N:N) entities.")] bool includeIntersect = false)
        {
            return Run(() =>
            {
                var props = new MetadataPropertiesExpression("LogicalName", "SchemaName", "DisplayName", "ObjectTypeCode", "IsCustomEntity", "IsManaged",
                    "OwnershipType", "PrimaryIdAttribute", "PrimaryNameAttribute", "IsIntersect", "IsActivity", "IsCustomizable");
                var resp = Conn.Execute<RetrieveMetadataChangesResponse>(new RetrieveMetadataChangesRequest
                {
                    Query = new EntityQueryExpression { Properties = props }
                });
                var f = filter?.Trim();
                return resp.EntityMetadata
                    .Where(e => includeIntersect || e.IsIntersect != true)
                    .Where(e => !customOnly || e.IsCustomEntity == true)
                    .Where(e => string.IsNullOrEmpty(f)
                                || e.LogicalName.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0
                                || (e.SchemaName ?? string.Empty).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0
                                || (LabelText(e.DisplayName) ?? string.Empty).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderBy(e => e.LogicalName)
                    .Select(e => new JObject
                    {
                        ["LogicalName"] = e.LogicalName,
                        ["SchemaName"] = e.SchemaName,
                        ["DisplayName"] = LabelText(e.DisplayName),
                        ["ObjectTypeCode"] = e.ObjectTypeCode,
                        ["IsCustom"] = e.IsCustomEntity,
                        ["IsManaged"] = e.IsManaged,
                        ["IsActivity"] = e.IsActivity,
                        ["Ownership"] = e.OwnershipType?.ToString(),
                        ["PrimaryId"] = e.PrimaryIdAttribute,
                        ["PrimaryName"] = e.PrimaryNameAttribute
                    }).ToList();
            });
        }

        [McpServerTool(Name = "get_entity", ReadOnly = true, Idempotent = true)]
        [Description("Get entity metadata summary, optionally with a compact attribute list and relationships. Use get_attribute for full attribute metadata " +
                     "or execute_sdk_message RetrieveEntity for raw metadata.")]
        public string GetEntity(
            [Description("Entity logical name.")] string logicalName,
            [Description("Include attributes.")] bool includeAttributes = true,
            [Description("Include 1:N, N:1 and N:N relationships.")] bool includeRelationships = false,
            [Description("Only custom attributes.")] bool customAttributesOnly = false,
            [Description("Optional substring filter on attribute logical/display name.")] string attributeFilter = null)
        {
            return Run(() =>
            {
                var filters = EntityFilters.Entity;
                if (includeAttributes) filters |= EntityFilters.Attributes;
                if (includeRelationships) filters |= EntityFilters.Relationships;
                var e = Conn.Execute<RetrieveEntityResponse>(new RetrieveEntityRequest { LogicalName = logicalName.Trim().ToLowerInvariant(), EntityFilters = filters, RetrieveAsIfPublished = true }).EntityMetadata;

                var result = new JObject
                {
                    ["LogicalName"] = e.LogicalName,
                    ["SchemaName"] = e.SchemaName,
                    ["EntitySetName"] = e.EntitySetName,
                    ["DisplayName"] = Json.ToJToken(e.DisplayName),
                    ["DisplayCollectionName"] = Json.ToJToken(e.DisplayCollectionName),
                    ["Description"] = Json.ToJToken(e.Description),
                    ["ObjectTypeCode"] = e.ObjectTypeCode,
                    ["MetadataId"] = e.MetadataId,
                    ["Ownership"] = e.OwnershipType?.ToString(),
                    ["PrimaryIdAttribute"] = e.PrimaryIdAttribute,
                    ["PrimaryNameAttribute"] = e.PrimaryNameAttribute,
                    ["IsCustomEntity"] = e.IsCustomEntity,
                    ["IsManaged"] = e.IsManaged,
                    ["IsActivity"] = e.IsActivity,
                    ["IsCustomizable"] = e.IsCustomizable?.Value,
                    ["IsAuditEnabled"] = e.IsAuditEnabled?.Value,
                    ["ChangeTrackingEnabled"] = e.ChangeTrackingEnabled,
                    ["IsQuickCreateEnabled"] = e.IsQuickCreateEnabled,
                    ["IsDuplicateDetectionEnabled"] = e.IsDuplicateDetectionEnabled?.Value,
                    ["IsConnectionsEnabled"] = e.IsConnectionsEnabled?.Value,
                    ["IsValidForAdvancedFind"] = e.IsValidForAdvancedFind,
                    ["IconSmallName"] = e.IconSmallName,
                    ["Keys"] = e.Keys == null ? null : new JArray(e.Keys.Select(k => new JObject { ["LogicalName"] = k.LogicalName, ["KeyAttributes"] = new JArray(k.KeyAttributes) }))
                };

                if (includeAttributes && e.Attributes != null)
                {
                    var f = attributeFilter?.Trim();
                    result["Attributes"] = new JArray(e.Attributes
                        .Where(a => a.AttributeOf == null)
                        .Where(a => !customAttributesOnly || a.IsCustomAttribute == true)
                        .Where(a => string.IsNullOrEmpty(f) || a.LogicalName.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0
                                    || (LabelText(a.DisplayName) ?? string.Empty).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)
                        .OrderBy(a => a.LogicalName)
                        .Select(AttributeSummary));
                }

                if (includeRelationships)
                {
                    result["OneToMany"] = new JArray((e.OneToManyRelationships ?? new OneToManyRelationshipMetadata[0]).OrderBy(r => r.SchemaName).Select(r =>
                        new JObject { ["SchemaName"] = r.SchemaName, ["ReferencingEntity"] = r.ReferencingEntity, ["ReferencingAttribute"] = r.ReferencingAttribute, ["IsCustom"] = r.IsCustomRelationship }));
                    result["ManyToOne"] = new JArray((e.ManyToOneRelationships ?? new OneToManyRelationshipMetadata[0]).OrderBy(r => r.SchemaName).Select(r =>
                        new JObject { ["SchemaName"] = r.SchemaName, ["ReferencedEntity"] = r.ReferencedEntity, ["ReferencingAttribute"] = r.ReferencingAttribute, ["IsCustom"] = r.IsCustomRelationship }));
                    result["ManyToMany"] = new JArray((e.ManyToManyRelationships ?? new ManyToManyRelationshipMetadata[0]).OrderBy(r => r.SchemaName).Select(r =>
                        new JObject { ["SchemaName"] = r.SchemaName, ["Entity1"] = r.Entity1LogicalName, ["Entity2"] = r.Entity2LogicalName, ["IntersectEntity"] = r.IntersectEntityName, ["IsCustom"] = r.IsCustomRelationship }));
                }
                return result;
            });
        }

        [McpServerTool(Name = "create_entity")]
        [Description("Create a custom entity (table) with its primary name attribute.")]
        public string CreateEntity(
            [Description("Schema name with publisher prefix, e.g. 'new_LoanApplication'.")] string schemaName,
            [Description("Display name (base language).")] string displayName,
            [Description("Plural display name.")] string pluralDisplayName,
            [Description("Primary name attribute schema name, e.g. 'new_Name'.")] string primaryAttributeSchemaName,
            [Description("Primary name attribute display name.")] string primaryAttributeDisplayName = "Name",
            [Description("Primary name attribute max length.")] int primaryAttributeMaxLength = 100,
            [Description("UserOwned or OrganizationOwned.")] string ownershipType = "UserOwned",
            [Description("Description.")] string description = null,
            [Description("Create as an activity entity.")] bool isActivity = false,
            [Description("Enable notes (attachments).")] bool hasNotes = true,
            [Description("Enable activities.")] bool hasActivities = false,
            [Description("Solution unique name (defaults to D365_DEFAULT_SOLUTION).")] string solutionUniqueName = null,
            [Description("Translations for displayName, e.g. {\"1025\":\"طلب قرض\"}.")] JsonElement? displayNameTranslations = null,
            [Description("Translations for pluralDisplayName.")] JsonElement? pluralDisplayNameTranslations = null,
            [Description("Extra EntityMetadata properties as JSON, e.g. {\"IsAuditEnabled\":true,\"ChangeTrackingEnabled\":true}.")] JsonElement? additionalProperties = null)
        {
            return Write("create_entity", () =>
            {
                var entity = new EntityMetadata
                {
                    SchemaName = schemaName,
                    DisplayName = Label(displayName, displayNameTranslations),
                    DisplayCollectionName = Label(pluralDisplayName, pluralDisplayNameTranslations),
                    Description = Label(description ?? string.Empty),
                    OwnershipType = (OwnershipTypes)Enum.Parse(typeof(OwnershipTypes), ownershipType, true),
                    IsActivity = isActivity
                };
                var extra = JsonArg.ToObject(additionalProperties, nameof(additionalProperties));
                if (extra != null) Json.Populate(extra, entity);

                var resp = Conn.Execute<CreateEntityResponse>(new CreateEntityRequest
                {
                    Entity = entity,
                    PrimaryAttribute = new StringAttributeMetadata
                    {
                        SchemaName = primaryAttributeSchemaName,
                        DisplayName = Label(primaryAttributeDisplayName),
                        RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.ApplicationRequired),
                        MaxLength = primaryAttributeMaxLength,
                        FormatName = StringFormatName.Text
                    },
                    HasNotes = hasNotes,
                    HasActivities = hasActivities,
                    SolutionUniqueName = Conn.ResolveSolution(solutionUniqueName)
                });
                return new JObject { ["EntityId"] = resp.EntityId, ["PrimaryAttributeId"] = resp.AttributeId, ["LogicalName"] = schemaName.ToLowerInvariant(), ["Note"] = "Publish the entity to make UI changes visible." };
            });
        }

        [McpServerTool(Name = "update_entity")]
        [Description("Update entity metadata. Pass the properties to change as JSON (EntityMetadata property names), e.g. " +
                     "{\"DisplayName\":{\"Labels\":{\"1033\":\"Loan\",\"1025\":\"قرض\"}},\"IsAuditEnabled\":true,\"ChangeTrackingEnabled\":true}.")]
        public string UpdateEntity(
            [Description("Entity logical name.")] string logicalName,
            [Description("EntityMetadata properties to change (JSON object).")] JsonElement properties,
            [Description("Merge labels with existing translations instead of replacing them.")] bool mergeLabels = true,
            [Description("Solution unique name (defaults to D365_DEFAULT_SOLUTION).")] string solutionUniqueName = null)
        {
            return Write("update_entity", () =>
            {
                var entity = Conn.Execute<RetrieveEntityResponse>(new RetrieveEntityRequest { LogicalName = logicalName.Trim().ToLowerInvariant(), EntityFilters = EntityFilters.Entity, RetrieveAsIfPublished = true }).EntityMetadata;
                Json.Populate(JsonArg.ToObject(properties, nameof(properties)) ?? throw new ArgumentException("properties is required."), entity);
                Conn.Execute(new UpdateEntityRequest { Entity = entity, MergeLabels = mergeLabels, SolutionUniqueName = Conn.ResolveSolution(solutionUniqueName) });
                Conn.InvalidateMetadata(logicalName);
                return new JObject { ["Updated"] = entity.LogicalName, ["Note"] = "Publish the entity to apply the changes." };
            });
        }

        [McpServerTool(Name = "delete_entity", Destructive = true)]
        [Description("Delete a custom entity and ALL its data. Check get_dependencies kind=ForDelete first.")]
        public string DeleteEntity([Description("Entity logical name.")] string logicalName)
        {
            return Write("delete_entity", () =>
            {
                Conn.Execute(new DeleteEntityRequest { LogicalName = logicalName.Trim().ToLowerInvariant() });
                Conn.InvalidateMetadata(logicalName);
                return new JObject { ["Deleted"] = logicalName };
            });
        }

        // ---------------- Attributes ----------------

        [McpServerTool(Name = "get_attribute", ReadOnly = true, Idempotent = true)]
        [Description("Get full metadata for an attribute (column), including option set values and all label translations.")]
        public string GetAttribute(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("Attribute logical name.")] string attributeLogicalName)
        {
            return Run(() => Conn.Execute<RetrieveAttributeResponse>(new RetrieveAttributeRequest
            {
                EntityLogicalName = entityLogicalName.Trim().ToLowerInvariant(),
                LogicalName = attributeLogicalName.Trim().ToLowerInvariant(),
                RetrieveAsIfPublished = true
            }).AttributeMetadata);
        }

        [McpServerTool(Name = "create_attribute")]
        [Description("Create an attribute (column) on an entity. Types: String, Memo, Integer, BigInt, Decimal, Double, Money, Boolean, DateTime, Picklist, MultiSelectPicklist. " +
                     "For lookups use create_one_to_many_relationship; for anything else use execute_sdk_message CreateAttribute.")]
        public string CreateAttribute(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("String | Memo | Integer | BigInt | Decimal | Double | Money | Boolean | DateTime | Picklist | MultiSelectPicklist")] string attributeType,
            [Description("Schema name with publisher prefix, e.g. 'new_CustomerCif'.")] string schemaName,
            [Description("Display name (base language).")] string displayName,
            [Description("Description.")] string description = null,
            [Description("None | Recommended | ApplicationRequired")] string requiredLevel = "None",
            [Description("String/Memo max length.")] int? maxLength = null,
            [Description("Format. String: Text, Email, Url, Phone, TextArea, TickerSymbol. Integer: None, Duration, TimeZone, Language, Locale. DateTime: DateOnly, DateAndTime.")] string format = null,
            [Description("Minimum value (numeric types).")] double? minValue = null,
            [Description("Maximum value (numeric types).")] double? maxValue = null,
            [Description("Precision (Decimal/Double/Money).")] int? precision = null,
            [Description("DateTime behavior: UserLocal, DateOnly, TimeZoneIndependent.")] string dateTimeBehavior = null,
            [Description("Picklist options: [\"Low\",\"High\"] or [{\"value\":100000000,\"label\":\"Low\",\"labels\":{\"1025\":\"منخفض\"},\"description\":\"...\"}].")] JsonElement? options = null,
            [Description("Use an existing global option set (Picklist/MultiSelectPicklist) instead of local options.")] string globalOptionSetName = null,
            [Description("Boolean true label.")] string trueLabel = "Yes",
            [Description("Boolean false label.")] string falseLabel = "No",
            [Description("Default value: Boolean true/false; Picklist option value.")] string defaultValue = null,
            [Description("Enable auditing for the column.")] bool? isAuditEnabled = null,
            [Description("Solution unique name (defaults to D365_DEFAULT_SOLUTION).")] string solutionUniqueName = null,
            [Description("Translations for displayName, e.g. {\"1025\":\"رقم العميل\"}.")] JsonElement? displayNameTranslations = null,
            [Description("Extra AttributeMetadata properties as JSON, e.g. {\"IsSecured\":true,\"SourceType\":0}.")] JsonElement? additionalProperties = null)
        {
            return Write("create_attribute", () =>
            {
                var solution = Conn.ResolveSolution(solutionUniqueName);
                var attr = BuildAttribute(attributeType, format, maxLength, minValue, maxValue, precision, dateTimeBehavior, options, globalOptionSetName, trueLabel, falseLabel, defaultValue, solution);
                attr.SchemaName = schemaName;
                attr.DisplayName = Label(displayName, displayNameTranslations);
                attr.Description = Label(description ?? string.Empty);
                attr.RequiredLevel = new AttributeRequiredLevelManagedProperty((AttributeRequiredLevel)Enum.Parse(typeof(AttributeRequiredLevel), requiredLevel ?? "None", true));
                if (isAuditEnabled.HasValue) attr.IsAuditEnabled = new BooleanManagedProperty(isAuditEnabled.Value);
                var extra = JsonArg.ToObject(additionalProperties, nameof(additionalProperties));
                if (extra != null) Json.Populate(extra, attr);

                var entity = entityLogicalName.Trim().ToLowerInvariant();
                var resp = Conn.Execute<CreateAttributeResponse>(new CreateAttributeRequest
                {
                    EntityName = entity,
                    Attribute = attr,
                    SolutionUniqueName = solution
                });
                Conn.InvalidateMetadata(entity);
                return new JObject { ["AttributeId"] = resp.AttributeId, ["LogicalName"] = schemaName.ToLowerInvariant(), ["Type"] = attr.GetType().Name, ["Note"] = "Publish the entity to make the column available on forms/views." };
            });
        }

        [McpServerTool(Name = "update_attribute")]
        [Description("Update attribute metadata. Pass properties to change as JSON (AttributeMetadata property names), e.g. " +
                     "{\"DisplayName\":{\"Labels\":{\"1033\":\"CIF\",\"1025\":\"رقم العميل\"}},\"RequiredLevel\":\"ApplicationRequired\",\"MaxLength\":50,\"IsAuditEnabled\":true}.")]
        public string UpdateAttribute(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("Attribute logical name.")] string attributeLogicalName,
            [Description("AttributeMetadata properties to change (JSON object).")] JsonElement properties,
            [Description("Merge labels with existing translations instead of replacing them.")] bool mergeLabels = true,
            [Description("Solution unique name (defaults to D365_DEFAULT_SOLUTION).")] string solutionUniqueName = null)
        {
            return Write("update_attribute", () =>
            {
                var entity = entityLogicalName.Trim().ToLowerInvariant();
                var attr = Conn.Execute<RetrieveAttributeResponse>(new RetrieveAttributeRequest { EntityLogicalName = entity, LogicalName = attributeLogicalName.Trim().ToLowerInvariant(), RetrieveAsIfPublished = true }).AttributeMetadata;
                var changes = JsonArg.ToObject(properties, nameof(properties)) ?? throw new ArgumentException("properties is required.");
                changes.Remove("$type");
                changes.Remove("AttributeType");
                Json.Populate(changes, attr);
                Conn.Execute(new UpdateAttributeRequest { EntityName = entity, Attribute = attr, MergeLabels = mergeLabels, SolutionUniqueName = Conn.ResolveSolution(solutionUniqueName) });
                Conn.InvalidateMetadata(entity);
                return new JObject { ["Updated"] = entity + "." + attr.LogicalName, ["Note"] = "Publish the entity to apply the changes." };
            });
        }

        [McpServerTool(Name = "delete_attribute", Destructive = true)]
        [Description("Delete a custom attribute (column) and its data. Check get_dependencies kind=ForDelete first.")]
        public string DeleteAttribute(
            [Description("Entity logical name.")] string entityLogicalName,
            [Description("Attribute logical name.")] string attributeLogicalName)
        {
            return Write("delete_attribute", () =>
            {
                var entity = entityLogicalName.Trim().ToLowerInvariant();
                Conn.Execute(new DeleteAttributeRequest { EntityLogicalName = entity, LogicalName = attributeLogicalName.Trim().ToLowerInvariant() });
                Conn.InvalidateMetadata(entity);
                return new JObject { ["Deleted"] = entity + "." + attributeLogicalName };
            });
        }

        // ---------------- helpers ----------------

        private AttributeMetadata BuildAttribute(string type, string format, int? maxLength, double? min, double? max, int? precision, string dateTimeBehavior,
            JsonElement? options, string globalOptionSetName, string trueLabel, string falseLabel, string defaultValue, string solution)
        {
            switch ((type ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "string":
                case "text":
                    return new StringAttributeMetadata { MaxLength = maxLength ?? 100, FormatName = StringFormat(format ?? "Text") };
                case "memo":
                case "multiline":
                    return new MemoAttributeMetadata { MaxLength = maxLength ?? 2000, Format = Microsoft.Xrm.Sdk.Metadata.StringFormat.TextArea };
                case "integer":
                case "int":
                case "wholenumber":
                    return new IntegerAttributeMetadata
                    {
                        Format = format == null ? IntegerFormat.None : (IntegerFormat)Enum.Parse(typeof(IntegerFormat), format, true),
                        MinValue = min.HasValue ? (int?)Convert.ToInt32(min.Value) : null,
                        MaxValue = max.HasValue ? (int?)Convert.ToInt32(max.Value) : null
                    };
                case "bigint":
                    // BigInt range is fixed by the platform (MinValue/MaxValue are read-only).
                    return new BigIntAttributeMetadata();
                case "decimal":
                    return new DecimalAttributeMetadata { Precision = precision ?? 2, MinValue = min.HasValue ? (decimal?)Convert.ToDecimal(min.Value) : null, MaxValue = max.HasValue ? (decimal?)Convert.ToDecimal(max.Value) : null };
                case "double":
                case "float":
                    return new DoubleAttributeMetadata { Precision = precision ?? 2, MinValue = min, MaxValue = max };
                case "money":
                case "currency":
                    return new MoneyAttributeMetadata { Precision = precision, PrecisionSource = precision.HasValue ? 0 : 2, MinValue = min, MaxValue = max };
                case "boolean":
                case "bool":
                case "twooptions":
                    var b = new BooleanAttributeMetadata
                    {
                        OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(Label(trueLabel ?? "Yes"), 1), new OptionMetadata(Label(falseLabel ?? "No"), 0))
                    };
                    if (defaultValue != null) b.DefaultValue = bool.Parse(defaultValue);
                    return b;
                case "datetime":
                case "date":
                    var dt = new DateTimeAttributeMetadata
                    {
                        Format = format == null ? (type.Equals("date", StringComparison.OrdinalIgnoreCase) ? DateTimeFormat.DateOnly : DateTimeFormat.DateAndTime)
                                                : (DateTimeFormat)Enum.Parse(typeof(DateTimeFormat), format, true)
                    };
                    if (dateTimeBehavior != null) dt.DateTimeBehavior = DateTimeBehaviorFromName(dateTimeBehavior);
                    return dt;
                case "picklist":
                case "optionset":
                case "choice":
                    var p = new PicklistAttributeMetadata { OptionSet = BuildOptionSet(options, globalOptionSetName, solution) };
                    if (defaultValue != null) p.DefaultFormValue = int.Parse(defaultValue);
                    return p;
                case "multiselectpicklist":
                case "multiselect":
                case "choices":
                    return new MultiSelectPicklistAttributeMetadata { OptionSet = BuildOptionSet(options, globalOptionSetName, solution) };
                default:
                    throw new ArgumentException($"Unsupported attributeType '{type}'. Use execute_sdk_message CreateAttribute for other types (e.g. Image, File).");
            }
        }

        private OptionSetMetadata BuildOptionSet(JsonElement? options, string globalOptionSetName, string solution)
        {
            if (!string.IsNullOrWhiteSpace(globalOptionSetName))
                return new OptionSetMetadata { IsGlobal = true, Name = globalOptionSetName.Trim() };
            var set = new OptionSetMetadata { IsGlobal = false, OptionSetType = OptionSetType.Picklist };
            foreach (var o in OptionSetTools.ParseOptions(Json, options, () => OptionSetTools.OptionValueBase(Conn, solution))) set.Options.Add(o);
            if (set.Options.Count == 0) throw new ArgumentException("Provide 'options' or 'globalOptionSetName'.");
            return set;
        }

        // StringFormatName.Text and its siblings are StringFormatName values, not strings; read the text they carry.
        private static string FormatText(object value) => value is StringFormatName f ? f.Value : value?.ToString();

        private static string StringFormat(string name)
        {
            var member = typeof(StringFormatName).GetField(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase);
            if (member != null) return FormatText(member.GetValue(null));
            var prop = typeof(StringFormatName).GetProperty(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase);
            if (prop != null) return FormatText(prop.GetValue(null));
            throw new ArgumentException($"Unknown string format '{name}'.");
        }

        private static DateTimeBehavior DateTimeBehaviorFromName(string name)
        {
            switch (name.Trim().ToLowerInvariant())
            {
                case "userlocal": return DateTimeBehavior.UserLocal;
                case "dateonly": return DateTimeBehavior.DateOnly;
                case "timezoneindependent": return DateTimeBehavior.TimeZoneIndependent;
                default: throw new ArgumentException("dateTimeBehavior must be UserLocal, DateOnly or TimeZoneIndependent.");
            }
        }

        private JObject AttributeSummary(AttributeMetadata a)
        {
            var o = new JObject
            {
                ["LogicalName"] = a.LogicalName,
                ["SchemaName"] = a.SchemaName,
                ["DisplayName"] = LabelText(a.DisplayName),
                ["Type"] = a.AttributeTypeName?.Value ?? a.AttributeType?.ToString(),
                ["RequiredLevel"] = a.RequiredLevel?.Value.ToString(),
                ["IsCustom"] = a.IsCustomAttribute
            };
            switch (a)
            {
                case StringAttributeMetadata s: o["MaxLength"] = s.MaxLength; o["Format"] = s.FormatName?.Value; break;
                case MemoAttributeMetadata m: o["MaxLength"] = m.MaxLength; break;
                case LookupAttributeMetadata l: o["Targets"] = new JArray(l.Targets ?? new string[0]); break;
                case EnumAttributeMetadata en when en.OptionSet != null:
                    if (en.OptionSet.IsGlobal == true) o["GlobalOptionSet"] = en.OptionSet.Name;
                    o["Options"] = new JArray(en.OptionSet.Options.Select(x => $"{x.Value}: {LabelText(x.Label)}"));
                    break;
                case BooleanAttributeMetadata b when b.OptionSet != null:
                    o["Options"] = new JArray($"1: {LabelText(b.OptionSet.TrueOption?.Label)}", $"0: {LabelText(b.OptionSet.FalseOption?.Label)}");
                    break;
                case DateTimeAttributeMetadata d: o["Format"] = d.Format?.ToString(); o["Behavior"] = d.DateTimeBehavior?.Value; break;
                case DecimalAttributeMetadata dec: o["Precision"] = dec.Precision; break;
                case MoneyAttributeMetadata money: o["Precision"] = money.Precision; break;
            }
            return o;
        }

        internal static string LabelText(Label label) => label?.UserLocalizedLabel?.Label ?? label?.LocalizedLabels?.FirstOrDefault()?.Label;
    }
}
