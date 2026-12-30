using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using D365.OnPrem.McpServer.Config;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Backup
{
    /// <summary>Append-only log of every write the server sent to CRM (activity.jsonl, rotated at 5 MB).</summary>
    public sealed class ActivityLog
    {
        private const long MaxBytes = 5 * 1024 * 1024;
        private readonly object _sync = new object();
        private readonly string _path;
        private readonly SettingsStore _settings;

        public ActivityLog(SettingsStore settings)
        {
            _settings = settings;
            _path = Path.Combine(settings.Directory, "activity.jsonl");
        }

        public void Write(string profile, string operation, string target, bool ok, string error, string backupId)
        {
            string environment = null;
            try { environment = profile != null ? _settings.Current.Find(profile)?.Environment : Crm.CrmSettings.FromEnvironment().Environment; }
            catch { /* logging must never break a CRM call */ }
            var line = new JObject
            {
                ["Time"] = DateTime.UtcNow.ToString("o"),
                ["Profile"] = profile ?? "(environment)",
                ["Environment"] = environment,
                ["Operation"] = operation,
                ["Target"] = target,
                ["Ok"] = ok,
                ["Error"] = error,
                ["BackupId"] = backupId
            }.ToString(Formatting.None);
            lock (_sync)
            {
                try
                {
                    if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                    {
                        var old = _path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(_path, old);
                    }
                    File.AppendAllText(_path, line + Environment.NewLine);
                }
                catch { /* logging must never break a CRM call */ }
            }
        }

        public IList<JObject> Tail(int count = 200)
        {
            lock (_sync)
            {
                if (!File.Exists(_path)) return new List<JObject>();
                return File.ReadLines(_path).Reverse().Take(Math.Max(1, count))
                    .Select(l => { try { return JObject.Parse(l); } catch { return null; } })
                    .Where(o => o != null).ToList();
            }
        }
    }
}
