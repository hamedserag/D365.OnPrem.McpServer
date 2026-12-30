using System;
using System.Collections.Generic;
using System.Linq;
using D365.OnPrem.McpServer.Config;

namespace D365.OnPrem.McpServer.Deploy
{
    /// <summary>The facts a deployment is decided on. Versions are null when the solution is not there.</summary>
    public sealed class DeploymentFacts
    {
        public string Solution, SourceTag, TargetTag;
        public string RequestedMode; // auto, update or upgrade
        public bool PackageManaged, TargetReadOnly, OverwriteCustomizations;
        public Version PackageVersion, PackageCrmVersion, TargetCrmVersion;
        public bool Installed, InstalledManaged, UpgradeLeftOver;
        public Version InstalledVersion;
        /// <summary>For a patch: its parent solution, and that solution in the target.</summary>
        public string Parent;
        public bool ParentInstalled, ParentManaged;
        public Version ParentVersion;
        public List<string> OtherTags = new List<string>();
    }

    /// <summary>Decides how a package goes into the target, what stops it and what the user should know. No CRM access.</summary>
    public static class DeploymentRules
    {
        public static string Decide(DeploymentFacts f, List<string> blockers, List<string> warnings)
        {
            if (f.TargetTag == null) blockers.Add("The target profile has no environment tag. The user can set it in the manager page (open_manager).");
            if (f.SourceTag == null) warnings.Add("The source profile has no environment tag.");
            if (f.TargetReadOnly) blockers.Add("The target is read-only. Only the user can allow changes, in the manager page (open_manager): Edit profile, Access, Read and write.");
            if (f.PackageCrmVersion != null && f.TargetCrmVersion != null && MajorMinor(f.PackageCrmVersion) > MajorMinor(f.TargetCrmVersion))
                blockers.Add($"The package needs CRM {MajorMinor(f.PackageCrmVersion)}, but the target runs {MajorMinor(f.TargetCrmVersion)}.");
            if (f.UpgradeLeftOver) blockers.Add($"The target still has an unfinished upgrade, solution {f.Solution}_Upgrade. Finish or delete it first.");

            var mode = f.PackageManaged ? "managed update" : "unmanaged";
            if (f.Parent != null)
            {
                mode = f.PackageManaged ? "managed patch" : "unmanaged patch";
                if (!f.ParentInstalled) blockers.Add($"This is a patch of {f.Parent}, which is not in the target. Deploy {f.Parent} first.");
                else
                {
                    if (f.ParentManaged != f.PackageManaged) blockers.Add($"The patch is {State(f.PackageManaged)}, but {f.Parent} is {State(f.ParentManaged)} in the target.");
                    if (f.ParentVersion != null && MajorMinor(f.ParentVersion) != MajorMinor(f.PackageVersion))
                        blockers.Add($"The patch is for {f.Parent} {MajorMinor(f.PackageVersion)}, but the target has {f.ParentVersion}.");
                }
                if (f.RequestedMode == "upgrade") blockers.Add("A patch cannot be deployed as an upgrade.");
            }
            else if (f.RequestedMode == "upgrade")
            {
                if (!f.PackageManaged) blockers.Add("An upgrade needs a managed package.");
                else if (!f.Installed) warnings.Add("The solution is not in the target yet, so it is installed instead of upgraded.");
                else
                {
                    mode = "managed upgrade";
                    if (f.InstalledVersion != null && f.PackageVersion <= f.InstalledVersion) blockers.Add($"An upgrade needs a higher version than {f.InstalledVersion}; the package is {f.PackageVersion}. Raise the version in the source.");
                }
            }

            if (f.Installed && f.PackageManaged && !f.InstalledManaged)
                blockers.Add("The target holds the unmanaged original of this solution, so CRM does not accept a managed package.");
            else if (f.Installed && !f.PackageManaged && f.InstalledManaged)
                blockers.Add("The target holds this solution as managed, so CRM does not accept an unmanaged package.");
            else if (f.Installed && f.InstalledVersion != null && mode != "managed upgrade")
            {
                if (f.PackageVersion < f.InstalledVersion)
                {
                    var text = $"The target has version {f.InstalledVersion}, which is newer than the package ({f.PackageVersion}).";
                    if (f.PackageManaged) blockers.Add(text); else warnings.Add(text);
                }
                else if (f.PackageVersion == f.InstalledVersion) warnings.Add($"The target already has version {f.InstalledVersion}. The version number will not show that something changed.");
            }

            if (f.PackageManaged)
            {
                warnings.Add("A managed deployment has no simple undo. The way back is a new higher version with the old content, or a database restore by the CRM administrator.");
                if (mode == "managed update" && f.Installed) warnings.Add("An update does not remove components that were removed in the source. Use mode 'upgrade' for that.");
                warnings.Add(f.OverwriteCustomizations
                    ? "Unmanaged changes made directly in the target are overwritten, except on forms and site maps."
                    : "Unmanaged changes made directly in the target stay, and can hide the deployed version of the same component.");
            }
            else
            {
                warnings.Add("An unmanaged package merges into the target's own customizations and overwrites the same components. Deleting the solution later does not remove them.");
                if (f.TargetTag != null && f.TargetTag != "DEV") warnings.Add($"Managed is the usual package for {f.TargetTag}.");
            }
            var stages = Stages(f);
            if (stages != null) warnings.Add(stages);
            return mode;
        }

        private static string Stages(DeploymentFacts f)
        {
            int from = Array.IndexOf(EnvironmentTag.All, f.SourceTag), to = Array.IndexOf(EnvironmentTag.All, f.TargetTag);
            if (from < 0 || to < 0) return null;
            if (from > to) return $"This goes backwards, from {f.SourceTag} to {f.TargetTag}.";
            // Only stages the user has a profile for can be skipped.
            var skipped = EnvironmentTag.All.Skip(from + 1).Take(Math.Max(0, to - from - 1)).Where(f.OtherTags.Contains).ToList();
            return skipped.Count == 0 ? null : $"This skips {string.Join(" and ", skipped)}.";
        }

        public static Version MajorMinor(Version v) => new Version(v.Major, v.Minor);

        private static string State(bool managed) => managed ? "managed" : "unmanaged";
    }
}
