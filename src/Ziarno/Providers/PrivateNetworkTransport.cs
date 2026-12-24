using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Ziarno.Providers;

/// <summary>
/// Result of evaluating a single IP address against the private network policy (<see cref="PrivateNetworkPolicy"/>).
/// </summary>
/// <param name="Allowed">Whether a connection to this address is allowed.</param>
/// <param name="Reason">
/// Short decision code for diagnostics and auditing (for example <c>loopback</c>, <c>rfc1918</c>, <c>unique_local</c>,
/// <c>denied_cloud_metadata</c>, <c>denied_public_or_disallowed</c>).
/// </param>
public readonly record struct PrivateNetworkAddressDecision(bool Allowed, string Reason);

/// <summary>
/// Policy of allowed IP addresses for private network connections: by default it allows only loopback
/// (<c>127/8</c>, <c>::1</c>), RFC 1918 private IPv4 networks (<c>10/8</c>, <c>172.16/12</c>,
/// <c>192.168/16</c>) and local IPv6 ULA addresses (<c>fc00::/7</c>). Cloud metadata (IMDS) addresses
/// (<c>169.254.169.254</c>, <c>169.254.170.2</c>, <c>169.254.170.23</c>, <c>169.254.169.249–253</c>, <c>169.254.169.123</c>,
/// <c>100.100.100.200</c>, <c>168.63.129.16</c>, the whole <c>fd00:ec2::/32</c> prefix and <c>fe80::a9fe:a9fe</c>, also inside the
/// IPv6 translation prefixes NAT64 / SIIT / 6to4 / Teredo / IPv4-mapped), unspecified addresses (<c>0.0.0.0/8</c>, <c>::</c>),
/// broadcast and multicast are always rejected, regardless of the flags and <see cref="AdditionalAllowedNetworks"/>.
/// </summary>
public sealed record PrivateNetworkPolicyOptions
{
    /// <summary>Default maximum lifetime of a pooled connection, which forces periodic DNS revalidation.</summary>
    public static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(2);

    /// <summary>Maximum number of explicit CIDR networks in <see cref="AdditionalAllowedNetworks"/>.</summary>
    public const int MaxAdditionalAllowedNetworks = 64;

    /// <summary>Minimum prefix length of an additional IPv4 network (blocks overly broad masks <c>/0</c>–<c>/7</c>).</summary>
    public const int MinIpv4PrefixLength = 8;

    /// <summary>Minimum prefix length of an additional IPv6 network (blocks overly broad masks <c>/0</c>–<c>/15</c>).</summary>
    public const int MinIpv6PrefixLength = 16;

    private IReadOnlyList<IPNetwork>? _additionalAllowedNetworks;

    /// <summary>Default private network policy: loopback + RFC 1918 + IPv6 ULA; no CGNAT and no link-local.</summary>
    public static PrivateNetworkPolicyOptions Default { get; } = new();

    /// <summary>Whether to allow loopback (<c>127.0.0.0/8</c>, <c>::1</c>). Defaults to <see langword="true"/>.</summary>
    public bool AllowLoopback { get; init; } = true;

    /// <summary>Whether to allow RFC 1918 private IPv4 networks (<c>10/8</c>, <c>172.16/12</c>, <c>192.168/16</c>). Defaults to <see langword="true"/>.</summary>
    public bool AllowRfc1918 { get; init; } = true;

    /// <summary>Whether to allow local IPv6 ULA networks (<c>fc00::/7</c>, except <c>fd00:ec2::/32</c>). Defaults to <see langword="true"/>.</summary>
    public bool AllowUniqueLocal { get; init; } = true;

    /// <summary>
    /// Whether to allow the RFC 6598 CGNAT range (<c>100.64.0.0/10</c>, for example Tailscale overlay networks; except the Alibaba IMDS
    /// <c>100.100.100.200</c>). Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowCarrierGradeNat { get; init; }

    /// <summary>
    /// Whether to allow link-local addresses (<c>169.254.0.0/16</c> and <c>fe80::/10</c>, except cloud metadata IMDS).
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowLinkLocal { get; init; }

    /// <summary>
    /// Additional explicit CIDR networks (for example a routable corporate subnet), checked only after the unconditional deny list
    /// (IMDS metadata, multicast, broadcast, <c>0.0.0.0/8</c>, <c>::</c>). The prefix must be at least <c>/8</c> for IPv4
    /// and <c>/16</c> for IPv6; IPv4-mapped IPv6 networks and base addresses with a <c>ScopeId</c> are rejected.
    /// </summary>
    public IReadOnlyList<IPNetwork>? AdditionalAllowedNetworks
    {
        get => _additionalAllowedNetworks;
        init => _additionalAllowedNetworks = value is null ? null : [.. value];
    }

    /// <summary>
    /// Maximum lifetime of a connection in the <see cref="SocketsHttpHandler"/> pool (2 minutes by default; range (0, 1 h]), so that
    /// a DNS change in the network is picked up instead of the client staying on an old socket.
    /// </summary>
    public TimeSpan PooledConnectionLifetime { get; init; } = DefaultPooledConnectionLifetime;

    /// <summary>Returns the list of policy configuration errors (an empty list = the policy is valid).</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (PooledConnectionLifetime <= TimeSpan.Zero || PooledConnectionLifetime > TimeSpan.FromHours(1))
        {
            errors.Add("PooledConnectionLifetime must be in the range (0, 1 h].");
        }

        if (_additionalAllowedNetworks is { Count: > 0 } networks)
        {
            if (networks.Count > MaxAdditionalAllowedNetworks)
            {
                errors.Add($"AdditionalAllowedNetworks can contain at most {MaxAdditionalAllowedNetworks.ToString(CultureInfo.InvariantCulture)} CIDR networks.");
            }

            for (var i = 0; i < networks.Count; i++)
            {
                var network = networks[i];
                if (network.BaseAddress is null)
                {
                    errors.Add($"AdditionalAllowedNetworks[{i.ToString(CultureInfo.InvariantCulture)}] is an empty CIDR network.");
                    continue;
                }

                if (network.BaseAddress.IsIPv4MappedToIPv6)
                {
                    errors.Add($"AdditionalAllowedNetworks[{i.ToString(CultureInfo.InvariantCulture)}] ({network}): specify an IPv4 network instead of IPv4-mapped IPv6.");
                    continue;
                }

                if (network.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6 && network.BaseAddress.ScopeId != 0)
                {
                    errors.Add($"AdditionalAllowedNetworks[{i.ToString(CultureInfo.InvariantCulture)}] ({network}): a CIDR network must not contain an IPv6 zone identifier (%ScopeId).");
                }

                var minPrefix = network.BaseAddress.AddressFamily == AddressFamily.InterNetwork
                    ? MinIpv4PrefixLength
                    : MinIpv6PrefixLength;
                if (network.PrefixLength < minPrefix)
                {
                    errors.Add($"AdditionalAllowedNetworks[{i.ToString(CultureInfo.InvariantCulture)}] ({network}): prefix /{network.PrefixLength.ToString(CultureInfo.InvariantCulture)} is too broad (at least /{minPrefix.ToString(CultureInfo.InvariantCulture)} is required).");
                }
            }
        }

        return errors;
    }

    internal void ThrowIfInvalid()
    {
        var errors = Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException("Invalid private network policy: " + string.Join("; ", errors), nameof(PrivateNetworkPolicyOptions));
        }
    }

    /// <summary>Deterministic hash of the policy, used to isolate connection pools between clients with different rules.</summary>
    internal string ComputeFingerprint()
    {
        var sb = new StringBuilder(128);
        sb.Append(AllowLoopback ? '1' : '0');
        sb.Append(AllowRfc1918 ? '1' : '0');
        sb.Append(AllowUniqueLocal ? '1' : '0');
        sb.Append(AllowCarrierGradeNat ? '1' : '0');
        sb.Append(AllowLinkLocal ? '1' : '0');
        sb.Append('|');
        sb.Append(PooledConnectionLifetime.Ticks.ToString(CultureInfo.InvariantCulture));
        if (_additionalAllowedNetworks is { Count: > 0 } networks)
        {
            var sorted = networks.Select(static n => n.ToString()).OrderBy(static s => s, StringComparer.Ordinal).ToArray();
            foreach (var cidr in sorted)
            {
                sb.Append('|');
                sb.Append(cidr);
            }
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    public bool Equals(PrivateNetworkPolicyOptions? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null
            || AllowLoopback != other.AllowLoopback
            || AllowRfc1918 != other.AllowRfc1918
            || AllowUniqueLocal != other.AllowUniqueLocal
            || AllowCarrierGradeNat != other.AllowCarrierGradeNat
            || AllowLinkLocal != other.AllowLinkLocal
            || PooledConnectionLifetime != other.PooledConnectionLifetime)
        {
            return false;
        }

        var a = _additionalAllowedNetworks;
        var b = other._additionalAllowedNetworks;
        if (a is null || a.Count == 0)
        {
            return b is null || b.Count == 0;
        }

        if (b is null || a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!a[i].Equals(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(AllowLoopback);
        hash.Add(AllowRfc1918);
        hash.Add(AllowUniqueLocal);
        hash.Add(AllowCarrierGradeNat);
        hash.Add(AllowLinkLocal);
        hash.Add(PooledConnectionLifetime);
        if (_additionalAllowedNetworks is { Count: > 0 } networks)
        {
            for (var i = 0; i < networks.Count; i++)
            {
                hash.Add(networks[i]);
            }
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Exception thrown when <see cref="PrivateNetworkPolicy"/> blocks a connection (disallowed IP address,
/// empty DNS result, mixed DNS answer with a public address, HTTP/3 attempt or invalid URI).
/// Derives from <see cref="HttpRequestException"/>; <see cref="ProviderHttp.SendAsync"/> and the realtime clients
/// map it to an <see cref="LlmException"/> of kind <see cref="LlmErrorKind.InvalidRequest"/> with code
/// <see cref="LlmException.PrivateNetworkBlockedCode"/> (no retries and no failover).
/// </summary>
public sealed class PrivateNetworkBlockedException : HttpRequestException
{
    public PrivateNetworkBlockedException(string host, IPAddress? blockedAddress, string reason, string message)
        : base(message)
    {
        Host = host ?? "";
        BlockedAddress = blockedAddress;
        Reason = reason ?? "denied";
    }

    /// <summary>Target host (DNS name or IP literal) to which the connection was blocked.</summary>
    public string Host { get; }

    /// <summary>The specific rejected IP address, or <see langword="null"/> for an empty DNS result / rejected URI / HTTP/3.</summary>
    public IPAddress? BlockedAddress { get; }

    /// <summary>Refusal reason code (from <see cref="PrivateNetworkAddressDecision.Reason"/> or a DNS/URI/HTTP/3 validation code).</summary>
    public string Reason { get; }

    /// <summary>
    /// Finds a <see cref="PrivateNetworkBlockedException"/> in the chain of inner exceptions (including
    /// <see cref="AggregateException"/> and <see cref="HttpRequestException"/>/<see cref="System.Net.WebSockets.WebSocketException"/> wrappers).
    /// </summary>
    public static PrivateNetworkBlockedException? Find(Exception? exception)
    {
        var current = exception;
        for (var depth = 0; current is not null && depth < 16; depth++)
        {
            if (current is PrivateNetworkBlockedException blocked)
            {
                return blocked;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (Find(inner) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            }

            current = current.InnerException;
        }

        return null;
    }
}

/// <summary>
/// Policy and TCP socket connector for private network transport with DNS pinning.
/// Resolves the host name exactly once, verifies <b>all</b> returned IP addresses against a strict allow list of private
/// networks (fail-closed — a single disallowed address rejects the whole connection) and connects directly to the approved
/// <see cref="IPEndPoint"/> without a second DNS query (which removes the DNS rebinding TOCTOU window).
/// </summary>
public static class PrivateNetworkPolicy
{
    /// <summary>Checks whether an IP address is allowed by the private network policy.</summary>
    public static bool IsAllowed(IPAddress address, PrivateNetworkPolicyOptions? options = null) =>
        Evaluate(address, options).Allowed;

    /// <summary>
    /// Evaluates a single IP address against the policy (unwrapping IPv4-mapped IPv6, checking IPv4 embedded in the translation
    /// prefixes NAT64 / SIIT / 6to4 / Teredo / IPv4-compatible, and ignoring <c>ScopeId</c> manipulation).
    /// </summary>
    public static PrivateNetworkAddressDecision Evaluate(IPAddress address, PrivateNetworkPolicyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        var policy = options ?? PrivateNetworkPolicyOptions.Default;
        policy.ThrowIfInvalid();
        return EvaluateValidated(address, policy);
    }

    private static PrivateNetworkAddressDecision EvaluateValidated(IPAddress address, PrivateNetworkPolicyOptions policy)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        Span<byte> bytes = stackalloc byte[16];
        if (!normalized.TryWriteBytes(bytes, out var length))
        {
            return new PrivateNetworkAddressDecision(false, "denied_public_or_disallowed");
        }

        if (length == 4)
        {
            var b0 = bytes[0];
            var b1 = bytes[1];
            var b2 = bytes[2];
            var b3 = bytes[3];

            // Stage 1: unconditional deny list (takes precedence over the flags and AdditionalAllowedNetworks).
            if (EvaluateIpv4Stage1(b0, b1, b2, b3) is { } deniedStage1)
            {
                return deniedStage1;
            }

            // Stage 2: strict allow list.
            if (b0 == 127)
            {
                return policy.AllowLoopback
                    ? new PrivateNetworkAddressDecision(true, "loopback")
                    : new PrivateNetworkAddressDecision(false, "denied_loopback");
            }

            if (b0 == 10 || (b0 == 172 && b1 is >= 16 and <= 31) || (b0 == 192 && b1 == 168))
            {
                return policy.AllowRfc1918
                    ? new PrivateNetworkAddressDecision(true, "rfc1918")
                    : new PrivateNetworkAddressDecision(false, "denied_rfc1918");
            }

            if (b0 == 100 && (b1 & 0xC0) == 64)
            {
                return policy.AllowCarrierGradeNat
                    ? new PrivateNetworkAddressDecision(true, "cgnat")
                    : new PrivateNetworkAddressDecision(false, "denied_cgnat");
            }

            if (b0 == 169 && b1 == 254)
            {
                return policy.AllowLinkLocal
                    ? new PrivateNetworkAddressDecision(true, "link_local")
                    : new PrivateNetworkAddressDecision(false, "denied_link_local");
            }

            if (MatchesAdditionalNetwork(normalized, bytes[..4], policy))
            {
                return new PrivateNetworkAddressDecision(true, "additional_allowed_network");
            }

            return new PrivateNetworkAddressDecision(false, "denied_public_or_disallowed");
        }

        if (length == 16)
        {
            var span = bytes[..16];

            // Stage 1: unconditional deny list (::, ff00::/8, AWS EC2/EKS IPv6 fd00:ec2::/32, fe80::a9fe:a9fe
            // and IPv4 addresses from Stage 1 embedded in the translation prefixes NAT64, SIIT, IPv4-compatible, 6to4 and Teredo).
            if (IsAllZeros(span))
            {
                return new PrivateNetworkAddressDecision(false, "denied_unspecified");
            }

            if (span[0] == 0xFF)
            {
                return new PrivateNetworkAddressDecision(false, "denied_multicast");
            }

            if (IsIpv6CloudMetadata(span))
            {
                return new PrivateNetworkAddressDecision(false, "denied_cloud_metadata");
            }

            if (TryExtractTranslatedIpv4(span, out var v4b0, out var v4b1, out var v4b2, out var v4b3)
                && EvaluateIpv4Stage1(v4b0, v4b1, v4b2, v4b3) is { } embeddedDenied)
            {
                return embeddedDenied;
            }

            // Stage 2: strict allow list.
            if (IsIpv6Loopback(span))
            {
                return policy.AllowLoopback
                    ? new PrivateNetworkAddressDecision(true, "loopback")
                    : new PrivateNetworkAddressDecision(false, "denied_loopback");
            }

            if ((span[0] & 0xFE) == 0xFC)
            {
                return policy.AllowUniqueLocal
                    ? new PrivateNetworkAddressDecision(true, "unique_local")
                    : new PrivateNetworkAddressDecision(false, "denied_unique_local");
            }

            if (span[0] == 0xFE && (span[1] & 0xC0) == 0x80)
            {
                return policy.AllowLinkLocal
                    ? new PrivateNetworkAddressDecision(true, "link_local")
                    : new PrivateNetworkAddressDecision(false, "denied_link_local");
            }

            if (MatchesAdditionalNetwork(normalized, span, policy))
            {
                return new PrivateNetworkAddressDecision(true, "additional_allowed_network");
            }

            return new PrivateNetworkAddressDecision(false, "denied_public_or_disallowed");
        }

        return new PrivateNetworkAddressDecision(false, "denied_public_or_disallowed");
    }

    private static PrivateNetworkAddressDecision? EvaluateIpv4Stage1(byte b0, byte b1, byte b2, byte b3)
    {
        if (b0 == 0)
        {
            return new PrivateNetworkAddressDecision(false, "denied_unspecified");
        }

        if (b0 == 255 && b1 == 255 && b2 == 255 && b3 == 255)
        {
            return new PrivateNetworkAddressDecision(false, "denied_broadcast");
        }

        if ((b0 & 0xF0) == 224)
        {
            return new PrivateNetworkAddressDecision(false, "denied_multicast");
        }

        if (IsIpv4CloudMetadata(b0, b1, b2, b3))
        {
            return new PrivateNetworkAddressDecision(false, "denied_cloud_metadata");
        }

        return null;
    }

    /// <summary>
    /// Static validation of an HTTP(S) endpoint address without DNS calls: requires <c>http</c>/<c>https</c>, rejects credentials in the
    /// URL (<c>user:pass@host</c>), checks that the policy is valid, rejects disallowed IP literals (including those with a trailing dot or
    /// an IPv6 zone <c>%25</c> outside link-local) and <c>localhost</c> when <see cref="PrivateNetworkPolicyOptions.AllowLoopback"/>
    /// is disabled. Returns <see langword="null"/> for a valid address, otherwise a description of the error.
    /// </summary>
    public static string? ValidateEndpointUri(Uri? uri, PrivateNetworkPolicyOptions? options = null) =>
        ValidateUriCore(uri, options, allowWebSocketSchemes: false);

    internal static string? ValidateWebSocketOrHttpUri(Uri? uri, PrivateNetworkPolicyOptions? options, bool requireWebSocketScheme) =>
        ValidateUriCore(uri, options, allowWebSocketSchemes: true, requireWebSocketScheme: requireWebSocketScheme);

    private static string? ValidateUriCore(
        Uri? uri,
        PrivateNetworkPolicyOptions? options,
        bool allowWebSocketSchemes,
        bool requireWebSocketScheme = false)
    {
        if (uri is null)
        {
            return "the private network endpoint address is missing";
        }

        if (!uri.IsAbsoluteUri)
        {
            return $"the private network address must be absolute (got '{uri}')";
        }

        var schemeOk = requireWebSocketScheme
            ? uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
            : allowWebSocketSchemes
                ? uri.Scheme is "http" or "https" or "ws" or "wss"
                : uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        if (!schemeOk)
        {
            return requireWebSocketScheme
                ? $"the private network WebSocket address must use the ws or wss scheme (got '{uri}')"
                : allowWebSocketSchemes
                    ? $"the private network address must use the http(s) or ws(s) scheme (got '{uri}')"
                    : $"the private network address must use the http or https scheme (got '{uri}')";
        }

        if (uri.UserInfo.Length > 0)
        {
            return "the private network address must not contain credentials in the URL (user:pass@host)";
        }

        var host = StripBrackets(uri.DnsSafeHost);
        if (string.IsNullOrWhiteSpace(host))
        {
            return "the private network address does not contain a host name";
        }

        var policy = options ?? PrivateNetworkPolicyOptions.Default;
        var policyErrors = policy.Validate();
        if (policyErrors.Count > 0)
        {
            return string.Join("; ", policyErrors);
        }

        if (TryParseHostIp(host, out var ip, out var hadTrailingDot, out var hadZoneId))
        {
            if (hadTrailingDot)
            {
                return $"an IP literal with a trailing dot ('{host}') is not allowed in a private network endpoint";
            }

            if (hadZoneId && (!policy.AllowLinkLocal || !ip.IsIPv6LinkLocal))
            {
                return $"an IPv6 zone identifier (%ScopeId) in '{host}' is allowed only for link-local addresses with AllowLinkLocal = true";
            }

            var decision = EvaluateValidated(ip, policy);
            if (!decision.Allowed)
            {
                return $"IP address '{ip}' in the private network endpoint is blocked ({decision.Reason})";
            }
        }
        else if (!policy.AllowLoopback && IsLoopbackHostName(host))
        {
            return $"loopback host '{host}' is blocked by the private network policy (AllowLoopback = false)";
        }

        return null;
    }

    /// <summary>
    /// Opens a TCP connection with DNS pinning: resolves the host name once, verifies all IP addresses and connects
    /// directly to the approved <see cref="IPEndPoint"/>, with TCP keep-alive support.
    /// </summary>
    public static ValueTask<Stream> ConnectAsync(
        DnsEndPoint endpoint,
        PrivateNetworkPolicyOptions? options = null,
        int keepAliveSeconds = 15,
        CancellationToken cancellationToken = default) =>
        ConnectCoreAsync(endpoint, options, keepAliveSeconds, dnsResolver: null, socketConnector: null, cancellationToken);

    internal static async ValueTask<Stream> ConnectCoreAsync(
        DnsEndPoint endpoint,
        PrivateNetworkPolicyOptions? options,
        int keepAliveSeconds,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver,
        Func<IPEndPoint, int, CancellationToken, Task<Socket>>? socketConnector,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentOutOfRangeException.ThrowIfNegative(keepAliveSeconds);
        if (endpoint.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint.Port, "The port must be in the range 1–65535.");
        }

        var policy = options ?? PrivateNetworkPolicyOptions.Default;
        policy.ThrowIfInvalid();

        var host = StripBrackets(endpoint.Host);
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new PrivateNetworkBlockedException(endpoint.Host ?? "", null, "denied_empty_host",
                "The private network policy blocked a connection without a host name.");
        }

        IPAddress[] addresses;
        if (TryParseHostIp(host, out var literal, out var hadTrailingDot, out var hadZoneId))
        {
            if (hadTrailingDot)
            {
                throw new PrivateNetworkBlockedException(host, literal, "denied_trailing_dot_ip",
                    $"The private network policy blocked an IP literal with a trailing dot ('{host}').");
            }

            if (hadZoneId && (!policy.AllowLinkLocal || !literal.IsIPv6LinkLocal))
            {
                throw new PrivateNetworkBlockedException(host, literal, "denied_zone_id",
                    $"The private network policy blocked an IPv6 zone identifier in '{host}'.");
            }

            addresses = [literal];
        }
        else
        {
            if (!policy.AllowLoopback && IsLoopbackHostName(host))
            {
                throw new PrivateNetworkBlockedException(host, null, "denied_loopback",
                    $"The private network policy blocked the connection to loopback host '{host}' (AllowLoopback = false).");
            }

            addresses = dnsResolver is not null
                ? await dnsResolver(host, cancellationToken).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }

        if (addresses is null || addresses.Length == 0)
        {
            throw new PrivateNetworkBlockedException(host, null, "denied_dns_empty",
                $"The private network policy blocked the connection to '{host}': DNS returned no IP address.");
        }

        // Fail-closed: every single address in the DNS answer must satisfy the policy before any socket is opened.
        // IPv4-mapped IPv6 addresses (::ffff:127.0.0.1) are unwrapped to IPv4 for the socket connection as well; otherwise
        // Socket(InterNetworkV6) without DualMode would fail with AddressNotAvailable.
        var validated = new List<IPAddress>(addresses.Length);
        var seen = new HashSet<IPAddress>();
        foreach (var candidate in addresses)
        {
            if (candidate is null)
            {
                throw new PrivateNetworkBlockedException(host, null, "denied_dns_invalid",
                    $"The private network policy blocked the connection to '{host}': empty entry in the DNS result.");
            }

            var decision = EvaluateValidated(candidate, policy);
            if (!decision.Allowed)
            {
                throw new PrivateNetworkBlockedException(host, candidate, decision.Reason,
                    $"The private network policy blocked the connection to '{host}' (IP address {candidate}: {decision.Reason}).");
            }

            var connectAddress = candidate.IsIPv4MappedToIPv6 ? candidate.MapToIPv4() : candidate;
            if (seen.Add(connectAddress))
            {
                validated.Add(connectAddress);
            }
        }

        var connect = socketConnector ?? ProviderConnections.ConnectSocketAsync;
        Exception? lastFailure = null;
        for (var i = 0; i < validated.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var socket = await connect(new IPEndPoint(validated[i], endpoint.Port), keepAliveSeconds, cancellationToken).ConfigureAwait(false);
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
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                lastFailure = ex;
            }
        }

        throw lastFailure ?? new SocketException((int)SocketError.HostUnreachable);
    }

    internal static bool TryParseHostIp(string host, out IPAddress address, out bool hadTrailingDot, out bool hadZoneId)
    {
        hadTrailingDot = false;
        hadZoneId = false;
        var trimmed = StripBrackets(host);
        if (string.IsNullOrEmpty(trimmed))
        {
            address = IPAddress.None;
            return false;
        }

        // RFC 6874: an IPv6 zone in a URI encodes the '%' character as '%25' (e.g. fe80::1%254); restore the single '%' before parsing.
        var candidate = trimmed;
        if (candidate.Contains(':') && candidate.Contains("%25", StringComparison.Ordinal))
        {
            candidate = candidate.Replace("%25", "%", StringComparison.Ordinal);
        }

        var percentIndex = candidate.IndexOf('%');
        if (percentIndex >= 0)
        {
            hadZoneId = true;
        }

        if (IPAddress.TryParse(candidate, out var parsed))
        {
            address = parsed;
            return true;
        }

        // IPv4 literal with a trailing dot (e.g. 169.254.169.254., 8.8.8.8., 0177.0.0.1.): checked after stripping the trailing dots.
        if (candidate.EndsWith('.'))
        {
            var withoutDots = candidate.TrimEnd('.');
            if (withoutDots.Length > 0 && !withoutDots.Contains(':') && IPAddress.TryParse(withoutDots, out var dottedIp))
            {
                hadTrailingDot = true;
                address = dottedIp;
                return true;
            }
        }

        address = IPAddress.None;
        return false;
    }

    internal static string StripBrackets(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return "";
        }

        var trimmed = host.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']'
            ? trimmed[1..^1]
            : trimmed;
    }

    private static bool IsLoopbackHostName(string host)
    {
        var trimmed = host.TrimEnd('.');
        return trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIpv4CloudMetadata(byte b0, byte b1, byte b2, byte b3) =>
        (b0 == 169 && b1 == 254 && (
            (b2 == 169 && b3 is 254 or 253 or 251 or 250 or 249 or 123)
            || (b2 == 170 && b3 is 2 or 23)))
        || (b0 == 100 && b1 == 100 && b2 == 100 && b3 == 200)
        || (b0 == 168 && b1 == 63 && b2 == 129 && b3 == 16);

    private static bool IsIpv6CloudMetadata(ReadOnlySpan<byte> span)
    {
        // The whole AWS EC2/EKS IPv6 IMDS and Pod Identity prefix: fd00:ec2::/32 (fd00:ec2::254, fd00:ec2::23, fd00:ec2::253, fd00:ec2::123).
        if (span[0] == 0xFD && span[1] == 0x00 && span[2] == 0x0E && span[3] == 0xC2)
        {
            return true;
        }

        // Link-local IPv6 IMDS: fe80::a9fe:a9fe.
        if (span[0] == 0xFE && span[1] == 0x80
            && IsAllZeros(span.Slice(2, 10))
            && span[12] == 169 && span[13] == 254 && span[14] == 169 && span[15] == 254)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts the embedded IPv4 bytes from IPv6 translation prefixes: NAT64 (<c>64:ff9b::/96</c>, <c>64:ff9b:1::/48</c>),
    /// IPv4-translated SIIT (<c>::ffff:0:0:0/96</c>), deprecated IPv4-compatible (<c>::/96</c> except <c>::1</c>),
    /// 6to4 (<c>2002::/16</c>) and Teredo (<c>2001:0000::/32</c>).
    /// </summary>
    private static bool TryExtractTranslatedIpv4(ReadOnlySpan<byte> span, out byte b0, out byte b1, out byte b2, out byte b3)
    {
        // NAT64 well-known (64:ff9b::/96) and NAT64 local-use (64:ff9b:1::/48): the last 4 bytes carry the IPv4 address.
        if (span[0] == 0x00 && span[1] == 0x64 && span[2] == 0xFF && span[3] == 0x9B
            && ((IsAllZeros(span.Slice(4, 8))) || (span[4] == 0x00 && span[5] == 0x01)))
        {
            b0 = span[12];
            b1 = span[13];
            b2 = span[14];
            b3 = span[15];
            return true;
        }

        // IPv4-translated SIIT (::ffff:0:0:0/96): 0..7 = 0, 8..9 = FF FF, 10..11 = 00 00, 12..15 = IPv4.
        if (IsAllZeros(span[..8]) && span[8] == 0xFF && span[9] == 0xFF && span[10] == 0x00 && span[11] == 0x00)
        {
            b0 = span[12];
            b1 = span[13];
            b2 = span[14];
            b3 = span[15];
            return true;
        }

        // Deprecated IPv4-compatible (::/96 except :: and ::1).
        if (IsAllZeros(span[..12]) && !IsIpv6Loopback(span))
        {
            b0 = span[12];
            b1 = span[13];
            b2 = span[14];
            b3 = span[15];
            return true;
        }

        // 6to4 (2002::/16): bytes 2..5 carry the IPv4 address.
        if (span[0] == 0x20 && span[1] == 0x02)
        {
            b0 = span[2];
            b1 = span[3];
            b2 = span[4];
            b3 = span[5];
            return true;
        }

        // Teredo (2001:0000::/32): bytes 12..15 XOR 0xFF carry the client's IPv4 address.
        if (span[0] == 0x20 && span[1] == 0x01 && span[2] == 0x00 && span[3] == 0x00)
        {
            b0 = (byte)(span[12] ^ 0xFF);
            b1 = (byte)(span[13] ^ 0xFF);
            b2 = (byte)(span[14] ^ 0xFF);
            b3 = (byte)(span[15] ^ 0xFF);
            return true;
        }

        b0 = b1 = b2 = b3 = 0;
        return false;
    }

    private static bool IsAllZeros(ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIpv6Loopback(ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < 15; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        return bytes[15] == 1;
    }

    private static bool MatchesAdditionalNetwork(IPAddress normalized, ReadOnlySpan<byte> rawBytes, PrivateNetworkPolicyOptions policy)
    {
        if (policy.AdditionalAllowedNetworks is not { Count: > 0 } networks)
        {
            return false;
        }

        // For IPv6, drop the ScopeId before IPNetwork.Contains so that the prefix is compared on the address bits alone.
        var lookup = normalized.AddressFamily == AddressFamily.InterNetworkV6 && normalized.ScopeId != 0
            ? new IPAddress(rawBytes)
            : normalized;

        for (var i = 0; i < networks.Count; i++)
        {
            if (networks[i].Contains(lookup))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Factory and <see cref="IHttpClientBuilder"/> extensions for private network transport: disables automatic HTTP
/// redirects (<c>AllowAutoRedirect = false</c>), the system proxy (<c>UseProxy = false</c>) and cookies
/// (<c>UseCookies = false</c>), blocks HTTP/3 (QUIC/UDP bypasses <c>ConnectCallback</c>), sets periodic refresh of the connection
/// pool and attaches <see cref="PrivateNetworkPolicy.ConnectAsync"/> with a guard on every request.
/// </summary>
public static class PrivateNetworkHttp
{
    /// <summary>Provider setting key in <c>Providers:x:Settings</c> that enables private network transport (<c>true</c>/<c>false</c>).</summary>
    public const string ProviderSettingKey = "PrivateNetwork";

    /// <summary>Setting key in <c>Providers:x:Settings</c>: <see cref="PrivateNetworkPolicyOptions.AllowLoopback"/>.</summary>
    public const string AllowLoopbackSettingKey = "PrivateNetworkAllowLoopback";

    /// <summary>Setting key in <c>Providers:x:Settings</c>: <see cref="PrivateNetworkPolicyOptions.AllowRfc1918"/>.</summary>
    public const string AllowRfc1918SettingKey = "PrivateNetworkAllowRfc1918";

    /// <summary>Setting key in <c>Providers:x:Settings</c>: <see cref="PrivateNetworkPolicyOptions.AllowUniqueLocal"/>.</summary>
    public const string AllowUniqueLocalSettingKey = "PrivateNetworkAllowUniqueLocal";

    /// <summary>Setting key in <c>Providers:x:Settings</c>: <see cref="PrivateNetworkPolicyOptions.AllowCarrierGradeNat"/>.</summary>
    public const string AllowCarrierGradeNatSettingKey = "PrivateNetworkAllowCarrierGradeNat";

    /// <summary>Setting key in <c>Providers:x:Settings</c>: <see cref="PrivateNetworkPolicyOptions.AllowLinkLocal"/>.</summary>
    public const string AllowLinkLocalSettingKey = "PrivateNetworkAllowLinkLocal";

    /// <summary>Setting key in <c>Providers:x:Settings</c>: list of additional CIDR networks separated by commas or semicolons.</summary>
    public const string AllowedCidrsSettingKey = "PrivateNetworkAllowedCidrs";

    /// <summary>
    /// Reserved name prefix of internal private network clients (<see cref="CreatePrivateClientName"/>),
    /// disjoint from ordinary provider names in <c>Ziarno:Providers</c>.
    /// </summary>
    public const string PrivateClientNamePrefix = "ziarno-internal-private-";

    internal const string RerankerPrivateClientName = "ziarno-rerank-private";

    internal const string ReservedProviderRerankPrivateName = "rerank-private";

    internal const string ReservedProviderPrivatePrefix = "internal-private-";

    /// <summary>
    /// Creates a complete <see cref="HttpMessageHandler"/> chain ready for <c>new HttpClient(...)</c>: a guard on every request
    /// (blocking HTTP/3, <c>RequestVersionOrHigher</c> and <c>UserInfo</c>, also on pooled keep-alive connections) wrapping a
    /// <see cref="SocketsHttpHandler"/> without proxy, redirects or cookies and with DNS pinning.
    /// </summary>
    public static HttpMessageHandler CreateMessageHandler(PrivateNetworkPolicyOptions? options = null, int keepAliveSeconds = 15)
    {
        var policy = options ?? PrivateNetworkPolicyOptions.Default;
        var primary = CreateHandler(policy, keepAliveSeconds);
        return new PrivateNetworkRequestGuardHandler(policy, configuredPrimaryHandler: true) { InnerHandler = primary };
    }

    /// <summary>
    /// Creates a bare <see cref="SocketsHttpHandler"/> secured with the private network policy (no proxy, no
    /// redirects, no cookies, with DNS pinning and keep-alive). Note: <c>SocketsHttpHandler</c> itself invokes
    /// <c>ConnectCallback</c> only when it opens a new TCP connection (this does not cover HTTP/3 or rechecking
    /// <c>UserInfo</c> on an open keep-alive socket) — for a direct <c>new HttpClient(...)</c> use
    /// <see cref="CreateMessageHandler"/>, and in DI use <see cref="ConfigurePrivateNetwork"/>.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(PrivateNetworkPolicyOptions? options = null, int keepAliveSeconds = 15) =>
        ConfigureHandler(new SocketsHttpHandler(), options, keepAliveSeconds);

    /// <summary>
    /// Configures an existing <see cref="SocketsHttpHandler"/> in place (keeping, for example, custom <c>SslOptions</c> for an
    /// internal CA on the local network). The limitations are the same as for <see cref="CreateHandler"/>.
    /// </summary>
    public static SocketsHttpHandler ConfigureHandler(SocketsHttpHandler handler, PrivateNetworkPolicyOptions? options = null, int keepAliveSeconds = 15)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfNegative(keepAliveSeconds);
        var policy = options ?? PrivateNetworkPolicyOptions.Default;
        policy.ThrowIfInvalid();
        ApplyToHandler(handler, policy, () => keepAliveSeconds);
        return handler;
    }

    /// <summary>
    /// Configures a named HTTP client in DI (<c>IHttpClientBuilder</c>) to work only within a private network (for example local model
    /// APIs, TEI, Qdrant, Neo4j). Keeps custom <c>SslOptions</c> on <see cref="SocketsHttpHandler"/>, disables the proxy,
    /// redirects and cookies, blocks HTTP/3 and adds a guard on every request. When <paramref name="keepAliveSeconds"/>
    /// is <see langword="null"/>, it reads <c>Ziarno:Transport:KeepAliveSeconds</c> from DI (without <c>AddZiarno()</c> it uses 15 s).
    /// </summary>
    public static IHttpClientBuilder ConfigurePrivateNetwork(
        this IHttpClientBuilder builder,
        PrivateNetworkPolicyOptions? options = null,
        int? keepAliveSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (keepAliveSeconds is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keepAliveSeconds), keepAliveSeconds, "KeepAliveSeconds must not be negative.");
        }

        var policy = options ?? PrivateNetworkPolicyOptions.Default;
        policy.ThrowIfInvalid();
        Func<IServiceProvider, int> resolver = keepAliveSeconds is { } explicitSeconds
            ? _ => explicitSeconds
            : static sp => ResolveZiarnoKeepAliveSeconds(sp);
        return ConfigurePrivateNetworkCore(builder, policy, resolver);
    }

    private static IHttpClientBuilder ConfigurePrivateNetworkCore(
        IHttpClientBuilder builder,
        PrivateNetworkPolicyOptions policy,
        Func<IServiceProvider, int> keepAliveResolver)
    {
        builder.Services.Configure<HttpClientFactoryOptions>(builder.Name, factoryOptions =>
        {
            factoryOptions.HttpMessageHandlerBuilderActions.Add(messageHandlerBuilder =>
            {
                var services = messageHandlerBuilder.Services;
                int KeepAlive() => keepAliveResolver(services);

                if (messageHandlerBuilder.PrimaryHandler is SocketsHttpHandler existing)
                {
                    ApplyToHandler(existing, policy, KeepAlive);
                }
                else
                {
                    messageHandlerBuilder.PrimaryHandler = ConfigureHandlerWithResolver(new SocketsHttpHandler(), policy, KeepAlive);
                }

                // Remove a previous guard, if any (repeated ConfigurePrivateNetwork), and add a fresh one
                // with a consistent policy.
                for (var i = messageHandlerBuilder.AdditionalHandlers.Count - 1; i >= 0; i--)
                {
                    if (messageHandlerBuilder.AdditionalHandlers[i] is PrivateNetworkRequestGuardHandler)
                    {
                        messageHandlerBuilder.AdditionalHandlers.RemoveAt(i);
                    }
                }

                messageHandlerBuilder.AdditionalHandlers.Add(new PrivateNetworkRequestGuardHandler(policy, configuredPrimaryHandler: true));
            });
        });

        return builder;
    }

    /// <summary>
    /// Creates a deterministic name for a private HTTP client (<c>ziarno-internal-private-&lt;purpose&gt;[-&lt;fingerprint&gt;]</c>),
    /// which isolates the connection pool of a custom policy without colliding with <c>Ziarno:Providers</c> provider names.
    /// </summary>
    public static string CreatePrivateClientName(string purpose, PrivateNetworkPolicyOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        var trimmed = purpose.Trim();
        if (options is null)
        {
            return PrivateClientNamePrefix + trimmed;
        }

        options.ThrowIfInvalid();
        return $"{PrivateClientNamePrefix}{trimmed}-{options.ComputeFingerprint()}";
    }

    /// <summary>
    /// Verifies, fail-closed, that the given named client in <paramref name="httpClientFactory"/> has the private network guard
    /// attached with exactly the expected policy (prevents silently running on an HTTP client that is not hardened).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static void VerifyClientHardened(IHttpClientFactory httpClientFactory, string clientName, PrivateNetworkPolicyOptions? expectedPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);
        var expected = expectedPolicy ?? PrivateNetworkPolicyOptions.Default;
        expected.ThrowIfInvalid();

        if (httpClientFactory is not IHttpMessageHandlerFactory handlerFactory)
        {
            throw new InvalidOperationException(
                $"HTTP client '{clientName}' with PrivateNetwork = true requires a factory that supports IHttpMessageHandlerFactory, "
                + "configured by AddZiarno() or ConfigurePrivateNetwork().");
        }

        using var root = handlerFactory.CreateHandler(clientName);
        PrivateNetworkRequestGuardHandler? guard = null;
        HttpMessageHandler? current = root;
        while (current is DelegatingHandler delegating)
        {
            if (delegating is PrivateNetworkRequestGuardHandler found)
            {
                guard = found;
            }

            current = delegating.InnerHandler;
        }

        if (guard is null || current is not SocketsHttpHandler sockets || sockets.ConnectCallback is null
            || sockets.AllowAutoRedirect || sockets.UseProxy)
        {
            throw new InvalidOperationException(
                $"HTTP client '{clientName}' is not hardened for PrivateNetwork = true — "
                + "register AddZiarno() (for the default policy) or "
                + $"services.AddHttpClient(\"{clientName}\").ConfigurePrivateNetwork(policy).");
        }

        if (!guard.Policy.Equals(expected))
        {
            throw new InvalidOperationException(
                $"HTTP client '{clientName}' has a different private network policy than expected — "
                + "register a dedicated client with ConfigurePrivateNetwork(policy).");
        }
    }

    /// <summary>
    /// Reads and validates the provider's <c>Settings:PrivateNetwork*</c> settings. When <c>PrivateNetwork</c> is disabled
    /// (<see langword="false"/> or absent), returns <paramref name="policy"/> = <see langword="null"/> but still reports syntax errors
    /// in the subordinate <c>PrivateNetwork*</c> keys, misspelled key names and invalid CIDR networks.
    /// </summary>
    public static bool TryParseProviderPolicy(
        ProviderOptions options,
        out PrivateNetworkPolicyOptions? policy,
        out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();
        policy = null;

        // Misspelled Settings:PrivateNetwork* keys (e.g. PrivateNetworkLoopback instead of PrivateNetworkAllowLoopback)
        // are reported fail-closed, so that default flags are never left in place silently.
        foreach (var key in options.Settings.Keys)
        {
            if (key.StartsWith(ProviderSettingKey, StringComparison.OrdinalIgnoreCase) && !IsKnownPrivateNetworkSettingKey(key))
            {
                problems.Add($"Settings:{key} is not a recognized private network setting.");
            }
        }

        var enabled = false;
        if (TryGetTrimmedSetting(options, ProviderSettingKey, out var rawEnabled))
        {
            if (bool.TryParse(rawEnabled, out var parsedEnabled))
            {
                enabled = parsedEnabled;
            }
            else
            {
                problems.Add($"Settings:{ProviderSettingKey} '{rawEnabled}' — allowed values are true and false.");
            }
        }

        var allowLoopback = ParseBoolSetting(options, AllowLoopbackSettingKey, defaultValue: true, problems);
        var allowRfc1918 = ParseBoolSetting(options, AllowRfc1918SettingKey, defaultValue: true, problems);
        var allowUniqueLocal = ParseBoolSetting(options, AllowUniqueLocalSettingKey, defaultValue: true, problems);
        var allowCgnat = ParseBoolSetting(options, AllowCarrierGradeNatSettingKey, defaultValue: false, problems);
        var allowLinkLocal = ParseBoolSetting(options, AllowLinkLocalSettingKey, defaultValue: false, problems);
        var additionalNetworks = ParseCidrsSetting(options, AllowedCidrsSettingKey, problems);

        var candidate = new PrivateNetworkPolicyOptions
        {
            AllowLoopback = allowLoopback,
            AllowRfc1918 = allowRfc1918,
            AllowUniqueLocal = allowUniqueLocal,
            AllowCarrierGradeNat = allowCgnat,
            AllowLinkLocal = allowLinkLocal,
            AdditionalAllowedNetworks = additionalNetworks,
        };

        var candidateErrors = candidate.Validate();
        if (candidateErrors.Count > 0)
        {
            problems.AddRange(candidateErrors);
        }

        if (!enabled)
        {
            errors = problems;
            return problems.Count == 0;
        }

        if (problems.Count > 0)
        {
            errors = problems;
            return false;
        }

        ValidateProviderEndpoints(options, candidate, problems);
        if (problems.Count > 0)
        {
            errors = problems;
            return false;
        }

        policy = candidate;
        errors = [];
        return true;
    }

    internal static void ValidateProvider(string providerName, ProviderOptions options, bool isReferenced, List<string> errors)
    {
        if (providerName.Equals(ReservedProviderRerankPrivateName, StringComparison.OrdinalIgnoreCase)
            || providerName.StartsWith(ReservedProviderPrivatePrefix, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Providers:{providerName}: the name collides with a reserved name of Ziarno's internal private network client.");
        }

        var hasAnyPrivateKey = HasAnyPrivateNetworkSetting(options);
        if (!hasAnyPrivateKey)
        {
            return;
        }

        if (!TryParseProviderPolicy(options, out _, out var problems) && (isReferenced || hasAnyPrivateKey))
        {
            foreach (var problem in problems)
            {
                errors.Add($"Providers:{providerName}: {problem}");
            }
        }
    }

    internal static void ApplyToHandler(
        SocketsHttpHandler handler,
        PrivateNetworkPolicyOptions? defaultPolicy,
        Func<int> keepAliveSeconds)
    {
        var effectivePolicy = defaultPolicy ?? PrivateNetworkPolicyOptions.Default;
        handler.AllowAutoRedirect = false;
        handler.UseProxy = false;
        handler.UseCookies = false;
        if (handler.PooledConnectionLifetime == Timeout.InfiniteTimeSpan
            || handler.PooledConnectionLifetime > effectivePolicy.PooledConnectionLifetime)
        {
            handler.PooledConnectionLifetime = effectivePolicy.PooledConnectionLifetime;
        }

        ProviderConnections.SetConnectCallback(handler, (context, cancellationToken) =>
        {
            if (context.InitialRequestMessage is { } request)
            {
                ValidateHttpRequest(request, effectivePolicy);
            }

            return PrivateNetworkPolicy.ConnectAsync(context.DnsEndPoint, effectivePolicy, keepAliveSeconds(), cancellationToken);
        });
    }

    private static SocketsHttpHandler ConfigureHandlerWithResolver(
        SocketsHttpHandler handler,
        PrivateNetworkPolicyOptions policy,
        Func<int> keepAliveSeconds)
    {
        ApplyToHandler(handler, policy, keepAliveSeconds);
        return handler;
    }

    internal static void ValidateHttpRequest(HttpRequestMessage request, PrivateNetworkPolicyOptions policy)
    {
        var host = request.RequestUri is { IsAbsoluteUri: true } abs ? abs.DnsSafeHost : "";

        // HTTP/3 (QUIC/UDP) does not invoke SocketsHttpHandler.ConnectCallback and would bypass DNS pinning and the IP filter entirely.
        if (request.Version >= HttpVersion.Version30)
        {
            throw new PrivateNetworkBlockedException(host, null, "denied_http3",
                "The private network policy rejected an HTTP/3 request (QUIC/UDP bypasses DNS pinning in ConnectCallback).");
        }

        if (request.VersionPolicy == HttpVersionPolicy.RequestVersionOrHigher)
        {
            throw new PrivateNetworkBlockedException(host, null, "denied_http3_upgrade",
                "The private network policy rejected HttpVersionPolicy.RequestVersionOrHigher (risk of a silent switch to HTTP/3/QUIC through Alt-Svc).");
        }

        if (PrivateNetworkPolicy.ValidateEndpointUri(request.RequestUri, policy) is { } problem)
        {
            throw new PrivateNetworkBlockedException(host, null, "denied_uri",
                $"The private network policy rejected the request: {problem}.");
        }
    }

    internal static bool HasOwnPrimaryHardening(IList<DelegatingHandler> handlers)
    {
        for (var i = 0; i < handlers.Count; i++)
        {
            if (handlers[i] is PrivateNetworkRequestGuardHandler { ConfiguredPrimaryHandler: true })
            {
                return true;
            }
        }

        return false;
    }

    internal static int ResolveZiarnoKeepAliveSeconds(IServiceProvider? services) =>
        services?.GetService(typeof(IOptions<ZiarnoOptions>)) is IOptions<ZiarnoOptions> options
            ? Math.Max(0, options.Value.Transport.KeepAliveSeconds)
            : 15;

    private static bool IsKnownPrivateNetworkSettingKey(string key) =>
        key.Equals(ProviderSettingKey, StringComparison.OrdinalIgnoreCase)
        || key.Equals(AllowLoopbackSettingKey, StringComparison.OrdinalIgnoreCase)
        || key.Equals(AllowRfc1918SettingKey, StringComparison.OrdinalIgnoreCase)
        || key.Equals(AllowUniqueLocalSettingKey, StringComparison.OrdinalIgnoreCase)
        || key.Equals(AllowCarrierGradeNatSettingKey, StringComparison.OrdinalIgnoreCase)
        || key.Equals(AllowLinkLocalSettingKey, StringComparison.OrdinalIgnoreCase)
        || key.Equals(AllowedCidrsSettingKey, StringComparison.OrdinalIgnoreCase);

    private static bool HasAnyPrivateNetworkSetting(ProviderOptions options)
    {
        foreach (var key in options.Settings.Keys)
        {
            if (key.StartsWith(ProviderSettingKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateProviderEndpoints(ProviderOptions options, PrivateNetworkPolicyOptions policy, List<string> problems)
    {
        // Vertex always connects to Google Cloud (it ignores Endpoint and fetches an OAuth token from oauth2.googleapis.com).
        if (string.Equals(options.Type, "Vertex", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"Settings:{ProviderSettingKey}=true is not supported for the Vertex provider (it always connects to Google cloud services).");
            return;
        }

        var endpoint = options.Endpoint?.Trim();
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            if (string.Equals(options.Type, "Ollama", StringComparison.OrdinalIgnoreCase))
            {
                if (PrivateNetworkPolicy.ValidateEndpointUri(new Uri("http://localhost:11434"), policy) is { } defaultProblem)
                {
                    problems.Add($"default Ollama Endpoint (http://localhost:11434): {defaultProblem}.");
                }
            }
            else
            {
                problems.Add($"Settings:{ProviderSettingKey}=true requires an explicit Endpoint in a private network.");
            }
        }
        else if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            problems.Add($"Endpoint '{endpoint}' is not a valid URL.");
        }
        else if (PrivateNetworkPolicy.ValidateEndpointUri(uri, policy) is { } endpointProblem)
        {
            problems.Add(endpointProblem + ".");
        }

        if (TryGetTrimmedSetting(options, "TranscriptionEndpoint", out var transcriptionEndpoint))
        {
            if (!Uri.TryCreate(transcriptionEndpoint, UriKind.Absolute, out var sttUri))
            {
                problems.Add($"Settings:TranscriptionEndpoint '{transcriptionEndpoint}' is not a valid URL.");
            }
            else if (PrivateNetworkPolicy.ValidateEndpointUri(sttUri, policy) is { } sttProblem)
            {
                problems.Add($"Settings:TranscriptionEndpoint: {sttProblem}.");
            }
        }

        if (TryGetTrimmedSetting(options, "LiveEndpoint", out var liveEndpoint))
        {
            if (!Uri.TryCreate(liveEndpoint, UriKind.Absolute, out var liveUri))
            {
                problems.Add($"Settings:LiveEndpoint '{liveEndpoint}' is not a valid URL.");
            }
            else if (PrivateNetworkPolicy.ValidateWebSocketOrHttpUri(liveUri, policy, requireWebSocketScheme: false) is { } liveProblem)
            {
                problems.Add($"Settings:LiveEndpoint: {liveProblem}.");
            }
        }

        if (TryGetTrimmedSetting(options, "AuthTokensEndpoint", out var authTokensEndpoint))
        {
            if (!Uri.TryCreate(authTokensEndpoint, UriKind.Absolute, out var authUri))
            {
                problems.Add($"Settings:AuthTokensEndpoint '{authTokensEndpoint}' is not a valid URL.");
            }
            else if (PrivateNetworkPolicy.ValidateEndpointUri(authUri, policy) is { } authProblem)
            {
                problems.Add($"Settings:AuthTokensEndpoint: {authProblem}.");
            }
        }
    }

    private static bool TryGetTrimmedSetting(ProviderOptions options, string key, out string value)
    {
        if (options.Settings.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            value = raw.Trim();
            return true;
        }

        value = "";
        return false;
    }

    private static bool ParseBoolSetting(ProviderOptions options, string key, bool defaultValue, List<string> problems)
    {
        if (!TryGetTrimmedSetting(options, key, out var raw))
        {
            return defaultValue;
        }

        if (bool.TryParse(raw, out var parsed))
        {
            return parsed;
        }

        problems.Add($"Settings:{key} '{raw}' — allowed values are true and false.");
        return defaultValue;
    }

    private static IReadOnlyList<IPNetwork>? ParseCidrsSetting(ProviderOptions options, string key, List<string> problems)
    {
        if (!TryGetTrimmedSetting(options, key, out var raw))
        {
            return null;
        }

        var parts = raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return null;
        }

        if (parts.Length > PrivateNetworkPolicyOptions.MaxAdditionalAllowedNetworks)
        {
            problems.Add($"Settings:{key}: at most {PrivateNetworkPolicyOptions.MaxAdditionalAllowedNetworks.ToString(CultureInfo.InvariantCulture)} CIDR networks.");
            return null;
        }

        var result = new List<IPNetwork>(parts.Length);
        foreach (var part in parts)
        {
            if (!IPNetwork.TryParse(part, out var network))
            {
                problems.Add($"Settings:{key}: '{part}' is not valid CIDR notation (e.g. 192.168.50.0/24).");
                continue;
            }

            result.Add(network);
        }

        return result;
    }
}

/// <summary>
/// Request guard in the <see cref="HttpClient"/> pipeline of a private network: verifies every asynchronous and synchronous request
/// (including on pooled keep-alive connections) before it is sent — blocks HTTP/3 (QUIC/UDP), <c>RequestVersionOrHigher</c>,
/// credentials in the URL (<c>user:pass@host</c>), schemes other than http(s) and disallowed IP literals.
/// </summary>
internal sealed class PrivateNetworkRequestGuardHandler(PrivateNetworkPolicyOptions? policy, bool configuredPrimaryHandler = false)
    : DelegatingHandler
{
    internal PrivateNetworkPolicyOptions Policy { get; } = policy ?? PrivateNetworkPolicyOptions.Default;

    internal bool ConfiguredPrimaryHandler { get; } = configuredPrimaryHandler;

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PrivateNetworkHttp.ValidateHttpRequest(request, Policy);
        return base.Send(request, cancellationToken);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PrivateNetworkHttp.ValidateHttpRequest(request, Policy);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// Registry of verified private network policies for <see cref="ZiarnoOptions.Providers"/>, filled by
/// <see cref="ZiarnoOptionsValidator"/> without creating a DI dependency cycle or deadlocks for <see cref="ProviderHttpClientDefaults"/>.
/// </summary>
internal sealed class PrivateNetworkProviderRegistry
{
    private Dictionary<string, PrivateNetworkPolicyOptions>? _policies;

    public bool IsInitialized => Volatile.Read(ref _policies) is not null;

    public void Update(ZiarnoOptions options)
    {
        var snapshot = new Dictionary<string, PrivateNetworkPolicyOptions>(StringComparer.OrdinalIgnoreCase);
        foreach (var (providerName, provider) in options.Providers)
        {
            if (PrivateNetworkHttp.TryParseProviderPolicy(provider, out var policy, out _) && policy is not null)
            {
                snapshot[ProviderContext.HttpClientNameFor(providerName)] = policy;
            }
        }

        Volatile.Write(ref _policies, snapshot);
    }

    public bool TryGetPolicy(string clientName, out PrivateNetworkPolicyOptions? policy)
    {
        var current = Volatile.Read(ref _policies);
        if (current is not null && current.TryGetValue(clientName, out var found))
        {
            policy = found;
            return true;
        }

        policy = null;
        return false;
    }
}
