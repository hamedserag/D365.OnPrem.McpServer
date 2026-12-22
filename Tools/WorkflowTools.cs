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
    /// <summary>Classic processes stored in the workflow table: workflows (0), dialogs (1), business rules (2), actions (3), business process flows (4).</summary>
    [McpServerToolType]
    public sealed class WorkflowTools : CrmToolBase
    {
        private static readonly string[] CopyFields =
        {
            "category", "primaryentity", "xaml", "scope", "mode", "ondemand", "subprocess", "triggeroncreate", "triggerondelete",
            "triggeronupdateattributelist", "runas", "description", "asyncautodelete", "syncworkflowlogonfailure", "clientdata",
            "businessprocesstype", "inputparameters", "processorder", "rendererobjecttypecode", "createstage", "updatestage", "deletestage",
            "processroleassignment", "uidata", "languagecode"
        };

        public WorkflowTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "list_workflows", ReadOnly = true, Idempotent = true)]
        [Description("List processes: classic workflows, business rules, actions, dialogs or business process flows, with entity, state, mode, scope and triggers.")]
        public string ListWorkflows(
            [Description("Workflow (default), BusinessRule, Action, Dialog, BusinessProcessFlow, or All.")] string category = "Workflow",
            [Description("Primary entity logical name.")] string entity = null,
            [Description("Substring of the name.")] string nameContains = null,
            [Description("Only activated (true) or only draft (false).")] bool? activated = null) => Run(() =>
        {
            var q = new QueryExpression("workflow")
            {
                ColumnSet = new ColumnSet("name", "category", "primaryentity", "statecode", "mode", "scope", "ondemand", "subprocess", "triggeroncreate",
                    "triggerondelete", "triggeronupdateattributelist", "ismanaged", "modifiedon", "uniquename")
            };
            q.Criteria.AddCondition("type", ConditionOperator.Equal, 1); // definitions, not activation copies
            var cat = ParseCategory(category);
            if (cat.HasValue) q.Criteria.AddCondition("category", ConditionOperator.Equal, cat.Value);
            if (!string.IsNullOrWhiteSpace(entity)) q.Criteria.AddCondition("primaryentity", ConditionOperator.Equal, entity.Trim().ToLowerInvariant());
            if (!string.IsNullOrWhiteSpace(nameContains)) q.Criteria.AddCondition("name", ConditionOperator.Like, "%" + nameContains.Trim() + "%");
            if (activated.HasValue) q.Criteria.AddCondition("statecode", ConditionOperator.Equal, activated.Value ? 1 : 0);
            q.Orders.Add(new OrderExpression("name", OrderType.Ascending));
            return new JArray(Conn.RetrieveMultiple(q).Entities.Select(Summary));
        });

        [McpServerTool(Name = "get_workflow", ReadOnly = true, Idempotent = true)]
        [Description("Get a process definition: settings, triggers and its XAML (inline, or saved to a file for large ones). Read this before cloning or editing.")]
        public string GetWorkflow(
            [Description("Workflow id, or its exact name.")] string workflow,
            [Description("Include the XAML (default true).")] bool includeXaml = true,
            [Description("Optional .xaml file path to write the XAML to instead of returning it.")] string saveXamlTo = null) => Run(() =>
        {
            var wf = Find(workflow, new ColumnSet(true));
            var result = Summary(wf);
            result["Description"] = wf.GetAttributeValue<string>("description");
            result["RunAs"] = wf.GetAttributeValue<OptionSetValue>("runas")?.Value == 0 ? "Owner" : "CallingUser";
            result["AsyncAutoDelete"] = wf.GetAttributeValue<bool>("asyncautodelete");
            var xaml = wf.GetAttributeValue<string>("xaml");
            if (includeXaml && xaml != null)
            {
                if (!string.IsNullOrWhiteSpace(saveXamlTo))
                {
                    var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(saveXamlTo));
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, xaml);
                    result["XamlFile"] = path;
                }
                else if (xaml.Length > 100_000)
                {
                    var path = Path.Combine(Conn.OutputDirectory, $"workflow-{wf.Id}.xaml");
                    File.WriteAllText(path, xaml);
                    result["XamlFile"] = path;
                    result["XamlLength"] = xaml.Length;
                }
                else result["Xaml"] = xaml;
            }
            if (wf.GetAttributeValue<string>("clientdata") != null) result["HasClientData"] = true;
            return result;
        });

        [McpServerTool(Name = "set_workflow_state", Idempotent = true)]
        [Description("Activate or deactivate a process. Activation compiles the XAML on the server, so it also validates an edited or cloned workflow.")]
        public string SetWorkflowState(
            [Description("Workflow id or exact name.")] string workflow,
            [Description("true to activate, false to deactivate (draft).")] bool activate) => Write("set_workflow_state", () =>
        {
            var wf = Find(workflow, new ColumnSet("name", "statecode"));
            SetState(wf.Id, activate);
            return new JObject { ["Id"] = wf.Id, ["Name"] = wf.GetAttributeValue<string>("name"), ["Activated"] = activate };
        });

        [McpServerTool(Name = "update_workflow")]
        [Description("Change a process: XAML (inline or from a file), name, description, triggers or scope. An activated process is deactivated, " +
                     "updated and activated again; if activation fails, it is left as a draft and the server's error is returned.")]
        public string UpdateWorkflow(
            [Description("Workflow id or exact name.")] string workflow,
            [Description("New XAML.")] string xaml = null,
            [Description("Path of a .xaml file with the new XAML.")] string xamlFile = null,
            [Description("New name.")] string name = null,
            [Description("New description.")] string description = null,
            [Description("Run when a record is created.")] bool? triggerOnCreate = null,
            [Description("Run when a record is deleted.")] bool? triggerOnDelete = null,
            [Description("Comma-separated columns that trigger it on update; empty string to stop update triggers.")] string triggerOnUpdateAttributes = null,
            [Description("User, BusinessUnit, ParentChildBusinessUnits or Organization.")] string scope = null,
            [Description("Available to run on demand.")] bool? onDemand = null,
            [Description("Available as a child process.")] bool? subprocess = null) => Write("update_workflow", () =>
        {
            var wf = Find(workflow, new ColumnSet("name", "statecode"));
            var update = new Entity("workflow", wf.Id);
            var newXaml = ReadXaml(xaml, xamlFile);
            if (newXaml != null) update["xaml"] = newXaml;
            if (name != null) update["name"] = name;
            if (description != null) update["description"] = description;
            if (triggerOnCreate.HasValue) update["triggeroncreate"] = triggerOnCreate.Value;
            if (triggerOnDelete.HasValue) update["triggerondelete"] = triggerOnDelete.Value;
            if (triggerOnUpdateAttributes != null) update["triggeronupdateattributelist"] = string.IsNullOrWhiteSpace(triggerOnUpdateAttributes) ? null : Attrs(triggerOnUpdateAttributes);
            if (scope != null) update["scope"] = new OptionSetValue(ParseScope(scope));
            if (onDemand.HasValue) update["ondemand"] = onDemand.Value;
            if (subprocess.HasValue) update["subprocess"] = subprocess.Value;
            if (update.Attributes.Count == 0) throw new ArgumentException("Nothing to change.");

            var wasActive = wf.GetAttributeValue<OptionSetValue>("statecode")?.Value == 1;
            if (wasActive) SetState(wf.Id, false);
            Conn.Update(update);
            var result = new JObject { ["Id"] = wf.Id, ["Changed"] = new JArray(update.Attributes.Keys) };
            if (wasActive) result["Reactivation"] = TryActivate(wf.Id);
            return result;
        });

        [McpServerTool(Name = "clone_workflow")]
        [Description("Copy an existing process (workflow, business rule, action) into a new draft, optionally retargeting it. Business rules keep their client-side logic (clientdata): text replacements are applied to the XAML (e.g. field or entity names, " +
                     "{\"new_oldfield\":\"new_newfield\"}) and a new primary entity can be set. Optionally activates the copy to validate it.")]
        public string CloneWorkflow(
            [Description("Source workflow id or exact name.")] string sourceWorkflow,
            [Description("Name of the new process.")] string newName,
            [Description("Optional text replacements for the XAML, as a JSON object {\"find\":\"replace\"}.")] JsonElement? replacements = null,
            [Description("New primary entity logical name (also replaced in the XAML's entity references).")] string newPrimaryEntity = null,
            [Description("Activate after creating (validates the XAML).")] bool activate = false,
            [Description("Solution to add it to (defaults to the profile's default solution).")] string solutionUniqueName = null) => Write("clone_workflow", () =>
        {
            // Only copy columns this CRM version has and accepts on create (the list spans several versions).
            var md = Conn.GetEntityMetadata("workflow");
            var fields = CopyFields.Where(f => md.Attributes.Any(a => a.LogicalName == f && a.IsValidForCreate == true)).ToArray();
            var src = Find(sourceWorkflow, new ColumnSet(fields.Concat(new[] { "name", "type" }).ToArray()));
            var clone = new Entity("workflow") { ["name"] = newName, ["type"] = new OptionSetValue(1) };
            foreach (var f in fields)
                if (src.Contains(f) && src[f] != null) clone[f] = src[f];

            var xaml = src.GetAttributeValue<string>("xaml") ?? string.Empty;
            var oldEntity = src.GetAttributeValue<string>("primaryentity");
            if (!string.IsNullOrWhiteSpace(newPrimaryEntity) && !string.IsNullOrEmpty(oldEntity))
            {
                var ne = newPrimaryEntity.Trim().ToLowerInvariant();
                clone["primaryentity"] = ne;
                xaml = xaml.Replace("\"" + oldEntity + "\"", "\"" + ne + "\"")
                           .Replace("EntityName=\"" + oldEntity, "EntityName=\"" + ne)
                           .Replace("\u0027" + oldEntity + "\u0027", "\u0027" + ne + "\u0027");
            }
            var map = JsonArg.ToObject(replacements, nameof(replacements));
            var applied = new JArray();
            if (map != null)
            {
                foreach (var p in map.Properties())
                {
                    var count = CountOf(xaml, p.Name);
                    xaml = xaml.Replace(p.Name, (string)p.Value ?? string.Empty);
                    applied.Add(new JObject { ["Find"] = p.Name, ["Replace"] = (string)p.Value, ["Occurrences"] = count });
                }
            }
            clone["xaml"] = xaml;
            try { XDocument.Parse(xaml); }
            catch (Exception ex) { throw new ArgumentException("The XAML is not valid XML after the replacements: " + ex.Message); }

            var id = Conn.Create(clone, Conn.ResolveSolution(solutionUniqueName));
            var result = new JObject { ["Id"] = id, ["Name"] = newName, ["Replacements"] = applied, ["PrimaryEntity"] = clone.GetAttributeValue<string>("primaryentity") };
            result["Activation"] = activate ? TryActivate(id) : (JToken)"Left as draft";
            return result;
        });

        [McpServerTool(Name = "delete_workflow", Destructive = true)]
        [Description("Delete a process (deactivated first if needed).")]
        public string DeleteWorkflow([Description("Workflow id or exact name.")] string workflow) => Write("delete_workflow", () =>
        {
            var wf = Find(workflow, new ColumnSet("name", "statecode"));
            if (wf.GetAttributeValue<OptionSetValue>("statecode")?.Value == 1) SetState(wf.Id, false);
            Conn.Delete("workflow", wf.Id);
            return new JObject { ["Deleted"] = wf.GetAttributeValue<string>("name"), ["Id"] = wf.Id };
        });

        // ---------- helpers ----------

        private Entity Find(string workflow, ColumnSet columns)
        {
            if (string.IsNullOrWhiteSpace(workflow)) throw new ArgumentException("Workflow id or name is required.");
            if (Guid.TryParse(workflow.Trim(), out var id)) return Conn.Retrieve("workflow", id, columns);
            var q = new QueryExpression("workflow") { ColumnSet = columns, TopCount = 3 };
            q.Criteria.AddCondition("type", ConditionOperator.Equal, 1);
            q.Criteria.AddCondition("name", ConditionOperator.Equal, workflow.Trim());
            var found = Conn.RetrieveMultiple(q).Entities;
            if (found.Count == 0) throw new ArgumentException($"No process named '{workflow}'.");
            if (found.Count > 1) throw new ArgumentException($"{found.Count} processes are named '{workflow}'; use the id (list_workflows).");
            return found[0];
        }

        private void SetState(Guid id, bool activate) =>
            Conn.Execute(new SetStateRequest
            {
                EntityMoniker = new EntityReference("workflow", id),
                State = new OptionSetValue(activate ? 1 : 0),
                Status = new OptionSetValue(activate ? 2 : 1)
            });

        private JToken TryActivate(Guid id)
        {
            try
            {
                SetState(id, true);
                return "Activated";
            }
            catch (Exception ex)
            {
                return new JObject { ["Activated"] = false, ["Error"] = Conn.Scrub(Conn.Wrap(ex).Message), ["State"] = "Draft (fix the XAML and activate again)" };
            }
        }

        private static JObject Summary(Entity w) => new JObject
        {
            ["Id"] = w.Id,
            ["Name"] = w.GetAttributeValue<string>("name"),
            ["Category"] = CategoryName(w.GetAttributeValue<OptionSetValue>("category")?.Value),
            ["Entity"] = w.GetAttributeValue<string>("primaryentity"),
            ["Activated"] = w.GetAttributeValue<OptionSetValue>("statecode")?.Value == 1,
            ["Mode"] = w.GetAttributeValue<OptionSetValue>("mode")?.Value == 1 ? "RealTime" : "Background",
            ["Scope"] = ScopeName(w.GetAttributeValue<OptionSetValue>("scope")?.Value),
            ["OnDemand"] = w.GetAttributeValue<bool>("ondemand"),
            ["ChildProcess"] = w.GetAttributeValue<bool>("subprocess"),
            ["TriggerOnCreate"] = w.GetAttributeValue<bool>("triggeroncreate"),
            ["TriggerOnDelete"] = w.GetAttributeValue<bool>("triggerondelete"),
            ["TriggerOnUpdate"] = w.GetAttributeValue<string>("triggeronupdateattributelist"),
            ["Managed"] = w.GetAttributeValue<bool>("ismanaged"),
            ["ModifiedOn"] = w.GetAttributeValue<DateTime?>("modifiedon")
        };

        private static string ReadXaml(string xaml, string file)
        {
            if (!string.IsNullOrWhiteSpace(file))
            {
                var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(file));
                if (!File.Exists(path)) throw new FileNotFoundException("XAML file not found.", path);
                xaml = File.ReadAllText(path);
            }
            if (string.IsNullOrWhiteSpace(xaml)) return null;
            try { XDocument.Parse(xaml); }
            catch (Exception ex) { throw new ArgumentException("The XAML is not valid XML: " + ex.Message); }
            return xaml;
        }

        private static int CountOf(string text, string find)
        {
            if (string.IsNullOrEmpty(find)) return 0;
            int count = 0, i = 0;
            while ((i = text.IndexOf(find, i, StringComparison.Ordinal)) >= 0) { count++; i += find.Length; }
            return count;
        }

        private static string Attrs(string list) =>
            string.Join(",", list.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(a => a.Trim().ToLowerInvariant()).Distinct());

        private static int? ParseCategory(string c)
        {
            switch ((c ?? "workflow").Trim().ToLowerInvariant().Replace(" ", string.Empty))
            {
                case "all": return null;
                case "workflow": case "0": return 0;
                case "dialog": case "1": return 1;
                case "businessrule": case "2": return 2;
                case "action": case "3": return 3;
                case "businessprocessflow": case "bpf": case "4": return 4;
                default: throw new ArgumentException("Category must be Workflow, Dialog, BusinessRule, Action, BusinessProcessFlow or All.");
            }
        }

        private static string CategoryName(int? v) =>
            v == 0 ? "Workflow" : v == 1 ? "Dialog" : v == 2 ? "BusinessRule" : v == 3 ? "Action" : v == 4 ? "BusinessProcessFlow" : v?.ToString();

        private static int ParseScope(string s)
        {
            switch ((s ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "user": case "1": return 1;
                case "businessunit": case "2": return 2;
                case "parentchildbusinessunits": case "3": return 3;
                case "organization": case "4": return 4;
                default: throw new ArgumentException("Scope must be User, BusinessUnit, ParentChildBusinessUnits or Organization.");
            }
        }

        private static string ScopeName(int? v) =>
            v == 1 ? "User" : v == 2 ? "BusinessUnit" : v == 3 ? "ParentChildBusinessUnits" : v == 4 ? "Organization" : v?.ToString();
    }
}
