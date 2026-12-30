using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using D365.OnPrem.McpServer.Analysis;
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Deploy
{
    /// <summary>
    /// Runs a plan. The import is submitted in the tool call, so refusals reach the user; the rest runs on a background thread
    /// that saves each step, and a later run_deployment picks it up when the server stopped in between.
    /// </summary>
    public sealed class DeploymentRunner
    {
        private const int MaxPollErrors = 20;
        private readonly DeploymentStore _store;
        private readonly SettingsStore _settings;

        public DeploymentRunner(DeploymentStore store, SettingsStore settings)
        {
            _store = store;
            _settings = settings;
        }

        public void Start(string id, CrmConnection active, bool background, int waitSeconds)
        {
            id = id?.Trim();
            var plan = _store.Load(id);
            var state = (string)plan["State"];
            if (state == "Blocked") throw new InvalidOperationException("This plan has blockers: " + string.Join(" ", ((JArray)plan["Blockers"]).Select(b => (string)b)) + " Solve them, then make a new plan.");
            if (state == "Succeeded") throw new InvalidOperationException("This plan has already been deployed. Make a new plan to deploy again.");
            if (state == "Failed") throw new InvalidOperationException("This deployment failed: " + plan["Error"] + " Make a new plan to try again.");
            var package = _store.Package(id, plan);

            var held = _store.TryLock((string)plan["Target"]["OrganizationId"]);
            if (held == null)
            {
                if (DeploymentStore.IsRunning(state)) throw new InvalidOperationException("This deployment is running. Follow it with deployment_status.");
                throw new InvalidOperationException("Another deployment to this target is running. Wait until it is done (deployment_status).");
            }
            CrmConnection target = null;
            Thread worker;
            try
            {
                // Its own connection: switching the active profile must not send the rest of a deployment somewhere else.
                target = ProfileConnections.Dedicated(active, (string)plan["Target"]["Profile"]);
                target.EnsureWritable("run_deployment");
                if (target.Client.ConnectedOrgId.ToString() != (string)plan["Target"]["OrganizationId"])
                    throw new InvalidOperationException($"Profile {target.Settings.ProfileName} now points to another organization than in the plan. Make a new plan.");
                if (state == "Planned")
                {
                    CheckUnchanged(plan, active, target);
                    Import(id, plan, target, package, background);
                }
                var (runPlan, runTarget) = (plan, target);
                worker = new Thread(() =>
                {
                    try { Finish(id, runPlan, active, runTarget); }
                    finally { runTarget.Dispose(); held.Dispose(); }
                }) { IsBackground = true, Name = "deployment " + id };
            }
            catch
            {
                target?.Dispose();
                held.Dispose();
                throw;
            }
            worker.Start();
            worker.Join(TimeSpan.FromSeconds(waitSeconds));
        }

        private static void CheckUnchanged(JObject plan, CrmConnection active, CrmConnection target)
        {
            var solution = (string)plan["Solution"];
            var now = DeploymentPlanner.Describe(DeploymentPlanner.Find(target, solution));
            if (now != (string)plan["Target"]["Installed"]) throw new InvalidOperationException($"The target changed since the plan: {solution} was {plan["Target"]["Installed"]}, and is {now}. Make a new plan.");
            if (!((string)plan["Package"]["Origin"]).StartsWith("Exported", StringComparison.Ordinal)) return;
            var connection = ProfileConnections.Shared(active, (string)plan["Source"]["Profile"]);
            CheckSource(plan, connection);
            var source = DeploymentPlanner.Find(connection, solution)?.GetAttributeValue<string>("version");
            if (source != (string)plan["Package"]["Version"]) throw new InvalidOperationException($"The source changed since the plan: {solution} was {plan["Package"]["Version"]}, and is {source ?? "gone"}. Make a new plan.");
        }

        private static void CheckSource(JObject plan, CrmConnection source)
        {
            if (source.Client.ConnectedOrgId.ToString() != (string)plan["Source"]["OrganizationId"])
                throw new InvalidOperationException($"Profile {source.Settings.ProfileName} now points to another organization than in the plan. Make a new plan.");
        }

        private void Import(string id, JObject plan, CrmConnection target, byte[] package, bool background)
        {
            var job = Guid.NewGuid();
            var request = new ImportSolutionRequest
            {
                CustomizationFile = package,
                OverwriteUnmanagedCustomizations = (bool)plan["OverwriteUnmanagedCustomizations"],
                PublishWorkflows = true,
                HoldingSolution = (string)plan["Mode"] == "managed upgrade",
                ImportJobId = job
            };
            plan["StartedAt"] = DateTime.Now.ToString("s");
            plan["ImportJobId"] = job.ToString();
            // Saved first: when the answer is lost or the server stops, the import may be running, and the plan must not start it again.
            Move(id, plan, "Importing");
            try
            {
                if (background)
                {
                    plan["AsyncOperationId"] = target.Execute<ExecuteAsyncResponse>(new ExecuteAsyncRequest { Request = request }).AsyncJobId.ToString();
                    _store.Save(id, plan);
                }
                else target.Execute(request);
            }
            catch (Exception ex)
            {
                // Stopped before the import, because a backup needs the user's answer: the plan can still run.
                if (ex is BackupDecisionRequiredException || ex.Message.StartsWith("PROD_BACKUP_FAILED", StringComparison.Ordinal)) Move(id, plan, "Planned");
                else if (!IsConnection(ex)) Fail(id, plan, target, ex);
                throw;
            }
            AddWarnings(id, plan, target);
        }

        private void Finish(string id, JObject plan, CrmConnection active, CrmConnection target)
        {
            try
            {
                plan.Remove("Interruption");
                var upgrade = (string)plan["Mode"] == "managed upgrade";
                var solution = (string)plan["Solution"];
                if ((string)plan["State"] == "Importing")
                {
                    WaitForImport(id, plan, target);
                    // The system job can end well while CRM skipped the solution.
                    Expect(target, upgrade ? solution + "_Upgrade" : solution, (string)plan["Package"]["Version"], "after the import");
                    Move(id, plan, upgrade ? "Promoting" : (bool)plan["Package"]["Managed"] ? "Verifying" : "Publishing");
                }
                if ((string)plan["State"] == "Promoting")
                {
                    // After an interruption CRM may have finished this step already.
                    if (DeploymentPlanner.Find(target, solution + "_Upgrade") != null) target.Execute(new DeleteAndPromoteRequest { UniqueName = solution });
                    Expect(target, solution, (string)plan["Package"]["Version"], "after the upgrade");
                    Move(id, plan, "Verifying");
                }
                if ((string)plan["State"] == "Publishing")
                {
                    target.Execute(new PublishAllXmlRequest());
                    Move(id, plan, "Verifying");
                }
                plan["Verification"] = Verify(id, plan, active, target);
                plan["FinishedAt"] = DateTime.Now.ToString("s");
                AddWarnings(id, plan, target);
                Move(id, plan, "Succeeded");
            }
            catch (InterruptedImportException ex)
            {
                plan["Interruption"] = target.Scrub(ex.Message);
                TrySave(id, plan);
            }
            catch (Exception ex) when (IsConnection(ex))
            {
                plan["Interruption"] = "The connection failed; CRM may go on by itself. " + target.Scrub(ex.Message);
                TrySave(id, plan);
            }
            catch (Exception ex)
            {
                Fail(id, plan, target, ex);
            }
        }

        /// <summary>No answer from CRM, which says nothing about whether the request was carried out.</summary>
        public static bool IsConnection(Exception ex)
        {
            for (; ex != null; ex = ex.InnerException)
                if (ex is TimeoutException || ex is System.Net.WebException || ex is System.IO.IOException || (ex is System.ServiceModel.CommunicationException && !(ex is System.ServiceModel.FaultException))) return true;
            return false;
        }

        private sealed class InterruptedImportException : Exception { public InterruptedImportException(string message) : base(message) { } }

        private void WaitForImport(string id, JObject plan, CrmConnection target)
        {
            var job = Guid.Parse((string)plan["ImportJobId"]);
            var operation = (string)plan["AsyncOperationId"];
            var errors = 0;
            var absent = 0;
            for (var wait = 3000; ; wait = Math.Min(wait + 1000, 15000))
            {
                try
                {
                    var import = Rows(target, "importjob", "importjobid", job, "progress", "completedon").FirstOrDefault();
                    plan["ImportProgress"] = import == null ? (double?)null : Math.Round(import.GetAttributeValue<double?>("progress") ?? 0, 1);
                    var system = operation == null ? null : Rows(target, "asyncoperation", "asyncoperationid", Guid.Parse(operation), "statecode", "statuscode", "message", "friendlymessage").FirstOrDefault();
                    if (import != null || system != null) absent = 0;
                    else if (++absent >= 10) throw new ImportFailedException("CRM has no record of this import. It did not start, or it still waits as a system job: check Settings, System Jobs in the target before making a new plan.");
                    // CRM can be set to delete finished system jobs; then the import job tells.
                    var done = system != null ? system.GetAttributeValue<OptionSetValue>("statecode")?.Value == 3 : import?.GetAttributeValue<DateTime?>("completedon") != null;
                    if (done)
                    {
                        plan["ImportFailures"] = Failures(target, job);
                        var status = system?.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
                        if (status == 31 || status == 32)
                            throw new ImportFailedException((status == 32 ? "The import was cancelled in CRM. " : "CRM could not import the solution. ") + (system.GetAttributeValue<string>("friendlymessage") ?? system.GetAttributeValue<string>("message")));
                        TrySave(id, plan);
                        return;
                    }
                    errors = 0;
                }
                catch (ImportFailedException) { throw; }
                catch (Exception ex)
                {
                    // The import goes on in CRM without this server, for example while the web server restarts.
                    if (++errors >= MaxPollErrors) throw new InterruptedImportException("CRM did not answer for several minutes. The import may still be running there. Last error: " + ex.Message);
                }
                TrySave(id, plan);
                Thread.Sleep(wait);
            }
        }

        private sealed class ImportFailedException : Exception { public ImportFailedException(string message) : base(message) { } }

        private static List<Entity> Rows(CrmConnection c, string entity, string key, Guid id, params string[] columns)
        {
            var q = new QueryExpression(entity) { ColumnSet = new ColumnSet(columns), TopCount = 1 };
            q.Criteria.AddCondition(key, ConditionOperator.Equal, id);
            return c.RetrieveMultiple(q).Entities.ToList();
        }

        private static JArray Failures(CrmConnection target, Guid job)
        {
            var data = Rows(target, "importjob", "importjobid", job, "data").FirstOrDefault()?.GetAttributeValue<string>("data");
            return string.IsNullOrEmpty(data) ? new JArray() : ReadFailures(data);
        }

        public static JArray ReadFailures(string data)
        {
            try
            {
                return new JArray(XDocument.Parse(data).Descendants("result").Where(r => !string.Equals((string)r.Attribute("result"), "success", StringComparison.OrdinalIgnoreCase)).Take(50).Select(r => new JObject
                {
                    ["Component"] = r.Parent?.Name.LocalName,
                    ["Name"] = (string)r.Parent?.Attribute("LocalizedName") ?? (string)r.Parent?.Attribute("name") ?? (string)r.Parent?.Attribute("id"),
                    ["Result"] = (string)r.Attribute("result"),
                    ["Error"] = (string)r.Attribute("errortext")
                }));
            }
            catch (System.Xml.XmlException) { return new JArray(); }
        }

        private static void Expect(CrmConnection target, string solution, string version, string when)
        {
            var found = DeploymentPlanner.Find(target, solution)?.GetAttributeValue<string>("version");
            if (SolutionPackage.ParseVersion(found) != SolutionPackage.ParseVersion(version)) throw new InvalidOperationException($"{solution} is {found ?? "not there"} in the target {when}, instead of {version}.");
        }

        /// <summary>Compares source and target. The deployment is done by then, so a problem here is reported and does not fail it.</summary>
        private JObject Verify(string id, JObject plan, CrmConnection active, CrmConnection target)
        {
            CrmConnection source = null;
            try
            {
                var scope = DeploymentSnapshot.DefaultProfile(new[] { (string)plan["Solution"] });
                scope["managed"] = plan["Package"]["Managed"];
                scope["currencies"] = false;
                scope["ribbons"] = false; // a ribbon also holds buttons of other solutions
                source = ProfileConnections.OpenReadOnly(_settings, active, (string)plan["Source"]["Profile"]);
                CheckSource(plan, source);
                var rows = DeploymentSnapshot.Compare(DeploymentSnapshot.Capture(source, scope), DeploymentSnapshot.Capture(target, scope));
                var path = _store.PathOf(id, "verification.json");
                System.IO.File.WriteAllText(path, new JArray(rows).ToString(Formatting.Indented));
                var findings = rows.Where(r => (string)r["status"] != "PASS" && (string)r["status"] != "SKIPPED").ToList();
                return new JObject
                {
                    ["Summary"] = JObject.FromObject(rows.GroupBy(r => (string)r["status"]).ToDictionary(g => g.Key, g => g.Count())),
                    ["Findings"] = new JArray(findings.Take(20).Select(r => $"{r["status"]} {r["module"]} {r["name"]}")),
                    ["Report"] = path
                };
            }
            catch (Exception ex)
            {
                return new JObject { ["Error"] = "The deployment is done, but it could not be compared with the source: " + target.Scrub((source ?? target).Scrub(ex.Message)) };
            }
            finally { source?.Dispose(); }
        }

        private void Fail(string id, JObject plan, CrmConnection target, Exception ex)
        {
            plan["FailedAt"] = plan["State"];
            plan["Error"] = target.Scrub(target.Wrap(ex).Message);
            plan["FinishedAt"] = DateTime.Now.ToString("s");
            plan["State"] = "Failed";
            TrySave(id, plan);
        }

        private void Move(string id, JObject plan, string state)
        {
            plan["State"] = state;
            _store.Save(id, plan);
        }

        private void TrySave(string id, JObject plan)
        {
            try { _store.Save(id, plan); } catch (System.IO.IOException) { /* progress only; the next save has it */ }
        }

        private void AddWarnings(string id, JObject plan, CrmConnection target)
        {
            var warnings = target.Backups?.DrainWarnings();
            if (warnings == null || warnings.Count == 0) return;
            foreach (var w in warnings) ((JArray)plan["Warnings"]).Add(w);
            TrySave(id, plan);
        }
    }
}
