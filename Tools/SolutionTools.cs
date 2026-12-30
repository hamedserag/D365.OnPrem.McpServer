using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    [McpServerToolType]
    public sealed class SolutionTools : CrmToolBase
    {
        public SolutionTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "list_solutions", ReadOnly = true, Idempotent = true)]
        [Description("List solutions in the organization (unique name, display name, version, managed flag, publisher).")]
        public string ListSolutions(
            [Description("Include managed solutions.")] bool includeManaged = false,
            [Description("Optional substring filter on unique or friendly name.")] string filter = null, [Description(ProfileHelp)] string profile = null)
        {
            return Run(profile, () =>
            {
                var q = new QueryExpression("solution")
                {
                    ColumnSet = new ColumnSet("uniquename", "friendlyname", "version", "ismanaged", "publisherid", "installedon", "modifiedon", "parentsolutionid"),
                    Orders = { new OrderExpression("friendlyname", OrderType.Ascending) }
                };
                q.Criteria.AddCondition("isvisible", ConditionOperator.Equal, true);
                if (!includeManaged) q.Criteria.AddCondition("ismanaged", ConditionOperator.Equal, false);
                if (!string.IsNullOrWhiteSpace(filter))
                {
                    var f = q.Criteria.AddFilter(LogicalOperator.Or);
                    f.AddCondition("uniquename", ConditionOperator.Like, $"%{filter.Trim()}%");
                    f.AddCondition("friendlyname", ConditionOperator.Like, $"%{filter.Trim()}%");
                }
                return Conn.RetrieveMultiple(q).Entities.Select(e => new JObject
                {
                    ["UniqueName"] = e.GetAttributeValue<string>("uniquename"),
                    ["FriendlyName"] = e.GetAttributeValue<string>("friendlyname"),
                    ["Version"] = e.GetAttributeValue<string>("version"),
                    ["IsManaged"] = e.GetAttributeValue<bool>("ismanaged"),
                    ["Publisher"] = e.GetAttributeValue<EntityReference>("publisherid")?.Name,
                    ["ParentSolution"] = e.GetAttributeValue<EntityReference>("parentsolutionid")?.Name,
                    ["ModifiedOn"] = e.GetAttributeValue<DateTime?>("modifiedon"),
                    ["SolutionId"] = e.Id
                }).ToList();
            });
        }

        [McpServerTool(Name = "list_publishers", ReadOnly = true, Idempotent = true)]
        [Description("List solution publishers with their customization prefix and option value prefix.")]
        public string ListPublishers()
        {
            return Run(() =>
            {
                var q = new QueryExpression("publisher") { ColumnSet = new ColumnSet("uniquename", "friendlyname", "customizationprefix", "customizationoptionvalueprefix", "isreadonly") };
                return Conn.RetrieveMultiple(q).Entities.Select(e => new JObject
                {
                    ["UniqueName"] = e.GetAttributeValue<string>("uniquename"),
                    ["FriendlyName"] = e.GetAttributeValue<string>("friendlyname"),
                    ["Prefix"] = e.GetAttributeValue<string>("customizationprefix"),
                    ["OptionValuePrefix"] = e.GetAttributeValue<int?>("customizationoptionvalueprefix"),
                    ["PublisherId"] = e.Id
                }).ToList();
            });
        }

        [McpServerTool(Name = "create_publisher")]
        [Description("Create a solution publisher.")]
        public string CreatePublisher(
            [Description("Unique name (letters, digits, underscore).")] string uniqueName,
            [Description("Display name.")] string friendlyName,
            [Description("Customization prefix, 2-8 chars, e.g. 'new'.")] string prefix,
            [Description("Option value prefix (10000-99999).")] int optionValuePrefix,
            [Description("Optional description.")] string description = null)
        {
            return Write("create_publisher", () =>
            {
                var e = new Entity("publisher")
                {
                    ["uniquename"] = uniqueName,
                    ["friendlyname"] = friendlyName,
                    ["customizationprefix"] = prefix,
                    ["customizationoptionvalueprefix"] = optionValuePrefix,
                    ["description"] = description
                };
                return new JObject { ["PublisherId"] = Conn.Create(e) };
            });
        }

        [McpServerTool(Name = "create_solution")]
        [Description("Create an unmanaged solution linked to a publisher.")]
        public string CreateSolution(
            [Description("Solution unique name.")] string uniqueName,
            [Description("Display name.")] string friendlyName,
            [Description("Publisher unique name (see list_publishers).")] string publisherUniqueName,
            [Description("Version, e.g. 1.0.0.0.")] string version = "1.0.0.0",
            [Description("Optional description.")] string description = null)
        {
            return Write("create_solution", () =>
            {
                var publisherId = FindId("publisher", "uniquename", publisherUniqueName);
                var e = new Entity("solution")
                {
                    ["uniquename"] = uniqueName,
                    ["friendlyname"] = friendlyName,
                    ["publisherid"] = new EntityReference("publisher", publisherId),
                    ["version"] = version,
                    ["description"] = description
                };
                return new JObject { ["SolutionId"] = Conn.Create(e) };
            });
        }

        [McpServerTool(Name = "get_solution", ReadOnly = true, Idempotent = true)]
        [Description("Get a solution's details and its components (grouped by component type, with friendly names resolved where possible).")]
        public string GetSolution(
            [Description("Solution unique name.")] string solutionUniqueName,
            [Description("Optional component type filter (name or code), e.g. 'Entity', 'WebResource', 61.")] string componentType = null,
            [Description("Resolve component names (slower for large solutions).")] bool resolveNames = true, [Description(ProfileHelp)] string profile = null)
        {
            return Run(profile, () =>
            {
                var solution = FindSolution(solutionUniqueName, "uniquename", "friendlyname", "version", "ismanaged", "publisherid", "description", "parentsolutionid");
                var q = new QueryExpression("solutioncomponent") { ColumnSet = new ColumnSet("componenttype", "objectid", "rootcomponentbehavior", "rootsolutioncomponentid", "ismetadata") };
                q.Criteria.AddCondition("solutionid", ConditionOperator.Equal, solution.Id);
                if (!string.IsNullOrWhiteSpace(componentType))
                    q.Criteria.AddCondition("componenttype", ConditionOperator.Equal, SolutionComponents.ParseType(componentType));
                var components = RetrieveAll(q);

                var groups = new JObject();
                foreach (var g in components.GroupBy(c => c.GetAttributeValue<OptionSetValue>("componenttype")?.Value ?? 0).OrderBy(g => g.Key))
                {
                    var ids = g.Select(c => c.GetAttributeValue<Guid>("objectid")).ToList();
                    var names = resolveNames ? SolutionComponents.ResolveNames(Conn, g.Key, ids) : new Dictionary<Guid, string>();
                    groups[$"{SolutionComponents.TypeName(g.Key)} ({g.Key})"] = new JArray(g.Select(c =>
                    {
                        var id = c.GetAttributeValue<Guid>("objectid");
                        var item = new JObject { ["ObjectId"] = id };
                        if (names.TryGetValue(id, out var n)) item["Name"] = n;
                        var behavior = c.GetAttributeValue<OptionSetValue>("rootcomponentbehavior")?.Value;
                        if (behavior.HasValue) item["RootComponentBehavior"] = behavior == 0 ? "IncludeSubcomponents" : behavior == 1 ? "DoNotIncludeSubcomponents" : "IncludeAsShellOnly";
                        if (c.GetAttributeValue<EntityReference>("rootsolutioncomponentid") != null) item["IsSubcomponent"] = true;
                        return item;
                    }).OrderBy(x => (string)x["Name"]));
                }

                return new JObject
                {
                    ["UniqueName"] = solution.GetAttributeValue<string>("uniquename"),
                    ["FriendlyName"] = solution.GetAttributeValue<string>("friendlyname"),
                    ["Version"] = solution.GetAttributeValue<string>("version"),
                    ["IsManaged"] = solution.GetAttributeValue<bool>("ismanaged"),
                    ["Publisher"] = solution.GetAttributeValue<EntityReference>("publisherid")?.Name,
                    ["ParentSolution"] = solution.GetAttributeValue<EntityReference>("parentsolutionid")?.Name,
                    ["Description"] = solution.GetAttributeValue<string>("description"),
                    ["SolutionId"] = solution.Id,
                    ["ComponentCount"] = components.Count,
                    ["Components"] = groups
                };
            });
        }

        [McpServerTool(Name = "add_solution_component")]
        [Description("Add an existing component to an unmanaged solution. Identify it by componentId (GUID) or componentName: " +
                     "Entity 'account'; Attribute 'account.new_code'; Relationship/OptionSet schema name; EntityKey 'account.keyname'; " +
                     "SystemForm/SavedQuery 'entity/Name'; WebResource/PluginAssembly/Step/Role/Workflow/AppModule by name.")]
        public string AddSolutionComponent(
            [Description("Target solution unique name (defaults to D365_DEFAULT_SOLUTION).")] string solutionUniqueName,
            [Description("Component type name or code, e.g. Entity, Attribute, OptionSet, Relationship, SystemForm, SavedQuery, WebResource, Workflow, PluginAssembly, SDKMessageProcessingStep, Role, SiteMap, AppModule.")] string componentType,
            [Description("Component name (see description for formats).")] string componentName = null,
            [Description("Component GUID (alternative to componentName).")] string componentId = null,
            [Description("Also add required components.")] bool addRequiredComponents = false,
            [Description("Entities only: add the entity without all its subcomponents (attributes/forms/views).")] bool doNotIncludeSubcomponents = false)
        {
            return Write("add_solution_component", () =>
            {
                var type = SolutionComponents.ParseType(componentType);
                var id = SolutionComponents.ResolveId(Conn, type, componentId ?? componentName);
                var solution = RequireSolution(solutionUniqueName);
                var resp = Conn.Execute<AddSolutionComponentResponse>(new AddSolutionComponentRequest
                {
                    SolutionUniqueName = solution,
                    ComponentType = type,
                    ComponentId = id,
                    AddRequiredComponents = addRequiredComponents,
                    DoNotIncludeSubcomponents = doNotIncludeSubcomponents
                });
                return new JObject { ["Solution"] = solution, ["ComponentType"] = SolutionComponents.TypeName(type), ["ComponentId"] = id, ["SolutionComponentId"] = resp.id };
            });
        }

        [McpServerTool(Name = "remove_solution_component", Destructive = true)]
        [Description("Remove a component from an unmanaged solution (the component itself is not deleted).")]
        public string RemoveSolutionComponent(
            [Description("Solution unique name (defaults to D365_DEFAULT_SOLUTION).")] string solutionUniqueName,
            [Description("Component type name or code.")] string componentType,
            [Description("Component name (same formats as add_solution_component).")] string componentName = null,
            [Description("Component GUID.")] string componentId = null)
        {
            return Write("remove_solution_component", () =>
            {
                var type = SolutionComponents.ParseType(componentType);
                var id = SolutionComponents.ResolveId(Conn, type, componentId ?? componentName);
                var solution = RequireSolution(solutionUniqueName);
                Conn.Execute(new RemoveSolutionComponentRequest { SolutionUniqueName = solution, ComponentType = type, ComponentId = id });
                return new JObject { ["Removed"] = true, ["Solution"] = solution, ["ComponentType"] = SolutionComponents.TypeName(type), ["ComponentId"] = id };
            });
        }

        [McpServerTool(Name = "export_solution", ReadOnly = true)]
        [Description("Export a solution to a .zip file on the local machine.")]
        public string ExportSolution(
            [Description("Solution unique name.")] string solutionUniqueName,
            [Description("Export as managed.")] bool managed = false,
            [Description("Output .zip path or directory. Defaults to the server output directory.")] string outputPath = null,
            [Description("Optional target CRM version, e.g. '9.0.0.0'.")] string targetVersion = null,
            [Description("Organization settings to include: AutoNumbering, Calendar, Customization, EmailTracking, General, IsvConfig, Marketing, OutlookSynchronization, RelationshipRoles, Sales.")]
            string[] exportSettings = null, [Description(ProfileHelp)] string profile = null)
        {
            return Run(profile, () =>
            {
                var req = new ExportSolutionRequest { SolutionName = solutionUniqueName, Managed = managed };
                if (!string.IsNullOrWhiteSpace(targetVersion)) req.TargetVersion = targetVersion;
                foreach (var s in exportSettings ?? new string[0])
                {
                    var prop = typeof(ExportSolutionRequest).GetProperty("Export" + s.Trim() + (s.Trim().EndsWith("Settings", StringComparison.OrdinalIgnoreCase) ? string.Empty : "Settings"))
                               ?? typeof(ExportSolutionRequest).GetProperty("Export" + s.Trim());
                    if (prop == null || prop.PropertyType != typeof(bool)) throw new ArgumentException($"Unknown export setting '{s}'.");
                    prop.SetValue(req, true);
                }
                var resp = Conn.Execute<ExportSolutionResponse>(req);
                var fileName = $"{solutionUniqueName}{(managed ? "_managed" : string.Empty)}.zip";
                string path;
                if (string.IsNullOrWhiteSpace(outputPath)) path = Path.Combine(Conn.OutputDirectory, fileName);
                else
                {
                    path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(outputPath));
                    if (Directory.Exists(path) || path.EndsWith("\\") || path.EndsWith("/")) path = Path.Combine(path, fileName);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, resp.ExportSolutionFile);
                return new JObject { ["Solution"] = solutionUniqueName, ["Managed"] = managed, ["File"] = path, ["Bytes"] = resp.ExportSolutionFile.Length };
            });
        }

        [McpServerTool(Name = "import_solution")]
        [Description("Import a solution .zip from the local machine. Synchronous by default (uses D365_TIMEOUT_MINUTES); set runAsync=true for large solutions " +
                     "and poll with get_import_job / get_async_operation.")]
        public string ImportSolution(
            [Description("Path to the solution .zip.")] string filePath,
            [Description("Overwrite unmanaged customizations.")] bool overwriteUnmanagedCustomizations = true,
            [Description("Activate processes/workflows after import.")] bool publishWorkflows = true,
            [Description("Convert unmanaged components to managed (when importing a managed solution).")] bool convertToManaged = false,
            [Description("Import as a holding solution (managed upgrade staging).")] bool holdingSolution = false,
            [Description("Skip product update dependencies.")] bool skipProductUpdateDependencies = false,
            [Description("Run as an async operation and return immediately.")] bool runAsync = false, [Description(ProfileHelp)] string profile = null)
        {
            return Write(profile, "import_solution", () =>
            {
                var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(filePath));
                if (!File.Exists(path)) throw new FileNotFoundException("Solution file not found.", path);
                var importJobId = Guid.NewGuid();
                var req = new ImportSolutionRequest
                {
                    CustomizationFile = File.ReadAllBytes(path),
                    OverwriteUnmanagedCustomizations = overwriteUnmanagedCustomizations,
                    PublishWorkflows = publishWorkflows,
                    ConvertToManaged = convertToManaged,
                    HoldingSolution = holdingSolution,
                    SkipProductUpdateDependencies = skipProductUpdateDependencies,
                    ImportJobId = importJobId
                };

                if (runAsync)
                {
                    var resp = Conn.Execute<ExecuteAsyncResponse>(new ExecuteAsyncRequest { Request = req });
                    return new JObject { ["ImportJobId"] = importJobId, ["AsyncOperationId"] = resp.AsyncJobId, ["Status"] = "Started" };
                }

                try
                {
                    Conn.Execute(req);
                }
                catch (Exception ex)
                {
                    var job = TryGetImportJob(importJobId);
                    throw new InvalidOperationException(Conn.Wrap(ex).Message + (job != null ? " Import job: " + job.ToString(Newtonsoft.Json.Formatting.None) : string.Empty), ex);
                }
                Conn.InvalidateMetadata();
                var result = TryGetImportJob(importJobId) ?? new JObject();
                result["ImportJobId"] = importJobId;
                result["Status"] = "Completed";
                return result;
            });
        }

        [McpServerTool(Name = "get_import_job", ReadOnly = true, Idempotent = true)]
        [Description("Get progress and per-component results of a solution import job (failures are listed with their error text).")]
        public string GetImportJob([Description("Import job id.")] string importJobId, [Description(ProfileHelp)] string profile = null) =>
            Run(profile, () => TryGetImportJob(ParseGuid(importJobId, nameof(importJobId))) ?? throw new ArgumentException("Import job not found."));

        [McpServerTool(Name = "get_async_operation", ReadOnly = true, Idempotent = true)]
        [Description("Get the status of an async operation (system job), e.g. from an async import or publish.")]
        public string GetAsyncOperation([Description("Async operation id.")] string asyncOperationId, [Description(ProfileHelp)] string profile = null)
        {
            return Run(profile, () =>
            {
                var e = Conn.Retrieve("asyncoperation", ParseGuid(asyncOperationId, nameof(asyncOperationId)),
                    new ColumnSet("name", "operationtype", "statecode", "statuscode", "message", "friendlymessage", "startedon", "completedon", "createdon"));
                return new JObject
                {
                    ["Name"] = e.GetAttributeValue<string>("name"),
                    ["State"] = e.FormattedValues.Contains("statecode") ? e.FormattedValues["statecode"] : null,
                    ["Status"] = e.FormattedValues.Contains("statuscode") ? e.FormattedValues["statuscode"] : null,
                    ["StatusCode"] = e.GetAttributeValue<OptionSetValue>("statuscode")?.Value,
                    ["Message"] = e.GetAttributeValue<string>("message"),
                    ["FriendlyMessage"] = e.GetAttributeValue<string>("friendlymessage"),
                    ["CreatedOn"] = e.GetAttributeValue<DateTime?>("createdon"),
                    ["StartedOn"] = e.GetAttributeValue<DateTime?>("startedon"),
                    ["CompletedOn"] = e.GetAttributeValue<DateTime?>("completedon")
                };
            });
        }

        [McpServerTool(Name = "publish_all_customizations")]
        [Description("Publish all customizations (PublishAllXml). Can take several minutes on large organizations.")]
        public string PublishAll([Description(ProfileHelp)] string profile = null) => Write(profile, "publish_all_customizations", () =>
        {
            Conn.Execute(new PublishAllXmlRequest());
            Conn.InvalidateMetadata();
            return new JObject { ["Published"] = "All" };
        });

        [McpServerTool(Name = "publish_customizations")]
        [Description("Publish specific components (PublishXml): entities (logical names), web resources (names or ids), global option sets, dashboards, site maps, app modules.")]
        public string Publish(
            [Description("Entity logical names.")] string[] entities = null,
            [Description("Web resource names or GUIDs.")] string[] webResources = null,
            [Description("Global option set names.")] string[] optionSets = null,
            [Description("Dashboard (systemform) GUIDs.")] string[] dashboards = null,
            [Description("Site map GUIDs or unique names.")] string[] siteMaps = null,
            [Description("App module GUIDs or unique names.")] string[] appModules = null, [Description(ProfileHelp)] string profile = null)
        {
            return Write(profile, "publish_customizations", () =>
            {
                var xml = PublishXmlBuilder.Build(Conn, entities, webResources, optionSets, dashboards, siteMaps, appModules);
                Conn.Execute(new PublishXmlRequest { ParameterXml = xml });
                foreach (var e in entities ?? new string[0]) Conn.InvalidateMetadata(e);
                return new JObject { ["Published"] = true, ["ParameterXml"] = xml };
            });
        }

        [McpServerTool(Name = "clone_as_patch")]
        [Description("Create a solution patch from an unmanaged parent solution.")]
        public string CloneAsPatch(
            [Description("Parent solution unique name.")] string parentSolutionUniqueName,
            [Description("Patch display name.")] string displayName,
            [Description("Patch version; must share major.minor with the parent, e.g. 1.0.1.0.")] string versionNumber)
        {
            return Write("clone_as_patch", () =>
            {
                var resp = Conn.Execute<CloneAsPatchResponse>(new CloneAsPatchRequest { ParentSolutionUniqueName = parentSolutionUniqueName, DisplayName = displayName, VersionNumber = versionNumber });
                return new JObject { ["SolutionId"] = resp.SolutionId };
            });
        }

        [McpServerTool(Name = "clone_as_solution")]
        [Description("Roll up a solution and its patches into a new solution version (CloneAsSolution).")]
        public string CloneAsSolution(
            [Description("Parent solution unique name.")] string parentSolutionUniqueName,
            [Description("Display name.")] string displayName,
            [Description("New version, e.g. 1.1.0.0.")] string versionNumber)
        {
            return Write("clone_as_solution", () =>
            {
                var resp = Conn.Execute<CloneAsSolutionResponse>(new CloneAsSolutionRequest { ParentSolutionUniqueName = parentSolutionUniqueName, DisplayName = displayName, VersionNumber = versionNumber });
                return new JObject { ["SolutionId"] = resp.SolutionId };
            });
        }

        [McpServerTool(Name = "delete_solution", Destructive = true)]
        [Description("Delete (uninstall) a solution. Unmanaged: removes only the solution container. Managed: uninstalls its components and data.")]
        public string DeleteSolution([Description("Solution unique name.")] string solutionUniqueName)
        {
            return Write("delete_solution", () =>
            {
                var solution = FindSolution(solutionUniqueName, "uniquename");
                Conn.Delete("solution", solution.Id);
                Conn.InvalidateMetadata();
                return new JObject { ["Deleted"] = solutionUniqueName };
            });
        }

        [McpServerTool(Name = "get_dependencies", ReadOnly = true, Idempotent = true)]
        [Description("Analyze dependencies. kind: 'Dependent' (what depends on a component), 'Required' (what a component needs), " +
                     "'ForDelete' (what blocks deleting a component), 'ForUninstall' (what blocks uninstalling a solution; pass solutionUniqueName), " +
                     "'Missing' (components a solution requires that are missing in the org; pass solutionUniqueName).")]
        public string GetDependencies(
            [Description("Dependent | Required | ForDelete | ForUninstall | Missing")] string kind,
            [Description("Component type name or code (for Dependent/Required/ForDelete).")] string componentType = null,
            [Description("Component name (same formats as add_solution_component).")] string componentName = null,
            [Description("Component GUID.")] string componentId = null,
            [Description("Solution unique name (for ForUninstall/Missing).")] string solutionUniqueName = null, [Description(ProfileHelp)] string profile = null)
        {
            return Run(profile, () =>
            {
                EntityCollection deps;
                switch ((kind ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "foruninstall":
                        deps = Conn.Execute<RetrieveDependenciesForUninstallResponse>(new RetrieveDependenciesForUninstallRequest { SolutionUniqueName = RequireSolution(solutionUniqueName) }).EntityCollection;
                        break;
                    case "missing":
                        deps = Conn.Execute<RetrieveMissingDependenciesResponse>(new RetrieveMissingDependenciesRequest { SolutionUniqueName = RequireSolution(solutionUniqueName) }).EntityCollection;
                        break;
                    default:
                        var type = SolutionComponents.ParseType(componentType);
                        var id = SolutionComponents.ResolveId(Conn, type, componentId ?? componentName);
                        switch ((kind ?? string.Empty).Trim().ToLowerInvariant())
                        {
                            case "dependent":
                                deps = Conn.Execute<RetrieveDependentComponentsResponse>(new RetrieveDependentComponentsRequest { ComponentType = type, ObjectId = id }).EntityCollection;
                                break;
                            case "required":
                                deps = Conn.Execute<RetrieveRequiredComponentsResponse>(new RetrieveRequiredComponentsRequest { ComponentType = type, ObjectId = id }).EntityCollection;
                                break;
                            case "fordelete":
                                deps = Conn.Execute<RetrieveDependenciesForDeleteResponse>(new RetrieveDependenciesForDeleteRequest { ComponentType = type, ObjectId = id }).EntityCollection;
                                break;
                            default:
                                throw new ArgumentException("kind must be Dependent, Required, ForDelete, ForUninstall or Missing.");
                        }
                        break;
                }
                return DescribeDependencies(deps);
            });
        }

        // ---------- helpers ----------

        private JObject DescribeDependencies(EntityCollection deps)
        {
            var rows = deps.Entities.Select(d => new
            {
                DependentType = d.GetAttributeValue<OptionSetValue>("dependentcomponenttype")?.Value ?? 0,
                DependentId = d.GetAttributeValue<Guid>("dependentcomponentobjectid"),
                RequiredType = d.GetAttributeValue<OptionSetValue>("requiredcomponenttype")?.Value ?? 0,
                RequiredId = d.GetAttributeValue<Guid>("requiredcomponentobjectid"),
                DependencyType = d.FormattedValues.Contains("dependencytype") ? d.FormattedValues["dependencytype"] : d.GetAttributeValue<OptionSetValue>("dependencytype")?.Value.ToString()
            }).ToList();

            var names = new Dictionary<Guid, string>();
            foreach (var g in rows.SelectMany(r => new[] { (r.DependentType, r.DependentId), (r.RequiredType, r.RequiredId) }).GroupBy(x => x.Item1))
                foreach (var kv in SolutionComponents.ResolveNames(Conn, g.Key, g.Select(x => x.Item2).Distinct().ToList(), 100))
                    names[kv.Key] = kv.Value;

            return new JObject
            {
                ["Count"] = rows.Count,
                ["Dependencies"] = new JArray(rows.Select(r => new JObject
                {
                    ["DependentType"] = SolutionComponents.TypeName(r.DependentType),
                    ["Dependent"] = names.TryGetValue(r.DependentId, out var dn) ? dn : r.DependentId.ToString(),
                    ["RequiredType"] = SolutionComponents.TypeName(r.RequiredType),
                    ["Required"] = names.TryGetValue(r.RequiredId, out var rn) ? rn : r.RequiredId.ToString(),
                    ["DependencyType"] = r.DependencyType
                }))
            };
        }

        private JObject TryGetImportJob(Guid importJobId)
        {
            Entity job;
            try
            {
                job = Conn.Retrieve("importjob", importJobId, new ColumnSet("solutionname", "progress", "startedon", "completedon", "data"));
            }
            catch
            {
                return null;
            }

            var result = new JObject
            {
                ["Solution"] = job.GetAttributeValue<string>("solutionname"),
                ["Progress"] = job.GetAttributeValue<double?>("progress"),
                ["StartedOn"] = job.GetAttributeValue<DateTime?>("startedon"),
                ["CompletedOn"] = job.GetAttributeValue<DateTime?>("completedon")
            };

            var data = job.GetAttributeValue<string>("data");
            if (string.IsNullOrEmpty(data)) return result;
            try
            {
                var xdoc = XDocument.Parse(data);
                var results = xdoc.Descendants("result").ToList();
                var failures = results.Where(r => !string.Equals((string)r.Attribute("result"), "success", StringComparison.OrdinalIgnoreCase)).ToList();
                result["ComponentResults"] = results.Count;
                result["Failures"] = new JArray(failures.Take(100).Select(r =>
                {
                    var owner = r.Parent;
                    return new JObject
                    {
                        ["Component"] = owner?.Name.LocalName,
                        ["Name"] = (string)owner?.Attribute("LocalizedName") ?? (string)owner?.Attribute("name") ?? (string)owner?.Attribute("id"),
                        ["Result"] = (string)r.Attribute("result"),
                        ["ErrorCode"] = (string)r.Attribute("errorcode"),
                        ["ErrorText"] = (string)r.Attribute("errortext")
                    };
                }));
                var dataPath = Path.Combine(Conn.OutputDirectory, $"importjob-{importJobId}.xml");
                File.WriteAllText(dataPath, data);
                result["DataFile"] = dataPath;
            }
            catch
            {
                result["Data"] = data.Length > 4000 ? data.Substring(0, 4000) : data;
            }
            return result;
        }

        private string RequireSolution(string solutionUniqueName)
        {
            var s = Conn.ResolveSolution(solutionUniqueName);
            if (string.IsNullOrEmpty(s)) throw new ArgumentException("solutionUniqueName is required (or set D365_DEFAULT_SOLUTION).");
            return s;
        }

        private Entity FindSolution(string uniqueName, params string[] columns)
        {
            var q = new QueryExpression("solution") { ColumnSet = new ColumnSet(columns), TopCount = 1 };
            q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, RequireSolution(uniqueName));
            return Conn.RetrieveMultiple(q).Entities.FirstOrDefault() ?? throw new ArgumentException($"Solution '{uniqueName}' not found.");
        }

        private Guid FindId(string entity, string attribute, string value)
        {
            var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(false), TopCount = 1 };
            q.Criteria.AddCondition(attribute, ConditionOperator.Equal, value);
            return Conn.RetrieveMultiple(q).Entities.FirstOrDefault()?.Id ?? throw new ArgumentException($"{entity} '{value}' not found.");
        }

        private List<Entity> RetrieveAll(QueryExpression q)
        {
            var all = new List<Entity>();
            q.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };
            while (true)
            {
                var page = Conn.RetrieveMultiple(q);
                all.AddRange(page.Entities);
                if (!page.MoreRecords) break;
                q.PageInfo.PageNumber++;
                q.PageInfo.PagingCookie = page.PagingCookie;
            }
            return all;
        }
    }

    /// <summary>Builds the PublishXml parameter document.</summary>
    internal static class PublishXmlBuilder
    {
        public static string Build(CrmConnection conn, string[] entities, string[] webResources, string[] optionSets, string[] dashboards, string[] siteMaps, string[] appModules)
        {
            var root = new XElement("importexportxml");
            void Section(string container, string item, IEnumerable<string> values)
            {
                var list = (values ?? Enumerable.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
                if (list.Count > 0) root.Add(new XElement(container, list.Select(v => new XElement(item, v))));
            }
            Section("entities", "entity", entities?.Select(e => e.Trim().ToLowerInvariant()));
            Section("webresources", "webresource", webResources?.Select(w => Braced(ResolveRecord(conn, "webresource", "name", w))));
            Section("optionsets", "optionset", optionSets?.Select(o => o.Trim()));
            Section("dashboards", "dashboard", dashboards?.Select(d => Braced(Guid.Parse(d))));
            Section("sitemaps", "sitemap", siteMaps?.Select(s => Braced(ResolveRecord(conn, "sitemap", "sitemapnameunique", s))));
            Section("appmodules", "appmodule", appModules?.Select(a => Braced(ResolveRecord(conn, "appmodule", "uniquename", a))));
            if (!root.HasElements) throw new ArgumentException("Specify at least one component to publish.");
            return root.ToString(SaveOptions.DisableFormatting);
        }

        private static string Braced(Guid id) => "{" + id + "}";

        private static Guid ResolveRecord(CrmConnection conn, string entity, string nameAttribute, string value)
        {
            if (Guid.TryParse(value, out var id)) return id;
            var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(false), TopCount = 1 };
            q.Criteria.AddCondition(nameAttribute, ConditionOperator.Equal, value.Trim());
            return conn.RetrieveMultiple(q).Entities.FirstOrDefault()?.Id ?? throw new ArgumentException($"{entity} '{value}' not found.");
        }
    }
}
