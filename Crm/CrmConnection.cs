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
using D365.OnPrem.McpServer.Backup;
using D365.OnPrem.McpServer.Config;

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
        private WebApiClient _webApi;

        public CrmConnection(CrmSettings settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        public CrmSettings Settings => _settings;

        /// <summary>Set at startup; null in tests or when running without a settings folder.</summary>
        public BackupStore Backups { get; set; }
        public ActivityLog Activity { get; set; }

        /// <summary>Switch to other settings (another profile). Connects lazily on the next call.</summary>
        public void Reset(CrmSettings settings)
        {
            lock (_sync)
            {
                var old = _client;
                _client = null;
                _settings = settings ?? throw new ArgumentNullException(nameof(settings));
                _orgLanguageCode = null;
                _entityCache.Clear();
                try { old?.Dispose(); } catch { /* ignore */ }
            }
        }

        /// <summary>Open a separate, short-lived connection (for "Test connection" in the manager page).</summary>
        public static CrmServiceClient Open(CrmSettings settings) => CreateClient(settings);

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

        /// <summary>Web API access for the current settings; signs in on the first call, separately from the SOAP client.</summary>
        public WebApiClient WebApi
        {
            get
            {
                lock (_sync)
                {
                    if (_webApi != null && ReferenceEquals(_webApi.Settings, _settings)) return _webApi;
                    // The previous client is not disposed here: another call may still be using it.
                    return _webApi = new WebApiClient(_settings);
                }
            }
        }

        /// <summary>Set for connections that may write: access is then read from the saved profile on each write, so turning writes
        /// off in the manager page also stops other running servers.</summary>
        public SettingsStore Store { get; set; }

        public bool ReadOnly
        {
            get
            {
                var saved = Store == null || _settings.ProfileName == null ? null : Store.Current.Find(_settings.ProfileName);
                if (saved != null) return saved.EffectiveReadOnly || CrmSettings.ForcedReadOnly;
                // The profile was renamed or deleted since connecting: its access can no longer be confirmed.
                if (Store != null && _settings.ProfileName != null) return true;
                return _settings.ReadOnly;
            }
        }

        /// <summary>The connection of the running tool call when it was given a profile; null for the active one. Tool calls run on one thread.</summary>
        [ThreadStatic] private static CrmConnection _scoped;

        public static CrmConnection Scoped => _scoped;

        /// <summary>Runs <paramref name="call"/> with every tool helper on this thread using <paramref name="conn"/>.</summary>
        public static T With<T>(CrmConnection conn, Func<T> call)
        {
            var before = _scoped;
            _scoped = conn;
            try { return call(); }
            finally { _scoped = before; }
        }

        [ThreadStatic] private static string _written;

        /// <summary>The environment a tool call was allowed to change, for its result. Reading it clears it.</summary>
        public static string TakeWritten()
        {
            var w = _written;
            _written = null;
            return w;
        }

        public void EnsureWritable(string operation)
        {
            // The tag may have been changed in the manager page of another running server.
            var saved = _settings.ProfileName == null ? null : Store?.Current.Find(_settings.ProfileName);
            if (saved != null) _settings.Environment = saved.Environment;
            if (ReadOnly)
                throw new InvalidOperationException($"'{operation}' is blocked: {_settings.Label} is read-only. " +
                    (CrmSettings.ForcedReadOnly ? "This server runs with D365_READ_ONLY=true."
                    : _settings.ProfileName != null ? "Only the user can allow changes, in the manager page (open_manager): Edit profile, Access, Read and write."
                    : "Set D365_READ_ONLY=false in the MCP client configuration to allow changes."));
            _written = _settings.Label;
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
            var write = WriteClassifier.Describe(request);
            string backupId = null;
            if (write != null)
            {
                // Second line of defence: tools check this too, but nothing that changes CRM may pass in read-only mode.
                EnsureWritable(write.Operation);
                _ = Client; // connect before snapshotting
                backupId = Backups?.BeforeWrite(write, this);
            }

            var client = Client;
            OrganizationResponse response;
            try
            {
                response = client.Execute(request);
            }
            catch (Exception ex)
            {
                var wrapped = Wrap(ex);
                if (write != null) Activity?.Write(_settings.ProfileName, write.Operation, write.Target, false, wrapped.Message, backupId);
                throw wrapped;
            }
            if (write != null) Activity?.Write(_settings.ProfileName, write.Operation, write.Target, response != null, response == null ? Scrub(client.LastCrmError) : null, backupId);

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

            // A saved service description replaces the metadata download (for proxies/WAFs that block ?wsdl).
            if (!string.IsNullOrWhiteSpace(settings.MetadataFile) && string.IsNullOrWhiteSpace(settings.ConnectionString))
                return CreateClientFromSavedMetadata(settings);

            var httpsFallbackPossible = CanUseHttpsEndpointFallback(settings);
            if (settings.ForceHttpsEndpoint && httpsFallbackPossible)
                return CreateClientWithHttpsEndpoint(settings, null);

            var client = new CrmServiceClient(BuildConnectionString(settings));
            if (client.IsReady) return client;

            var error = Scrub(settings, DescribeFailure(client));
            try { client.Dispose(); } catch { /* ignore */ }

            // Common on-prem layout: the CRM deployment is configured for http but sits behind an SSL proxy,
            // so its WSDL advertises http endpoints and XrmTooling finds no endpoint for the https URL.
            if (httpsFallbackPossible)
                return CreateClientWithHttpsEndpoint(settings, error);

            throw new InvalidOperationException("Failed to connect to Dynamics 365: " + error);
        }

        private static bool CanUseHttpsEndpointFallback(CrmSettings s) =>
            string.IsNullOrWhiteSpace(s.ConnectionString) &&
            string.Equals(string.IsNullOrWhiteSpace(s.AuthType) ? "AD" : s.AuthType.Trim(), "AD", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(s.Url?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

        /// <summary>
        /// Reads the service metadata from the deployment's http address, then talks to the https address the
        /// proxy exposes (same host and path), keeping the binding's Windows (SSPI) message security.
        /// </summary>
        private static CrmServiceClient CreateClientWithHttpsEndpoint(CrmSettings settings, string firstError)
        {
            try
            {
                var orgUrl = new Uri(settings.Url.Trim().TrimEnd('/') + "/XRMServices/2011/Organization.svc");
                var metadataUrl = new UriBuilder(orgUrl) { Scheme = Uri.UriSchemeHttp, Port = -1 }.Uri;

                var management = Microsoft.Xrm.Sdk.Client.ServiceConfigurationFactory
                    .CreateManagement<IOrganizationService>(metadataUrl);
                var endpoint = management.CurrentServiceEndpoint
                    ?? throw new InvalidOperationException("The service metadata has no endpoint for Windows authentication.");

                endpoint.Address = new System.ServiceModel.EndpointAddress(orgUrl, endpoint.Address.Identity, endpoint.Address.Headers);
                endpoint.Binding = ToHttps(endpoint.Binding);

                var credentials = new System.ServiceModel.Description.ClientCredentials();
                credentials.Windows.ClientCredential = string.IsNullOrEmpty(settings.Username)
                    ? CredentialCache.DefaultNetworkCredentials
                    : new NetworkCredential(SplitUser(settings, out var domain), settings.Password, domain);

                var proxy = new Microsoft.Xrm.Sdk.Client.OrganizationServiceProxy(management, credentials)
                {
                    Timeout = TimeSpan.FromMinutes(settings.TimeoutMinutes)
                };
                proxy.Execute(new Microsoft.Crm.Sdk.Messages.WhoAmIRequest()); // fail fast on bad credentials

#pragma warning disable CS0618 // the proxy constructor is the supported way to wrap a pre-built on-prem connection
                var client = new CrmServiceClient(proxy);
#pragma warning restore CS0618
                if (client.IsReady) return client;
                var err = DescribeFailure(client);
                try { client.Dispose(); } catch { /* ignore */ }
                throw new InvalidOperationException(err);
            }
            catch (Exception ex)
            {
                var parts = new System.Collections.Generic.List<string>();
                for (var e = ex; e != null; e = e.InnerException)
                    if (!string.IsNullOrWhiteSpace(e.Message) && !parts.Contains(e.Message.Trim())) parts.Add(e.Message.Trim());
                var fallbackError = Scrub(settings, string.Join(" | ", parts));
                throw new InvalidOperationException(
                    "Failed to connect to Dynamics 365. " +
                    (firstError != null ? "Standard login: " + firstError + " || " : string.Empty) +
                    "https-endpoint fallback: " + fallbackError, ex);
            }
        }

        /// <summary>
        /// Connects using a saved copy of the organization service WSDL (D365_METADATA_FILE) instead of downloading it.
        /// XrmTooling cannot start without the service metadata, and some deployments sit behind a proxy/WAF that
        /// blocks the ?wsdl URLs while allowing normal SOAP calls. The file is served to the SDK from a loopback HTTPS
        /// listener only while the service configuration is read; the endpoint is then pointed at the real
        /// organization URL, so the ADFS token request and every Organization.svc call go over the normal network path.
        /// </summary>
        private static CrmServiceClient CreateClientFromSavedMetadata(CrmSettings settings)
        {
            var path = Environment.ExpandEnvironmentVariables(settings.MetadataFile.Trim().Trim('"'));
            if (!File.Exists(path))
                throw new InvalidOperationException($"Failed to connect to Dynamics 365: the saved metadata file '{path}' (D365_METADATA_FILE) does not exist.");
            if (!Uri.TryCreate(settings.Url?.Trim(), UriKind.Absolute, out _))
                throw new InvalidOperationException("Failed to connect to Dynamics 365: D365_URL must be an absolute URL when D365_METADATA_FILE is used.");

            var orgUrl = new Uri(settings.Url.Trim().TrimEnd('/') + "/XRMServices/2011/Organization.svc");
            var served = 0;
            var previousValidation = ServicePointManager.ServerCertificateValidationCallback;
            try
            {
                using (var server = new SavedMetadataServer(File.ReadAllBytes(path)))
                {
                    var loopbackThumbprint = server.Thumbprint;
                    // Trust the throwaway loopback certificate by thumbprint; everything else validates as before.
                    ServicePointManager.ServerCertificateValidationCallback = (sender, cert, chain, errors) =>
                        errors == System.Net.Security.SslPolicyErrors.None
                        || (cert != null && string.Equals(cert.GetCertHashString(), loopbackThumbprint, StringComparison.OrdinalIgnoreCase))
                        || (previousValidation != null && previousValidation(sender, cert, chain, errors));

                    try
                    {
                        var management = Microsoft.Xrm.Sdk.Client.ServiceConfigurationFactory
                            .CreateManagement<IOrganizationService>(server.ServiceUrl);
                        served = server.RequestsServed;
                        var endpoint = management.CurrentServiceEndpoint
                            ?? throw new InvalidOperationException("The saved metadata has no usable Organization.svc endpoint.");

                        endpoint.Address = new System.ServiceModel.EndpointAddress(orgUrl, endpoint.Address.Identity, endpoint.Address.Headers);
                        if (orgUrl.Scheme == Uri.UriSchemeHttps) endpoint.Binding = ToHttps(endpoint.Binding);

                        var credentials = new System.ServiceModel.Description.ClientCredentials();
                        if (management.AuthenticationType == Microsoft.Xrm.Sdk.Client.AuthenticationProviderType.ActiveDirectory)
                        {
                            credentials.Windows.ClientCredential = string.IsNullOrEmpty(settings.Username)
                                ? CredentialCache.DefaultNetworkCredentials
                                : new NetworkCredential(SplitUser(settings, out var domain), settings.Password, domain);
                        }
                        else
                        {
                            if (string.IsNullOrEmpty(settings.Username) || string.IsNullOrEmpty(settings.Password))
                                throw new InvalidOperationException("Claims/IFD sign-in needs D365_USERNAME and D365_PASSWORD.");
                            credentials.UserName.UserName = FederatedUserName(settings);
                            credentials.UserName.Password = settings.Password;
                        }

                        Microsoft.Xrm.Sdk.Client.OrganizationServiceProxy proxy;
                        if (management.AuthenticationType != Microsoft.Xrm.Sdk.Client.AuthenticationProviderType.ActiveDirectory &&
                            !string.IsNullOrWhiteSpace(settings.HomeRealmUri))
                        {
                            // The SDK only takes a home realm through Authenticate (the proxy's HomeRealmUri is read-only).
                            var token = management.Authenticate(new Microsoft.Xrm.Sdk.Client.AuthenticationCredentials
                            {
                                ClientCredentials = credentials,
                                HomeRealm = new Uri(settings.HomeRealmUri.Trim())
                            });
                            proxy = new Microsoft.Xrm.Sdk.Client.OrganizationServiceProxy(management, token.SecurityTokenResponse);
                        }
                        else
                        {
                            // With client credentials the proxy signs in itself and renews the ADFS token when it expires.
                            proxy = new Microsoft.Xrm.Sdk.Client.OrganizationServiceProxy(management, credentials);
                        }
                        proxy.Timeout = TimeSpan.FromMinutes(settings.TimeoutMinutes);
                        proxy.Execute(new Microsoft.Crm.Sdk.Messages.WhoAmIRequest()); // fail fast on bad credentials

#pragma warning disable CS0618 // the proxy constructor is the supported way to wrap a pre-built on-prem connection
                        var client = new CrmServiceClient(proxy);
#pragma warning restore CS0618
                        if (client.IsReady) return client;
                        var err = DescribeFailure(client);
                        try { client.Dispose(); } catch { /* ignore */ }
                        throw new InvalidOperationException(err);
                    }
                    finally
                    {
                        if (served == 0) served = server.RequestsServed;
                    }
                }
            }
            catch (Exception ex)
            {
                var parts = new System.Collections.Generic.List<string>();
                for (var e = ex; e != null; e = e.InnerException)
                    if (!string.IsNullOrWhiteSpace(e.Message) && !parts.Contains(e.Message.Trim())) parts.Add(e.Message.Trim());
                throw new InvalidOperationException(
                    $"Failed to connect to Dynamics 365 using saved metadata '{Path.GetFileName(path)}' (served to the SDK {served} time(s)): " +
                    Scrub(settings, string.Join(" | ", parts)), ex);
            }
            finally
            {
                ServicePointManager.ServerCertificateValidationCallback = previousValidation;
            }
        }

        /// <summary>ADFS expects DOMAIN\user or a UPN; combine D365_DOMAIN and D365_USERNAME when given separately.</summary>
        private static string FederatedUserName(CrmSettings s)
        {
            var user = s.Username.Trim();
            if (user.Contains("\\") || user.Contains("@") || string.IsNullOrWhiteSpace(s.Domain)) return user;
            return s.Domain.Trim() + "\\" + user;
        }

        private static System.ServiceModel.Channels.Binding ToHttps(System.ServiceModel.Channels.Binding binding)
        {
            var custom = binding as System.ServiceModel.Channels.CustomBinding
                         ?? new System.ServiceModel.Channels.CustomBinding(binding);
            var elements = custom.Elements.Clone();
            for (var i = 0; i < elements.Count; i++)
            {
                if (elements[i] is System.ServiceModel.Channels.HttpsTransportBindingElement) return custom;
                if (elements[i] is System.ServiceModel.Channels.HttpTransportBindingElement http)
                {
                    elements[i] = new System.ServiceModel.Channels.HttpsTransportBindingElement
                    {
                        MaxReceivedMessageSize = http.MaxReceivedMessageSize,
                        MaxBufferSize = http.MaxBufferSize,
                        MaxBufferPoolSize = http.MaxBufferPoolSize,
                        TransferMode = http.TransferMode,
                        AuthenticationScheme = http.AuthenticationScheme,
                        UseDefaultWebProxy = http.UseDefaultWebProxy,
                        KeepAliveEnabled = http.KeepAliveEnabled
                    };
                }
            }
            return new System.ServiceModel.Channels.CustomBinding(elements)
            {
                Name = custom.Name,
                Namespace = custom.Namespace,
                OpenTimeout = custom.OpenTimeout,
                CloseTimeout = custom.CloseTimeout,
                SendTimeout = custom.SendTimeout,
                ReceiveTimeout = custom.ReceiveTimeout
            };
        }

        private static string SplitUser(CrmSettings s, out string domain)
        {
            var user = s.Username;
            domain = s.Domain;
            if (user.Contains("\\") && string.IsNullOrEmpty(domain))
            {
                var parts = user.Split(new[] { '\\' }, 2);
                domain = parts[0];
                user = parts[1];
            }
            return user;
        }

        private static string DescribeFailure(CrmServiceClient client)
        {
            // XrmTooling wraps the real cause ("Unable to Login to Dynamics CRM"); surface the whole chain.
            var parts = new System.Collections.Generic.List<string>();
            for (var e = client.LastCrmException; e != null; e = e.InnerException)
                if (!string.IsNullOrWhiteSpace(e.Message) && !parts.Contains(e.Message.Trim())) parts.Add(e.Message.Trim());
            if (!string.IsNullOrWhiteSpace(client.LastCrmError) && !parts.Contains(client.LastCrmError.Trim())) parts.Add(client.LastCrmError.Trim());
            return parts.Count > 0 ? string.Join(" | ", parts) : "Unknown error.";
        }

        private static string Scrub(CrmSettings settings, string message) =>
            string.IsNullOrEmpty(message) || string.IsNullOrEmpty(settings.Password) ? message : message.Replace(settings.Password, "********");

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
            try { _webApi?.Dispose(); } catch { /* ignore */ }
        }
    }
}
