using System.ComponentModel;
using System.Linq;
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Config;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using D365.OnPrem.McpServer.Ui;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    [McpServerToolType]
    public sealed class ProfileTools : CrmToolBase
    {
        private readonly SettingsStore _store;
        private readonly ManagerServer _manager;
        private readonly BackupStore _backups;

        public ProfileTools(CrmConnection conn, SdkJson json, SettingsStore store, ManagerServer manager, BackupStore backups) : base(conn, json)
        {
            _store = store;
            _manager = manager;
            _backups = backups;
        }

        [McpServerTool(Name = "list_profiles", ReadOnly = true, Idempotent = true)]
        [Description("List the connection profiles (organizations) set up in the manager page, their environment tag (DEV, QA, UAT, PREPROD, PROD), which one is active, and whether each is read-only. Only the user changes tags and access, in the manager page.")]
        public string ListProfiles() => Run(() =>
        {
            var s = _store.Current;
            return new JObject
            {
                ["ActiveProfile"] = Conn.Settings.ProfileName,
                ["UsingClaudeConfig"] = Conn.Settings.ProfileName == null,
                ["Profiles"] = new JArray(s.Profiles.OrderBy(p => p.Name).Select(p => new JObject
                {
                    ["Name"] = p.Name,
                    ["Url"] = p.Url,
                    ["Account"] = p.UseWindowsLogin ? "Windows login" : (string.IsNullOrEmpty(p.Domain) ? "" : p.Domain + "\\") + p.Username,
                    ["Environment"] = p.Environment,
                    ["ReadOnly"] = p.EffectiveReadOnly || CrmSettings.ForcedReadOnly,
                    ["DefaultSolution"] = p.DefaultSolution,
                    ["BackupMode"] = p.BackupMode
                }))
            };
        });

        [McpServerTool(Name = "switch_profile", Idempotent = true)]
        [Description("Make another profile (organization) the active one, e.g. 'RCRC'. All following tool calls go to that organization.")]
        public string SwitchProfile([Description("Profile name from list_profiles.")] string name) => Run(() =>
        {
            var p = _store.Current.Find(name) ?? throw new System.ArgumentException($"Profile '{name}' not found. Use list_profiles, or add it in the manager page.");
            _store.Update(s => s.ActiveProfile = p.Name);
            Conn.Reset(CrmSettings.Resolve(_store));
            return new JObject { ["ActiveProfile"] = p.Name, ["Url"] = p.Url, ["Environment"] = p.Environment, ["ReadOnly"] = Conn.ReadOnly };
        });

        [McpServerTool(Name = "open_manager", ReadOnly = true, Idempotent = true)]
        [Description("Get the link to the local manager page (profiles, credentials, backups, activity). Give the link to the user to open in their browser.")]
        public string OpenManager() => Run(() =>
        {
            if (_manager.Url == null)
                return new JObject { ["Available"] = false, ["Reason"] = _manager.StartError ?? "The manager page is disabled (D365_MANAGER_DISABLED)." };
            return new JObject
            {
                ["Available"] = true,
                ["Url"] = _manager.Url,
                ["Note"] = "Works on this computer only, while the Claude desktop app is running. The same link is saved in " + System.IO.Path.Combine(_store.Directory, "manager-url.txt") + "."
            };
        });
    }
}
