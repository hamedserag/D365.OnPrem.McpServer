using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace D365.OnPrem.McpServer.Crm
{
    /// <summary>
    /// Serves a saved copy of the organization service WSDL on a loopback HTTPS port, for the moment the
    /// SDK reads the service configuration. Used when a proxy/WAF in front of CRM blocks the ?wsdl metadata
    /// URLs but lets normal SOAP calls through.
    ///
    /// The Organization.svc addresses inside the served copy are rewritten to this loopback URL, so the SDK
    /// sees the same thing it would see when fetching metadata from the server itself (same scheme, host and
    /// port as the metadata URL) and picks its endpoint normally. The caller then points that endpoint back at
    /// the real organization URL. Other addresses in the file (the ADFS/STS endpoints) are left as they are.
    /// </summary>
    internal sealed class SavedMetadataServer : IDisposable
    {
        private const string ServicePath = "/XRMServices/2011/Organization.svc";
        private static readonly Regex OrgServiceAddress = new Regex(
            @"https?://[^\s""'<>]+?/XRMServices/2011/Organization\.svc", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly byte[] _body;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private int _served;

        public SavedMetadataServer(byte[] wsdl)
        {
            if (wsdl == null || wsdl.Length == 0) throw new ArgumentException("The saved metadata file is empty.");
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _certificate = CreateCertificate();
            _body = RewriteServiceAddresses(wsdl, ServiceUrl);
            Task.Run(AcceptLoop);
        }

        public int Port { get; }

        /// <summary>The loopback URL to give the SDK as the organization service (metadata) address.</summary>
        public Uri ServiceUrl => new Uri("https://127.0.0.1:" + Port + ServicePath);

        /// <summary>Thumbprint of the throwaway certificate; only this certificate is trusted for the loopback hop.</summary>
        public string Thumbprint => _certificate.Thumbprint;

        /// <summary>How many metadata requests were answered (0 means the SDK never asked this server).</summary>
        public int RequestsServed => Volatile.Read(ref _served);

        internal static byte[] RewriteServiceAddresses(byte[] wsdl, Uri replacement)
        {
            var text = Encoding.UTF8.GetString(wsdl).TrimStart('\uFEFF');
            if (!OrgServiceAddress.IsMatch(text))
                throw new InvalidOperationException("The saved metadata file does not look like the Organization.svc WSDL (no Organization.svc address found). " +
                                                    "Save it from <org url>/XRMServices/2011/Organization.svc?singleWsdl.");
            return Encoding.UTF8.GetBytes(OrgServiceAddress.Replace(text, replacement.AbsoluteUri));
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch { break; } // listener stopped
                var accepted = client;
                _ = Task.Run(() => Serve(accepted));
            }
        }

        private void Serve(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 15000;
                    client.SendTimeout = 15000;
                    using (var ssl = new SslStream(client.GetStream(), false))
                    {
                        ssl.AuthenticateAsServer(_certificate, false, SslProtocols.Tls12, false);
                        ReadRequestHead(ssl);
                        var head = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Type: text/xml; charset=utf-8\r\nContent-Length: " + _body.Length +
                            "\r\nConnection: close\r\n\r\n");
                        ssl.Write(head, 0, head.Length);
                        ssl.Write(_body, 0, _body.Length);
                        ssl.Flush();
                        Interlocked.Increment(ref _served);
                    }
                }
            }
            catch
            {
                // A failed metadata request surfaces on the SDK side as a connection error; nothing to do here.
            }
        }

        /// <summary>Consumes the request line and headers (the answer is the same for every metadata request).</summary>
        private static void ReadRequestHead(Stream stream)
        {
            var one = new byte[1];
            var lastFour = 0;
            for (var total = 0; total < 65536; total++)
            {
                if (stream.Read(one, 0, 1) <= 0) return;
                lastFour = (lastFour << 8) | one[0];
                if (lastFour == 0x0D0A0D0A) return;
            }
        }

        private static X509Certificate2 CreateCertificate()
        {
            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (var temp = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1)))
                {
                    // SChannel (SslStream on Windows) cannot use an in-memory key, so round-trip it through a PFX
                    // into the current user's key store. The key is deleted again in Dispose.
                    return new X509Certificate2(temp.Export(X509ContentType.Pfx), (string)null,
                        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener.Stop(); } catch { /* ignore */ }
            try
            {
                using (var key = _certificate.GetRSAPrivateKey())
                {
                    if (key is RSACng cng) cng.Key.Delete();
                    else if (key is RSACryptoServiceProvider csp) { csp.PersistKeyInCsp = false; csp.Clear(); }
                }
            }
            catch { /* best effort */ }
            try { _certificate.Dispose(); } catch { /* ignore */ }
            _stop.Dispose();
        }
    }
}
