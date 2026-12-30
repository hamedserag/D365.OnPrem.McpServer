using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using D365.OnPrem.McpServer.Sdk;
using Microsoft.Xrm.Sdk;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Generic access to every request message exposed by the Dynamics 365 SDK assemblies.</summary>
    [McpServerToolType]
    public sealed class SdkTools : CrmToolBase
    {
        private const int MaxInlineChars = 120_000;

        public SdkTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "list_sdk_messages", ReadOnly = true, Idempotent = true)]
        [Description("List the organization request messages exposed by the Dynamics 365 SDK (Microsoft.Xrm.Sdk.Messages and Microsoft.Crm.Sdk.Messages), " +
                     "e.g. CreateAttribute, ImportSolution, PublishXml, AddSolutionComponent. Use describe_sdk_message to see parameters, " +
                     "then execute_sdk_message to run one.")]
        public string ListSdkMessages(
            [Description("Optional case-insensitive substring filter, e.g. 'Solution', 'Attribute', 'OptionSet'.")] string filter = null,
            [Description("Include the one-line summary for each message.")] bool includeSummary = false)
        {
            return Run(() =>
            {
                var items = SdkCatalog.Requests
                    .Where(kv => string.IsNullOrWhiteSpace(filter) || kv.Key.IndexOf(filter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    .Select(kv =>
                    {
                        if (!includeSummary) return (JToken)kv.Key;
                        return new JObject
                        {
                            ["Message"] = kv.Key,
                            ["Namespace"] = kv.Value.Namespace,
                            ["ReadOnly"] = SdkMessageBuilder.IsReadOnlyMessage(kv.Key),
                            ["Summary"] = SdkCatalog.TypeDoc(kv.Value)
                        };
                    }).ToList();
                return new JObject { ["Count"] = items.Count, ["Messages"] = new JArray(items) };
            });
        }

        [McpServerTool(Name = "describe_sdk_message", ReadOnly = true, Idempotent = true)]
        [Description("Describe an SDK request message: its parameters (name, type, documentation, JSON input format) and response properties.")]
        public string DescribeSdkMessage(
            [Description("Message name, e.g. 'CreateAttribute' or 'CreateAttributeRequest'.")] string message)
        {
            return Run(() =>
            {
                var type = SdkCatalog.FindRequest(message);
                if (type == null)
                {
                    var suggestions = SdkCatalog.Requests.Select(k => k.Key)
                        .Where(k => k.IndexOf(message ?? string.Empty, StringComparison.OrdinalIgnoreCase) >= 0).Take(20).ToArray();
                    throw new ArgumentException($"SDK message '{message}' not found." +
                                                (suggestions.Length > 0 ? " Did you mean: " + string.Join(", ", suggestions) : " Custom actions can still be executed by name via execute_sdk_message."));
                }
                return SdkCatalog.DescribeMessage(type);
            });
        }

        [McpServerTool(Name = "describe_sdk_type", ReadOnly = true, Idempotent = true)]
        [Description("Describe an SDK data type used in message parameters (e.g. StringAttributeMetadata, EntityMetadata, OneToManyRelationshipMetadata, " +
                     "CascadeConfiguration, QueryExpression, AttributeTypeCode): properties, enum values, concrete subtypes and JSON input format.")]
        public string DescribeSdkType(
            [Description("Type name (short or full), e.g. 'PicklistAttributeMetadata'.")] string typeName)
        {
            return Run(() =>
            {
                var type = SdkCatalog.FindType(typeName) ?? SdkCatalog.FindType((typeName ?? string.Empty) + "Metadata");
                if (type == null) throw new ArgumentException($"SDK type '{typeName}' not found.");
                return SdkCatalog.DescribeType(type);
            });
        }

        [McpServerTool(Name = "execute_sdk_message", OpenWorld = true)]
        [Description("Execute ANY Dynamics 365 SDK organization request (or a custom action / custom message by name) with JSON parameters. " +
                     "Covers every customization message: CreateEntity, UpdateEntity, CreateAttribute, UpdateAttribute, CreateOneToMany, CreateManyToMany, " +
                     "CreateOptionSet, InsertOptionValue, InsertStatusValue, CreateEntityKey, AddSolutionComponent, ImportSolution, ExportSolution, PublishXml, " +
                     "CloneAsPatch, RetrieveDependenciesForDelete, AddPrivilegesRole, SetLocLabels, etc. " +
                     "JSON conventions: Label = string or {\"Labels\":{\"1033\":\"..\",\"1025\":\"..\"}}; managed properties = bool; RequiredLevel = \"None\"; " +
                     "polymorphic metadata uses \"$type\" (e.g. {\"$type\":\"StringAttributeMetadata\",...}); EntityReference = {\"LogicalName\",\"Id\"}; " +
                     "byte[] = base64 or a local file path; Entity = {\"LogicalName\",\"Attributes\":{..}} with values coerced from metadata. " +
                     "Call describe_sdk_message first if unsure of parameters.")]
        public string ExecuteSdkMessage(
            [Description("Message name, e.g. 'CreateAttribute', 'PublishAllXml', or a custom action unique name like 'new_MyAction'.")] string message,
            [Description("Request parameters as a JSON object, e.g. {\"EntityName\":\"account\",\"Attribute\":{\"$type\":\"StringAttributeMetadata\",\"SchemaName\":\"new_Code\",\"DisplayName\":\"Code\",\"RequiredLevel\":\"None\",\"MaxLength\":100},\"SolutionUniqueName\":\"MySolution\"}.")]
            JsonElement? parameters = null,
            [Description("Optional file path to write the full JSON response to (useful for very large responses).")] string outputFile = null)
        {
            return Run(() =>
            {
                var type = SdkCatalog.FindRequest(message);
                var name = type != null ? SdkCatalog.MessageName(type) : message;
                if (!SdkMessageBuilder.IsReadOnlyMessage(name)) Conn.EnsureWritable(name);

                _ = Conn.Client; // connect before building so entity metadata can be used for value coercion
                var request = SdkMessageBuilder.Build(Json, message, JsonArg.ToObject(parameters, nameof(parameters)));
                Conn.Backups?.BeforeBatch(WriteClassifier.Batch(request), Conn);
                var response = Conn.Execute(request);
                if (IsMetadataChange(name)) Conn.InvalidateMetadata();

                var text = Json.Serialize(response);
                if (!string.IsNullOrWhiteSpace(outputFile))
                {
                    var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputFile));
                    File.WriteAllText(path, text);
                    return new JObject { ["ResponseName"] = response.ResponseName, ["WrittenTo"] = path, ["Length"] = text.Length };
                }
                if (text.Length > MaxInlineChars)
                {
                    var path = Path.Combine(Conn.OutputDirectory, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                    File.WriteAllText(path, text);
                    return new JObject
                    {
                        ["ResponseName"] = response.ResponseName,
                        ["Truncated"] = true,
                        ["FullResponseFile"] = path,
                        ["Length"] = text.Length,
                        ["Preview"] = text.Substring(0, 4000)
                    };
                }
                return text;
            });
        }

        private static bool IsMetadataChange(string name) =>
            !SdkMessageBuilder.IsReadOnlyMessage(name) &&
            (name.IndexOf("Entity", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Attribute", StringComparison.OrdinalIgnoreCase) >= 0 ||
             name.IndexOf("Option", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Relationship", StringComparison.OrdinalIgnoreCase) >= 0 ||
             name.IndexOf("ManyToMany", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("OneToMany", StringComparison.OrdinalIgnoreCase) >= 0 ||
             name.IndexOf("Status", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Import", StringComparison.OrdinalIgnoreCase) >= 0 ||
             name.IndexOf("Publish", StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
