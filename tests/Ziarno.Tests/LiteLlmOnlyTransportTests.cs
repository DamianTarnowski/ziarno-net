using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Ziarno.Providers;

namespace Ziarno.Tests;

public sealed class LiteLlmOnlyTransportTests
{
    private static readonly Uri Gateway = new("http://127.0.0.1:18500/");
    private const string Client = "ziarno-proba";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Custom_handling_is_not_invoked(bool plaintextFilter, bool replaced)
    {
        var callbacks = 0;
        var collection = new ServiceCollection();
        ConfigureGateway(collection, Gateway);
        collection.AddHttpClient(Client).ConfigurePrimaryHttpMessageHandler(() =>
        {
            var handler = new SocketsHttpHandler();
            if (replaced)
                ProviderConnections.SetConnectCallback(handler, static (_, _) =>
                    throw new InvalidOperationException("The earlier configuration is not a connection test."));
            if (plaintextFilter)
            {
                // A pinned connection does not give the right to change the HTTP stream either.
                handler.PlaintextStreamFilter = (_, _) =>
                {
                    callbacks++;
                    throw new InvalidOperationException("The filter must not run.");
                };
            }
            else
            {
                handler.ConnectCallback = (_, _) =>
                {
                    callbacks++;
                    throw new InvalidOperationException("The connect callback must not run.");
                };
            }
            return handler;
        });

        await using var services = collection.BuildServiceProvider();
        using var http = services.GetRequiredService<IHttpClientFactory>().CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Gateway, "v1/models"));
        var error = await Assert.ThrowsAsync<LlmException>(() => http.SendAsync(request, TestContext.Current.CancellationToken));
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Contains("A custom connection", error.Message);
        Assert.Equal(0, callbacks);
    }

    [Fact]
    public async Task Previously_registered_filter_does_not_replace_the_boundary()
    {
        var callbacks = 0;
        var collection = new ServiceCollection();
        collection.AddHttpClient(Client);
        collection.AddSingleton<IHttpMessageHandlerBuilderFilter>(new LatePrimaryFilter(() =>
            new SocketsHttpHandler
            {
                ConnectCallback = (_, _) =>
                {
                    callbacks++;
                    throw new InvalidOperationException("The connect callback must not run.");
                },
            }));
        ConfigureGateway(collection, Gateway);
        await using var di = collection.BuildServiceProvider();
        using var http = di.GetRequiredService<IHttpClientFactory>().CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Gateway, "v1/models"));
        var result = await Assert.ThrowsAsync<LlmException>(() => http.SendAsync(request, TestContext.Current.CancellationToken));
        Assert.Equal(LlmErrorKind.InvalidRequest, result.Kind);
        Assert.Equal(0, callbacks);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task Standard_request_reaches_the_local_gateway(bool privateNetwork, int httpMajor)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder([]);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0,
            listening => listening.Protocols = httpMajor == 2 ? HttpProtocols.Http2 : HttpProtocols.Http1));
        await using var app = builder.Build();
        app.MapGet("/v1/models", () => "katalog próbny");
        await app.StartAsync(ct);
        var endpoint = new Uri(app.Urls.Single());
        var collection = new ServiceCollection();
        collection.AddHttpClient(Client);
        ConfigureGateway(collection, endpoint, privateNetwork);
        await using var di = collection.BuildServiceProvider();
        _ = di.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
        using var http = di.GetRequiredService<IHttpClientFactory>().CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, "v1/models"))
        {
            Version = httpMajor == 2 ? HttpVersion.Version20 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var response = await http.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(httpMajor, response.Version.Major);
        Assert.Equal("katalog próbny", await response.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public void Local_network_configuration_is_recognized()
    {
        using var plain = new SocketsHttpHandler();
        Assert.True(ProviderConnections.UsesKnownConnection(plain));
        using var hardened = PrivateNetworkHttp.CreateHandler(new() { AllowLoopback = true });
        Assert.NotNull(hardened.ConnectCallback);
        Assert.True(ProviderConnections.UsesKnownConnection(hardened));

        var owned = hardened.ConnectCallback;
        plain.ConnectCallback = owned;
        Assert.False(ProviderConnections.UsesKnownConnection(plain));
        hardened.ConnectCallback = null;
        Assert.False(ProviderConnections.UsesKnownConnection(hardened));
    }

    [Theory]
    [InlineData(1, HttpVersionPolicy.RequestVersionExact, true)]
    [InlineData(2, HttpVersionPolicy.RequestVersionExact, true)]
    [InlineData(2, HttpVersionPolicy.RequestVersionOrLower, true)]
    [InlineData(1, HttpVersionPolicy.RequestVersionOrHigher, false)]
    [InlineData(2, HttpVersionPolicy.RequestVersionOrHigher, false)]
    [InlineData(3, HttpVersionPolicy.RequestVersionExact, false)]
    [InlineData(3, HttpVersionPolicy.RequestVersionOrLower, false)]
    public void Profile_checks_the_protocol_before_the_route(int major, HttpVersionPolicy policy, bool allowed)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Gateway, "v1/models"))
        {
            Version = new Version(major, major == 1 ? 1 : 0),
            VersionPolicy = policy,
        };
        Assert.Equal(allowed, new LiteLlmOnlyPolicy(Gateway, [Client]).Allows(Client, request));
    }

    private static void ConfigureGateway(IServiceCollection collection, Uri endpoint, bool privateNetwork = false) =>
        collection.AddZiarno(o =>
        {
            o.Transport.LiteLlmOnlyEndpoint = endpoint.AbsoluteUri;
            o.Providers["proba"] = new()
            {
                Type = "OpenAICompatible", Endpoint = new Uri(endpoint, "v1").AbsoluteUri, ApiKey = "syntetyczny",
                Settings = { ["PrivateNetwork"] = privateNetwork.ToString() },
            };
        }).AddOpenAI();

    private sealed class LatePrimaryFilter(Func<SocketsHttpHandler> create) : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (builder.Name != Client) return;

            builder.PrimaryHandler.Dispose();
            builder.PrimaryHandler = create();
        };
    }
}
