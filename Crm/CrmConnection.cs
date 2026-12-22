using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.IO;
using System.Net;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Tooling.Connector;

namespace D365.OnPrem.McpServer.Crm
{
    /// <summary>
    /// Owns the CrmServiceClient (on-prem AD / IFD / Claims username+password auth) and common helpers.
    /// </summary>
    public sealed class CrmConnection : IDisposable
    {
        private readonly object _sync = new object();
        private readonly ConcurrentDictionary<string, EntityMetadata> _entityCache =
            new ConcurrentDictionary<string, EntityMetadata>(StringComparer.OrdinalIgnoreCase);

        private CrmSettings _settings;
        private CrmServiceClient _client;
        private int? _orgLanguageCode;

        public CrmConnection(CrmSettings settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        public CrmSettings Settings => _settings;

        public bool IsConnected => _client != null && _client.IsReady;

        public CrmServiceClient Client
        {
            get
            {
                lock (_sync)
                {
                    if (_client != null && _client.IsReady) return _client;
                    if (!_settings.HasConnectionInfo)
                    {
                        throw new InvalidOperationException(
                            "Not connected to Dynamics 365. Set D365_URL / D365_USERNAME / D365_PASSWORD (and optionally D365_DOMAIN, D365_AUTH_TYPE) " +
                            "or D365_CONNECTION_STRING in the MCP server environment, or call the 'connect' tool.");
                    }
                    _client = CreateClient(_settings);
                    return _client;
                }
            }
        }

        /// <summary>Replaces the current connection with one built from the supplied settings.</summary>
        public CrmServiceClient Connect(CrmSettings settings)
        {
            lock (_sync)
            {
                var client = CreateClient(settings);
                var old = _client;
                _client = client;
                _settings = settings;
                _orgLanguageCode = null;
                _entityCache.Clear();
                try { old?.Dispose(); } catch { /* ignore */ }
                return client;
            }
        }

        public bool ReadOnly => _settings.ReadOnly;

        public void EnsureWritable(string operation)
        {
            if (_settings.ReadOnly)
                throw new InvalidOperationException($"'{operation}' is blocked because the server runs in read-only mode (D365_READ_ONLY=true).");
        }

        public string ResolveSolution(string solutionUniqueName) =>
            string.IsNullOrWhiteSpace(solutionUniqueName) ? _settings.DefaultSolution : solutionUniqueName.Trim();

        public int LanguageCode
        {
            get
            {
                if (_settings.LanguageCode.HasValue) return _settings.LanguageCode.Value;
                if (_orgLanguageCode.HasValue) return _orgLanguageCode.Value;
                try
                {
                    var q = new QueryExpression("organization") { ColumnSet = new ColumnSet("languagecode"), TopCount = 1 };
                    var org = RetrieveMultiple(q).Entities;
                    _orgLanguageCode = org.Count > 0 ? org[0].GetAttributeValue<int>("languagecode") : 1033;
                }
                catch
                {
                    _orgLanguageCode = 1033;
                }
                return _orgLanguageCode.Value;
            }
        }

        public string OutputDirectory
        {
            get
            {
                var dir = _settings.OutputDirectory ?? Path.Combine(Path.GetTempPath(), "D365.OnPrem.McpServer");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public OrganizationResponse Execute(OrganizationRequest request)
        {
            var client = Client;
            OrganizationResponse response;
            try
            {
                response = client.Execute(request);
            }
            catch (Exception ex)
            {
                throw Wrap(ex);
            }

            if (response == null)
            {
                if (client.LastCrmException != null) throw Wrap(client.LastCrmException);
                throw new InvalidOperationException(Scrub(client.LastCrmError) ?? $"'{request.RequestName}' returned no response.");
            }
            return response;
        }

        public T Execute<T>(OrganizationRequest request) where T : OrganizationResponse => (T)Execute(request);

        public EntityCollection RetrieveMultiple(QueryBase query) =>
            Execute<RetrieveMultipleResponse>(new RetrieveMultipleRequest { Query = query }).EntityCollection;

        public Entity Retrieve(string entityName, Guid id, ColumnSet columns) =>
            Execute<RetrieveResponse>(new RetrieveRequest { Target = new EntityReference(entityName, id), ColumnSet = columns }).Entity;

        public Guid Create(Entity entity, string solutionUniqueName = null)
        {
            var req = new CreateRequest { Target = entity };
            if (!string.IsNullOrEmpty(solutionUniqueName)) req["SolutionUniqueName"] = solutionUniqueName;
            return Execute<CreateResponse>(req).id;
        }

        public void Update(Entity entity, string solutionUniqueName = null)
        {
            var req = new UpdateRequest { Target = entity };
            if (!string.IsNullOrEmpty(solutionUniqueName)) req["SolutionUniqueName"] = solutionUniqueName;
            Execute(req);
        }

        public void Delete(string entityName, Guid id) =>
            Execute(new DeleteRequest { Target = new EntityReference(entityName, id) });

        /// <summary>Entity metadata including attributes (cached until a metadata change is made through this server).</summary>
        public EntityMetadata GetEntityMetadata(string logicalName)
        {
            if (string.IsNullOrWhiteSpace(logicalName)) throw new ArgumentException("Entity logical name is required.");
            return _entityCache.GetOrAdd(logicalName.Trim().ToLowerInvariant(), name =>
                Execute<RetrieveEntityResponse>(new RetrieveEntityRequest
                {
                    LogicalName = name,
                    EntityFilters = EntityFilters.Entity | EntityFilters.Attributes,
                    RetrieveAsIfPublished = true
                }).EntityMetadata);
        }

        public EntityMetadata TryGetEntityMetadata(string logicalName)
        {
            try { return GetEntityMetadata(logicalName); }
            catch { return null; }
        }

        public void InvalidateMetadata(string logicalName = null)
        {
            if (logicalName == null) _entityCache.Clear();
            else _entityCache.TryRemove(logicalName, out _);
        }

        public Exception Wrap(Exception ex)
        {
            if (ex is FaultException<OrganizationServiceFault> fault)
            {
                var d = fault.Detail;
                var msg = d?.Message ?? fault.Message;
                var inner = d?.InnerFault;
                while (inner != null)
                {
                    if (!string.IsNullOrEmpty(inner.Message) && inner.Message != msg) msg += " | " + inner.Message;
                    inner = inner.InnerFault;
                }
                var code = d != null ? $" (ErrorCode 0x{d.ErrorCode:X8})" : string.Empty;
                return new InvalidOperationException(Scrub(msg) + code, ex);
            }
            if (ex is InvalidOperationException || ex is ArgumentException) return ex;
            return new InvalidOperationException(Scrub(ex.Message), ex);
        }

        public string Scrub(string message)
        {
            if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(_settings.Password)) return message;
            return message.Replace(_settings.Password, "********");
        }

        private static CrmServiceClient CreateClient(CrmSettings settings)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            if (settings.IgnoreSslErrors)
                ServicePointManager.ServerCertificateValidationCallback = (s, c, ch, e) => true;

            CrmServiceClient.MaxConnectionTimeout = TimeSpan.FromMinutes(settings.TimeoutMinutes);

            var client = new CrmServiceClient(BuildConnectionString(settings));
            if (!client.IsReady)
            {
                // XrmTooling wraps the real cause ("Unable to Login to Dynamics CRM"); surface the whole chain.
                var parts = new System.Collections.Generic.List<string>();
                for (var e = client.LastCrmException; e != null; e = e.InnerException)
                    if (!string.IsNullOrWhiteSpace(e.Message) && !parts.Contains(e.Message.Trim())) parts.Add(e.Message.Trim());
                if (!string.IsNullOrWhiteSpace(client.LastCrmError) && !parts.Contains(client.LastCrmError.Trim())) parts.Add(client.LastCrmError.Trim());
                var error = parts.Count > 0 ? string.Join(" | ", parts) : "Unknown error.";
                if (!string.IsNullOrEmpty(settings.Password)) error = error.Replace(settings.Password, "********");
                try { client.Dispose(); } catch { /* ignore */ }
                throw new InvalidOperationException("Failed to connect to Dynamics 365: " + error);
            }
            return client;
        }

        public static string BuildConnectionString(CrmSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.ConnectionString))
            {
                var cs = s.ConnectionString;
                if (cs.IndexOf("RequireNewInstance", StringComparison.OrdinalIgnoreCase) < 0) cs = cs.TrimEnd(';') + ";RequireNewInstance=true";
                return cs;
            }

            var username = s.Username;
            var domain = s.Domain;
            // Accept DOMAIN\user for AD auth.
            if (!string.IsNullOrEmpty(username) && username.Contains("\\") && string.IsNullOrEmpty(domain))
            {
                var parts = username.Split(new[] { '\\' }, 2);
                domain = parts[0];
                username = parts[1];
            }

            var b = new DbConnectionStringBuilder
            {
                ["AuthType"] = string.IsNullOrWhiteSpace(s.AuthType) ? "AD" : s.AuthType,
                ["Url"] = s.Url,
                ["RequireNewInstance"] = "true"
            };
            if (!string.IsNullOrEmpty(domain)) b["Domain"] = domain;
            if (!string.IsNullOrEmpty(username)) b["Username"] = username;
            if (!string.IsNullOrEmpty(s.Password)) b["Password"] = s.Password;
            if (!string.IsNullOrEmpty(s.HomeRealmUri)) b["HomeRealmUri"] = s.HomeRealmUri;
            return b.ConnectionString;
        }

        public void Dispose()
        {
            try { _client?.Dispose(); } catch { /* ignore */ }
        }
    }
}
