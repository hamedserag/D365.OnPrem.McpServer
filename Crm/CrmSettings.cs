using System;
using D365.OnPrem.McpServer.Config;

namespace D365.OnPrem.McpServer.Crm
{
    /// <summary>
    /// Connection settings read from environment variables (set them in the MCP client config).
    /// </summary>
    public sealed class CrmSettings
    {
        public string ConnectionString { get; set; }
        public string Url { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public string Domain { get; set; }
        public string AuthType { get; set; } = "AD";
        public string HomeRealmUri { get; set; }
        /// <summary>Saved Organization.svc?singleWsdl file used instead of downloading metadata (D365_METADATA_FILE).</summary>
        public string MetadataFile { get; set; }
        public int TimeoutMinutes { get; set; } = 20;
        public bool ReadOnly { get; set; }
        public bool IgnoreSslErrors { get; set; }
        public bool ForceHttpsEndpoint { get; set; }
        public string DefaultSolution { get; set; }
        public int? LanguageCode { get; set; }
        public string OutputDirectory { get; set; }
        /// <summary>Name of the profile these settings came from; null when they came from D365_* variables.</summary>
        public string ProfileName { get; set; }
        /// <summary>DEV, QA, UAT, PREPROD or PROD; null when not tagged.</summary>
        public string Environment { get; set; }
        public bool Production => EnvironmentTag.IsProd(Environment);
        public string BackupMode { get; set; } = "auto";

        /// <summary>
        /// The active profile from settings.json (or the one named by D365_PROFILE); falls back to D365_* variables
        /// when no profile is configured.
        /// </summary>
        public static CrmSettings Resolve(SettingsStore store)
        {
            var app = store.Current;
            var wanted = Env("D365_PROFILE") ?? app.ActiveProfile;
            var profile = app.Find(wanted);
            return profile != null ? FromProfile(profile, Env("D365_OUTPUT_DIR")) : FromEnvironment();
        }

        public static CrmSettings FromProfile(Profile p, string outputDirectory = null, string passwordOverride = null)
        {
            string password = null;
            if (!p.UseWindowsLogin)
                password = passwordOverride ?? CredentialStore.Read(p.CredentialTarget);
            return new CrmSettings
            {
                ProfileName = p.Name,
                Url = p.Url?.Trim(),
                AuthType = string.IsNullOrWhiteSpace(p.AuthType) ? "AD" : p.AuthType.Trim(),
                Domain = p.UseWindowsLogin ? null : p.Domain,
                Username = p.UseWindowsLogin ? null : p.Username,
                Password = password,
                HomeRealmUri = p.HomeRealmUri,
                MetadataFile = string.IsNullOrWhiteSpace(p.MetadataFile) ? null : p.MetadataFile.Trim(),
                TimeoutMinutes = p.TimeoutMinutes > 0 ? p.TimeoutMinutes : 20,
                // D365_READ_ONLY=true can only tighten a profile (e.g. for a local agent), never loosen it.
                ReadOnly = p.EffectiveReadOnly || ForcedReadOnly,
                Environment = p.Environment,
                IgnoreSslErrors = p.IgnoreSslErrors,
                ForceHttpsEndpoint = p.ForceHttpsEndpoint,
                DefaultSolution = string.IsNullOrWhiteSpace(p.DefaultSolution) ? null : p.DefaultSolution.Trim(),
                LanguageCode = p.LanguageCode,
                OutputDirectory = outputDirectory,
                BackupMode = p.BackupMode ?? "auto"
            };
        }

        public static CrmSettings FromEnvironment()
        {
            string tag = null;
            try { tag = EnvironmentTag.Parse(Env("D365_ENVIRONMENT")); }
            catch (ArgumentException ex) { Console.Error.WriteLine("D365_ENVIRONMENT ignored: " + ex.Message); }
            return new CrmSettings
            {
                ConnectionString = Env("D365_CONNECTION_STRING"),
                Url = Env("D365_URL"),
                Username = Env("D365_USERNAME"),
                Password = Env("D365_PASSWORD"),
                Domain = Env("D365_DOMAIN"),
                AuthType = Env("D365_AUTH_TYPE") ?? "AD",
                HomeRealmUri = Env("D365_HOME_REALM_URI"),
                MetadataFile = Env("D365_METADATA_FILE"),
                TimeoutMinutes = int.TryParse(Env("D365_TIMEOUT_MINUTES"), out var t) && t > 0 ? t : 20,
                Environment = tag,
                // PROD is written to only after an explicit D365_READ_ONLY=false; everything else is writable unless told otherwise.
                ReadOnly = ForcedReadOnly || (EnvironmentTag.IsProd(tag) && Env("D365_READ_ONLY") == null),
                IgnoreSslErrors = IsTrue(Env("D365_IGNORE_SSL_ERRORS")),
                ForceHttpsEndpoint = IsTrue(Env("D365_FORCE_HTTPS_ENDPOINT")),
                DefaultSolution = Env("D365_DEFAULT_SOLUTION"),
                LanguageCode = int.TryParse(Env("D365_LANGUAGE_CODE"), out var l) ? l : (int?)null,
                OutputDirectory = Env("D365_OUTPUT_DIR"),
                BackupMode = (Env("D365_BACKUP_MODE") ?? "auto").ToLowerInvariant()
            };
        }

        /// <summary>D365_READ_ONLY=true: this server instance never writes, whatever a profile allows.</summary>
        public static bool ForcedReadOnly => IsTrue(Env("D365_READ_ONLY"));

        /// <summary>"PROD (Contoso)", for messages and results.</summary>
        public string Label => EnvironmentTag.Describe(Environment, ProfileName);

        public bool HasConnectionInfo => !string.IsNullOrWhiteSpace(ConnectionString) || !string.IsNullOrWhiteSpace(Url);

        private static string Env(string name)
        {
            var v = System.Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        private static bool IsTrue(string v) =>
            v != null && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }
}
