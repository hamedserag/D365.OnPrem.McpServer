using System.ComponentModel;
using System.Linq;
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    [McpServerToolType]
    public sealed class BackupTools : CrmToolBase
    {
        private readonly BackupStore _backups;

        public BackupTools(CrmConnection conn, SdkJson json, BackupStore backups) : base(conn, json)
        {
            _backups = backups;
        }

        [McpServerTool(Name = "backup_status", ReadOnly = true, Idempotent = true)]
        [Description("Backup mode of the active profile (auto, ask, off), storage used against the size limit, and the retention settings.")]
        public string BackupStatus() => Run(() =>
        {
            var usage = _backups.Usage();
            usage["ActiveProfile"] = Conn.Settings.ProfileName;
            usage["Mode"] = Conn.Settings.BackupMode;
            return usage;
        });

        [McpServerTool(Name = "list_backups", ReadOnly = true, Idempotent = true)]
        [Description("List backups (newest first): id, profile, operation, target, size, pinned, and whether it can be restored automatically.")]
        public string ListBackups(
            [Description("Only this profile's backups.")] string profile = null,
            [Description("Maximum number to return.")] int top = 30) =>
            Run(() => new JArray(_backups.List(profile).Take(top > 0 ? top : 30)));

        [McpServerTool(Name = "set_backup_decision")]
        [Description("For profiles in 'ask' backup mode, or after PROD_BACKUP_FAILED: record the user's answer for the next change. 'backup' snapshots first, 'skip' goes ahead without a backup. " +
                     "Valid for 2 minutes. Only call this after asking the user.")]
        public string SetBackupDecision([Description("'backup' or 'skip'.")] string decision, [Description(ProfileHelp)] string profile = null) => Run(profile, () =>
        {
            _backups.SetDecision(Conn.Settings.ProfileName, decision);
            return new JObject { ["Decision"] = decision, ["ValidForMinutes"] = 2 };
        });

        [McpServerTool(Name = "backup_solution")]
        [Description("Back up an unmanaged solution now (exports it to the backup folder), whatever the backup mode. Useful before a risky session.")]
        public string BackupSolution([Description("Solution unique name.")] string solutionUniqueName, [Description(ProfileHelp)] string profile = null) =>
            Run(profile, () => new JObject { ["BackupId"] = _backups.BackupSolution(solutionUniqueName, Conn) });

        [McpServerTool(Name = "restore_backup", Destructive = true)]
        [Description("Restore a backup into the organization of its profile: records are updated or re-created, columns/entity settings/relationships/option sets " +
                     "are put back and published, solutions are re-imported. The current state is backed up first. Confirm with the user before calling.")]
        public string RestoreBackup([Description("Backup id from list_backups.")] string id, [Description(ProfileHelp)] string profile = null) =>
            Write(profile, "restore_backup", () => _backups.Restore(id, Conn));

        [McpServerTool(Name = "pin_backup", Idempotent = true)]
        [Description("Pin a backup so retention never deletes it (or unpin it). Pinned backups still count toward the size limit.")]
        public string PinBackup([Description("Backup id.")] string id, [Description("true to pin, false to unpin.")] bool pinned = true) => Run(() =>
        {
            _backups.Pin(id, pinned);
            return new JObject { ["Id"] = id, ["Pinned"] = pinned };
        });

        [McpServerTool(Name = "delete_backup", Destructive = true)]
        [Description("Delete a backup from disk permanently.")]
        public string DeleteBackup([Description("Backup id.")] string id) => Run(() =>
        {
            _backups.Delete(id);
            return new JObject { ["Deleted"] = id };
        });
    }
}
