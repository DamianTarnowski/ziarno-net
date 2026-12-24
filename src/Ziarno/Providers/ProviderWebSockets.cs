using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace Ziarno.Providers;

/// <summary>
/// Connects the WebSockets of realtime voice providers. <see cref="ClientWebSocket"/> itself tries the server addresses one by one
/// and waits for the system TCP timeout: on Windows a lost SYN packet costs 3 s, then 9 s, a black hole (for example broken IPv6 to a
/// Cloudflare address) 21 s before the next address, and a refused connection (RST) about 2 s, because Windows retries the SYN even
/// after a refusal. When failing over from a dead model, this is what took seconds (7–22 s instead of about 1 s on an LTE link).
/// Here the TCP connection is established by <see cref="ConnectAsync(IReadOnlyList{IPAddress}, int, Func{IPEndPoint, CancellationToken, Task{Socket}}, CancellationToken)"/>
/// in the style of Happy Eyeballs (RFC 8305): IPv6 and IPv4 addresses alternate, the next attempt starts after 250 ms if the previous one
/// is still running (or immediately if it failed), further rounds follow after 1, 2 and 4 s instead of system SYN retries, and an address
/// that refused (RST) is not retried. The first established connection wins; the others are closed.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class ProviderWebSockets
{
    /// <summary>Delay before trying the next address while the previous attempt is still running (RFC 8305: 250 ms).</summary>
    internal static readonly TimeSpan AttemptDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>Maximum number of attempts for one connection (all addresses and repeats together).</summary>
    internal const int MaxAttempts = 8;

    // One handler for all voice sockets: WebSocket connections do not return to the pool, and the handler holds no resources
    // beyond its settings. The HTTP proxy from the system settings applies as in a plain ClientWebSocket (the proxy is then what we connect to).
    private static readonly HttpMessageInvoker Invoker = new(new SocketsHttpHandler
    {
        ConnectCallback = static (context, cancellationToken) => ConnectStreamAsync(context.DnsEndPoint, cancellationToken),
        UseCookies = false,
        AllowAutoRedirect = false,
    });

    private static readonly HttpMessageInvoker DefaultPrivateInvoker = new(new SocketsHttpHandler
    {
        ConnectCallback = static (context, cancellationToken) =>
            PrivateNetworkPolicy.ConnectAsync(context.DnsEndPoint, PrivateNetworkPolicyOptions.Default, keepAliveSeconds: 15, cancellationToken),
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
    });

    /// <summary>
    /// <see cref="ClientWebSocket.ConnectAsync(Uri, HttpMessageInvoker?, CancellationToken)"/> with fast TCP connection setup.
    /// Headers, <see cref="ClientWebSocketOptions.KeepAliveInterval"/> and <see cref="ClientWebSocketOptions.CollectHttpResponseDetails"/>
    /// work as usual; <see cref="ClientWebSocketOptions.Proxy"/> and credentials must not be set (a .NET restriction for
    /// connections with a custom handler).
    /// </summary>
    public static Task ConnectAsync(ClientWebSocket socket, Uri uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return socket.ConnectAsync(uri, Invoker, cancellationToken);
    }

    /// <summary>
    /// WebSocket connection restricted to a private network: verifies the <c>ws</c>/<c>wss</c> scheme and the absence of
    /// <c>UserInfo</c> credentials, disables the system proxy and redirects, and connects the socket with DNS pinning through
    /// <see cref="PrivateNetworkPolicy.ConnectAsync"/>.
    /// </summary>
    public static async Task ConnectAsync(
        ClientWebSocket socket,
        Uri uri,
        PrivateNetworkPolicyOptions privateNetworkPolicy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(privateNetworkPolicy);
        privateNetworkPolicy.ThrowIfInvalid();

        if (PrivateNetworkPolicy.ValidateWebSocketOrHttpUri(uri, privateNetworkPolicy, requireWebSocketScheme: true) is { } problem)
        {
            var host = uri.IsAbsoluteUri ? uri.DnsSafeHost : "";
            throw new PrivateNetworkBlockedException(host, null, "denied_uri",
                $"The private network policy rejected the WebSocket connection: {problem}.");
        }

        if (privateNetworkPolicy.Equals(PrivateNetworkPolicyOptions.Default))
        {
            await socket.ConnectAsync(uri, DefaultPrivateInvoker, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            ConnectCallback = (context, ct) =>
                PrivateNetworkPolicy.ConnectAsync(context.DnsEndPoint, privateNetworkPolicy, keepAliveSeconds: 15, ct),
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
        }, disposeHandler: true);
        await socket.ConnectAsync(uri, invoker, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<Stream> ConnectStreamAsync(DnsEndPoint endpoint, CancellationToken cancellationToken)
    {
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        var socket = await ConnectAsync(Interleave(addresses), endpoint.Port, AttemptAsync, cancellationToken).ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>Addresses alternating between both families, starting with the family of the first address from DNS (RFC 8305, section 4).</summary>
    internal static List<IPAddress> Interleave(IReadOnlyList<IPAddress> addresses)
    {
        if (addresses.Count == 0)
        {
            return [];
        }

        var first = addresses.Where(a => a.AddressFamily == addresses[0].AddressFamily).ToList();
        var other = addresses.Where(a => a.AddressFamily != addresses[0].AddressFamily).ToList();
        var result = new List<IPAddress>(addresses.Count);
        for (var i = 0; i < Math.Max(first.Count, other.Count); i++)
        {
            if (i < first.Count)
            {
                result.Add(first[i]);
            }

            if (i < other.Count)
            {
                result.Add(other[i]);
            }
        }

        return result;
    }

    /// <summary>
    /// Race of connection attempts in rounds: a round is one pass over the addresses (without those that refused). Within a round the next
    /// address starts <see cref="AttemptDelay"/> after the previous one, or immediately if the previous attempt failed; the next round starts
    /// 1, 2, 4 s after the last attempt of the previous one started (repeats instead of system SYN retries). An error does not shorten that
    /// wait, so an address that fails fast (for example IPv6 without a route) does not burn attempts in a tight loop. An address that refused is
    /// not retried; when all refused or the attempts ran out (<see cref="MaxAttempts"/>), the exception of the last attempt is thrown.
    /// </summary>
    /// <param name="addresses">Addresses in the order in which they are tried.</param>
    /// <param name="port">Port.</param>
    /// <param name="attempt">A single connection attempt (tests substitute their own to check order and timing without a network).</param>
    /// <param name="cancellationToken">Cancellation (Ziarno's session setup timeout).</param>
    internal static async Task<Socket> ConnectAsync(
        IReadOnlyList<IPAddress> addresses, int port, Func<IPEndPoint, CancellationToken, Task<Socket>> attempt, CancellationToken cancellationToken)
    {
        if (addresses.Count == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new Dictionary<Task<Socket>, IPAddress>();
        var refused = new HashSet<IPAddress>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Exception? last = null;
        var started = 0;
        var slot = 0;                       // next position in the rounds: address slot mod n, round slot / n
        var lastRound = 0;
        var nextAt = TimeSpan.Zero;         // earliest start of the next attempt
        try
        {
            while (true)
            {
                var next = started < MaxAttempts ? NextSlot(addresses, refused, slot) : null;
                if (next is int ready && clock.Elapsed >= nextAt)
                {
                    var address = addresses[ready % addresses.Count];
                    pending.Add(attempt(new IPEndPoint(address, port), race.Token), address);
                    started++;
                    slot = ready + 1;
                    lastRound = ready / addresses.Count;
                    var following = started < MaxAttempts ? NextSlot(addresses, refused, slot) : null;
                    nextAt = clock.Elapsed + (following is int f && f / addresses.Count == lastRound
                        ? AttemptDelay
                        : Backoff(lastRound));
                    continue;
                }

                if (pending.Count == 0)
                {
                    if (next is null)
                    {
                        throw last ?? new SocketException((int)SocketError.ConnectionRefused);
                    }

                    await Task.Delay(Max(nextAt - clock.Elapsed, TimeSpan.Zero), race.Token).ConfigureAwait(false);
                    continue;
                }

                // Wait for the result of any attempt or for the time of the next one (if there is still an address and an attempt left).
                var delay = next is not null ? Task.Delay(Max(nextAt - clock.Elapsed, TimeSpan.Zero), race.Token) : null;
                var finished = await Task.WhenAny(delay is null ? [.. pending.Keys] : [.. pending.Keys, delay]).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (finished == delay)
                {
                    continue;
                }

                var done = (Task<Socket>)finished;
                pending.Remove(done, out var failedAddress);
                if (done.IsCompletedSuccessfully)
                {
                    return done.Result;
                }

                // The exception of this attempt, not the previous one (a canceled attempt must not inherit another address's refusal).
                var error = done.Exception?.InnerException;
                last = error ?? last;
                if (error is SocketException { SocketErrorCode: SocketError.ConnectionRefused } && failedAddress is not null)
                {
                    refused.Add(failedAddress);
                }

                // Error within a round — go to the next address of the round immediately (RFC 8305); an error does not shorten the round boundary.
                if (started < MaxAttempts && NextSlot(addresses, refused, slot) is int after && after / addresses.Count == lastRound)
                {
                    nextAt = clock.Elapsed;
                }
            }
        }
        finally
        {
            // Losing and still running attempts: cancel them and close sockets that managed to connect.
            await race.CancelAsync().ConfigureAwait(false);
            foreach (var loser in pending.Keys)
            {
                _ = loser.ContinueWith(
                    static t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            t.Result.Dispose();
                        }
                        else
                        {
                            _ = t.Exception; // observe the exception of the losing attempt
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    /// <summary>First position from <paramref name="from"/> whose address has not refused; null — all refused.</summary>
    private static int? NextSlot(IReadOnlyList<IPAddress> addresses, HashSet<IPAddress> refused, int from)
    {
        for (var i = 0; i < addresses.Count; i++)
        {
            if (!refused.Contains(addresses[(from + i) % addresses.Count]))
            {
                return from + i;
            }
        }

        return null;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>Pause before the repeat round that follows round <paramref name="round"/> (from 0): 1, 2, 4, 4… s.</summary>
    private static TimeSpan Backoff(int round) => TimeSpan.FromSeconds(Math.Min(4, 1 << Math.Min(round, 2)));

    /// <summary>
    /// A single TCP attempt. On Windows without system SYN retries (<c>SIO_TCP_INITIAL_RTO</c>, 3 s wait for an answer): a refusal
    /// ends the attempt immediately instead of after about 2 s, and a lost SYN after 3 s; the race above provides the retries, in parallel.
    /// </summary>
    internal static async Task<Socket> AttemptAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (OperatingSystem.IsWindows())
            {
                WithoutSynRetransmissions(socket);
            }

            DetectDeadPath(socket);
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>After this many seconds of silence the system sends probes (like the default <c>Transport:KeepAliveSeconds</c>).</summary>
    internal const int KeepAliveSeconds = 15;

    /// <summary>
    /// A dead network path drops the socket after about 30 s: probes during silence and, on Linux, also a limit on unacknowledged data
    /// (TCP_USER_TIMEOUT), because no probes are sent while audio is being sent continuously. KeepAliveTimeout is not used: a PONG is
    /// processed only by a pending receive, and the tool loop pauses receiving while a tool runs, so a long tool would drop a healthy conversation.
    /// </summary>
    private static void DetectDeadPath(Socket socket)
    {
        ProviderConnections.EnableKeepAlive(socket, KeepAliveSeconds);
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        const int IpProtoTcp = 6;
        const int TcpUserTimeout = 18;
        var limit = (KeepAliveSeconds + (ProviderConnections.ProbeIntervalSeconds * ProviderConnections.ProbeCount)) * 1000;
        try
        {
            socket.SetRawSocketOption(IpProtoTcp, TcpUserTimeout, BitConverter.GetBytes(limit));
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or NotSupportedException)
        {
            // A system without this option keeps only the probes during silence.
        }
    }

    private static void WithoutSynRetransmissions(Socket socket)
    {
        // TCP_INITIAL_RTO_PARAMETERS { USHORT Rtt; UCHAR MaxSynRetransmissions; } — Rtt in ms, 0xFE = TCP_INITIAL_RTO_NO_SYN_RETRANSMISSIONS.
        const int SioTcpInitialRto = unchecked((int)0x98000011);
        var parameters = new byte[4];
        BitConverter.TryWriteBytes(parameters, (ushort)3000);
        parameters[2] = 0xFE;
        try
        {
            socket.IOControl(SioTcpInitialRto, parameters, null);
        }
        catch (Exception ex) when (ex is SocketException or NotSupportedException or PlatformNotSupportedException)
        {
            // An older system without this option — system retries remain (a refusal takes about 2 s) and the attempt race still works.
        }
    }
}
