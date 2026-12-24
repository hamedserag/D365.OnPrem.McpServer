using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>
    /// Custom API Manager equivalents: the customapi, customapirequestparameter and customapiresponseproperty tables.
    /// An organization without those tables returns the server's "entity does not exist" error.
    /// </summary>
    [McpServerToolType]
    public sealed class CustomApiTools : CrmToolBase
    {
        public CustomApiTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        private const string Api = "customapi";
        private const string Request = "customapirequestparameter";
        private const string Response = "customapiresponseproperty";

        // Index = the option value of the "type" column.
        private static readonly string[] Types =
        {
            "Boolean", "DateTime", "Decimal", "Entity", "EntityCollection", "EntityReference", "Float",
            "Integer", "Money", "Picklist", "String", "StringArray", "Guid"
        };
        private static readonly string[] Bindings = { "Global", "Entity", "EntityCollection" };
        private static readonly string[] StepTypes = { "None", "AsyncOnly", "SyncAndAsync" };

        private const string ParameterHelp =
            "JSON array, e.g. [{\"uniqueName\":\"AccountId\",\"type\":\"Guid\",\"displayName\":\"Account id\",\"description\":\"...\"}]. " +
            "type: Boolean, DateTime, Decimal, Entity, EntityCollection, EntityReference, Float, Integer, Money, Picklist, String, StringArray, Guid. " +
            "Entity, EntityCollection and EntityReference may take \"entity\" (logical name).";

        // ---------- Read ----------

        [McpServerTool(Name = "list_custom_apis", ReadOnly = true, Idempotent = true)]
        [Description("List Custom APIs: unique name, binding, function or action, plugin type and whether they are managed.")]
        public string ListCustomApis(
            [Description("Optional substring filter on the unique name.")] string filter = null) => Run(() =>
        {
            var q = new QueryExpression(Api) { ColumnSet = new ColumnSet(true) };
            q.Orders.Add(new OrderExpression("uniquename", OrderType.Ascending));
            if (!string.IsNullOrWhiteSpace(filter)) q.Criteria.AddCondition("uniquename", ConditionOperator.Like, "%" + filter.Trim() + "%");
            return new JArray(Conn.RetrieveMultiple(q).Entities.Select(Summary));
        });

        [McpServerTool(Name = "get_custom_api", ReadOnly = true, Idempotent = true)]
        [Description("Show one Custom API with its request parameters, response properties, plugin type and the plugin steps registered on its message.")]
        public string GetCustomApi([Description("Unique name or id.")] string customApi) => Run(() =>
        {
            var api = FindApi(customApi);
            var result = Summary(api);
            result["Description"] = api.GetAttributeValue<string>("description");
            result["ExecutePrivilege"] = api.GetAttributeValue<string>("executeprivilegename");
            result["RequestParameters"] = new JArray(Children(Request, api.Id).Select(p => Describe(p, true)));
            result["ResponseProperties"] = new JArray(Children(Response, api.Id).Select(p => Describe(p, false)));
            result["Steps"] = new JArray(StepNames(api.GetAttributeValue<string>("uniquename")));
            return result;
        });

        // ---------- Create ----------

        [McpServerTool(Name = "create_custom_api")]
        [Description("Create a Custom API with its request parameters and response properties in one transaction, optionally linked to a registered plugin type " +
                     "(its main operation). Unique name, binding type, bound entity, function/action, allowed step type and parameter types cannot be changed later.")]
        public string CreateCustomApi(
            [Description("Unique name including the publisher prefix, e.g. 'new_ApproveRequest'.")] string uniqueName,
            [Description("Display name (defaults to the unique name).")] string displayName = null,
            [Description("Description (defaults to the display name).")] string description = null,
            [Description("Global (default), Entity or EntityCollection.")] string bindingType = "Global",
            [Description("Logical name of the bound entity (required unless Global).")] string boundEntity = null,
            [Description("true for a function (GET, must have a response property); false (default) for an action (POST).")] bool isFunction = false,
            [Description("Hide from the Web API metadata.")] bool isPrivate = false,
            [Description("Custom plugin steps allowed on the message: None (default), AsyncOnly or SyncAndAsync.")] string allowedStepType = "None",
            [Description("Privilege the caller needs, e.g. 'prvReadAccount'.")] string executePrivilege = null,
            [Description("Full name of a registered plugin type that implements the API.")] string pluginTypeName = null,
            [Description(ParameterHelp + " Add \"optional\":true for optional parameters.")] JsonElement? requestParameters = null,
            [Description(ParameterHelp)] JsonElement? responseProperties = null,
            [Description("Solution to add the components to (defaults to the profile's default solution).")] string solutionUniqueName = null) =>
            Write("create_custom_api", () =>
        {
            var unique = Required(uniqueName, "uniqueName");
            if (TryFindApi(unique) != null) throw new ArgumentException($"Custom API '{unique}' already exists. Use update_custom_api.");
            var binding = IndexOf(Bindings, bindingType, "bindingType");
            if (binding != 0 && string.IsNullOrWhiteSpace(boundEntity)) throw new ArgumentException("boundEntity is required unless bindingType is Global.");
            if (binding == 0 && !string.IsNullOrWhiteSpace(boundEntity)) throw new ArgumentException("boundEntity only applies to Entity or EntityCollection binding.");
            var inputs = ParseParameters(requestParameters, "requestParameters");
            var outputs = ParseParameters(responseProperties, "responseProperties");
            if (isFunction && outputs.Count == 0) throw new ArgumentException("A function needs at least one response property.");

            var display = string.IsNullOrWhiteSpace(displayName) ? unique : displayName.Trim();
            var api = new Entity(Api, Guid.NewGuid())
            {
                ["uniquename"] = unique,
                ["name"] = unique,
                ["displayname"] = display,
                ["description"] = string.IsNullOrWhiteSpace(description) ? display : description,
                ["bindingtype"] = new OptionSetValue(binding),
                ["isfunction"] = isFunction,
                ["isprivate"] = isPrivate,
                ["allowedcustomprocessingsteptype"] = new OptionSetValue(IndexOf(StepTypes, allowedStepType, "allowedStepType"))
            };
            if (binding != 0) api["boundentitylogicalname"] = boundEntity.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(executePrivilege)) api["executeprivilegename"] = executePrivilege.Trim();
            if (!string.IsNullOrWhiteSpace(pluginTypeName)) api["plugintypeid"] = PluginType(pluginTypeName);

            var records = new List<Entity> { api };
            records.AddRange(inputs.Select(p => ToRecord(Request, p, api.Id)));
            records.AddRange(outputs.Select(p => ToRecord(Response, p, api.Id)));
            var solution = Conn.ResolveSolution(solutionUniqueName);
            CreateAll(records, solution);

            return new JObject
            {
                ["CustomApiId"] = api.Id,
                ["UniqueName"] = unique,
                ["RequestParameters"] = inputs.Count,
                ["ResponseProperties"] = outputs.Count,
                ["Solution"] = solution,
                ["PluginType"] = pluginTypeName
            };
        });

        // ---------- Update ----------

        [McpServerTool(Name = "update_custom_api")]
        [Description("Change a Custom API: display name, description, privacy, execute privilege or plugin type, and add or remove request parameters and " +
                     "response properties. Only the values you pass change. Binding, function/action, allowed step type and existing parameter types " +
                     "are fixed: delete and recreate to change them.")]
        public string UpdateCustomApi(
            [Description("Unique name or id.")] string customApi,
            [Description("Display name.")] string displayName = null,
            [Description("Description.")] string description = null,
            [Description("Hide from the Web API metadata.")] bool? isPrivate = null,
            [Description("Execute privilege; empty string clears it.")] string executePrivilege = null,
            [Description("Registered plugin type that implements the API; empty string unlinks it.")] string pluginTypeName = null,
            [Description(ParameterHelp + " Add \"optional\":true for optional parameters.")] JsonElement? addRequestParameters = null,
            [Description(ParameterHelp)] JsonElement? addResponseProperties = null,
            [Description("Unique names of request parameters to delete.")] string[] removeRequestParameters = null,
            [Description("Unique names of response properties to delete.")] string[] removeResponseProperties = null,
            [Description("Solution to add new components to (defaults to the profile's default solution).")] string solutionUniqueName = null) =>
            Write("update_custom_api", () =>
        {
            var found = FindApi(customApi);
            var unique = found.GetAttributeValue<string>("uniquename");
            var currentInputs = Children(Request, found.Id);
            var currentOutputs = Children(Response, found.Id);

            // Check everything before the first change.
            var removals = new List<Entity>();
            removals.AddRange(ToRemove(currentInputs, removeRequestParameters, "request parameter"));
            removals.AddRange(ToRemove(currentOutputs, removeResponseProperties, "response property"));
            var adds = new List<Entity>();
            var present = new JArray();
            foreach (var p in ParseParameters(addRequestParameters, "addRequestParameters"))
                PlanAdd(Request, p, found.Id, currentInputs, removeRequestParameters, adds, present);
            foreach (var p in ParseParameters(addResponseProperties, "addResponseProperties"))
                PlanAdd(Response, p, found.Id, currentOutputs, removeResponseProperties, adds, present);

            var change = new Entity(Api, found.Id);
            if (displayName != null) change["displayname"] = Required(displayName, "displayName");
            if (description != null) change["description"] = Required(description, "description");
            if (isPrivate.HasValue) change["isprivate"] = isPrivate.Value;
            if (executePrivilege != null) change["executeprivilegename"] = string.IsNullOrWhiteSpace(executePrivilege) ? null : executePrivilege.Trim();
            if (pluginTypeName != null) change["plugintypeid"] = string.IsNullOrWhiteSpace(pluginTypeName) ? null : PluginType(pluginTypeName);
            if (change.Attributes.Count == 0 && adds.Count == 0 && removals.Count == 0 && present.Count == 0) throw new ArgumentException("Nothing to change.");

            var solution = Conn.ResolveSolution(solutionUniqueName);
            var changed = new JArray(change.Attributes.Keys);
            if (change.Attributes.Count > 0) Conn.Update(change);
            if (adds.Count > 0) CreateAll(adds, solution);
            // Removals go last, one by one, so each is backed up and a failure above removes nothing.
            foreach (var r in removals) Conn.Delete(r.LogicalName, r.Id);

            return new JObject
            {
                ["UniqueName"] = unique,
                ["Changed"] = changed,
                ["Added"] = new JArray(adds.Select(a => a.GetAttributeValue<string>("uniquename"))),
                ["AlreadyPresent"] = present,
                ["Removed"] = new JArray(removals.Select(r => r.GetAttributeValue<string>("uniquename")))
            };
        });

        // ---------- Delete ----------

        [McpServerTool(Name = "delete_custom_api", Destructive = true)]
        [Description("Delete a Custom API with its request parameters and response properties. Refuses while plugin steps are registered on its message, or if it is managed.")]
        public string DeleteCustomApi([Description("Unique name or id.")] string customApi) => Write("delete_custom_api", () =>
        {
            var api = FindApi(customApi);
            var unique = api.GetAttributeValue<string>("uniquename");
            if (api.GetAttributeValue<bool>("ismanaged")) throw new InvalidOperationException($"'{unique}' is managed; uninstall its solution instead.");
            var steps = StepNames(unique);
            if (steps.Count > 0)
                throw new InvalidOperationException($"'{unique}' still has plugin steps: {string.Join("; ", steps)}. Delete them with delete_step first.");

            var children = Children(Request, api.Id).Concat(Children(Response, api.Id)).ToList();
            foreach (var c in children) Conn.Delete(c.LogicalName, c.Id);
            Conn.Delete(Api, api.Id);
            return new JObject { ["Deleted"] = unique, ["DeletedParametersAndProperties"] = children.Count };
        });

        // ---------- helpers ----------

        private sealed class Parameter
        {
            public string UniqueName;
            public string DisplayName;
            public string Description;
            public int Type;
            public string EntityName;
            public bool Optional;
        }

        private static List<Parameter> ParseParameters(JsonElement? element, string name)
        {
            var list = new List<Parameter>();
            var token = JsonArg.ToToken(element);
            if (token == null) return list;
            if (!(token is JArray array)) throw new ArgumentException($"'{name}' must be a JSON array.");
            foreach (var item in array)
            {
                if (!(item is JObject o)) throw new ArgumentException($"Each entry in '{name}' must be an object.");
                var unique = Required((string)o["uniqueName"], name + ".uniqueName");
                list.Add(new Parameter
                {
                    UniqueName = unique,
                    DisplayName = (string)o["displayName"] ?? unique,
                    Description = (string)o["description"],
                    Type = IndexOf(Types, (string)o["type"], name + ".type"),
                    EntityName = ((string)o["entity"])?.Trim().ToLowerInvariant(),
                    Optional = (bool?)o["optional"] ?? false
                });
            }
            var twice = list.GroupBy(p => p.UniqueName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (twice != null) throw new ArgumentException($"'{twice.Key}' appears twice in '{name}'.");
            return list;
        }

        private static Entity ToRecord(string table, Parameter p, Guid apiId)
        {
            var record = new Entity(table, Guid.NewGuid())
            {
                ["customapiid"] = new EntityReference(Api, apiId),
                ["uniquename"] = p.UniqueName,
                ["name"] = p.UniqueName,
                ["displayname"] = p.DisplayName,
                ["description"] = string.IsNullOrWhiteSpace(p.Description) ? p.DisplayName : p.Description,
                ["type"] = new OptionSetValue(p.Type)
            };
            if (!string.IsNullOrEmpty(p.EntityName)) record["logicalentityname"] = p.EntityName;
            if (table == Request) record["isoptional"] = p.Optional;
            return record;
        }

        private void CreateAll(IEnumerable<Entity> records, string solution)
        {
            var transaction = new ExecuteTransactionRequest { Requests = new OrganizationRequestCollection(), ReturnResponses = false };
            foreach (var record in records)
            {
                var create = new CreateRequest { Target = record };
                if (!string.IsNullOrEmpty(solution)) create["SolutionUniqueName"] = solution;
                transaction.Requests.Add(create);
            }
            Conn.Execute(transaction);
        }

        private static IEnumerable<Entity> ToRemove(IList<Entity> current, string[] names, string kind)
        {
            foreach (var n in names ?? new string[0])
                yield return current.FirstOrDefault(c => SameName(c, n))
                             ?? throw new ArgumentException($"There is no {kind} '{n}' on this Custom API.");
        }

        /// <summary>An identical entry that already exists is skipped, so a call repeated after a backup decision succeeds.</summary>
        private static void PlanAdd(string table, Parameter p, Guid apiId, IList<Entity> current, string[] removing, List<Entity> adds, JArray present)
        {
            if ((removing ?? new string[0]).Any(n => string.Equals(n?.Trim(), p.UniqueName, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"'{p.UniqueName}' cannot be removed and added in one call. Remove it first, then add it.");
            var existing = current.FirstOrDefault(c => SameName(c, p.UniqueName));
            if (existing == null) adds.Add(ToRecord(table, p, apiId));
            else if (existing.GetAttributeValue<OptionSetValue>("type")?.Value == p.Type) present.Add(p.UniqueName);
            else throw new ArgumentException($"'{p.UniqueName}' already exists with another type. Remove it first, then add it.");
        }

        private static bool SameName(Entity record, string name) =>
            string.Equals(record.GetAttributeValue<string>("uniquename"), name?.Trim(), StringComparison.OrdinalIgnoreCase);

        private Entity TryFindApi(string nameOrId)
        {
            var value = Required(nameOrId, "customApi");
            var q = new QueryExpression(Api) { ColumnSet = new ColumnSet(true), TopCount = 1 };
            if (Guid.TryParse(value, out var id)) q.Criteria.AddCondition("customapiid", ConditionOperator.Equal, id);
            else q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, value);
            return Conn.RetrieveMultiple(q).Entities.FirstOrDefault();
        }

        private Entity FindApi(string nameOrId) =>
            TryFindApi(nameOrId) ?? throw new ArgumentException($"Custom API '{nameOrId}' was not found.");

        private IList<Entity> Children(string table, Guid apiId)
        {
            var q = new QueryExpression(table) { ColumnSet = new ColumnSet(true) };
            q.Criteria.AddCondition("customapiid", ConditionOperator.Equal, apiId);
            q.Orders.Add(new OrderExpression("uniquename", OrderType.Ascending));
            return Conn.RetrieveMultiple(q).Entities.ToList();
        }

        private IList<string> StepNames(string message)
        {
            var q = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new ColumnSet("name") };
            q.Criteria.AddCondition("ishidden", ConditionOperator.Equal, false);
            var link = q.AddLink("sdkmessage", "sdkmessageid", "sdkmessageid");
            link.LinkCriteria.AddCondition("name", ConditionOperator.Equal, message);
            return Conn.RetrieveMultiple(q).Entities.Select(s => s.GetAttributeValue<string>("name")).ToList();
        }

        private EntityReference PluginType(string typeName)
        {
            var q = new QueryExpression("plugintype") { ColumnSet = new ColumnSet("typename"), TopCount = 1 };
            q.Criteria.AddCondition("typename", ConditionOperator.Equal, typeName.Trim());
            var type = Conn.RetrieveMultiple(q).Entities.FirstOrDefault()
                       ?? throw new ArgumentException($"Plugin type '{typeName}' is not registered. Register its assembly first (register_assembly).");
            return type.ToEntityReference();
        }

        private static JObject Summary(Entity api) => new JObject
        {
            ["Id"] = api.Id,
            ["UniqueName"] = api.GetAttributeValue<string>("uniquename"),
            ["DisplayName"] = api.GetAttributeValue<string>("displayname"),
            ["BindingType"] = NameOf(Bindings, api.GetAttributeValue<OptionSetValue>("bindingtype")),
            ["BoundEntity"] = api.GetAttributeValue<string>("boundentitylogicalname"),
            ["IsFunction"] = api.GetAttributeValue<bool>("isfunction"),
            ["IsPrivate"] = api.GetAttributeValue<bool>("isprivate"),
            ["AllowedStepType"] = NameOf(StepTypes, api.GetAttributeValue<OptionSetValue>("allowedcustomprocessingsteptype")),
            ["PluginType"] = api.GetAttributeValue<EntityReference>("plugintypeid")?.Name,
            ["Managed"] = api.GetAttributeValue<bool>("ismanaged")
        };

        private static JObject Describe(Entity p, bool request)
        {
            var o = new JObject
            {
                ["UniqueName"] = p.GetAttributeValue<string>("uniquename"),
                ["DisplayName"] = p.GetAttributeValue<string>("displayname"),
                ["Type"] = NameOf(Types, p.GetAttributeValue<OptionSetValue>("type")),
                ["Entity"] = p.GetAttributeValue<string>("logicalentityname"),
                ["Description"] = p.GetAttributeValue<string>("description")
            };
            if (request) o["Optional"] = p.GetAttributeValue<bool>("isoptional");
            return o;
        }

        private static string NameOf(string[] names, OptionSetValue value) =>
            value == null ? null : value.Value >= 0 && value.Value < names.Length ? names[value.Value] : value.Value.ToString();

        private static int IndexOf(string[] names, string value, string argument)
        {
            var i = Array.FindIndex(names, n => string.Equals(n, value?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (i < 0) throw new ArgumentException($"'{argument}' must be one of: {string.Join(", ", names)}.");
            return i;
        }

        private static string Required(string value, string argument) =>
            string.IsNullOrWhiteSpace(value) ? throw new ArgumentException($"'{argument}' is required.") : value.Trim();
    }
}
