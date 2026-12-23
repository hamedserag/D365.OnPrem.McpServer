using System.ComponentModel;
using D365.OnPrem.McpServer.Crm;
using D365.OnPrem.McpServer.Json;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Tools
{
    [McpServerToolType]
    public sealed class ConnectionTools : CrmToolBase
    {
        public ConnectionTools(CrmConnection conn, SdkJson json) : base(conn, json) { }

        [McpServerTool(Name = "connect", Idempotent = true, OpenWorld = true)]
        [Description("Connect (or reconnect) to an on-premises Dynamics 365 CRM organization with username/password. " +
                     "Any argument omitted falls back to the server's environment configuration (D365_* variables). " +
                     "Prefer configuring the password via D365_PASSWORD rather than passing it here.")]
        public string Connect(
            [Description("Organization URL, e.g. https://crm.contoso.local/OrgName or https://org.contoso.com (IFD).")] string url = null,
            [Description("User name: 'user', 'DOMAIN\\user' or 'user@domain'.")] string username = null,
            [Description("Password. Omit to use D365_PASSWORD.")] string password = null,
            [Description("Windows domain (AD auth).")] string domain = null,
            [Description("AD (Windows/NTLM/Kerberos, default), IFD (claims-based internet-facing) or Claims.")] string authType = null,
            [Description("Optional ADFS home realm URI (IFD/Claims).")] string homeRealmUri = null,
            [Description("Full XrmTooling connection string; overrides all other arguments.")] string connectionString = null)
        {
            return Run(() =>
            {
                var current = Conn.Settings;

                // Never send the configured password to a different server: switching to another
                // URL (or a full connection string) requires the caller to supply credentials explicitly.
                var targetsOtherServer = !string.IsNullOrWhiteSpace(connectionString) ||
                                         (url != null && !SameServer(url, current.Url));
                if (targetsOtherServer && password == null)
                    throw new System.ArgumentException(
                        "Connecting to a different organization URL requires an explicit password (or a connection string with credentials); " +
                        "the configured D365_PASSWORD is only sent to the configured D365_URL.");

                var settings = new CrmSettings
                {
                    ConnectionString = connectionString,
                    Url = url ?? current.Url,
                    Username = username ?? current.Username,
                    Password = password ?? current.Password,
                    Domain = domain ?? (username != null ? null : current.Domain),
                    AuthType = authType ?? current.AuthType,
                    HomeRealmUri = homeRealmUri ?? current.HomeRealmUri,
                    // The saved WSDL describes one server; never reuse it for a different URL.
                    MetadataFile = targetsOtherServer ? null : current.MetadataFile,
                    TimeoutMinutes = current.TimeoutMinutes,
                    ReadOnly = current.ReadOnly,
                    IgnoreSslErrors = current.IgnoreSslErrors,
                    ForceHttpsEndpoint = current.ForceHttpsEndpoint,
                    DefaultSolution = current.DefaultSolution,
                    LanguageCode = current.LanguageCode,
                    OutputDirectory = current.OutputDirectory
                };
                Conn.Connect(settings);
                return Info();
            });
        }

        private static bool SameServer(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            if (!System.Uri.TryCreate(a.Trim(), System.UriKind.Absolute, out var ua) ||
                !System.Uri.TryCreate(b.Trim(), System.UriKind.Absolute, out var ub)) return false;
            return string.Equals(ua.Scheme, ub.Scheme, System.StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(ua.Host, ub.Host, System.StringComparison.OrdinalIgnoreCase) &&
                   ua.Port == ub.Port;
        }

        [McpServerTool(Name = "connection_info", ReadOnly = true, Idempotent = true)]
        [Description("Show the connected organization, CRM version, current user (WhoAmI), base language and server mode (read-only, default solution).")]
        public string ConnectionInfo() => Run(Info);

        private JObject Info()
        {
            var client = Conn.Client;
            var who = Conn.Execute<WhoAmIResponse>(new WhoAmIRequest());
            string userName = null;
            try { userName = Conn.Retrieve("systemuser", who.UserId, new ColumnSet("fullname", "domainname")).GetAttributeValue<string>("domainname"); }
            catch { /* ignore */ }
            var orgName = client.ConnectedOrgFriendlyName;
            if (string.IsNullOrEmpty(orgName))
            {
                // Connections built through the https-endpoint fallback don't carry discovery details.
                try { orgName = Conn.Retrieve("organization", who.OrganizationId, new ColumnSet("name")).GetAttributeValue<string>("name"); }
                catch { /* ignore */ }
            }
            return new JObject
            {
                ["Profile"] = Conn.Settings.ProfileName ?? "(Claude config / D365_* variables)",
                ["Production"] = Conn.Settings.Production,
                ["BackupMode"] = Conn.Settings.BackupMode,
                ["Organization"] = orgName,
                ["OrganizationUniqueName"] = client.ConnectedOrgUniqueName,
                ["OrganizationId"] = who.OrganizationId,
                ["Version"] = client.ConnectedOrgVersion?.ToString(),
                ["Url"] = client.CrmConnectOrgUriActual?.ToString(),
                ["UserId"] = who.UserId,
                ["User"] = userName,
                ["BusinessUnitId"] = who.BusinessUnitId,
                ["BaseLanguageCode"] = Conn.LanguageCode,
                ["ReadOnlyMode"] = Conn.ReadOnly,
                ["DefaultSolution"] = Conn.Settings.DefaultSolution,
                ["OutputDirectory"] = Conn.OutputDirectory
            };
        }
    }
}
