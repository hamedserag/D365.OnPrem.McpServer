using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace D365.OnPrem.McpServer.Crm
{
    public sealed class WebApiResponse
    {
        public int Status { get; set; }
        public string Reason { get; set; }
        public string ContentType { get; set; }
        public string Text { get; set; }
        /// <summary>The OData-EntityId header: the address of a created or changed record.</summary>
        public string EntityId { get; set; }
        public bool Ok => Status >= 200 && Status < 300;
    }

    /// <summary>
    /// Calls the organization's Web API (/api/data/vX.Y) with the profile's credentials.
    /// AD: Windows authentication. IFD/Claims: the same ADFS web sign-in a browser does, keeping the session cookies in memory.
    /// Only the organization's own Web API can be addressed. The password is only posted over https to the sign-in
    /// server the organization redirects to, and the token only to the organization, the realm it asked for, or a host in the organization's own domain.
    /// </summary>
    public sealed class WebApiClient : IDisposable
    {
        private const int MaxResponseBytes = 64 * 1024 * 1024;
        private static readonly TimeSpan RejectedPause = TimeSpan.FromMinutes(5);

        private readonly object _sync = new object();
        private readonly HttpClient _http;
        private readonly bool _claims;
        private readonly Uri _organization;
        private bool _signedIn;
        /// <summary>The steps of the last sign-in, for error messages: addresses without query strings and cookie names, never values.</summary>
        private readonly List<string> _trace = new List<string>();
        private string _rejected;
        private DateTime _rejectedUntil;

        public WebApiClient(CrmSettings settings)
        {
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            if (!Uri.TryCreate(settings.Url?.Trim(), UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
                throw new InvalidOperationException("The Web API needs a profile with an organization URL (a raw connection string is not enough).");
            _organization = new Uri(url.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
            _claims = !string.Equals(string.IsNullOrWhiteSpace(settings.AuthType) ? "AD" : settings.AuthType.Trim(), "AD", StringComparison.OrdinalIgnoreCase);

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            // Redirects are followed by hand so credentials and tokens never go to an unexpected host.
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = true,
                CookieContainer = new CookieContainer(),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            if (settings.IgnoreSslErrors) handler.ServerCertificateCustomValidationCallback = (m, c, ch, e) => true;
            if (!_claims)
            {
                var credential = string.IsNullOrEmpty(settings.Username) ? CredentialCache.DefaultNetworkCredentials : WindowsCredential(settings);
                var origin = new Uri(_organization.GetLeftPart(UriPartial.Authority));
                handler.Credentials = new CredentialCache { { origin, "Negotiate", credential }, { origin, "NTLM", credential } };
            }
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(settings.TimeoutMinutes > 0 ? settings.TimeoutMinutes : 20),
                MaxResponseContentBufferSize = MaxResponseBytes
            };
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; D365.OnPrem.McpServer)");
        }

        public CrmSettings Settings { get; }

        // ---------- Addresses ----------

        /// <summary>
        /// Turns "accounts?$top=5", "/api/data/v9.1/accounts" or a full @odata.nextLink into an address inside this
        /// organization's Web API. Anything else is refused.
        /// </summary>
        public Uri Resolve(string path, string apiVersion = "9.1")
        {
            var text = path?.Trim();
            if (string.IsNullOrEmpty(text)) throw new ArgumentException("'path' is required, e.g. \"accounts?$select=name&$top=5\".");
            if (text.IndexOf('\\') >= 0 || text.IndexOf('#') >= 0 || text.Any(char.IsControl))
                throw new ArgumentException("'path' must not contain '\\', '#' or control characters. Write # as %23 inside values.");
            var version = (apiVersion ?? "9.1").Trim().TrimStart('v', 'V');
            if (!Regex.IsMatch(version, @"^\d+\.\d+$")) throw new ArgumentException("'apiVersion' must look like 9.1.");

            if (Regex.IsMatch(text, @"^https?://", RegexOptions.IgnoreCase))
            {
                if (!Uri.TryCreate(text, UriKind.Absolute, out var full) || !string.Equals(full.Host, _organization.Host, StringComparison.OrdinalIgnoreCase) || full.UserInfo.Length > 0)
                    throw new ArgumentException("Only this profile's organization can be called; pass a path relative to its Web API.");
                // Behind an SSL proxy nextLink may say http; always use the profile's own scheme and port.
                text = full.PathAndQuery;
                var prefix = _organization.AbsolutePath;
                if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The address is outside this profile's organization.");
                text = text.Substring(prefix.Length);
            }
            text = text.TrimStart('/');
            var given = Regex.Match(text, @"^api/data/v(\d+\.\d+)(/|$)", RegexOptions.IgnoreCase);
            if (given.Success)
            {
                version = given.Groups[1].Value;
                text = text.Substring(given.Length);
            }

            var root = new Uri(_organization, "api/data/v" + version + "/");
            var uri = new Uri(root.AbsoluteUri + text);
            // Uri has collapsed any "../" by now, so this catches paths that climb out of the Web API.
            if (!uri.AbsoluteUri.StartsWith(root.AbsoluteUri, StringComparison.Ordinal) || Regex.IsMatch(uri.AbsolutePath, @"%2e|%2f|%5c", RegexOptions.IgnoreCase) || uri.AbsolutePath.Contains("//"))
                throw new ArgumentException("'path' must stay inside the organization's Web API.");
            return uri;
        }

        /// <summary>The part after /api/data/vX.Y/, unescaped and without the query string.</summary>
        public static string Resource(Uri address)
        {
            var path = Uri.UnescapeDataString(address.AbsolutePath);
            var m = Regex.Match(path, @"/api/data/v\d+\.\d+/(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value : string.Empty;
        }

        // ---------- Requests ----------

        public WebApiResponse Send(string method, Uri address, string body = null, IDictionary<string, string> headers = null)
        {
            lock (_sync)
            {
                if (_claims && !_signedIn) SignIn();
                var response = SendOnce(method, address, body, headers, out var needsSignIn);
                if (!needsSignIn) return response;
                if (!_claims)
                    throw new InvalidOperationException(response.Status == 401
                        ? "The Web API refused the profile's Windows credentials (401)."
                        : "The organization redirected to a sign-in page. Set the profile's authentication type to IFD or Claims.");
                // The session expired. CRM refused the call before running it, so sending it once more is safe.
                _signedIn = false;
                SignIn();
                response = SendOnce(method, address, body, headers, out needsSignIn);
                if (needsSignIn) throw new InvalidOperationException($"Signed in through ADFS, but the Web API still refused the session (HTTP {response.Status}).");
                return response;
            }
        }

        private WebApiResponse SendOnce(string method, Uri address, string body, IDictionary<string, string> headers, out bool needsSignIn)
        {
            using (var request = new HttpRequestMessage(new HttpMethod(method), address))
            {
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                request.Headers.TryAddWithoutValidation("OData-MaxVersion", "4.0");
                request.Headers.TryAddWithoutValidation("OData-Version", "4.0");
                foreach (var h in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(h.Key, h.Value);
                if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using (var response = Exchange(request))
                {
                    var status = (int)response.StatusCode;
                    needsSignIn = status == 401 || (status >= 300 && status < 400 && status != 304);
                    return new WebApiResponse
                    {
                        Status = status,
                        Reason = response.ReasonPhrase,
                        ContentType = response.Content?.Headers.ContentType?.MediaType,
                        Text = Read(response),
                        EntityId = response.Headers.TryGetValues("OData-EntityId", out var ids) ? ids.FirstOrDefault() : null
                    };
                }
            }
        }

        private HttpResponseMessage Exchange(HttpRequestMessage request)
        {
            var host = request.RequestUri.Host;
            try { return _http.SendAsync(request).GetAwaiter().GetResult(); }
            catch (OperationCanceledException ex) { throw new InvalidOperationException($"The request to {host} timed out.", ex); }
            catch (HttpRequestException ex)
            {
                Exception e = ex;
                while (e.InnerException != null) e = e.InnerException;
                throw new InvalidOperationException($"The request to {host} failed: {e.Message}", ex);
            }
        }

        private static string Read(HttpResponseMessage response) =>
            response.Content == null ? string.Empty : response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

        // ---------- ADFS web sign-in ----------

        private void SignIn()
        {
            if (_rejected != null && DateTime.UtcNow < _rejectedUntil)
                throw new InvalidOperationException(_rejected + " Not trying again for a few minutes, so the account is not locked out. Fix the profile's password in the manager page, then switch_profile.");
            _trace.Clear();
            try { SignInSteps(); }
            catch (InvalidOperationException ex) when (_trace.Count > 0)
            {
                throw new InvalidOperationException(ex.Message + " Sign-in steps: " + string.Join(" -> ", _trace), ex);
            }
        }

        private void SignInSteps()
        {
            if (string.IsNullOrEmpty(Settings.Username) || string.IsNullOrEmpty(Settings.Password))
                throw new InvalidOperationException("IFD/Claims sign-in needs a user name and password in the profile.");
            if (_organization.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("IFD/Claims sign-in needs an https organization URL.");

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _organization.Host };
            var tokenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _organization.Host };
            string stsHost = null;

            var page = Follow(HttpMethod.Get, new Uri(_organization, "main.aspx"), null, allowed, tokenHosts, ref stsHost);
            var passwordSent = false;
            var tokenSent = false;
            for (var step = 0; step < 6; step++)
            {
                // The token has been delivered and CRM answered with a page: signed in. CRM's own page can carry
                // hidden sign-in fields, and submitting those starts the sign-in again and loses the session.
                if (tokenSent && page.Status == 200
                    && string.Equals(page.Address.Host, _organization.Host, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(page.Address.Host, stsHost, StringComparison.OrdinalIgnoreCase))
                {
                    _signedIn = true;
                    _rejected = null;
                    return;
                }

                var forms = Forms(page.Html);
                var token = forms.FirstOrDefault(f => f.Fields.ContainsKey("wresult"));
                if (token != null)
                {
                    var target = new Uri(page.Address, token.Action);
                    RequireHttps(target);
                    // ADFS posts to the address registered for CRM, which on IFD is often auth.<domain> even when the
                    // redirect named only the organization. Accept that from the sign-in server, within CRM's own domain.
                    var fromSignInServer = stsHost != null && string.Equals(page.Address.Host, stsHost, StringComparison.OrdinalIgnoreCase);
                    if (!tokenHosts.Contains(target.Host) && !(fromSignInServer && SameParentDomain(target.Host, _organization.Host)))
                        throw new InvalidOperationException($"Sign-in stopped: the token would have gone to {target.Host}, which is outside the organization's domain.");
                    allowed.Add(target.Host);
                    tokenSent = true;
                    page = Follow(HttpMethod.Post, target, token.Fields, allowed, tokenHosts, ref stsHost);
                    continue;
                }

                var login = forms.FirstOrDefault(f => f.PasswordField != null);
                if (login != null)
                {
                    if (passwordSent)
                    {
                        // Pause either way, so a failing sign-in is never repeated in a loop against the account.
                        _rejectedUntil = DateTime.UtcNow + RejectedPause;
                        if (tokenSent)
                        {
                            _rejected = "ADFS accepted the password and issued a token, but then showed the login form again: the session was not kept.";
                            throw new InvalidOperationException(_rejected);
                        }
                        var reason = ErrorText(page.Html);
                        _rejected = reason.Length > 0
                            ? "ADFS did not accept the profile's user name or password" + reason + "."
                            : "ADFS showed the login form again after the password was sent, without giving a reason.";
                        throw new InvalidOperationException(_rejected);
                    }
                    var target = new Uri(page.Address, login.Action);
                    RequireHttps(target);
                    if (stsHost == null || !string.Equals(page.Address.Host, stsHost, StringComparison.OrdinalIgnoreCase) || !string.Equals(target.Host, stsHost, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Sign-in stopped: the login form on {page.Address.Host} is not on the sign-in server the organization uses.");
                    var userField = login.Fields.Keys.FirstOrDefault(k => k.EndsWith("UserName", StringComparison.OrdinalIgnoreCase))
                                    ?? throw new InvalidOperationException("The ADFS login page has no user name field; its layout is not supported.");
                    login.Fields[userField] = FederatedUserName(Settings);
                    login.Fields[login.PasswordField] = Settings.Password;
                    if (!login.Fields.TryGetValue("AuthMethod", out var authMethod) || string.IsNullOrEmpty(authMethod)) login.Fields["AuthMethod"] = "FormsAuthentication";
                    passwordSent = true;
                    page = Follow(HttpMethod.Post, target, login.Fields, allowed, tokenHosts, ref stsHost);
                    continue;
                }

                var onOrganization = string.Equals(page.Address.Host, _organization.Host, StringComparison.OrdinalIgnoreCase);
                if (onOrganization && stsHost != null)
                {
                    // Any page or error of the organization itself will do; the Web API call that follows shows whether the session works.
                    _signedIn = true;
                    _rejected = null;
                    return;
                }
                throw new InvalidOperationException(passwordSent
                    ? $"ADFS accepted the form but asks for something else (HTTP {page.Status} on {page.Address.Host}), such as multi-factor authentication or a password change. That cannot be done here; use an account without it, or OAuth."
                    : page.Status == 401
                        ? $"{page.Address.Host} asks for Windows sign-in instead of showing the ADFS login form."
                        : $"No ADFS login form was found (HTTP {page.Status} on {page.Address.Host}).");
            }
            throw new InvalidOperationException("The ADFS sign-in did not finish.");
        }

        private sealed class Page
        {
            public Uri Address;
            public int Status;
            public string Html;
        }

        private sealed class Form
        {
            public string Action;
            public Dictionary<string, string> Fields;
            public string PasswordField;
        }

        private Page Follow(HttpMethod method, Uri address, IDictionary<string, string> fields, HashSet<string> allowed, HashSet<string> tokenHosts, ref string stsHost)
        {
            for (var hop = 0; hop < 12; hop++)
            {
                RequireHttps(address);
                using (var request = new HttpRequestMessage(method, address))
                {
                    request.Headers.TryAddWithoutValidation("Accept", "text/html");
                    // Encoded by hand: FormUrlEncodedContent fails on .NET Framework when a value (the token) is over 64 KB.
                    if (fields != null)
                        request.Content = new StringContent(string.Join("&", fields.Select(f => WebUtility.UrlEncode(f.Key) + "=" + WebUtility.UrlEncode(f.Value))), Encoding.UTF8, "application/x-www-form-urlencoded");
                    using (var response = Exchange(request))
                    {
                        var status = (int)response.StatusCode;
                        var location = response.Headers.Location;
                        Trace(method, address, status, location, response);
                        if (status < 300 || status >= 400 || location == null)
                            return new Page { Address = address, Status = status, Html = Read(response) };

                        var next = location.IsAbsoluteUri ? location : new Uri(address, location);
                        if (!allowed.Contains(next.Host))
                        {
                            // One new host may join: the sign-in server, named by a sign-in redirect from the organization.
                            var query = Query(next);
                            if (stsHost != null || !string.Equals(address.Host, _organization.Host, StringComparison.OrdinalIgnoreCase)
                                || !query.TryGetValue("wa", out var wa) || wa != "wsignin1.0")
                                throw new InvalidOperationException($"Sign-in stopped: unexpected redirect from {address.Host} to {next.Host}.");
                            RequireHttps(next);
                            stsHost = next.Host;
                            allowed.Add(next.Host);
                            // IFD sends the token to its own realm host (often auth.<domain>), which then returns to the organization.
                            foreach (var key in new[] { "wtrealm", "wreply" })
                                if (query.TryGetValue(key, out var realm) && Uri.TryCreate(realm, UriKind.Absolute, out var r) && r.Scheme == Uri.UriSchemeHttps) tokenHosts.Add(r.Host);
                        }
                        else if (stsHost == null && Query(next).TryGetValue("wa", out var same) && same == "wsignin1.0")
                        {
                            stsHost = next.Host; // ADFS on the same host name as CRM
                        }
                        address = next;
                        method = HttpMethod.Get;
                        fields = null;
                    }
                }
            }
            throw new InvalidOperationException("The sign-in redirected too many times.");
        }

        /// <summary>auth.contoso.com and org.contoso.com share "contoso.com"; a bare top-level name is never shared.</summary>
        private static bool SameParentDomain(string host, string organizationHost)
        {
            var dot = organizationHost.IndexOf('.');
            var parent = dot < 0 ? string.Empty : organizationHost.Substring(dot);
            return parent.IndexOf('.', 1) > 0 && host.EndsWith(parent, StringComparison.OrdinalIgnoreCase);
        }

        private void Trace(HttpMethod method, Uri address, int status, Uri location, HttpResponseMessage response)
        {
            var step = $"{method} {address.Host}{address.AbsolutePath} {status}";
            if (location != null)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(address, location);
                step += $" to {next.Host}{next.AbsolutePath}";
            }
            if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
                step += " [cookies " + string.Join(", ", cookies.Select(c =>
                {
                    var scope = Regex.Match(c, @";\s*domain=([^;]+)", RegexOptions.IgnoreCase);
                    return c.Split('=')[0].Trim() + (scope.Success ? "@" + scope.Groups[1].Value.Trim() : string.Empty);
                })) + "]";
            _trace.Add(step);
        }

        private static void RequireHttps(Uri address)
        {
            if (address.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException($"Sign-in stopped: {address.Host} was addressed without https.");
        }

        private static Dictionary<string, string> Query(Uri address)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in address.Query.TrimStart('?').Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var i = pair.IndexOf('=');
                result[WebUtility.UrlDecode(i < 0 ? pair : pair.Substring(0, i))] = i < 0 ? string.Empty : WebUtility.UrlDecode(pair.Substring(i + 1));
            }
            return result;
        }

        private static List<Form> Forms(string html)
        {
            var forms = new List<Form>();
            foreach (Match f in Regex.Matches(html ?? string.Empty, @"<form\b([^>]*)>(.*?)</form>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                var form = new Form { Action = Attribute(f.Groups[1].Value, "action") ?? string.Empty, Fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
                foreach (Match i in Regex.Matches(f.Groups[2].Value, @"<input\b((?:""[^""]*""|'[^']*'|[^>""'])*)>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
                {
                    var name = Attribute(i.Groups[1].Value, "name");
                    var type = (Attribute(i.Groups[1].Value, "type") ?? "text").ToLowerInvariant();
                    if (string.IsNullOrEmpty(name) || type == "checkbox" || type == "radio" || type == "submit" || type == "button") continue;
                    form.Fields[name] = Attribute(i.Groups[1].Value, "value") ?? string.Empty;
                    if (type == "password" && form.PasswordField == null) form.PasswordField = name;
                }
                forms.Add(form);
            }
            return forms;
        }

        private static string Attribute(string tag, string name)
        {
            var m = Regex.Match(tag, @"(?:^|\s)" + name + @"\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return WebUtility.HtmlDecode(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
        }

        private static string ErrorText(string html)
        {
            var m = Regex.Match(html ?? string.Empty, @"id=[""']errorText[""'][^>]*>(.*?)<", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var text = m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : string.Empty;
            return text.Length == 0 ? string.Empty : " (" + text.TrimEnd('.') + ")";
        }

        private static string FederatedUserName(CrmSettings s)
        {
            var user = s.Username.Trim();
            return user.Contains("\\") || user.Contains("@") || string.IsNullOrWhiteSpace(s.Domain) ? user : s.Domain.Trim() + "\\" + user;
        }

        private static NetworkCredential WindowsCredential(CrmSettings s)
        {
            var user = s.Username.Trim();
            var domain = s.Domain;
            var slash = user.IndexOf('\\');
            if (slash > 0)
            {
                if (string.IsNullOrWhiteSpace(domain)) domain = user.Substring(0, slash);
                user = user.Substring(slash + 1);
            }
            return new NetworkCredential(user, s.Password, domain ?? string.Empty);
        }

        public void Dispose() => _http.Dispose();
    }
}
