using System;
using System.Linq;

namespace D365.OnPrem.McpServer.Config
{
    /// <summary>Which stage of the release path an organization is: DEV, QA, UAT, PREPROD or PROD. A tag never decides access by itself.</summary>
    public static class EnvironmentTag
    {
        public const string Prod = "PROD";
        public static readonly string[] All = { "DEV", "QA", "UAT", "PREPROD", Prod };

        /// <summary>The tag for a typed value (any case, a few common spellings); null when empty; throws when it is not a known tag.</summary>
        public static string Parse(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var v = value.Trim().ToUpperInvariant().Replace("-", string.Empty).Replace(" ", string.Empty).Replace("_", string.Empty);
            if (v == "PRODUCTION") v = Prod;
            else if (v == "PREPRODUCTION") v = "PREPROD";
            else if (v == "DEVELOPMENT") v = "DEV";
            return All.Contains(v) ? v : throw new ArgumentException($"'{value}' is not an environment tag. Use one of: {string.Join(", ", All)}.");
        }

        public static bool IsProd(string tag) => string.Equals(tag, Prod, StringComparison.OrdinalIgnoreCase);

        /// <summary>"PROD (Contoso)", or just the name when there is no tag.</summary>
        public static string Describe(string tag, string profile)
        {
            var name = profile ?? "D365_* variables";
            return string.IsNullOrEmpty(tag) ? name + " (no environment tag)" : $"{tag} ({name})";
        }
    }
}
