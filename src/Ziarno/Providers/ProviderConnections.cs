using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ziarno.Providers;

/// <summary>
/// Provider HTTP connections with TCP keep-alive. When the network path disappears after a request has been sent (WAN switch, dropout
/// on a mobile link), the response never arrives, and a socket without keep-alive waits until the call timeout — minutes by
/// default. With keep-alive, the system sends probes after <see cref="TransportOptions.KeepAliveSeconds"/> of silence; after
/// <see cref="ProbeCount"/> unacknowledged probes (one every <see cref="ProbeIntervalSeconds"/> s) it drops the connection and the call
/// ends with a connection error (<see cref="LlmErrorKind.Unavailable"/>), which the pipeline retries on a new connection.
/// This does not shorten long generations: the server's operating system acknowledges the probes even while the model is still computing.
/// </summary>
internal static class ProviderConnections
{
    /// <summary>Interval between unacknowledged probes, in seconds.</summary>
    internal const int ProbeIntervalSeconds = 5;

    /// <summary>Number of unacknowledged probes after which the system drops the connection.</summary>
    internal const int ProbeCount = 3;

    /// <summary>Name prefix of Ziarno's HTTP clients in <c>IHttpClientFactory</c> (providers, Google token, ranking, decision models).</summary>
    internal const string ClientNamePrefix = "ziarno-";

    private static readonly ConditionalWeakTable<SocketsHttpHandler,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>> KnownConnections = new();

    internal static void SetConnectCallback(SocketsHttpHandler handler,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect)
    {
        handler.ConnectCallback = connect;
        KnownConnections.AddOrUpdate(handler, connect);
    }

    internal static bool UsesKnownConnection(SocketsHttpHandler handler) =>
        KnownConnections.TryGetValue(handler, out var registered)
            ? ReferenceEquals(registered, handler.ConnectCallback)
            : handler.ConnectCallback is null;

    /// <summary>Connection stream for <see cref="SocketsHttpHandler.ConnectCallback"/>.</summary>
    internal static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, int keepAliveSeconds, CancellationToken cancellationToken)
    {
        var socket = await ConnectSocketAsync(endpoint, keepAliveSeconds, cancellationToken).ConfigureAwait(false);
        try
        {
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// TCP connection like the default one in <see cref="SocketsHttpHandler"/> (one socket for both address families, no delay of
    /// small packets), with keep-alive set before connecting. For an explicit <see cref="IPEndPoint"/> it opens the socket in
    /// the family of the target address, so it also works in IPv4-only containers.
    /// </summary>
    internal static async Task<Socket> ConnectSocketAsync(EndPoint endpoint, int keepAliveSeconds, CancellationToken cancellationToken)
    {
        var socket = endpoint is IPEndPoint ipEndPoint
            ? new Socket(ipEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }
            : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            EnableKeepAlive(socket, keepAliveSeconds);
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static void EnableKeepAlive(Socket socket, int keepAliveSeconds)
    {
        if (keepAliveSeconds <= 0)
        {
            return;
        }

        try
        {
            // Set the times first and enable last: if the system does not know one of the times, the socket stays without keep-alive
            // rather than with the system default (first probe after 2 hours).
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, keepAliveSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, ProbeIntervalSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, ProbeCount);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or NotSupportedException)
        {
            // An older system without these options — the connection works without keep-alive.
        }
    }
}

/// <summary>
/// Adds keep-alive to Ziarno's HTTP clients (names <c>ziarno-*</c>) after all application configuration. It leaves alone any client
/// for which the application set its own connect logic (<see cref="SocketsHttpHandler.ConnectCallback"/>) or a different kind of handler
/// (for example <see cref="HttpClientHandler"/>), as well as clients outside Ziarno.
/// <para>Ziarno options are read from the container only on the first connection — not through the constructor and not while the handler
/// is being built. The HTTP client factory is a dependency of providers (for example <c>GoogleProvider</c>), and providers are a
/// dependency of the Ziarno options validator, so injecting the options here would close a dependency cycle in DI; reading them under
/// the factory lock could also deadlock with registrations that create a client in a singleton factory.</para>
/// </summary>
internal sealed class ProviderHttpClientDefaults(IServiceProvider services) : IPostConfigureOptions<HttpClientFactoryOptions>
{
    private int _keepAliveSeconds = -1;

    public void PostConfigure(string? name, HttpClientFactoryOptions factoryOptions)
    {
        if (name is null || !name.StartsWith(ProviderConnections.ClientNamePrefix, StringComparison.Ordinal))
        {
            return;
        }

        factoryOptions.HttpMessageHandlerBuilderActions.Add(builder =>
        {
            // After a redirect .NET removes only the Authorization header: a key in api-key, x-api-key or x-goog-api-key, and with 307/308 also the
            // prompt, would go to whatever server the answer names.
            if (builder.PrimaryHandler is SocketsHttpHandler own)
            {
                own.AllowAutoRedirect = false;
            }
            else if (builder.PrimaryHandler is HttpClientHandler client)
            {
                client.AllowAutoRedirect = false;
            }

            if (services.GetService(typeof(LiteLlmAttributionRegistry)) is LiteLlmAttributionRegistry attribution)
            {
                var logger = (services.GetService(typeof(ILoggerFactory)) as ILoggerFactory)?.CreateLogger("Ziarno.LiteLlm")
                    ?? NullLogger.Instance;
                builder.AdditionalHandlers.Add(new LiteLlmAttributionHandler(attribution, logger));
            }

            if (services.GetService(typeof(LiteLlmReliabilityRegistry)) is LiteLlmReliabilityRegistry liteLlm)
            {
                var required = liteLlm.Find(name);
                System.Security.Cryptography.X509Certificates.X509Certificate2Collection? certificates = null;
                if (required is not null)
                {
                    if (builder.PrimaryHandler is not SocketsHttpHandler sockets
                        || sockets.ConnectCallback is not null && !PrivateNetworkHttp.HasOwnPrimaryHardening(builder.AdditionalHandlers))
                        throw new InvalidOperationException($"HTTP client '{name}' requires a standard SocketsHttpHandler connection to LiteLLM.");
                    certificates = required.Apply(sockets);
                }
                builder.AdditionalHandlers.Add(new LiteLlmReliabilityHandler(liteLlm, name, required, certificates));
            }

            // If the client has already been hardened by ConfigurePrivateNetwork(...) (e.g. with its own policy),
            // leave its configuration unchanged.
            if (PrivateNetworkHttp.HasOwnPrimaryHardening(builder.AdditionalHandlers))
            {
                return;
            }

            // Never call IOptions<ZiarnoOptions>.Value under the IHttpClientFactory lock (this avoids AB-BA deadlocks and
            // a validateOnStart: false regression on clients that are not providers). The registry is filled by ZiarnoOptionsValidator
            // before provider clients are built; for the default "ziarno-rerank-private" the policy is fixed by the name.
            var registry = services.GetService(typeof(PrivateNetworkProviderRegistry)) as PrivateNetworkProviderRegistry;
            PrivateNetworkPolicyOptions? requiredPolicy = null;
            if (registry is not null && registry.TryGetPolicy(name, out var providerPolicy))
            {
                requiredPolicy = providerPolicy;
            }
            else if (string.Equals(name, PrivateNetworkHttp.RerankerPrivateClientName, StringComparison.Ordinal))
            {
                requiredPolicy = PrivateNetworkPolicyOptions.Default;
            }

            if (requiredPolicy is not null)
            {
                if (builder.PrimaryHandler is not SocketsHttpHandler { ConnectCallback: null } privateHandler)
                {
                    // Fail-closed: a client that requires PrivateNetwork must not silently run on HttpClientHandler or a foreign ConnectCallback.
                    throw new InvalidOperationException(
                        $"HTTP client '{name}' requires PrivateNetwork mode but has a custom HTTP handler or its own ConnectCallback — "
                        + "use SocketsHttpHandler without a custom ConnectCallback (e.g. with custom SslOptions) or ConfigurePrivateNetwork().");
                }

                PrivateNetworkHttp.ApplyToHandler(privateHandler, requiredPolicy, KeepAliveSeconds);
                builder.AdditionalHandlers.Add(new PrivateNetworkRequestGuardHandler(requiredPolicy, configuredPrimaryHandler: true));
                return;
            }

            if (builder.PrimaryHandler is SocketsHttpHandler { ConnectCallback: null } handler)
            {
                var wasRegistryInitialized = registry is null || registry.IsInitialized;
                ProviderConnections.SetConnectCallback(handler, (context, cancellationToken) =>
                    ConnectRegularOrFailClosedAsync(name, wasRegistryInitialized, context.DnsEndPoint, cancellationToken));
            }
        });
    }

    // Also the clients of optional packages, which use the same connection settings.
    private static bool IsBuiltInNonProviderClient(string name) =>
        string.Equals(name, "ziarno-rerank", StringComparison.Ordinal)
        || string.Equals(name, "ziarno-google-oauth", StringComparison.Ordinal)
        || string.Equals(name, "ziarno-vertex-ranking", StringComparison.Ordinal)
        || string.Equals(name, "ziarno-systemone", StringComparison.Ordinal)
        || string.Equals(name, "ziarno-qdrant", StringComparison.Ordinal)
        || string.Equals(name, "ziarno-graph", StringComparison.Ordinal)
        || string.Equals(name, "ziarno-mcp", StringComparison.Ordinal);

    private ValueTask<Stream> ConnectRegularOrFailClosedAsync(
        string clientName,
        bool wasRegistryInitializedAtBuild,
        DnsEndPoint endpoint,
        CancellationToken cancellationToken)
    {
        if (!wasRegistryInitializedAtBuild
            && !IsBuiltInNonProviderClient(clientName)
            && services.GetService(typeof(PrivateNetworkProviderRegistry)) is PrivateNetworkProviderRegistry registry)
        {
            if (!registry.IsInitialized && services.GetService(typeof(IOptions<ZiarnoOptions>)) is IOptions<ZiarnoOptions> options)
            {
                _ = options.Value;
            }

            if (registry.TryGetPolicy(clientName, out _))
            {
                throw new PrivateNetworkBlockedException(
                    endpoint.Host,
                    null,
                    "denied_unhardened_handler",
                    $"HTTP client '{clientName}' was built before the ZiarnoOptions configuration was validated and does not have redirects and the proxy disabled for PrivateNetwork mode.");
            }
        }

        return ProviderConnections.ConnectAsync(endpoint, KeepAliveSeconds(), cancellationToken);
    }

    /// <summary>Setting from <c>Ziarno:Transport</c>, read once; 0 — a connection without keep-alive, as is the .NET default.</summary>
    private int KeepAliveSeconds()
    {
        var seconds = Volatile.Read(ref _keepAliveSeconds);
        if (seconds < 0)
        {
            seconds = PrivateNetworkHttp.ResolveZiarnoKeepAliveSeconds(services);
            Volatile.Write(ref _keepAliveSeconds, seconds);
        }

        return seconds;
    }
}
