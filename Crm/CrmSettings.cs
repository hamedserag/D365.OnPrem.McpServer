using System;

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
        public int TimeoutMinutes { get; set; } = 20;
        public bool ReadOnly { get; set; }
        public bool IgnoreSslErrors { get; set; }
        public bool ForceHttpsEndpoint { get; set; }
        public string DefaultSolution { get; set; }
        public int? LanguageCode { get; set; }
        public string OutputDirectory { get; set; }

        public static CrmSettings FromEnvironment()
        {
            return new CrmSettings
            {
                ConnectionString = Env("D365_CONNECTION_STRING"),
                Url = Env("D365_URL"),
                Username = Env("D365_USERNAME"),
                Password = Env("D365_PASSWORD"),
                Domain = Env("D365_DOMAIN"),
                AuthType = Env("D365_AUTH_TYPE") ?? "AD",
                HomeRealmUri = Env("D365_HOME_REALM_URI"),
                TimeoutMinutes = int.TryParse(Env("D365_TIMEOUT_MINUTES"), out var t) && t > 0 ? t : 20,
                ReadOnly = IsTrue(Env("D365_READ_ONLY")),
                IgnoreSslErrors = IsTrue(Env("D365_IGNORE_SSL_ERRORS")),
                ForceHttpsEndpoint = IsTrue(Env("D365_FORCE_HTTPS_ENDPOINT")),
                DefaultSolution = Env("D365_DEFAULT_SOLUTION"),
                LanguageCode = int.TryParse(Env("D365_LANGUAGE_CODE"), out var l) ? l : (int?)null,
                OutputDirectory = Env("D365_OUTPUT_DIR")
            };
        }

        public bool HasConnectionInfo => !string.IsNullOrWhiteSpace(ConnectionString) || !string.IsNullOrWhiteSpace(Url);

        private static string Env(string name)
        {
            var v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        private static bool IsTrue(string v) =>
            v != null && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }
}
