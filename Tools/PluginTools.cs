using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using D365.OnPrem.McpServer.Plugins;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Plugin Registration Tool equivalents: assemblies, plugin types, steps and images.</summary>
    [McpServerToolType]
    public sealed class PluginTools : CrmToolBase
    {
        public PluginTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        // ---------- Read ----------

        [McpServerTool(Name = "list_plugin_assemblies", ReadOnly = true, Idempotent = true)]
        [Description("List registered plugin assemblies: name, version, isolation mode, source, and their plugin / workflow activity types.")]
        public string ListPluginAssemblies(
            [Description("Optional substring filter on the assembly name.")] string filter = null,
            [Description("Include Microsoft's own assemblies such as ActivityFeeds (default false).")] bool includeSystem = false) => Run(() =>
        {
            var q = new QueryExpression("pluginassembly") { ColumnSet = new ColumnSet("name", "version", "isolationmode", "sourcetype", "publickeytoken", "modifiedon", "ismanaged") };
            q.Orders.Add(new OrderExpression("name", OrderType.Ascending));
            if (!string.IsNullOrWhiteSpace(filter)) q.Criteria.AddCondition("name", ConditionOperator.Like, "%" + filter.Trim() + "%");
            if (!includeSystem)
            {
                q.Criteria.AddCondition("name", ConditionOperator.NotLike, "Microsoft.%");
                // Microsoft's own assemblies (ActivityFeeds etc.) are signed with Microsoft's public key token.
                var notMicrosoft = new FilterExpression(LogicalOperator.Or);
                notMicrosoft.AddCondition("publickeytoken", ConditionOperator.Null);
                notMicrosoft.AddCondition("publickeytoken", ConditionOperator.NotIn, "31bf3856ad364e35", "b77a5c561934e089", "b03f5f7f11d50a3a");
                q.Criteria.AddFilter(notMicrosoft);
            }
            var assemblies = Conn.RetrieveMultiple(q).Entities;

            var types = new QueryExpression("plugintype") { ColumnSet = new ColumnSet("typename", "pluginassemblyid", "isworkflowactivity", "workflowactivitygroupname") };
            if (assemblies.Count > 0) types.Criteria.AddCondition("pluginassemblyid", ConditionOperator.In, assemblies.Select(a => (object)a.Id).ToArray());
            IList<Entity> typeRows = assemblies.Count > 0 ? (IList<Entity>)Conn.RetrieveMultiple(types).Entities : new List<Entity>();

            return new JArray(assemblies.Select(a => new JObject
            {
                ["Id"] = a.Id,
                ["Name"] = a.GetAttributeValue<string>("name"),
                ["Version"] = a.GetAttributeValue<string>("version"),
                ["Isolation"] = a.GetAttributeValue<OptionSetValue>("isolationmode")?.Value == 2 ? "Sandbox" : "None",
                ["Source"] = SourceName(a.GetAttributeValue<OptionSetValue>("sourcetype")?.Value),
                ["Managed"] = a.GetAttributeValue<bool>("ismanaged"),
                ["ModifiedOn"] = a.GetAttributeValue<DateTime?>("modifiedon"),
                ["Types"] = new JArray(typeRows.Where(t => t.GetAttributeValue<EntityReference>("pluginassemblyid")?.Id == a.Id)
                    .OrderBy(t => t.GetAttributeValue<string>("typename"))
                    .Select(t => new JObject
                    {
                        ["Id"] = t.Id,
                        ["TypeName"] = t.GetAttributeValue<string>("typename"),
                        ["Kind"] = t.GetAttributeValue<bool>("isworkflowactivity") ? "WorkflowActivity" : "Plugin"
                    }))
            }));
        });

        [McpServerTool(Name = "list_plugin_steps", ReadOnly = true, Idempotent = true)]
        [Description("List plugin steps with message, entity, stage, mode, rank, filtering attributes, state and images. Filter by assembly, plugin type, entity or message.")]
        public string ListPluginSteps(
            [Description("Assembly name (exact).")] string assemblyName = null,
            [Description("Plugin type full name (exact).")] string pluginTypeName = null,
            [Description("Primary entity logical name.")] string entity = null,
            [Description("Message name, e.g. Create, Update.")] string message = null,
            [Description("Include images (default true).")] bool includeImages = true) => Run(() =>
        {
            var q = new QueryExpression("sdkmessageprocessingstep")
            {
                ColumnSet = new ColumnSet("name", "stage", "mode", "rank", "filteringattributes", "statecode", "eventhandler", "sdkmessageid", "sdkmessagefilterid", "configuration", "description", "asyncautodelete", "ismanaged")
            };
            q.Criteria.AddCondition("ishidden", ConditionOperator.Equal, false);
            var type = q.AddLink("plugintype", "eventhandler", "plugintypeid");
            type.EntityAlias = "t";
            type.Columns = new ColumnSet("typename");
            var asm = type.AddLink("pluginassembly", "pluginassemblyid", "pluginassemblyid");
            asm.EntityAlias = "a";
            asm.Columns = new ColumnSet("name");
            if (!string.IsNullOrWhiteSpace(pluginTypeName)) type.LinkCriteria.AddCondition("typename", ConditionOperator.Equal, pluginTypeName.Trim());
            if (!string.IsNullOrWhiteSpace(assemblyName)) asm.LinkCriteria.AddCondition("name", ConditionOperator.Equal, assemblyName.Trim());
            else asm.LinkCriteria.AddCondition("name", ConditionOperator.NotLike, "Microsoft.%");
            var msg = q.AddLink("sdkmessage", "sdkmessageid", "sdkmessageid");
            msg.EntityAlias = "m";
            msg.Columns = new ColumnSet("name");
            if (!string.IsNullOrWhiteSpace(message)) msg.LinkCriteria.AddCondition("name", ConditionOperator.Equal, message.Trim());
            var filter = q.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid", JoinOperator.LeftOuter);
            filter.EntityAlias = "f";
            filter.Columns = new ColumnSet("primaryobjecttypecode");
            if (!string.IsNullOrWhiteSpace(entity)) filter.LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, entity.Trim().ToLowerInvariant());
            q.Orders.Add(new OrderExpression("name", OrderType.Ascending));
            var steps = Conn.RetrieveMultiple(q).Entities;

            var images = new List<Entity>();
            if (includeImages && steps.Count > 0)
            {
                var iq = new QueryExpression("sdkmessageprocessingstepimage") { ColumnSet = new ColumnSet("name", "entityalias", "imagetype", "attributes", "messagepropertyname", "sdkmessageprocessingstepid") };
                iq.Criteria.AddCondition("sdkmessageprocessingstepid", ConditionOperator.In, steps.Select(s => (object)s.Id).ToArray());
                images = Conn.RetrieveMultiple(iq).Entities.ToList();
            }

            return new JArray(steps.Select(s => new JObject
            {
                ["Id"] = s.Id,
                ["Name"] = s.GetAttributeValue<string>("name"),
                ["Assembly"] = Aliased(s, "a.name"),
                ["PluginType"] = Aliased(s, "t.typename"),
                ["Message"] = Aliased(s, "m.name"),
                ["Entity"] = Aliased(s, "f.primaryobjecttypecode"),
                ["Stage"] = StageName(s.GetAttributeValue<OptionSetValue>("stage")?.Value),
                ["Mode"] = s.GetAttributeValue<OptionSetValue>("mode")?.Value == 1 ? "Async" : "Sync",
                ["Rank"] = s.GetAttributeValue<int>("rank"),
                ["FilteringAttributes"] = s.GetAttributeValue<string>("filteringattributes"),
                ["Enabled"] = s.GetAttributeValue<OptionSetValue>("statecode")?.Value == 0,
                ["Configuration"] = s.GetAttributeValue<string>("configuration"),
                ["Managed"] = s.GetAttributeValue<bool>("ismanaged"),
                ["Images"] = new JArray(images.Where(i => i.GetAttributeValue<EntityReference>("sdkmessageprocessingstepid")?.Id == s.Id).Select(i => new JObject
                {
                    ["Id"] = i.Id,
                    ["Alias"] = i.GetAttributeValue<string>("entityalias"),
                    ["Type"] = ImageTypeName(i.GetAttributeValue<OptionSetValue>("imagetype")?.Value),
                    ["Attributes"] = i.GetAttributeValue<string>("attributes"),
                    ["MessageProperty"] = i.GetAttributeValue<string>("messagepropertyname")
                }))
            }));
        });

        // ---------- Assemblies ----------

        [McpServerTool(Name = "register_assembly")]
        [Description("Register a plugin assembly from a local .dll, or update it if an assembly with the same name exists (new content and version). " +
                     "Plugin (IPlugin) and custom workflow activity (CodeActivity) classes are found automatically and registered as plugin types; " +
                     "existing types and steps are kept. Sandbox isolation needs a strong-named assembly.")]
        public string RegisterAssembly(
            [Description("Path to the compiled plugin .dll.")] string filePath,
            [Description("Sandbox (default) or None.")] string isolationMode = "Sandbox",
            [Description("Solution to add new components to (defaults to the profile's default solution).")] string solutionUniqueName = null,
            [Description("Optional explicit type names to register instead of automatic discovery.")] string[] typeNames = null,
            [Description("Workflow activity group name shown in the process designer (default: assembly name and version).")] string workflowActivityGroup = null) =>
            Write("register_assembly", () =>
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(filePath));
            if (!File.Exists(path)) throw new FileNotFoundException("Assembly not found.", path);
            var bytes = File.ReadAllBytes(path);
            var an = AssemblyName.GetAssemblyName(path);
            var token = an.GetPublicKeyToken();
            var tokenHex = token == null || token.Length == 0 ? null : BitConverter.ToString(token).Replace("-", string.Empty).ToLowerInvariant();
            var isolation = string.Equals(isolationMode, "None", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
            if (isolation == 2 && tokenHex == null) throw new ArgumentException("Sandbox isolation needs a strong-named assembly (sign it with a .snk key), or use isolationMode 'None'.");
            var solution = Conn.ResolveSolution(solutionUniqueName);
            var version = an.Version.ToString();

            var existing = FindAssembly(an.Name);
            var assembly = new Entity("pluginassembly")
            {
                ["content"] = Convert.ToBase64String(bytes),
                ["version"] = version,
                ["culture"] = string.IsNullOrEmpty(an.CultureName) ? "neutral" : an.CultureName,
                ["publickeytoken"] = tokenHex,
                ["isolationmode"] = new OptionSetValue(isolation),
                ["sourcetype"] = new OptionSetValue(0)
            };
            Guid assemblyId;
            if (existing != null)
            {
                assembly.Id = assemblyId = existing.Id;
                Conn.Update(assembly, solution);
            }
            else
            {
                assembly["name"] = an.Name;
                assemblyId = Conn.Create(assembly, solution);
            }

            var discovered = typeNames != null && typeNames.Length > 0
                ? PluginInspector.FindTypes(bytes).Where(t => typeNames.Contains(t.FullName)).ToList()
                : PluginInspector.FindTypes(bytes).ToList();
            if (typeNames != null)
                foreach (var n in typeNames.Where(n => discovered.All(d => d.FullName != n)))
                    discovered.Add(new DiscoveredType { FullName = n, Kind = "Plugin" });

            var tq = new QueryExpression("plugintype") { ColumnSet = new ColumnSet("typename") };
            tq.Criteria.AddCondition("pluginassemblyid", ConditionOperator.Equal, assemblyId);
            var registered = Conn.RetrieveMultiple(tq).Entities.Select(t => t.GetAttributeValue<string>("typename")).ToList();
            var group = string.IsNullOrWhiteSpace(workflowActivityGroup) ? $"{an.Name} ({version})" : workflowActivityGroup.Trim();

            var added = new JArray();
            foreach (var t in discovered.Where(d => !registered.Contains(d.FullName)))
            {
                var pt = new Entity("plugintype")
                {
                    ["pluginassemblyid"] = new EntityReference("pluginassembly", assemblyId),
                    ["typename"] = t.FullName,
                    ["name"] = t.FullName,
                    ["friendlyname"] = Guid.NewGuid().ToString()
                };
                if (t.Kind == "WorkflowActivity")
                {
                    pt["workflowactivitygroupname"] = group;
                    pt["name"] = t.FullName.Substring(t.FullName.LastIndexOf('.') + 1);
                }
                var id = Conn.Create(pt, solution);
                added.Add(new JObject { ["Id"] = id, ["TypeName"] = t.FullName, ["Kind"] = t.Kind });
            }
            var missing = registered.Where(r => discovered.All(d => d.FullName != r)).ToList();

            return new JObject
            {
                ["AssemblyId"] = assemblyId,
                ["Name"] = an.Name,
                ["Version"] = version,
                ["Action"] = existing != null ? "Updated" : "Registered",
                ["Isolation"] = isolation == 2 ? "Sandbox" : "None",
                ["TypesAdded"] = added,
                ["TypesAlreadyRegistered"] = registered.Count,
                ["TypesNoLongerInDll"] = new JArray(missing),
                ["Note"] = missing.Count > 0 ? "Types listed under TypesNoLongerInDll are still registered; unregister their steps and delete them with delete_plugin_type if they were removed on purpose." : null
            };
        });

        [McpServerTool(Name = "delete_plugin_type", Destructive = true)]
        [Description("Delete a registered plugin type and all of its steps (with their images).")]
        public string DeletePluginType([Description("Plugin type full name.")] string typeName) => Write("delete_plugin_type", () =>
        {
            var type = FindType(typeName);
            var deleted = DeleteStepsOf(type.Id);
            Conn.Delete("plugintype", type.Id);
            return new JObject { ["DeletedType"] = typeName, ["DeletedSteps"] = deleted };
        });

        [McpServerTool(Name = "unregister_assembly", Destructive = true)]
        [Description("Unregister a plugin assembly completely: its steps, images, plugin types and the assembly. Check list_plugin_steps first.")]
        public string UnregisterAssembly([Description("Assembly name.")] string assemblyName) => Write("unregister_assembly", () =>
        {
            var asm = FindAssembly(assemblyName) ?? throw new ArgumentException($"Assembly '{assemblyName}' is not registered.");
            var tq = new QueryExpression("plugintype") { ColumnSet = new ColumnSet("typename") };
            tq.Criteria.AddCondition("pluginassemblyid", ConditionOperator.Equal, asm.Id);
            var steps = 0;
            var types = Conn.RetrieveMultiple(tq).Entities;
            foreach (var t in types)
            {
                steps += DeleteStepsOf(t.Id);
                Conn.Delete("plugintype", t.Id);
            }
            Conn.Delete("pluginassembly", asm.Id);
            return new JObject { ["Unregistered"] = assemblyName, ["DeletedTypes"] = types.Count, ["DeletedSteps"] = steps };
        });

        // ---------- Steps ----------

        [McpServerTool(Name = "register_step")]
        [Description("Register a plugin step: plugin type + message + entity + stage (PreValidation, PreOperation, PostOperation) + mode (Sync, Async). " +
                     "For Update, pass filteringAttributes so the plugin only runs when those columns change.")]
        public string RegisterStep(
            [Description("Plugin type full name, e.g. 'Contoso.Plugins.AccountPreCreate'.")] string pluginTypeName,
            [Description("Message, e.g. Create, Update, Delete, Assign, SetState, or a custom action name.")] string message,
            [Description("Primary entity logical name (omit for messages without an entity).")] string entity = null,
            [Description("PreValidation, PreOperation or PostOperation (or 10, 20, 40).")] string stage = "PostOperation",
            [Description("Sync or Async.")] string mode = "Sync",
            [Description("Execution order among steps on the same event.")] int rank = 1,
            [Description("Comma-separated column logical names (Update only).")] string filteringAttributes = null,
            [Description("Unsecure configuration string passed to the plugin constructor.")] string configuration = null,
            [Description("Step name; defaults to '<type>: <message> of <entity>'.")] string name = null,
            [Description("Description.")] string description = null,
            [Description("Async only: delete the system job when it succeeds.")] bool asyncAutoDelete = true,
            [Description("Solution to add the step to (defaults to the profile's default solution).")] string solutionUniqueName = null) =>
            Write("register_step", () =>
        {
            var type = FindType(pluginTypeName);
            var messageRef = FindMessage(message);
            var filterRef = string.IsNullOrWhiteSpace(entity) ? null : FindFilter(messageRef.Id, message, entity);
            var stageValue = ParseStage(stage);
            var modeValue = ParseMode(mode);
            if (modeValue == 1 && stageValue != 40) throw new ArgumentException("Async steps must use the PostOperation stage.");
            var step = new Entity("sdkmessageprocessingstep")
            {
                ["name"] = string.IsNullOrWhiteSpace(name) ? $"{pluginTypeName}: {message} of {(string.IsNullOrWhiteSpace(entity) ? "any entity" : entity)}" : name.Trim(),
                ["description"] = description,
                ["eventhandler"] = new EntityReference("plugintype", type.Id),
                ["sdkmessageid"] = messageRef,
                ["sdkmessagefilterid"] = filterRef,
                ["stage"] = new OptionSetValue(stageValue),
                ["mode"] = new OptionSetValue(modeValue),
                ["rank"] = rank,
                ["supporteddeployment"] = new OptionSetValue(0),
                ["configuration"] = configuration,
                ["asyncautodelete"] = modeValue == 1 && asyncAutoDelete
            };
            if (!string.IsNullOrWhiteSpace(filteringAttributes)) step["filteringattributes"] = NormalizeAttributes(filteringAttributes);
            var id = Conn.Create(step, Conn.ResolveSolution(solutionUniqueName));
            return new JObject { ["StepId"] = id, ["Name"] = (string)step["name"], ["Stage"] = StageName(stageValue), ["Mode"] = modeValue == 1 ? "Async" : "Sync" };
        });

        [McpServerTool(Name = "update_step")]
        [Description("Change a plugin step: stage, mode, rank, filtering attributes, configuration, name or description. Only the values you pass change.")]
        public string UpdateStep(
            [Description("Step id (from list_plugin_steps).")] string stepId,
            [Description("PreValidation, PreOperation or PostOperation.")] string stage = null,
            [Description("Sync or Async.")] string mode = null,
            [Description("Execution order.")] int? rank = null,
            [Description("Comma-separated columns; pass an empty string to clear (runs on any change).")] string filteringAttributes = null,
            [Description("Unsecure configuration.")] string configuration = null,
            [Description("Step name.")] string name = null,
            [Description("Description.")] string description = null) => Write("update_step", () =>
        {
            var id = ParseGuid(stepId, nameof(stepId));
            var step = new Entity("sdkmessageprocessingstep", id);
            if (stage != null) step["stage"] = new OptionSetValue(ParseStage(stage));
            if (mode != null) step["mode"] = new OptionSetValue(ParseMode(mode));
            if (rank.HasValue) step["rank"] = rank.Value;
            if (filteringAttributes != null) step["filteringattributes"] = string.IsNullOrWhiteSpace(filteringAttributes) ? null : NormalizeAttributes(filteringAttributes);
            if (configuration != null) step["configuration"] = configuration;
            if (name != null) step["name"] = name;
            if (description != null) step["description"] = description;
            if (step.Attributes.Count == 0) throw new ArgumentException("Nothing to change.");
            Conn.Update(step);
            return new JObject { ["StepId"] = id, ["Changed"] = new JArray(step.Attributes.Keys) };
        });

        [McpServerTool(Name = "set_step_state", Idempotent = true)]
        [Description("Enable or disable plugin steps (by step ids, or every step of a plugin type or assembly).")]
        public string SetStepState(
            [Description("true to enable, false to disable.")] bool enabled,
            [Description("Step ids.")] string[] stepIds = null,
            [Description("All steps of this plugin type.")] string pluginTypeName = null,
            [Description("All steps of this assembly.")] string assemblyName = null) => Write("set_step_state", () =>
        {
            var ids = new List<Guid>();
            foreach (var s in stepIds ?? new string[0]) ids.Add(ParseGuid(s, nameof(stepIds)));
            if (!string.IsNullOrWhiteSpace(pluginTypeName)) ids.AddRange(StepIdsOf(FindType(pluginTypeName).Id));
            if (!string.IsNullOrWhiteSpace(assemblyName))
            {
                var asm = FindAssembly(assemblyName) ?? throw new ArgumentException($"Assembly '{assemblyName}' is not registered.");
                var tq = new QueryExpression("plugintype") { ColumnSet = new ColumnSet(false) };
                tq.Criteria.AddCondition("pluginassemblyid", ConditionOperator.Equal, asm.Id);
                foreach (var t in Conn.RetrieveMultiple(tq).Entities) ids.AddRange(StepIdsOf(t.Id));
            }
            if (ids.Count == 0) throw new ArgumentException("No steps selected.");
            foreach (var id in ids.Distinct())
                Conn.Execute(new SetStateRequest
                {
                    EntityMoniker = new EntityReference("sdkmessageprocessingstep", id),
                    State = new OptionSetValue(enabled ? 0 : 1),
                    Status = new OptionSetValue(enabled ? 1 : 2)
                });
            return new JObject { ["Enabled"] = enabled, ["Steps"] = ids.Distinct().Count() };
        });

        [McpServerTool(Name = "delete_step", Destructive = true)]
        [Description("Delete a plugin step and its images.")]
        public string DeleteStep([Description("Step id.")] string stepId) => Write("delete_step", () =>
        {
            var id = ParseGuid(stepId, nameof(stepId));
            DeleteImagesOf(id);
            Conn.Delete("sdkmessageprocessingstep", id);
            return new JObject { ["DeletedStep"] = id };
        });

        // ---------- Images ----------

        [McpServerTool(Name = "register_image")]
        [Description("Add a pre-image, post-image or both to a plugin step. The message property (Target or Id) is picked from the step's message.")]
        public string RegisterImage(
            [Description("Step id.")] string stepId,
            [Description("Pre, Post or Both.")] string imageType,
            [Description("Alias the plugin uses, e.g. 'PreImage'.")] string alias,
            [Description("Comma-separated columns; empty for all columns (slower).")] string attributes = null,
            [Description("Display name; defaults to the alias.")] string name = null) => Write("register_image", () =>
        {
            var id = ParseGuid(stepId, nameof(stepId));
            var step = Conn.Retrieve("sdkmessageprocessingstep", id, new ColumnSet("sdkmessageid", "stage"));
            var messageName = Conn.Retrieve("sdkmessage", step.GetAttributeValue<EntityReference>("sdkmessageid").Id, new ColumnSet("name")).GetAttributeValue<string>("name");
            var type = ParseImageType(imageType);
            if (messageName == "Create" && type != 1) throw new ArgumentException("Create steps only support post-images.");
            if (messageName == "Delete" && type != 0) throw new ArgumentException("Delete steps only support pre-images.");
            var property = messageName == "Create" ? "Id" : messageName == "SetState" || messageName == "SetStateDynamicEntity" ? "EntityMoniker" : "Target";
            var image = new Entity("sdkmessageprocessingstepimage")
            {
                ["sdkmessageprocessingstepid"] = new EntityReference("sdkmessageprocessingstep", id),
                ["imagetype"] = new OptionSetValue(type),
                ["entityalias"] = alias,
                ["name"] = string.IsNullOrWhiteSpace(name) ? alias : name,
                ["messagepropertyname"] = property
            };
            if (!string.IsNullOrWhiteSpace(attributes)) image["attributes"] = NormalizeAttributes(attributes);
            var imageId = Conn.Create(image);
            return new JObject { ["ImageId"] = imageId, ["Type"] = ImageTypeName(type), ["Alias"] = alias, ["MessageProperty"] = property };
        });

        [McpServerTool(Name = "delete_image", Destructive = true)]
        [Description("Delete a plugin step image.")]
        public string DeleteImage([Description("Image id.")] string imageId) => Write("delete_image", () =>
        {
            var id = ParseGuid(imageId, nameof(imageId));
            Conn.Delete("sdkmessageprocessingstepimage", id);
            return new JObject { ["DeletedImage"] = id };
        });

        // ---------- helpers ----------

        private Entity FindAssembly(string name)
        {
            var q = new QueryExpression("pluginassembly") { ColumnSet = new ColumnSet("name", "ismanaged"), TopCount = 1 };
            q.Criteria.AddCondition("name", ConditionOperator.Equal, name.Trim());
            return Conn.RetrieveMultiple(q).Entities.FirstOrDefault();
        }

        private Entity FindType(string typeName)
        {
            if (string.IsNullOrWhiteSpace(typeName)) throw new ArgumentException("Plugin type name is required.");
            var q = new QueryExpression("plugintype") { ColumnSet = new ColumnSet("typename"), TopCount = 2 };
            q.Criteria.AddCondition("typename", ConditionOperator.Equal, typeName.Trim());
            var found = Conn.RetrieveMultiple(q).Entities;
            if (found.Count == 0) throw new ArgumentException($"Plugin type '{typeName}' is not registered. Register its assembly first (register_assembly).");
            return found[0];
        }

        private EntityReference FindMessage(string message)
        {
            var q = new QueryExpression("sdkmessage") { ColumnSet = new ColumnSet("name"), TopCount = 1 };
            q.Criteria.AddCondition("name", ConditionOperator.Equal, message.Trim());
            var m = Conn.RetrieveMultiple(q).Entities.FirstOrDefault() ?? throw new ArgumentException($"Message '{message}' not found.");
            return m.ToEntityReference();
        }

        private EntityReference FindFilter(Guid messageId, string message, string entity)
        {
            var q = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet("sdkmessagefilterid"), TopCount = 1 };
            q.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, messageId);
            q.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, entity.Trim().ToLowerInvariant());
            var f = Conn.RetrieveMultiple(q).Entities.FirstOrDefault()
                    ?? throw new ArgumentException($"Message '{message}' is not available for entity '{entity}' (no message filter), or the entity name is wrong.");
            return f.ToEntityReference();
        }

        private IEnumerable<Guid> StepIdsOf(Guid typeId)
        {
            var q = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new ColumnSet(false) };
            q.Criteria.AddCondition("eventhandler", ConditionOperator.Equal, typeId);
            return Conn.RetrieveMultiple(q).Entities.Select(e => e.Id).ToList();
        }

        private int DeleteStepsOf(Guid typeId)
        {
            var ids = StepIdsOf(typeId).ToList();
            foreach (var id in ids)
            {
                DeleteImagesOf(id);
                Conn.Delete("sdkmessageprocessingstep", id);
            }
            return ids.Count;
        }

        private void DeleteImagesOf(Guid stepId)
        {
            var q = new QueryExpression("sdkmessageprocessingstepimage") { ColumnSet = new ColumnSet(false) };
            q.Criteria.AddCondition("sdkmessageprocessingstepid", ConditionOperator.Equal, stepId);
            foreach (var i in Conn.RetrieveMultiple(q).Entities) Conn.Delete("sdkmessageprocessingstepimage", i.Id);
        }

        private static string Aliased(Entity e, string key) => (e.GetAttributeValue<AliasedValue>(key)?.Value) as string;

        private static string NormalizeAttributes(string list) =>
            string.Join(",", list.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(a => a.Trim().ToLowerInvariant()).Distinct());

        private static int ParseStage(string stage)
        {
            switch ((stage ?? string.Empty).Trim().ToLowerInvariant().Replace("-", string.Empty).Replace(" ", string.Empty))
            {
                case "10": case "prevalidation": return 10;
                case "20": case "preoperation": return 20;
                case "40": case "postoperation": return 40;
                default: throw new ArgumentException("Stage must be PreValidation, PreOperation or PostOperation.");
            }
        }

        private static int ParseMode(string mode)
        {
            switch ((mode ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "0": case "sync": case "synchronous": return 0;
                case "1": case "async": case "asynchronous": return 1;
                default: throw new ArgumentException("Mode must be Sync or Async.");
            }
        }

        private static int ParseImageType(string t)
        {
            switch ((t ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "0": case "pre": case "preimage": return 0;
                case "1": case "post": case "postimage": return 1;
                case "2": case "both": return 2;
                default: throw new ArgumentException("Image type must be Pre, Post or Both.");
            }
        }

        private static string StageName(int? v) => v == 10 ? "PreValidation" : v == 20 ? "PreOperation" : v == 40 ? "PostOperation" : v?.ToString();
        private static string ImageTypeName(int? v) => v == 0 ? "Pre" : v == 1 ? "Post" : v == 2 ? "Both" : v?.ToString();
        private static string SourceName(int? v) => v == 0 ? "Database" : v == 1 ? "Disk" : v == 2 ? "GAC" : v?.ToString();
    }
}
