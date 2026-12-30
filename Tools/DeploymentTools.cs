using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Deploy;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    /// <summary>Deploys a solution from one profile to another: plan, run, follow.</summary>
    [McpServerToolType]
    public sealed class DeploymentTools : CrmToolBase
    {
        private const int Listed = 100;
        private readonly SettingsStore _settings;
        private readonly DeploymentStore _store;

        public DeploymentTools(CrmConnection conn, SdkJson json, SettingsStore settings) : base(conn, json)
        {
            _settings = settings;
            _store = new DeploymentStore(settings);
        }

        [McpServerTool(Name = "plan_deployment", ReadOnly = true)]
        [Description("Plan the deployment of a solution from one environment (profile) to another. Exports the package from the source, checks the target (access, versions, managed state, " +
                     "missing components, what an upgrade removes) and returns the steps, warnings, blockers and a PlanId for run_deployment. Changes nothing in CRM. Show the plan to the user before running it.")]
        public string PlanDeployment(
            [Description("Source profile name.")] string sourceProfile,
            [Description("Target profile name.")] string targetProfile,
            [Description("Solution unique name.")] string solutionUniqueName,
            [Description("'managed', 'unmanaged' or 'auto' (default: unmanaged for a DEV target, otherwise managed).")] string package = "auto",
            [Description("'update' (default; adds and changes) or 'upgrade' (managed only; also removes what the new version no longer has, with its data).")] string mode = "update",
            [Description("Overwrite unmanaged changes made directly in the target (managed packages; default false).")] bool overwriteUnmanagedCustomizations = false,
            [Description("PlanId of an earlier deployment, to deploy exactly the same package file again.")] string packageFrom = null) => Run(() =>
        {
            if (string.IsNullOrWhiteSpace(solutionUniqueName)) throw new ArgumentException("solutionUniqueName is required.");
            package = OneOf(package, nameof(package), "auto", "managed", "unmanaged");
            mode = OneOf(mode, nameof(mode), "update", "upgrade");
            var source = ProfileConnections.Shared(Conn, sourceProfile);
            var target = ProfileConnections.Shared(Conn, targetProfile);
            if (ReferenceEquals(source, target)) throw new ArgumentException("Source and target are the same profile.");
            if (source.Settings.ProfileName == null || target.Settings.ProfileName == null) throw new ArgumentException("Deployments need saved profiles. Add them in the manager page (open_manager).");
            Connect(source);
            Connect(target);
            return Show(new DeploymentPlanner(_store).Plan(source, target, solutionUniqueName.Trim(), package, mode, overwriteUnmanagedCustomizations, packageFrom, _settings.Current.Profiles.Select(p => p.Environment)));
        });

        [McpServerTool(Name = "run_deployment", Destructive = true)]
        [Description("Run a plan from plan_deployment: back up, import, finish the upgrade or publish, and compare. Only after the user has seen the plan and agreed to it; on PROD, name the target. " +
                     "Refuses when the source, target or package changed since the plan. It goes on in the background: follow it with deployment_status. Call it again with the same PlanId to continue an interrupted deployment.")]
        public string RunDeployment(
            [Description("PlanId from plan_deployment.")] string planId,
            [Description("Import as a background job in CRM (default). Use false only when the target does not support that; the call then waits for the import.")] bool backgroundImport = true) => Run(() =>
        {
            new DeploymentRunner(_store, _settings).Start(planId, Conn, backgroundImport, 20);
            return Show(_store.Load(planId));
        });

        [McpServerTool(Name = "deployment_status", ReadOnly = true, Idempotent = true)]
        [Description("Progress and result of a deployment, with failed components and the comparison afterwards. Without a PlanId, lists the latest plans and deployments with their stored packages.")]
        public string DeploymentStatus([Description("PlanId (optional).")] string planId = null) => Run(() =>
        {
            if (!string.IsNullOrWhiteSpace(planId)) return Show(_store.Load(planId));
            return new JObject
            {
                ["Deployments"] = new JArray(_store.All().Take(20).Select(p => new JObject
                {
                    ["PlanId"] = p["PlanId"], ["State"] = StateOf(p), ["Solution"] = p["Solution"], ["Version"] = p["Package"]["Version"], ["Mode"] = p["Mode"],
                    ["From"] = p["Source"]["Label"], ["To"] = p["Target"]["Label"], ["CreatedAt"] = p["CreatedAt"], ["FinishedAt"] = p["FinishedAt"], ["Package"] = p["Package"]["File"]
                }))
            };
        });

        // ---------- helpers ----------

        private string StateOf(JObject plan)
        {
            var state = (string)plan["State"];
            if (!DeploymentStore.IsRunning(state)) return state;
            using (var free = _store.TryLock((string)plan["Target"]["OrganizationId"])) 
            {
                if (free == null) return state;
                // It may have finished between reading the plan and this check.
                var now = _store.Load((string)plan["PlanId"]);
                if (DeploymentStore.IsRunning((string)now["State"])) return "Interrupted";
                plan.ReplaceAll(now.Properties());
                return (string)plan["State"];
            }
        }

        private JObject Show(JObject plan)
        {
            var state = StateOf(plan);
            if (state == "Interrupted")
            {
                plan["InterruptedAt"] = plan["State"];
                plan["Next"] = "This server or the connection stopped in between. CRM may have gone on by itself. Call run_deployment with the same PlanId to continue.";
            }
            else if (state == "Planned") plan["Next"] = "Show the plan to the user. After they agree, call run_deployment with this PlanId.";
            else if (DeploymentStore.IsRunning(state)) plan["Next"] = "Running. Call deployment_status again in a minute or more.";
            plan["State"] = state;
            foreach (var name in new[] { "Removes", "MayRemove", "MissingComponents" })
                if (plan[name] is JArray list && list.Count > Listed)
                {
                    plan[name] = new JArray(list.Take(Listed));
                    plan[name + "Note"] = $"{list.Count - Listed} more in {_store.PathOf((string)plan["PlanId"], "plan.json")}";
                }
            return plan;
        }

        private static void Connect(CrmConnection c)
        {
            try { _ = c.Client; }
            catch (Exception ex) { throw new InvalidOperationException($"{c.Settings.Label}: {c.Scrub(c.Wrap(ex).Message)}", ex); }
        }

        private static string OneOf(string value, string name, params string[] allowed)
        {
            var v = string.IsNullOrWhiteSpace(value) ? allowed[0] : value.Trim().ToLowerInvariant();
            return allowed.Contains(v) ? v : throw new ArgumentException($"{name} must be one of: {string.Join(", ", allowed)}.");
        }
    }
}
