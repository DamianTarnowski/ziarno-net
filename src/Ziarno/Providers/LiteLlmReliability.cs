using System.Diagnostics.CodeAnalysis;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ziarno
{
    /// <summary>
    /// Connection and retry policy for the listed providers that lead to LiteLLM. Under it the end of a stream has to be confirmed, so
    /// streaming works only with a provider of type Anthropic, and with OpenAI when <c>Settings:LiteLlmResponsesRevision</c> is set. A streaming call
    /// of another provider, OpenAICompatible included, ends with <see cref="LlmErrorKind.InvalidRequest"/> before anything is sent, and without the
    /// fallback model.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public sealed class LiteLlmReliabilityOptions
    {
        /// <summary>Names of providers from the Ziarno catalog covered by the gateway policy.</summary>
        public List<string> Providers { get; set; } = [];

        /// <summary>PEM file with the certificate authority of the customer's gateway. An empty value keeps the system authorities.</summary>
        public string? ServerCaPemPath { get; set; }

        /// <summary>PEM client certificate for mutual TLS authentication.</summary>
        public string? ClientCertificatePemPath { get; set; }

        /// <summary>PEM key file of the client certificate, accessible only to the application process.</summary>
        public string? ClientKeyPemPath { get; set; }

        /// <summary>Allows HTTP on the loopback interface, for transport tests.</summary>
        public bool AllowLoopbackHttp { get; set; }
    }
}

namespace Ziarno.Providers
{
    internal sealed class LiteLlmReliabilityRegistry
    {
        private IReadOnlyDictionary<string, LiteLlmReliabilityPolicy> _policies =
            new Dictionary<string, LiteLlmReliabilityPolicy>(StringComparer.Ordinal);

        internal LiteLlmReliabilityPolicy? Find(string client) => Volatile.Read(ref _policies).GetValueOrDefault(client);
        internal void Update(IReadOnlyDictionary<string, LiteLlmReliabilityPolicy> policies) => Volatile.Write(ref _policies, policies);
    }

    internal sealed record LiteLlmReliabilityPolicy(Uri Gateway, string? ServerCa, string? ClientCertificate, string? ClientKey)
    {
        internal static Dictionary<string, LiteLlmReliabilityPolicy> Read(ZiarnoOptions options, List<string> errors)
        {
            var policies = new Dictionary<string, LiteLlmReliabilityPolicy>(StringComparer.Ordinal);
            if (options.Transport.LiteLlmReliability is not { } settings) return policies;

            if (settings.Providers is not { Count: > 0 } || settings.Providers.Any(string.IsNullOrWhiteSpace)
                || (settings.ClientCertificatePemPath is null) != (settings.ClientKeyPemPath is null)
                || new[] { settings.ServerCaPemPath, settings.ClientCertificatePemPath, settings.ClientKeyPemPath }
                    .Any(path => path is not null && string.IsNullOrWhiteSpace(path)))
            {
                errors.Add("Transport:LiteLlmReliability requires a list of providers and, if a client certificate is used, both its certificate and key.");
                return policies;
            }

            foreach (var name in settings.Providers)
            {
                if (!options.Providers.TryGetValue(name, out var provider) || LiteLlmPinnedRequest.Origin(provider.Endpoint) is not { } gateway
                    || (gateway.Scheme != "https" && !settings.AllowLoopbackHttp))
                {
                    errors.Add($"Transport:LiteLlmReliability: provider {name} requires an HTTPS gateway address.");
                    continue;
                }
                if (gateway.Scheme != "https" && (settings.ServerCaPemPath is not null || settings.ClientCertificatePemPath is not null))
                {
                    errors.Add($"Transport:LiteLlmReliability: provider {name} requires HTTPS to use certificates.");
                    continue;
                }
                var canonicalName = options.Providers.Keys.First(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));
                policies[ProviderContext.HttpClientNameFor(canonicalName)] =
                    new(gateway, settings.ServerCaPemPath, settings.ClientCertificatePemPath, settings.ClientKeyPemPath);
            }
            return policies;
        }

        internal bool Matches(Uri? uri) => uri is { IsAbsoluteUri: true } && uri.UserInfo.Length == 0
            && string.Equals(Gateway.GetLeftPart(UriPartial.Authority), uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith(Gateway.AbsolutePath, StringComparison.Ordinal)
            && !uri.AbsolutePath.Contains('%') && !uri.AbsolutePath.Contains("//", StringComparison.Ordinal);

        internal X509Certificate2Collection Apply(SocketsHttpHandler handler)
        {
            handler.AllowAutoRedirect = false;
            handler.UseProxy = false;
            handler.MaxResponseDrainSize = 0;
            // A separate connection for every attempt, so the HTTP client does not repeat a POST on a new connection after the old one breaks.
            handler.PooledConnectionLifetime = TimeSpan.Zero;
            var certificates = new X509Certificate2Collection();
            if (Gateway.Scheme != "https") return certificates;

            try
            {
                var revocation = handler.SslOptions.CertificateChainPolicy?.RevocationMode ?? handler.SslOptions.CertificateRevocationCheckMode;
                var tls = new SslClientAuthenticationOptions
                {
                    CertificateRevocationCheckMode = revocation,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                };
                if (ServerCa is not null)
                {
                    var roots = new X509Certificate2Collection();
                    roots.ImportFromPemFile(ServerCa);
                    certificates.AddRange(roots);
                    if (roots.Count == 0 || roots.Cast<X509Certificate2>().Any(root =>
                        !root.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority)))
                        throw new CryptographicException("The trust file must contain CA certificates.");
                    var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = revocation };
                    chain.CustomTrustStore.AddRange(roots);
                    tls.CertificateChainPolicy = chain;
                }
                if (ClientCertificate is not null)
                {
                    var certificate = LoadClientCertificate(ClientCertificate, ClientKey!);
                    certificates.Add(certificate);
                    var intermediates = new X509Certificate2Collection();
                    intermediates.ImportFromPemFile(ClientCertificate);
                    certificates.AddRange(intermediates);
                    foreach (var duplicate in intermediates.Cast<X509Certificate2>()
                                 .Where(item => item.RawData.AsSpan().SequenceEqual(certificate.RawData)).ToArray())
                        intermediates.Remove(duplicate);
                    tls.ClientCertificateContext = SslStreamCertificateContext.Create(certificate, intermediates, offline: true);
                }
                handler.SslOptions = tls;
                return certificates;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                foreach (var certificate in certificates) certificate.Dispose();
                throw new InvalidOperationException("The certificates for the LiteLLM transport could not be loaded.", error);
            }
        }

        private static X509Certificate2 LoadClientCertificate(string certificate, string key)
        {
            if (!OperatingSystem.IsWindows()) return X509Certificate2.CreateFromPemFile(certificate, key);

            // Schannel fetches the key outside the process and needs a handle from the user's store.
            using var pem = X509Certificate2.CreateFromPemFile(certificate, key);
            var pfx = pem.Export(X509ContentType.Pkcs12);
            try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
    }
}
