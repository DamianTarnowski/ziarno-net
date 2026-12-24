using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Ziarno.Anthropic;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// TCP keep-alive on provider connections: which HTTP clients get it, what is set on the socket, and that a request goes through the
/// custom connect callback. Tearing down a dead path cannot be shown here, because a local socket always acknowledges the probes; that
/// needs a firewall that drops the packets.
/// </summary>
public sealed class ProviderConnectionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Redirect_is_not_followed_because_the_key_would_go_along()
    {
        using var stranger = new HttpListener();
        var port = FreePort();
        stranger.Prefixes.Add($"http://127.0.0.1:{port}/");
        stranger.Start();
        var reached = stranger.GetContextAsync();
        using var gateway = new HttpListener();
        var gatewayPort = FreePort();
        gateway.Prefixes.Add($"http://127.0.0.1:{gatewayPort}/");
        gateway.Start();
        var answer = Task.Run(async () =>
        {
            var context = await gateway.GetContextAsync();
            context.Response.StatusCode = 307;
            context.Response.RedirectLocation = $"http://127.0.0.1:{port}/v1/messages?token=secret-token";
            context.Response.Close();
        }, Ct);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = "Anthropic", Endpoint = $"http://127.0.0.1:{gatewayPort}", ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "p", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("x", cancellationToken: Ct));

        await answer;
        Assert.Contains($"redirects to http://127.0.0.1:{port}", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", error.ToString(), StringComparison.Ordinal);
        Assert.False(error.IsTransient);   // the gateway answers only one request, so a retry would not end here
        Assert.False(reached.IsCompleted);
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static ServiceProvider Build(int? keepAliveSeconds = null, Action<IServiceCollection>? app = null, bool appFirst = false)
    {
        var services = new ServiceCollection();
        if (appFirst)
        {
            app?.Invoke(services);
        }

        services.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            if (keepAliveSeconds is { } seconds)
            {
                o.Transport.KeepAliveSeconds = seconds;
            }
        });
        if (!appFirst)
        {
            app?.Invoke(services);
        }

        return services.BuildServiceProvider();
    }

    private static HttpMessageHandler Primary(ServiceProvider services, string clientName)
    {
        var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(clientName);
        while (handler is DelegatingHandler { InnerHandler: { } inner })
        {
            handler = inner;
        }

        return handler;
    }

    [Theory]
    [InlineData("ziarno-openai")]
    [InlineData("ziarno-google-oauth")]
    [InlineData("ziarno-vertex-ranking")]
    [InlineData("ziarno-systemone")]
    public void Ziarno_client_gets_the_custom_connect_callback(string clientName)
    {
        using var services = Build();

        var primary = Assert.IsType<SocketsHttpHandler>(Primary(services, clientName));
        Assert.NotNull(primary.ConnectCallback);
    }

    [Fact]
    public void Client_from_outside_Ziarno_stays_unchanged()
    {
        using var services = Build();

        var primary = Assert.IsType<SocketsHttpHandler>(Primary(services, "aplikacja"));
        Assert.Null(primary.ConnectCallback);
        Assert.Null(Assert.IsType<SocketsHttpHandler>(Primary(services, Options.DefaultName)).ConnectCallback);
    }

    [Fact]
    public async Task Zero_disables_keep_alive_on_the_socket()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        using var socket = await ProviderConnections.ConnectSocketAsync(listener.LocalEndpoint, keepAliveSeconds: 0, Ct);

        Assert.True(socket.Connected);
        Assert.Equal(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
    }

    /// <summary>
    /// The HTTP client factory is a dependency of the providers (GoogleProvider), and the providers are a dependency of the Ziarno options
    /// validator. Keep-alive must not inject the Ziarno options into the factory, because that closes a dependency loop and hangs.
    /// </summary>
    [Fact]
    public async Task With_providers_the_client_factory_and_Ziarno_build_without_a_dependency_loop()
    {
        using var server = new FaultyProvider(FaultyReply.Body("""{"ok":true}"""));
        var collection = new ServiceCollection();
        collection.AddZiarno(o => o.FailOnMissingCredentials = false).AddOpenAI().AddGoogle().AddAnthropic().AddOllama();
        using var services = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        using var http = services.GetRequiredService<IHttpClientFactory>().CreateClient("ziarno-google");
        var body = await http.GetStringAsync(new Uri(server.Url), Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal("""{"ok":true}""", body);
        Assert.NotNull(services.GetRequiredService<IZiarno>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Connect_callback_of_the_application_takes_precedence(bool appFirst)
    {
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> own =
            static (_, _) => throw new InvalidOperationException("connect callback of the application");
        using var services = Build(appFirst: appFirst, app: s => s.AddHttpClient("ziarno-openai")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectCallback = own }));

        Assert.Same(own, Assert.IsType<SocketsHttpHandler>(Primary(services, "ziarno-openai")).ConnectCallback);
    }

    [Fact]
    public void Other_HTTP_handler_of_the_application_stays_unchanged()
    {
        using var services = Build(app: s => s.AddHttpClient("ziarno-openai")
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler()));

        Assert.IsType<HttpClientHandler>(Primary(services, "ziarno-openai"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(7201)]
    public void Value_out_of_range_stops_startup(int seconds)
    {
        using var services = Build(keepAliveSeconds: seconds);

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<ZiarnoOptions>>().Value);
        Assert.Contains(error.Failures, f => f.Contains("Transport:KeepAliveSeconds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Socket_sends_probes_after_silence_every_5_s_three_times()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        using var socket = await ProviderConnections.ConnectSocketAsync(listener.LocalEndpoint, keepAliveSeconds: 15, Ct);

        Assert.True(socket.Connected);
        Assert.True(socket.NoDelay);
        Assert.NotEqual(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Equal(15, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
        Assert.Equal(ProviderConnections.ProbeIntervalSeconds, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval)!);
        Assert.Equal(ProviderConnections.ProbeCount, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount)!);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task Request_goes_through_the_custom_connect_callback(string host)
    {
        using var server = new FaultyProvider(FaultyReply.Body("""{"ok":true}"""));
        using var services = Build();
        using var http = services.GetRequiredService<IHttpClientFactory>().CreateClient("ziarno-openai");

        var body = await http.GetStringAsync(new Uri($"http://{host}:{server.Port}/"), Ct);

        Assert.Equal("""{"ok":true}""", body);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Refused_connection_stays_a_socket_error()
    {
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        var error = await Assert.ThrowsAsync<SocketException>(
            () => ProviderConnections.ConnectSocketAsync(new IPEndPoint(IPAddress.Loopback, port), keepAliveSeconds: 15, Ct));

        Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
    }
}
