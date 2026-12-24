using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Private network transport with DNS pinning: classification of IPv4/IPv6/IMDS/EKS/NAT64/SIIT/6to4/Teredo/IPv4-mapped addresses,
/// blocking of HTTP/3 and guarding of the synchronous <c>Send</c>, keep-alive pooling without a <c>UserInfo</c> leak, no redirects and no proxy,
/// fail closed in DI (<c>validateOnStart: false</c>, name collisions, <c>HttpClientHandler</c>), no retries or failover when
/// a connection is blocked, and WebSocket.
/// </summary>
public sealed class PrivateNetworkTransportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Classification_of_IPv4_and_IPv6_addresses_translations_and_the_unconditional_IMDS_block()
    {
        // Allowed by default: loopback, RFC 1918, IPv6 ULA (except fd00:ec2::/32), also IPv4-mapped IPv6 in private ranges.
        Assert.Equal(new PrivateNetworkAddressDecision(true, "loopback"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("127.0.0.1")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "loopback"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("127.255.255.254")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "loopback"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("::1")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "rfc1918"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("10.0.0.1")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "rfc1918"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("172.16.0.1")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "rfc1918"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("172.31.255.254")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "rfc1918"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("192.168.50.10")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "unique_local"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("fc00::1")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "unique_local"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("fd12:3456::1")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "loopback"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "rfc1918"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("::ffff:192.168.50.10")));

        // Rejected by default (including the whole AWS EC2/EKS IPv6 range fd00:ec2::/32 despite AllowUniqueLocal=true).
        string[] defaultDenied =
        [
            "8.8.8.8", "1.1.1.1", "172.15.255.255", "172.32.0.1", "192.0.2.1", "198.51.100.1", "203.0.113.1",
            "0.0.0.0", "0.1.2.3", "224.0.0.1", "255.255.255.255", "100.64.0.1", "169.254.1.1",
            "169.254.169.254", "169.254.170.2", "169.254.170.23", "169.254.169.253", "169.254.169.251",
            "169.254.169.250", "169.254.169.249", "169.254.169.123", "100.100.100.200", "168.63.129.16",
            "::", "ff02::1", "fe80::1", "fe80::a9fe:a9fe", "2001:4860:4860::8888", "2002:0a00:0001::1",
            "2001:0000:4136:e378::1", "64:ff9b::10.0.0.1", "::10.0.0.1",
            "fd00:ec2::254", "fd00:ec2::23", "fd00:ec2::253", "fd00:ec2::123",
            "::ffff:8.8.8.8", "::ffff:169.254.169.254", "::ffff:169.254.170.23", "::ffff:168.63.129.16",
        ];
        foreach (var raw in defaultDenied)
        {
            Assert.False(PrivateNetworkPolicy.IsAllowed(IPAddress.Parse(raw)), $"Address {raw} must be blocked by default.");
        }

        // Unconditional IMDS block, even with AllowLinkLocal, AllowUniqueLocal, AllowCarrierGradeNat and explicit
        // AdditionalAllowedNetworks (including the NAT64 / SIIT / 6to4 / Teredo / IPv4-compatible translation prefixes).
        var permissive = new PrivateNetworkPolicyOptions
        {
            AllowLoopback = true,
            AllowRfc1918 = true,
            AllowUniqueLocal = true,
            AllowCarrierGradeNat = true,
            AllowLinkLocal = true,
            AdditionalAllowedNetworks =
            [
                IPNetwork.Parse("169.254.169.254/32"),
                IPNetwork.Parse("169.254.170.2/32"),
                IPNetwork.Parse("169.254.170.23/32"),
                IPNetwork.Parse("169.254.169.253/32"),
                IPNetwork.Parse("169.254.169.123/32"),
                IPNetwork.Parse("100.100.100.200/32"),
                IPNetwork.Parse("168.63.129.16/32"),
                IPNetwork.Parse("fd00:ec2::/32"),
                IPNetwork.Parse("fe80::a9fe:a9fe/128"),
                IPNetwork.Parse("64:ff9b::/96"),
                IPNetwork.Parse("64:ff9b:1::/48"),
                IPNetwork.Parse("::ffff:0:0:0/96"),
                IPNetwork.Parse("::/96"),
                IPNetwork.Parse("2002::/16"),
                IPNetwork.Parse("2001::/32"),
                IPNetwork.Parse("198.51.100.0/24"),
                IPNetwork.Parse("2001:db8:42::/48"),
            ],
        };

        string[] imds =
        [
            "169.254.169.254", "169.254.170.2", "169.254.170.23", "169.254.169.253", "169.254.169.249",
            "169.254.169.123", "100.100.100.200", "168.63.129.16",
            "fd00:ec2::254", "fd00:ec2::23", "fd00:ec2::253", "fd00:ec2::123", "fe80::a9fe:a9fe",
            "::ffff:169.254.169.254", "64:ff9b::169.254.169.254", "64:ff9b:1::169.254.170.23",
            "::ffff:0:169.254.169.254", "::169.254.169.254", "2002:a9fe:a9fe::1",
            // Teredo with an encoded (XOR 0xFF) 169.254.169.254 => 0x56 0x01 0x56 0x01
            "2001:0000:4136:e378:8000:63bf:5601:5601",
        ];
        foreach (var raw in imds)
        {
            var decision = PrivateNetworkPolicy.Evaluate(IPAddress.Parse(raw), permissive);
            Assert.False(decision.Allowed, $"IMDS {raw} must always be blocked.");
            Assert.Equal("denied_cloud_metadata", decision.Reason);
        }

        // An IPv6 ScopeId must not bypass the IMDS block or break the AdditionalAllowedNetworks check.
        var scopedImds = IPAddress.Parse("fd00:ec2::23");
        scopedImds.ScopeId = 7;
        Assert.Equal(new PrivateNetworkAddressDecision(false, "denied_cloud_metadata"), PrivateNetworkPolicy.Evaluate(scopedImds, permissive));

        var scopedAllowed = IPAddress.Parse("2001:db8:42::9");
        scopedAllowed.ScopeId = 3;
        Assert.Equal(new PrivateNetworkAddressDecision(true, "additional_allowed_network"), PrivateNetworkPolicy.Evaluate(scopedAllowed, permissive));

        // Opt-in CGNAT, link-local and an additional network work for ordinary addresses outside IMDS.
        Assert.Equal(new PrivateNetworkAddressDecision(true, "cgnat"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("100.64.0.1"), permissive));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "link_local"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("169.254.1.10"), permissive));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "link_local"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("fe80::1"), permissive));
        Assert.Equal(new PrivateNetworkAddressDecision(true, "additional_allowed_network"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("198.51.100.42"), permissive));

        // Opt-out blocks the individual classes.
        var restrictive = new PrivateNetworkPolicyOptions { AllowLoopback = false, AllowRfc1918 = false, AllowUniqueLocal = false };
        Assert.Equal(new PrivateNetworkAddressDecision(false, "denied_loopback"), PrivateNetworkPolicy.Evaluate(IPAddress.Loopback, restrictive));
        Assert.Equal(new PrivateNetworkAddressDecision(false, "denied_rfc1918"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("10.1.2.3"), restrictive));
        Assert.Equal(new PrivateNetworkAddressDecision(false, "denied_unique_local"), PrivateNetworkPolicy.Evaluate(IPAddress.Parse("fd00::1"), restrictive));

        // Overly wide masks (/0, /1, /7 for IPv4; /1, /15 for IPv6), an IPv4-mapped CIDR and a ScopeId in BaseAddress are rejected.
        foreach (var badCidr in new[] { "0.0.0.0/0", "0.0.0.0/1", "128.0.0.0/1", "10.0.0.0/7", "::/0", "::/1", "2000::/15", "::ffff:10.0.0.0/104" })
        {
            Assert.Throws<ArgumentException>(() => PrivateNetworkPolicy.Evaluate(IPAddress.Loopback, new PrivateNetworkPolicyOptions
            {
                AdditionalAllowedNetworks = [IPNetwork.Parse(badCidr)],
            }));
        }

        var scopedNetBase = IPAddress.Parse("2001:db8::");
        scopedNetBase.ScopeId = 5;
        Assert.Throws<ArgumentException>(() => PrivateNetworkPolicy.Evaluate(IPAddress.Loopback, new PrivateNetworkPolicyOptions
        {
            AdditionalAllowedNetworks = [new IPNetwork(scopedNetBase, 32)],
        }));

        // IP literals with a trailing dot, and an IPv6 zone %25 outside link-local or without AllowLinkLocal, are rejected statically.
        Assert.NotNull(PrivateNetworkPolicy.ValidateEndpointUri(new Uri("http://169.254.169.254./")));
        Assert.NotNull(PrivateNetworkPolicy.ValidateEndpointUri(new Uri("http://8.8.8.8./")));
        Assert.NotNull(PrivateNetworkPolicy.ValidateEndpointUri(new Uri("http://127.0.0.1./")));
        Assert.NotNull(PrivateNetworkPolicy.ValidateEndpointUri(new Uri("http://[fe80::1%254]:8080/")));
        Assert.Null(PrivateNetworkPolicy.ValidateEndpointUri(new Uri("http://[fe80::1%254]:8080/"), new PrivateNetworkPolicyOptions { AllowLinkLocal = true }));
        Assert.NotNull(PrivateNetworkPolicy.ValidateEndpointUri(new Uri("http://[fd00::1%254]:8080/"), new PrivateNetworkPolicyOptions { AllowLinkLocal = true }));

        // Defensive copy and structural equality of the record.
        var mutable = new List<IPNetwork> { IPNetwork.Parse("198.51.100.0/24") };
        var p1 = new PrivateNetworkPolicyOptions { AdditionalAllowedNetworks = mutable };
        mutable.Add(IPNetwork.Parse("203.0.113.0/24"));
        var p2 = new PrivateNetworkPolicyOptions { AdditionalAllowedNetworks = [IPNetwork.Parse("198.51.100.0/24")] };
        Assert.Equal(p2, p1);
        Assert.Equal(p2.GetHashCode(), p1.GetHashCode());
        Assert.False(PrivateNetworkPolicy.IsAllowed(IPAddress.Parse("203.0.113.5"), p1));
    }

    [Fact]
    public async Task DNS_pinning_rejects_mixed_and_empty_answers_and_connects_to_IPv4_mapped_IPv6()
    {
        // 1. Mixed DNS answer [127.0.0.1, 8.8.8.8]: fail closed without opening any socket.
        var socketCalls = 0;
        var mixedEx = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(async () =>
            await PrivateNetworkPolicy.ConnectCoreAsync(
                new DnsEndPoint("mixed.internal", 11434),
                PrivateNetworkPolicyOptions.Default,
                keepAliveSeconds: 15,
                dnsResolver: (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback, IPAddress.Parse("8.8.8.8")]),
                socketConnector: (_, _, _) => { socketCalls++; throw new InvalidOperationException("must not connect"); },
                Ct));
        Assert.Equal(0, socketCalls);
        Assert.Equal(IPAddress.Parse("8.8.8.8"), mixedEx.BlockedAddress);
        Assert.Equal("denied_public_or_disallowed", mixedEx.Reason);

        // 2. Empty DNS answer: fail closed.
        var emptyEx = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(async () =>
            await PrivateNetworkPolicy.ConnectCoreAsync(
                new DnsEndPoint("empty.internal", 11434),
                PrivateNetworkPolicyOptions.Default,
                keepAliveSeconds: 15,
                dnsResolver: (_, _) => Task.FromResult<IPAddress[]>([]),
                socketConnector: (_, _, _) => { socketCalls++; throw new InvalidOperationException("must not connect"); },
                Ct));
        Assert.Equal(0, socketCalls);
        Assert.Equal("denied_dns_empty", emptyEx.Reason);

        // 3. AllowLoopback = false blocks localhost before the DNS call.
        var dnsCalls = 0;
        var loopbackHostEx = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(async () =>
            await PrivateNetworkPolicy.ConnectCoreAsync(
                new DnsEndPoint("api.localhost.", 11434),
                new PrivateNetworkPolicyOptions { AllowLoopback = false },
                keepAliveSeconds: 15,
                dnsResolver: (_, _) => { dnsCalls++; return Task.FromResult<IPAddress[]>([IPAddress.Loopback]); },
                socketConnector: (_, _, _) => throw new InvalidOperationException("must not connect"),
                Ct));
        Assert.Equal(0, dnsCalls);
        Assert.Equal("denied_loopback", loopbackHostEx.Reason);

        // 4. DNS pinning (protection against DNS rebinding), moving on to the second approved private address,
        // and a correct connection to an allowed IPv4-mapped IPv6 address (::ffff:127.0.0.1 -> normalized to IPv4).
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var dnsResolveCount = 0;
        var attemptedEndpoints = new List<IPEndPoint>();

        await using var stream = await PrivateNetworkPolicy.ConnectCoreAsync(
            new DnsEndPoint("rebind.lan", port),
            PrivateNetworkPolicyOptions.Default,
            keepAliveSeconds: 15,
            dnsResolver: (_, _) =>
            {
                dnsResolveCount++;
                return Task.FromResult<IPAddress[]>(dnsResolveCount == 1
                    ? [IPAddress.Parse("10.255.255.254"), IPAddress.Parse("::ffff:127.0.0.1")]
                    : [IPAddress.Parse("8.8.8.8")]);
            },
            socketConnector: async (ep, keepAlive, ct) =>
            {
                attemptedEndpoints.Add(ep);
                if (ep.Address.Equals(IPAddress.Parse("10.255.255.254")))
                {
                    throw new SocketException((int)SocketError.ConnectionRefused);
                }

                return await ProviderConnections.ConnectSocketAsync(ep, keepAlive, ct);
            },
            Ct);

        Assert.Equal(1, dnsResolveCount);
        Assert.Equal([new IPEndPoint(IPAddress.Parse("10.255.255.254"), port), new IPEndPoint(IPAddress.Loopback, port)], attemptedEndpoints);
        Assert.True(stream.CanRead && stream.CanWrite);

        // The direct literal ::ffff:127.0.0.1 also connects without AddressNotAvailable.
        await using var mappedStream = await PrivateNetworkPolicy.ConnectAsync(
            new DnsEndPoint("::ffff:127.0.0.1", port), PrivateNetworkPolicyOptions.Default, keepAliveSeconds: 15, Ct);
        Assert.True(mappedStream.CanRead && mappedStream.CanWrite);
    }

    [Fact]
    public async Task HTTP_keep_alive_client_blocks_UserInfo_HTTP3_and_redirects_guards_synchronous_Send_and_handles_repeated_ConfigurePrivateNetwork()
    {
        var targetHits = 0;
        await using var keepAliveServer = new KeepAliveLoopbackServer(_ =>
        {
            Interlocked.Increment(ref targetHits);
            return "ok";
        });
        await using var redirectServer = new RawHttpLoopbackServer(_ =>
            $"HTTP/1.1 302 Found\r\nLocation: {keepAliveServer.Url}/leaked\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        // 1. CreateMessageHandler: the keep-alive socket is open (request 1 -> 200), and still request 2 with UserInfo,
        // an HTTP/3 request, RequestVersionOrHigher and a synchronous HttpClient.Send are blocked by the guard.
        using (var msgHandler = PrivateNetworkHttp.CreateMessageHandler())
        using (var client = new HttpClient(msgHandler))
        {
            var ok1 = await client.GetStringAsync(new Uri(keepAliveServer.Url + "/first"), Ct);
            Assert.Equal("ok", ok1);
            Assert.Equal(1, Volatile.Read(ref targetHits));

            // The second request, with UserInfo on the same host and port, must be blocked despite the active keep-alive connection in the pool.
            var userInfoEx = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(
                () => client.GetAsync(new Uri($"http://user:pass@127.0.0.1:{keepAliveServer.Port}/second"), Ct));
            Assert.Equal("denied_uri", userInfoEx.Reason);

            // Synchronous Send also goes through the guard.
            using var syncUserInfoReq = new HttpRequestMessage(HttpMethod.Get, $"http://user:pass@127.0.0.1:{keepAliveServer.Port}/sync");
            var syncEx = Assert.Throws<PrivateNetworkBlockedException>(() => client.Send(syncUserInfoReq, Ct));
            Assert.Equal("denied_uri", syncEx.Reason);

            // HTTP/3 and RequestVersionOrHigher (risk of Alt-Svc -> QUIC/UDP bypassing ConnectCallback) are blocked.
            using var h3Req = new HttpRequestMessage(HttpMethod.Get, keepAliveServer.Url + "/h3") { Version = HttpVersion.Version30 };
            var h3Ex = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(() => client.SendAsync(h3Req, Ct));
            Assert.Equal("denied_http3", h3Ex.Reason);

            using var upgradeReq = new HttpRequestMessage(HttpMethod.Get, keepAliveServer.Url + "/upgrade")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
            };
            var upgradeEx = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(() => client.SendAsync(upgradeReq, Ct));
            Assert.Equal("denied_http3_upgrade", upgradeEx.Reason);

            // The 302 redirect is not followed.
            using var redirectResponse = await client.GetAsync(new Uri(redirectServer.Url + "/start"), Ct);
            Assert.Equal(HttpStatusCode.Found, redirectResponse.StatusCode);
            Assert.Equal(1, Volatile.Read(ref targetHits));
        }

        // 2. A second ConfigurePrivateNetwork replaces the previous guard with the latest policy and keeps SslOptions.
        var services = new ServiceCollection();
        var customSsl = new System.Net.Security.SslClientAuthenticationOptions { TargetHost = "lan-ca.internal" };
        services.AddHttpClient("lan-custom")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { SslOptions = customSsl })
            .ConfigurePrivateNetwork(new PrivateNetworkPolicyOptions { AllowLoopback = true })
            .ConfigurePrivateNetwork(new PrivateNetworkPolicyOptions { AllowLoopback = false });
        await using var sp = services.BuildServiceProvider();

        var primary = UnwrapPrimary(sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("lan-custom"));
        var sockets = Assert.IsType<SocketsHttpHandler>(primary);
        Assert.Same(customSsl, sockets.SslOptions);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseProxy);
        Assert.False(sockets.UseCookies);

        var namedClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("lan-custom");
        var blockedBySecondPolicy = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(
            () => namedClient.GetAsync(new Uri(keepAliveServer.Url + "/blocked"), Ct));
        Assert.Equal("denied_uri", blockedBySecondPolicy.Reason);
    }

    [Fact]
    public async Task Ziarno_DI_Settings_PrivateNetwork_validation_no_name_collisions_lazy_validateOnStart_and_no_failover()
    {
        void AssertValidationFails(Action<ZiarnoOptions> configure, string expectedFragment)
        {
            var sc = new ServiceCollection();
            sc.AddZiarno(o =>
            {
                o.FailOnMissingCredentials = false;
                configure(o);
            }).AddOpenAI().AddGoogle().AddOllama();
            using var provider = sc.BuildServiceProvider();
            var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ZiarnoOptions>>().Value);
            Assert.Contains(ex.Failures, f => f.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase));
        }

        // Invalid values, a public IP, IMDS, UserInfo, a missing Endpoint for a cloud provider, a /1 CIDR, a typo in a key, Vertex, a name collision.
        AssertValidationFails(o => o.Providers["p"] = new()
        {
            Type = OllamaProvider.Type,
            Endpoint = "http://127.0.0.1:11434",
            Settings = { ["PrivateNetwork"] = "tak" },
        }, "PrivateNetwork");

        AssertValidationFails(o => o.Providers["p"] = new()
        {
            Type = OllamaProvider.Type,
            Endpoint = "http://127.0.0.1:11434",
            Settings = { ["PrivateNetwork"] = "true", ["PrivateNetworkLoopback"] = "false" },
        }, "is not known|is not a recognized".Split('|')[1]);

        AssertValidationFails(o => o.Providers["p"] = new()
        {
            Type = OllamaProvider.Type,
            Endpoint = "http://127.0.0.1:11434",
            Settings = { ["PrivateNetwork"] = "false", ["PrivateNetworkAllowedCidrs"] = "0.0.0.0/1" },
        }, "/1");

        AssertValidationFails(o => o.Providers["p"] = new()
        {
            Type = OllamaProvider.Type,
            Endpoint = "http://8.8.8.8:11434",
            Settings = { ["PrivateNetwork"] = "true" },
        }, "8.8.8.8");

        AssertValidationFails(o => o.Providers["p"] = new()
        {
            Type = OllamaProvider.Type,
            Endpoint = "http://169.254.169.254./",
            Settings = { ["PrivateNetwork"] = "true" },
        }, "with a trailing dot");

        AssertValidationFails(o => o.Providers["p"] = new()
        {
            Type = GoogleProvider.VertexType,
            Endpoint = "http://127.0.0.1:8080",
            Settings = { ["PrivateNetwork"] = "true" },
        }, "Vertex");

        AssertValidationFails(o => o.Providers["p"] = new()
        {
            Type = GoogleProvider.GeminiApiType,
            Endpoint = "http://127.0.0.1:8080",
            Settings = { ["PrivateNetwork"] = "true", ["LiveEndpoint"] = "wss://8.8.8.8/ws" },
        }, "LiveEndpoint");

        AssertValidationFails(o => o.Providers["rerank-private"] = new()
        {
            Type = OllamaProvider.Type,
            Endpoint = "http://127.0.0.1:11434",
        }, "collides");

        // 1. validateOnStart: false keeps working for clients outside the providers (ziarno-systemone, ziarno-qdrant, ziarno-graph, ziarno-mcp, ziarno-rerank).
        var invalidLazyServices = new ServiceCollection();
        invalidLazyServices.AddZiarno(o => o.Transport.KeepAliveSeconds = -1, validateOnStart: false);
        await using (var invalidLazySp = invalidLazyServices.BuildServiceProvider())
        {
            var factory = invalidLazySp.GetRequiredService<IHttpMessageHandlerFactory>();
            foreach (var nonProvider in new[] { "ziarno-systemone", "ziarno-qdrant", "ziarno-graph", "ziarno-mcp", "ziarno-rerank" })
            {
                using var handler = factory.CreateHandler(nonProvider);
                Assert.NotNull(handler);
            }
        }

        // 2. The provider names "private-ollama" and "private-public" do not collide with the internal prefix:
        // "private-ollama" enforces its own AllowLoopback=false, and "private-public" without PrivateNetwork=true stays an ordinary client.
        var collisionServices = new ServiceCollection();
        collisionServices.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            o.Providers["private-ollama"] = new()
            {
                Type = OllamaProvider.Type,
                Endpoint = "http://10.10.0.5:11434",
                Settings = { ["PrivateNetwork"] = "true", ["PrivateNetworkAllowLoopback"] = "false" },
            };
            o.Providers["private-public"] = new()
            {
                Type = OllamaProvider.Type,
                Endpoint = "http://127.0.0.1:11434",
            };
            o.Models["m1"] = new() { Provider = "private-ollama", Model = "qwen", Local = true };
            o.Models["m2"] = new() { Provider = "private-public", Model = "qwen", Local = true };
            o.Tasks["t1"] = new() { Model = "m1" };
            o.Tasks["t2"] = new() { Model = "m2" };
        }).AddOllama();
        await using (var collisionSp = collisionServices.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true }))
        {
            _ = collisionSp.GetRequiredService<IZiarno>();
            var privateOllamaClient = collisionSp.GetRequiredService<IHttpClientFactory>().CreateClient("ziarno-private-ollama");
            var loopbackDenied = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(
                () => privateOllamaClient.GetAsync("http://127.0.0.1:11434/", Ct));
            Assert.Equal("denied_uri", loopbackDenied.Reason);

            var regularPrimary = Assert.IsType<SocketsHttpHandler>(UnwrapPrimary(
                collisionSp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("ziarno-private-public")));
            Assert.True(regularPrimary.UseProxy);
        }

        // 3. Fail closed for HttpClientHandler on a client with PrivateNetwork = true (never a silent bypass).
        var badHandlerServices = new ServiceCollection();
        badHandlerServices.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            o.Providers["lan"] = new()
            {
                Type = OllamaProvider.Type,
                Endpoint = "http://127.0.0.1:11434",
                Settings = { ["PrivateNetwork"] = "true" },
            };
            o.Models["m"] = new() { Provider = "lan", Model = "qwen", Local = true };
            o.Tasks["t"] = new() { Model = "m" };
        }).AddOllama();
        badHandlerServices.AddHttpClient("ziarno-lan").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler());
        await using (var badHandlerSp = badHandlerServices.BuildServiceProvider())
        {
            _ = badHandlerSp.GetRequiredService<IZiarno>();
            Assert.Throws<InvalidOperationException>(() => badHandlerSp.GetRequiredService<IHttpClientFactory>().CreateClient("ziarno-lan"));
        }

        // 4. Full DI flow: Ollama and OpenAICompatible work on loopback, and a PrivateNetwork block in the primary model
        // does NOT trigger retries or failover to the fallback model in FallbackChatClient.
        var fallbackHits = 0;
        await using var ollamaServer = new RawHttpLoopbackServer(_ =>
        {
            const string json = """{"model":"qwen-local","message":{"role":"assistant","content":"Odpowiedź z sieci lokalnej"},"done":true,"done_reason":"stop","prompt_eval_count":5,"eval_count":4}""";
            return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n\r\n{json}";
        });
        await using var fallbackServer = new RawHttpLoopbackServer(_ =>
        {
            Interlocked.Increment(ref fallbackHits);
            const string json = """{"id":"c1","model":"fallback-model","choices":[{"index":0,"message":{"role":"assistant","content":"NIE WOLNO"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""";
            return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n\r\n{json}";
        });

        var scLive = new ServiceCollection();
        scLive.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            o.Retry.MaxRetries = 3;
            o.Providers["ollama-lan"] = new()
            {
                Type = OllamaProvider.Type,
                Endpoint = ollamaServer.Url,
                Settings = { ["PrivateNetwork"] = "true" },
            };
            o.Providers["blocked-primary"] = new()
            {
                Type = OllamaProvider.Type,
                // The DNS host passes startup validation, but AllowLoopback=false rejects it before the connection at run time.
                Endpoint = "http://127.0.0.1.nip.io:11434",
                Settings = { ["PrivateNetwork"] = "true", ["PrivateNetworkAllowLoopback"] = "false", ["PrivateNetworkAllowRfc1918"] = "false", ["PrivateNetworkAllowUniqueLocal"] = "false" },
            };
            o.Providers["vllm-fallback"] = new()
            {
                Type = OpenAICompatibleProvider.Type,
                Endpoint = fallbackServer.Url + "/v1",
                Settings = { ["PrivateNetwork"] = "true", ["RequireApiKey"] = "false" },
            };
            o.Models["qwen"] = new() { Provider = "ollama-lan", Model = "qwen-local", Local = true };
            o.Models["blocked"] = new() { Provider = "blocked-primary", Model = "blocked-model", Local = true };
            o.Models["vllm"] = new() { Provider = "vllm-fallback", Model = "vllm-local", Local = true };
            o.Tasks["ollama-task"] = new() { Model = "qwen" };
            o.Tasks["vllm-task"] = new() { Model = "vllm" };
            o.Tasks["no-failover-task"] = new() { Model = "blocked", Fallback = ["vllm"] };
        }).AddOpenAI().AddGoogle().AddAnthropic().AddOllama();

        // Tighten the policy of blocked-primary through a dedicated private network handler.
        scLive.AddHttpClient("ziarno-blocked-primary")
            .ConfigurePrivateNetwork(new PrivateNetworkPolicyOptions
            {
                AllowLoopback = false,
                AllowRfc1918 = false,
                AllowUniqueLocal = false,
            });
        // ConnectCallback is not replaced here; the block itself is tested below without DNS.
        await using var spLive = scLive.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        var ai = spLive.GetRequiredService<IZiarno>();
        var ollamaReply = await ai.Chat("ollama-task").GetResponseAsync("Hej", cancellationToken: Ct);
        var vllmReply = await ai.Chat("vllm-task").GetResponseAsync("Hej", cancellationToken: Ct);
        Assert.Equal("Odpowiedź z sieci lokalnej", ollamaReply.Text);
        Assert.Equal("NIE WOLNO", vllmReply.Text);

        // Test without external DNS: in a task with a fallback, the primary model points at a loopback address, and ConfigurePrivateNetwork
        // sets AllowLoopback=false for the primary provider (Endpoint = http://127.0.0.1:11434, policy overridden after validation).
        Interlocked.Exchange(ref fallbackHits, 0);
        var scNoFailover = new ServiceCollection();
        scNoFailover.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            o.Retry.MaxRetries = 2;
            o.Providers["primary-blocked"] = new()
            {
                Type = OllamaProvider.Type,
                Endpoint = "http://127.0.0.1:11434",
                Settings = { ["PrivateNetwork"] = "true" },
            };
            o.Providers["fallback-open"] = new()
            {
                Type = OpenAICompatibleProvider.Type,
                Endpoint = fallbackServer.Url + "/v1",
                Settings = { ["PrivateNetwork"] = "true", ["RequireApiKey"] = "false" },
            };
            o.Models["m-primary"] = new() { Provider = "primary-blocked", Model = "m1", Local = true };
            o.Models["m-fallback"] = new() { Provider = "fallback-open", Model = "m2", Local = true };
            o.Tasks["strict"] = new() { Model = "m-primary", Fallback = ["m-fallback"] };
        }).AddOpenAI().AddOllama();
        // Tighten the policy of the primary-blocked client to AllowLoopback=false: a request to 127.0.0.1 fails at run time without DNS.
        scNoFailover.AddHttpClient("ziarno-primary-blocked").ConfigurePrivateNetwork(new PrivateNetworkPolicyOptions { AllowLoopback = false });
        await using var spNoFailover = scNoFailover.BuildServiceProvider();
        var blockedErr = await Assert.ThrowsAsync<LlmException>(() =>
            spNoFailover.GetRequiredService<IZiarno>().Chat("strict").GetResponseAsync("test", cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.InvalidRequest, blockedErr.Kind);
        Assert.Equal(LlmException.PrivateNetworkBlockedCode, blockedErr.ProviderCode);
        Assert.Equal(0, Volatile.Read(ref fallbackHits));
    }

    [Fact]
    public async Task Private_network_WebSocket_blocks_public_addresses_and_UserInfo()
    {
        using var ws1 = new ClientWebSocket();
        var pubEx = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(() =>
            ProviderWebSockets.ConnectAsync(ws1, new Uri("ws://8.8.8.8:8080/realtime"), PrivateNetworkPolicyOptions.Default, Ct));
        Assert.Equal("denied_uri", pubEx.Reason);

        using var ws2 = new ClientWebSocket();
        var userInfoEx = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(() =>
            ProviderWebSockets.ConnectAsync(ws2, new Uri("ws://user:pass@127.0.0.1:8080/realtime"), PrivateNetworkPolicyOptions.Default, Ct));
        Assert.Equal("denied_uri", userInfoEx.Reason);

        using var ws3 = new ClientWebSocket();
        var httpSchemeEx = await Assert.ThrowsAsync<PrivateNetworkBlockedException>(() =>
            ProviderWebSockets.ConnectAsync(ws3, new Uri("http://127.0.0.1:8080/realtime"), PrivateNetworkPolicyOptions.Default, Ct));
        Assert.Equal("denied_uri", httpSchemeEx.Reason);
    }

    private static HttpMessageHandler UnwrapPrimary(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler { InnerHandler: { } inner })
        {
            handler = inner;
        }

        return handler;
    }

    /// <summary>A local HTTP/1.1 server with real keep-alive (several requests on one TCP socket).</summary>
    private sealed class KeepAliveLoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public KeepAliveLoopbackServer(Func<string, string> responder)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{Port}";
            _loop = ServeAsync(responder, _cts.Token);
        }

        public int Port { get; }

        public string Url { get; }

        private async Task ServeAsync(Func<string, string> responder, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = HandleConnectionAsync(client, responder, ct);
            }
        }

        private static async Task HandleConnectionAsync(TcpClient client, Func<string, string> responder, CancellationToken ct)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var buffer = new byte[8192];
                while (!ct.IsCancellationRequested)
                {
                    var total = 0;
                    var headerEnd = -1;
                    while (headerEnd < 0 && total < buffer.Length)
                    {
                        int read;
                        try
                        {
                            read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            return;
                        }

                        if (read == 0)
                        {
                            return;
                        }

                        total += read;
                        headerEnd = buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8);
                    }

                    if (headerEnd < 0)
                    {
                        return;
                    }

                    var headers = Encoding.ASCII.GetString(buffer, 0, headerEnd);
                    var body = Encoding.UTF8.GetBytes(responder(headers));
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n");
                    await stream.WriteAsync(head, ct).ConfigureAwait(false);
                    await stream.WriteAsync(body, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }

    private sealed class RawHttpLoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public RawHttpLoopbackServer(Func<string, string> responder)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{Port}";
            _loop = ServeAsync(responder, _cts.Token);
        }

        public int Port { get; }

        public string Url { get; }

        private async Task ServeAsync(Func<string, string> responder, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                using (client)
                await using (var stream = client.GetStream())
                {
                    var buffer = new byte[8192];
                    var total = 0;
                    var headerEnd = -1;
                    while (headerEnd < 0 && total < buffer.Length)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        total += read;
                        headerEnd = buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8);
                    }

                    var headers = headerEnd >= 0 ? Encoding.ASCII.GetString(buffer, 0, headerEnd) : "";
                    var contentLength = 0;
                    foreach (var line in headers.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), out contentLength);
                        }
                    }

                    var bodyRead = headerEnd >= 0 ? total - (headerEnd + 4) : 0;
                    var drain = new byte[4096];
                    while (bodyRead < contentLength)
                    {
                        var read = await stream.ReadAsync(drain, ct).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        bodyRead += read;
                    }

                    var responseBytes = Encoding.UTF8.GetBytes(responder(headers));
                    await stream.WriteAsync(responseBytes, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }
}
