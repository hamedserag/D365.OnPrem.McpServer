using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace D365.OnPrem.McpServer.Config
{
    /// <summary>Settings shared by the MCP server and its manager page: %APPDATA%\D365McpServer\settings.json.</summary>
    public sealed class AppSettings
    {
        public string ActiveProfile { get; set; }
        public int ManagerPort { get; set; } = 8790;
        public BackupSettings Backup { get; set; } = new BackupSettings();
        public List<Profile> Profiles { get; set; } = new List<Profile>();

        public Profile Find(string name) =>
            string.IsNullOrWhiteSpace(name) ? null : Profiles.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public sealed class Profile
    {
        public string Name { get; set; }
        public string Url { get; set; }
        public string AuthType { get; set; } = "AD";
        public string Domain { get; set; }
        public string Username { get; set; }
        /// <summary>Sign in as the Windows user running Claude (no stored password).</summary>
        public bool UseWindowsLogin { get; set; }
        public string HomeRealmUri { get; set; }
        /// <summary>
        /// Optional path to a saved copy of the organization service WSDL (Organization.svc?singleWsdl).
        /// When set, the server reads the service description from this file instead of downloading it,
        /// for deployments where a proxy/WAF blocks the ?wsdl metadata URLs but allows normal SOAP calls.
        /// </summary>
        public string MetadataFile { get; set; }
        public bool ReadOnly { get; set; } = true;
        /// <summary>Production profiles are always read-only, whatever ReadOnly says.</summary>
        public bool Production { get; set; }
        public string DefaultSolution { get; set; }
        public bool ForceHttpsEndpoint { get; set; }
        public bool IgnoreSslErrors { get; set; }
        public int? LanguageCode { get; set; }
        public int TimeoutMinutes { get; set; } = 20;
        /// <summary>auto: back up before updates/deletes; ask: require a decision per change; off: no backups.</summary>
        public string BackupMode { get; set; } = "auto";
        public string Notes { get; set; }
        /// <summary>Accounts UI tests can sign in as, and whose security roles may be changed. Passwords are in Credential Manager.</summary>
        public List<TestUser> TestUsers { get; set; } = new List<TestUser>();

        public string TestCredentialTarget(string key) => CredentialTarget + ":test:" + key.ToLowerInvariant();

        [JsonIgnore] public bool EffectiveReadOnly => Production || ReadOnly;
        [JsonIgnore] public string CredentialTarget => CredentialStore.TargetFor(Name);
    }

    public sealed class TestUser
    {
        /// <summary>Short name used by the tools, such as "agent".</summary>
        public string Key { get; set; }
        public string Domain { get; set; }
        public string Username { get; set; }

        [JsonIgnore] public string Account => string.IsNullOrWhiteSpace(Domain) || Username.Contains("\\") || Username.Contains("@") ? Username : Domain.Trim() + "\\" + Username;

        /// <summary>The user name without its domain, to compare two spellings of one account.</summary>
        public static string Bare(string account) => (account ?? string.Empty).Split('\\').Last().Split('@')[0].Trim().ToLowerInvariant();
    }

    public sealed class BackupSettings
    {
        public int MaxAgeDays { get; set; } = 14;
        public int MaxCount { get; set; } = 50;
        public int MaxTotalMB { get; set; } = 2048;
        public int WarnPercent { get; set; } = 80;
        /// <summary>deleteOldest: remove the oldest unpinned backups; skipNew: keep old ones and skip new backups (with a warning).</summary>
        public string OnFull { get; set; } = "deleteOldest";
    }

    /// <summary>Loads and saves settings.json; re-reads it when another process (the manager page) changed it.</summary>
    public sealed class SettingsStore
    {
        private readonly object _sync = new object();
        private AppSettings _settings;
        private DateTime _loadedStamp;

        public SettingsStore()
        {
            Directory = Environment.GetEnvironmentVariable("D365_SETTINGS_DIR")
                        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "D365McpServer");
            System.IO.Directory.CreateDirectory(Directory);
        }

        public string Directory { get; }
        public string FilePath => Path.Combine(Directory, "settings.json");

        public AppSettings Current
        {
            get
            {
                lock (_sync)
                {
                    var stamp = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
                    if (_settings == null || stamp != _loadedStamp)
                    {
                        _settings = Load();
                        _loadedStamp = stamp;
                    }
                    return _settings;
                }
            }
        }

        public void Update(Action<AppSettings> change)
        {
            lock (_sync)
            {
                var s = Current;
                change(s);
                Validate(s);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(s, Formatting.Indented));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
                _loadedStamp = File.GetLastWriteTimeUtc(FilePath);
                _settings = s;
            }
        }

        private AppSettings Load()
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            try
            {
                var s = JsonConvert.DeserializeObject<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
                s.Profiles = s.Profiles ?? new List<Profile>();
                s.Backup = s.Backup ?? new BackupSettings();
                return s;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Settings file '{FilePath}' is not valid JSON: {ex.Message}");
            }
        }

        private static void Validate(AppSettings s)
        {
            foreach (var p in s.Profiles)
            {
                if (string.IsNullOrWhiteSpace(p.Name)) throw new ArgumentException("Every profile needs a name.");
                if (p.Name.IndexOfAny(new[] { '/', '\\', ':', '"', '<', '>', '|', '?', '*' }) >= 0)
                    throw new ArgumentException($"Profile name '{p.Name}' contains characters that are not allowed.");
                if (!Uri.TryCreate(p.Url?.Trim(), UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                    throw new ArgumentException($"Profile '{p.Name}' needs a valid http(s) organization URL.");
                var mode = (p.BackupMode ?? "auto").Trim().ToLowerInvariant();
                if (mode != "auto" && mode != "ask" && mode != "off") throw new ArgumentException("BackupMode must be auto, ask or off.");
                p.BackupMode = mode;
                p.TestUsers = p.TestUsers ?? new List<TestUser>();
                foreach (var t in p.TestUsers)
                {
                    if (t.Key == null || !System.Text.RegularExpressions.Regex.IsMatch(t.Key, "^[A-Za-z0-9_-]{1,32}$") || string.Equals(t.Key, "admin", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("A test user's short name may use letters, digits, '-' and '_' (32 at most), and cannot be 'admin'.");
                    if (string.IsNullOrWhiteSpace(t.Username)) throw new ArgumentException($"Test user '{t.Key}' needs a user name.");
                    if (!string.IsNullOrWhiteSpace(p.Username) && TestUser.Bare(t.Username) == TestUser.Bare(p.Username))
                        throw new ArgumentException("A test user cannot be the profile's own account.");
                }
                if (p.TestUsers.GroupBy(t => t.Key, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                    throw new ArgumentException($"Profile '{p.Name}' has two test users with the same short name.");
            }
            var dupes = s.Profiles.GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (dupes.Count > 0) throw new ArgumentException("Duplicate profile names: " + string.Join(", ", dupes));
            if (s.ActiveProfile != null && s.Find(s.ActiveProfile) == null) s.ActiveProfile = null;
            var b = s.Backup;
            if (b.MaxAgeDays < 1 || b.MaxCount < 1 || b.MaxTotalMB < 10 || b.WarnPercent < 1 || b.WarnPercent > 100)
                throw new ArgumentException("Backup limits: age >= 1 day, count >= 1, size >= 10 MB, warning between 1 and 100%.");
            if (b.OnFull != "deleteOldest" && b.OnFull != "skipNew") throw new ArgumentException("OnFull must be deleteOldest or skipNew.");
            if (s.ManagerPort < 1024 || s.ManagerPort > 65000) throw new ArgumentException("Manager port must be between 1024 and 65000.");
        }
    }
}
