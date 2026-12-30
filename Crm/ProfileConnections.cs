using System;
using System.Collections.Concurrent;
using D365.OnPrem.McpServer.Config;

namespace D365.OnPrem.McpServer.Crm
{
    /// <summary>Separate connections to other profiles, for comparisons and for tool calls that name a profile.</summary>
    public static class ProfileConnections
    {
        private static readonly ConcurrentDictionary<string, CrmConnection> Open = new ConcurrentDictionary<string, CrmConnection>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The connection of a profile, kept open between calls because signing in takes seconds. It may write where the profile
        /// allows it, with backups and the activity log of the active connection. Callers do not dispose it.
        /// </summary>
        public static CrmConnection Shared(CrmConnection active, string profileName)
        {
            if (string.IsNullOrWhiteSpace(profileName) || string.Equals(profileName.Trim(), "active", StringComparison.OrdinalIgnoreCase)
                || string.Equals(profileName.Trim(), active.Settings.ProfileName, StringComparison.OrdinalIgnoreCase)) return active;
            var settings = Saved(active, profileName);
            // A changed address, account or password gets a new connection; another call may still be using the old one.
            var conn = Open.AddOrUpdate(settings.ProfileName, _ => New(settings, active), (_, kept) => SameSignIn(kept.Settings, settings) ? kept : New(settings, active));
            conn.Settings.Environment = settings.Environment;
            return conn;
        }

        /// <summary>A new connection for work that goes on after the tool call. The caller disposes it.</summary>
        public static CrmConnection Dedicated(CrmConnection active, string profileName) => New(Saved(active, profileName), active);

        private static CrmSettings Saved(CrmConnection active, string profileName)
        {
            var p = active.Store?.Current.Find(profileName) ?? throw new ArgumentException($"Profile '{profileName}' not found. Use list_profiles.");
            var settings = CrmSettings.FromProfile(p, active.Settings.OutputDirectory);
            if (!p.UseWindowsLogin && string.IsNullOrEmpty(settings.Password))
                throw new ArgumentException($"Profile '{p.Name}' has no saved password; add it in the manager page.");
            return settings;
        }

        private static CrmConnection New(CrmSettings settings, CrmConnection active) =>
            new CrmConnection(settings) { Store = active.Store, Backups = active.Backups, Activity = active.Activity };

        private static bool SameSignIn(CrmSettings a, CrmSettings b) =>
            a.Url == b.Url && a.AuthType == b.AuthType && a.Domain == b.Domain && a.Username == b.Username && a.Password == b.Password && a.HomeRealmUri == b.HomeRealmUri &&
            a.MetadataFile == b.MetadataFile && a.IgnoreSslErrors == b.IgnoreSslErrors && a.ForceHttpsEndpoint == b.ForceHttpsEndpoint && a.TimeoutMinutes == b.TimeoutMinutes &&
            a.DefaultSolution == b.DefaultSolution && a.LanguageCode == b.LanguageCode && a.BackupMode == b.BackupMode;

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
