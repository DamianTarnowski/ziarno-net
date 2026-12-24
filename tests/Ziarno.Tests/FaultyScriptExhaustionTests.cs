using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>The end of a script on real TCP/HTTP, without models: assigning a step does not count as reading the request.</summary>
public sealed class FaultyScriptExhaustionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Default_and_explicit_RepeatLast_keep_the_last_response(bool factory)
    {
        FaultyReply[] script = [FaultyReply.BadRequest(), FaultyReply.Unauthorized()];
        await using var server = factory ? FaultyProvider.Create(FaultyScriptExhaustion.RepeatLast, script) : new FaultyProvider(script);
        using var http = Client();
        foreach (var expected in new[] { HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized })
        {
            using var response = await http.GetAsync(server.Url, Ct);
            Assert.Equal(expected, response.StatusCode);
        }

        Assert.Equal(FaultyScriptExhaustion.RepeatLast, server.Exhaustion);
        Assert.Equal((2, 2, 3, 3, 1, 1), (server.ScriptLength, server.SelectedScriptSteps, server.Connections, server.Requests.Count,
            server.ConnectionsBeyondScript, server.RequestsBeyondScript));
        var error = Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
        Assert.Contains("ConnectionsBeyondScript=1", error.Message, StringComparison.Ordinal);
        Assert.Contains("RequestsBeyondScript=1", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FaultyScriptExhaustion.RepeatLast)]
    [InlineData(FaultyScriptExhaustion.FailOnExhaustion)]
    public async Task Verification_requires_the_whole_script_and_accepts_an_exact_run(FaultyScriptExhaustion mode)
    {
        await using var server = FaultyProvider.Create(mode, FaultyReply.BadRequest(), FaultyReply.Unauthorized());
        var empty = Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
        Assert.Contains("MissingTcpSteps=2", empty.Message, StringComparison.Ordinal);
        Assert.Contains("MissingScriptRequests=2", empty.Message, StringComparison.Ordinal);
        using var http = Client();
        using var first = await http.GetAsync(server.Url, Ct);
        var partial = Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
        Assert.Contains("MissingTcpSteps=1", partial.Message, StringComparison.Ordinal);
        Assert.Contains("MissingScriptRequests=1", partial.Message, StringComparison.Ordinal);
        using var second = await http.GetAsync(server.Url, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        server.VerifyScriptComplete();
        Assert.Equal((2, 2, 0, 0), (server.Connections, server.SelectedScriptSteps, server.ConnectionsBeyondScript, server.RequestsBeyondScript));
    }

    [Fact]
    public async Task Strict_does_not_repeat_a_recorded_tool_call_after_exhaustion()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-reasoning-function-call.json");
        var recording = await File.ReadAllTextAsync(fixture, Ct);
        using var original = JsonDocument.Parse(recording);
        Assert.Contains(original.RootElement.GetProperty("output").EnumerateArray(), item => item.GetProperty("type").GetString() == "function_call");
        await using var server = FaultyProvider.Create(FaultyScriptExhaustion.FailOnExhaustion, FaultyReply.FromFile(fixture));
        using var http = Client();
        using var first = await http.GetAsync(server.Url, Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(recording, await first.Content.ReadAsStringAsync(Ct));
        server.VerifyScriptComplete();

        for (var i = 0; i < 2; i++)
        {
            using var extra = await http.GetAsync(server.Url, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, extra.StatusCode);
            var body = await extra.Content.ReadAsStringAsync(Ct);
            using var parsed = JsonDocument.Parse(body);
            Assert.Equal("faulty_script_exhausted", parsed.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.DoesNotContain("function_call", body, StringComparison.Ordinal);
        }

        Assert.Equal((3, 3, 1, 2, 2), (server.Connections, server.Requests.Count, server.SelectedScriptSteps,
            server.ConnectionsBeyondScript, server.RequestsBeyondScript));
        Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
    }

    [Theory]
    [InlineData(FaultyScriptExhaustion.RepeatLast)]
    [InlineData(FaultyScriptExhaustion.FailOnExhaustion)]
    public async Task Preconnect_uses_a_step_and_an_extra_HTTP_request_does_not_hide_a_missing_read(FaultyScriptExhaustion mode)
    {
        await using var server = FaultyProvider.Create(mode, FaultyReply.Unauthorized());
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port, Ct);
            await WaitForConnections(server, 1);
        }

        Assert.Equal(1, server.SelectedScriptSteps);
        Assert.Empty(server.Requests);
        var beforeHttp = Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
        Assert.Contains("MissingTcpSteps=0", beforeHttp.Message, StringComparison.Ordinal);
        Assert.Contains("MissingScriptRequests=1", beforeHttp.Message, StringComparison.Ordinal);

        using var http = Client();
        using var response = await http.GetAsync(server.Url, Ct);
        Assert.Equal(mode == FaultyScriptExhaustion.RepeatLast ? HttpStatusCode.Unauthorized : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(2, Assert.Single(server.Requests).Connection);
        Assert.Equal((2, 1, 1, 1), (server.Connections, server.SelectedScriptSteps, server.ConnectionsBeyondScript, server.RequestsBeyondScript));
        var afterHttp = Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
        Assert.Contains("MissingScriptRequests=1", afterHttp.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionsBeyondScript=1", afterHttp.Message, StringComparison.Ordinal);
        Assert.Contains("RequestsBeyondScript=1", afterHttp.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Extra_TCP_without_HTTP_is_an_excess_of_connections_and_not_of_requests()
    {
        await using var server = FaultyProvider.Create(FaultyScriptExhaustion.FailOnExhaustion, FaultyReply.BadRequest());
        using var http = Client();
        using var first = await http.GetAsync(server.Url, Ct);
        server.VerifyScriptComplete();
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port, Ct);
            await WaitForConnections(server, 2);
        }

        Assert.Single(server.Requests);
        Assert.Equal((1, 0), (server.ConnectionsBeyondScript, server.RequestsBeyondScript));
        var error = Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
        Assert.Contains("MissingScriptRequests=0", error.Message, StringComparison.Ordinal);
        Assert.Contains("ConnectionsBeyondScript=1", error.Message, StringComparison.Ordinal);
        Assert.Contains("RequestsBeyondScript=0", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Parallel_connections_assign_each_step_only_once()
    {
        await using var server = FaultyProvider.Create(FaultyScriptExhaustion.FailOnExhaustion, FaultyReply.Status(410), FaultyReply.Status(418));
        using var http = Client();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var response = await http.GetAsync(server.Url + i, Ct);
            return (response.StatusCode, Body: await response.Content.ReadAsStringAsync(Ct));
        }));
        Assert.Single(results, result => result.StatusCode == HttpStatusCode.Gone);
        Assert.Single(results, result => (int)result.StatusCode == 418);
        Assert.Equal(6, results.Count(result => result.StatusCode == HttpStatusCode.BadRequest));
        Assert.All(results.Where(result => result.StatusCode == HttpStatusCode.BadRequest), result =>
            Assert.Contains("faulty_script_exhausted", result.Body, StringComparison.Ordinal));
        Assert.Equal((8, 8, 2, 6, 6), (server.Connections, server.Requests.Count, server.SelectedScriptSteps,
            server.ConnectionsBeyondScript, server.RequestsBeyondScript));
        Assert.Equal(Enumerable.Range(1, 8), server.Requests.Select(request => request.Connection).Order());
        Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
    }

    [Fact]
    public async Task Extra_WebSocket_upgrade_gets_HTTP400_instead_of_a_repeated_session()
    {
        await using var server = FaultyProvider.Create(FaultyScriptExhaustion.FailOnExhaustion, FaultyReply.WebSocket());
        using var first = new ClientWebSocket();
        await first.ConnectAsync(new Uri(server.WebSocketUrl), Ct);
        using var extra = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() => extra.ConnectAsync(new Uri(server.WebSocketUrl), Ct));
        var requests = await server.WaitForRequestsAsync(2, cancellationToken: Ct);
        Assert.True(requests.Single(request => request.Connection == 1).IsWebSocket);
        Assert.False(requests.Single(request => request.Connection == 2).IsWebSocket);
        Assert.Equal((1, 1), (server.ConnectionsBeyondScript, server.RequestsBeyondScript));
        Assert.Throws<InvalidOperationException>(server.VerifyScriptComplete);
    }

    [Fact]
    public void Legacy_ctor_null_default_and_validation_of_the_new_mode_stay_explicit()
    {
        var ctor = Assert.Single(typeof(FaultyProvider).GetConstructors());
        Assert.Equal(typeof(FaultyReply[]), Assert.Single(ctor.GetParameters()).ParameterType);
        Assert.Throws<ArgumentNullException>(() => new FaultyProvider(null!));
        Assert.Throws<ArgumentNullException>(() => new FaultyProvider(default!));
        Assert.Throws<ArgumentException>(() => new FaultyProvider());
        Assert.Throws<ArgumentNullException>(() => FaultyProvider.Create(FaultyScriptExhaustion.RepeatLast, null!));
        Assert.Throws<ArgumentException>(() => FaultyProvider.Create(FaultyScriptExhaustion.RepeatLast));
        var unknown = Assert.Throws<ArgumentOutOfRangeException>(() => FaultyProvider.Create((FaultyScriptExhaustion)99, FaultyReply.BadRequest()));
        Assert.Equal("exhaustion", unknown.ParamName);
    }

    private static HttpClient Client() => new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });

    private static async Task WaitForConnections(FaultyProvider server, int count)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (server.Connections < count)
        {
            await Task.Delay(5, limit.Token);
        }
    }
}
