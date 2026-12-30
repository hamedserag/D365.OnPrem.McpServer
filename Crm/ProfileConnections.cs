using System;
using D365.OnPrem.McpServer.Config;

namespace D365.OnPrem.McpServer.Crm
{
    /// <summary>Separate connections to other profiles, for cross-organization reads (comparisons). Always read-only.</summary>
    public static class ProfileConnections
    {
        public static CrmConnection OpenReadOnly(SettingsStore store, CrmConnection active, string profileName)
        {
            if (string.IsNullOrWhiteSpace(profileName) || string.Equals(profileName.Trim(), "active", StringComparison.OrdinalIgnoreCase))
            {
                if (active.Settings.ProfileName == null)
                {
                    var s = active.Settings;
                    return new CrmConnection(new CrmSettings
                    {
                        Url = s.Url, Username = s.Username, Password = s.Password, Domain = s.Domain, AuthType = s.AuthType, HomeRealmUri = s.HomeRealmUri, MetadataFile = s.MetadataFile,
                        ConnectionString = s.ConnectionString, Environment = s.Environment, TimeoutMinutes = s.TimeoutMinutes, IgnoreSslErrors = s.IgnoreSslErrors,
                        ForceHttpsEndpoint = s.ForceHttpsEndpoint, ReadOnly = true, OutputDirectory = s.OutputDirectory
                    });
                }
                profileName = active.Settings.ProfileName;
            }
            var p = store.Current.Find(profileName) ?? throw new ArgumentException($"Profile '{profileName}' not found. Use list_profiles.");
            var settings = CrmSettings.FromProfile(p, active.Settings.OutputDirectory);
            settings.ReadOnly = true;
            if (!p.UseWindowsLogin && string.IsNullOrEmpty(settings.Password))
                throw new ArgumentException($"Profile '{p.Name}' has no saved password; add it in the manager page.");
            return new CrmConnection(settings);
        }
    }
}
