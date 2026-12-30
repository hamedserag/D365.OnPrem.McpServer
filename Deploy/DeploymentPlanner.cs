using System;
using System.Collections.Generic;
using System.Linq;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Deploy
{
    /// <summary>Gets the package and checks the target. Changes nothing in CRM.</summary>
    public sealed class DeploymentPlanner
    {
        private readonly DeploymentStore _store;

        public DeploymentPlanner(DeploymentStore store) { _store = store; }

        public JObject Plan(CrmConnection source, CrmConnection target, string solution, string package, string mode, bool overwrite, string packageFrom, IEnumerable<string> tags)
        {
            var blockers = new List<string>();
            var warnings = new List<string>();
            var targetOrg = target.Client.ConnectedOrgId;
            if (source.Client.ConnectedOrgId == targetOrg) throw new ArgumentException("Source and target are the same organization.");
            var targetVersion = target.Client.ConnectedOrgVersion;

            var (bytes, origin, parent) = GetPackage(source, target, solution, package, packageFrom);
            var file = SolutionPackage.Read(bytes);
            if (!string.Equals(file.UniqueName, solution, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"The package holds solution {file.UniqueName}, not {solution}.");

            var installed = Find(target, file.UniqueName);
            var parentInstalled = parent == null ? null : Find(target, parent);
            var facts = new DeploymentFacts
            {
                Solution = file.UniqueName, SourceTag = source.Settings.Environment, TargetTag = target.Settings.Environment, TargetReadOnly = target.ReadOnly,
                RequestedMode = mode, OverwriteCustomizations = overwrite,
                PackageManaged = file.Managed, PackageVersion = file.Version, PackageCrmVersion = file.CrmVersion, TargetCrmVersion = targetVersion,
                Installed = installed != null, InstalledManaged = IsManaged(installed), InstalledVersion = VersionOf(installed), UpgradeLeftOver = Find(target, file.UniqueName + "_Upgrade") != null,
                Parent = parent, ParentInstalled = parentInstalled != null, ParentManaged = IsManaged(parentInstalled), ParentVersion = VersionOf(parentInstalled),
                OtherTags = tags.Where(t => t != null).Distinct().ToList()
            };
            var how = DeploymentRules.Decide(facts, blockers, warnings);

            var missing = Missing(target, bytes, warnings);
            if (missing.Count > 0) blockers.Add($"{missing.Count} components that the package needs are not in the target (see MissingComponents). Deploy the solutions that hold them first.");

            JArray removals = null, unsure = null;
            if (how == "managed upgrade")
            {
                (removals, unsure) = Removals(target, installed.Id, file);
                if (removals.Count > 0) warnings.Add($"The upgrade removes {removals.Count} components from the target (see Removes). Removed tables and columns lose their data.");
                if (unsure.Count > 0) warnings.Add($"{unsure.Count} more components could not be found in the package by ID or name, and may be removed as well (see MayRemove).");
            }

            var id = DeploymentStore.NewId();
            var steps = new JArray("Back up the target's unmanaged copy, if there is one", how == "managed upgrade" ? $"Import as {file.UniqueName}_Upgrade, next to the installed version" : $"Import as {how}");
            if (how == "managed upgrade") steps.Add("Replace the installed version with the new one");
            if (!file.Managed) steps.Add("Publish all customizations");
            steps.Add("Compare source and target");
            var plan = new JObject
            {
                ["PlanId"] = id,
                ["State"] = blockers.Count > 0 ? "Blocked" : "Planned",
                ["CreatedAt"] = DateTime.Now.ToString("s"),
                ["Solution"] = file.UniqueName,
                ["Source"] = Side(source, null),
                ["Target"] = Side(target, installed),
                ["Package"] = new JObject { ["Version"] = file.Version.ToString(), ["Managed"] = file.Managed, ["Sha256"] = DeploymentStore.Hash(bytes), ["Bytes"] = bytes.Length, ["Origin"] = origin, ["Parent"] = parent, ["File"] = _store.PathOf(id, "package.zip") },
                ["Mode"] = how,
                ["OverwriteUnmanagedCustomizations"] = overwrite,
                ["Steps"] = steps,
                ["Blockers"] = new JArray(blockers),
                ["Warnings"] = new JArray(warnings)
            };
            if (missing.Count > 0) plan["MissingComponents"] = missing;
            if (removals != null) { plan["Removes"] = removals; plan["MayRemove"] = unsure; }
            _store.Create(id, plan, bytes);
            return plan;
        }

        private (byte[] Bytes, string Origin, string Parent) GetPackage(CrmConnection source, CrmConnection target, string solution, string package, string packageFrom)
        {
            if (!string.IsNullOrWhiteSpace(packageFrom)) return Stored(_store.Load(packageFrom));

            var s = Find(source, solution) ?? throw new ArgumentException($"Solution '{solution}' was not found in {source.Settings.Label}.");
            var managed = package == "managed" || (package == "auto" && target.Settings.Environment != "DEV");
            if (IsManaged(s))
            {
                // CRM cannot export an installed managed solution, so the file that was deployed there goes on to the next environment.
                if (package == "unmanaged") throw new ArgumentException($"{solution} is managed in {source.Settings.Label}, so no unmanaged package can come from there. Deploy it from the environment where it is developed.");
                var org = source.Client.ConnectedOrgId.ToString();
                var version = VersionOf(s)?.ToString();
                var earlier = _store.All().FirstOrDefault(p => (string)p["State"] == "Succeeded" && (string)p["Target"]["OrganizationId"] == org && (string)p["Package"]["Version"] == version
                    && (bool)p["Package"]["Managed"] && string.Equals((string)p["Solution"], solution, StringComparison.OrdinalIgnoreCase));
                if (earlier == null)
                    throw new ArgumentException($"{solution} is managed in {source.Settings.Label}, and CRM cannot export an installed managed solution. No stored package of version {version} was deployed there with run_deployment. " +
                        "Deploy from the environment where it is developed.");
                return Stored(earlier);
            }
            var request = new ExportSolutionRequest { SolutionName = s.GetAttributeValue<string>("uniquename"), Managed = managed };
            Version from = source.Client.ConnectedOrgVersion, to = target.Client.ConnectedOrgVersion;
            if (from != null && to != null && DeploymentRules.MajorMinor(from) > DeploymentRules.MajorMinor(to)) request.TargetVersion = $"{to.Major}.{to.Minor}.0.0";
            var bytes = source.Execute<ExportSolutionResponse>(request).ExportSolutionFile;
            return (bytes, $"Exported from {source.Settings.Label}. Only published customizations are in it.", s.GetAttributeValue<EntityReference>("parentsolutionid") is EntityReference p1 ? UniqueName(source, p1.Id) : null);
        }

        private (byte[], string, string) Stored(JObject plan) =>
            (_store.Package((string)plan["PlanId"], plan), $"The package of deployment {plan["PlanId"]}, exactly the file that was made for {plan["Target"]["Label"]}", (string)plan["Package"]["Parent"]);

        private static JObject Side(CrmConnection c, Entity installed) => new JObject
        {
            ["Profile"] = c.Settings.ProfileName, ["Label"] = c.Settings.Label, ["Url"] = c.Settings.Url, ["OrganizationId"] = c.Client.ConnectedOrgId.ToString(), ["Installed"] = Describe(installed)
        };

        /// <summary>The installed solution as compared again before the plan runs.</summary>
        public static string Describe(Entity solution) =>
            solution == null ? "not installed" : $"{solution.GetAttributeValue<string>("version")} {(IsManaged(solution) ? "managed" : "unmanaged")}";

        public static Entity Find(CrmConnection c, string uniqueName)
        {
            var q = new QueryExpression("solution") { ColumnSet = new ColumnSet("uniquename", "version", "ismanaged", "parentsolutionid"), TopCount = 1 };
            q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, uniqueName);
            return c.RetrieveMultiple(q).Entities.FirstOrDefault();
        }

        private static string UniqueName(CrmConnection c, Guid id) => c.Retrieve("solution", id, new ColumnSet("uniquename")).GetAttributeValue<string>("uniquename");
        private static bool IsManaged(Entity s) => s != null && s.GetAttributeValue<bool>("ismanaged");
        private static Version VersionOf(Entity s) => SolutionPackage.ParseVersion(s?.GetAttributeValue<string>("version"));

        private static JArray Missing(CrmConnection target, byte[] package, List<string> warnings)
        {
            try
            {
                var found = target.Execute<RetrieveMissingComponentsResponse>(new RetrieveMissingComponentsRequest { CustomizationFile = package }).MissingComponents ?? new MissingComponent[0];
                return new JArray(found.GroupBy(m => m.RequiredComponent.Type + "|" + m.RequiredComponent.ParentSchemaName + "|" + m.RequiredComponent.SchemaName + "|" + m.RequiredComponent.DisplayName).Select(g =>
                {
                    var r = g.First().RequiredComponent;
                    return new JObject
                    {
                        ["Type"] = SolutionComponents.TypeName(r.Type), ["Name"] = r.SchemaName ?? r.DisplayName, ["Table"] = r.ParentSchemaName, ["Solution"] = r.Solution,
                        ["NeededBy"] = new JArray(g.Select(m => m.DependentComponent?.SchemaName ?? m.DependentComponent?.DisplayName).Where(n => n != null).Distinct().Take(5))
                    };
                }));
            }
            catch (Exception ex)
            {
                warnings.Add("The target could not check for missing components: " + target.Scrub(target.Wrap(ex).Message));
                return new JArray();
            }
        }

        /// <summary>What the installed solution and its patches hold that the new package does not.</summary>
        private static (JArray Removed, JArray Unsure) Removals(CrmConnection target, Guid solutionId, SolutionPackage package)
        {
            var patches = new QueryExpression("solution") { ColumnSet = new ColumnSet(false) };
            patches.Criteria.AddCondition("parentsolutionid", ConditionOperator.Equal, solutionId);
            var solutions = target.RetrieveAll(patches).Select(e => e.Id).Concat(new[] { solutionId }).Cast<object>().ToArray();
            var q = new QueryExpression("solutioncomponent") { ColumnSet = new ColumnSet("componenttype", "objectid") };
            q.Criteria.AddCondition("solutionid", ConditionOperator.In, solutions);
            var left = target.RetrieveAll(q).Select(e => (Type: e.GetAttributeValue<OptionSetValue>("componenttype")?.Value ?? 0, Id: e.GetAttributeValue<Guid>("objectid")))
                .Distinct().Where(c => !package.Holds(c.Type, c.Id, null)).ToList();

            var names = new Dictionary<(int, Guid), string>();
            var hidden = new HashSet<Guid>(); // columns that CRM keeps for another column, such as a lookup's name
            if (left.Any(c => c.Type == 1 || c.Type == 2 || c.Type == 3 || c.Type == 10 || c.Type == 14))
            {
                // One call for all tables: asking per column would take minutes on a large solution.
                var all = target.Execute<RetrieveAllEntitiesResponse>(new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Entity | EntityFilters.Attributes | EntityFilters.Relationships, RetrieveAsIfPublished = true });
                foreach (var e in all.EntityMetadata)
                {
                    if (e.MetadataId.HasValue) names[(1, e.MetadataId.Value)] = e.LogicalName;
                    foreach (var a in e.Attributes ?? new AttributeMetadata[0])
                    {
                        if (!a.MetadataId.HasValue) continue;
                        names[(2, a.MetadataId.Value)] = e.LogicalName + "." + a.LogicalName;
                        if (a.AttributeOf != null) hidden.Add(a.MetadataId.Value);
                    }
                    foreach (var r in (e.OneToManyRelationships ?? new OneToManyRelationshipMetadata[0]).Cast<RelationshipMetadataBase>().Concat(e.ManyToManyRelationships ?? new ManyToManyRelationshipMetadata[0]))
                        if (r.MetadataId.HasValue) names[(3, r.MetadataId.Value)] = names[(10, r.MetadataId.Value)] = r.SchemaName;
                }
            }
            foreach (var g in left.Where(c => !names.ContainsKey(c)).GroupBy(c => c.Type).Where(g => g.Key != 1 && g.Key != 2 && g.Key != 3 && g.Key != 10))
                foreach (var n in SolutionComponents.ResolveNames(target, g.Key, g.Select(c => c.Id).ToList())) names[(g.Key, n.Key)] = n.Value;

            // For these kinds the package is known to carry an ID or a name, so what is not found there is gone.
            var certain = new HashSet<int> { 1, 2, 3, 9, 10, 20, 24, 26, 29, 60, 61, 91, 92 };
            var removed = new JArray();
            var unsure = new JArray();
            foreach (var c in left.OrderBy(c => c.Type))
            {
                names.TryGetValue(c, out var name);
                if (hidden.Contains(c.Id) || package.Holds(c.Type, c.Id, name)) continue;
                (name != null && certain.Contains(c.Type) ? removed : unsure).Add($"{SolutionComponents.TypeName(c.Type)} {name ?? c.Id.ToString()}");
            }
            return (removed, unsure);
        }
    }
}
