using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The faulty test provider: every mode on a plain HTTP/WebSocket client and on the real Ziarno pipeline with the OpenAI provider
/// (errors, Retry-After, a broken and a silent stream, the scenario of 429 followed by a response). The model responses are recordings
/// of real Responses API responses from <c>Fixtures</c>.
/// </summary>
public sealed class FaultyProviderTests
{
    [Fact]
    public async Task One_request_notifies_every_current_waiter()
    {
        await using var server = new FaultyProvider(FaultyReply.Status(204));
        using var http = new HttpClient();
        var first = server.WaitForRequestsAsync(timeout: TimeSpan.FromMinutes(1), cancellationToken: Ct);
        var second = server.WaitForRequestsAsync(timeout: TimeSpan.FromMinutes(1), cancellationToken: Ct);

        using var response = await http.GetAsync(server.Url, Ct);

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Same(Assert.Single(results[0]), Assert.Single(results[1]));
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Disposing_the_server_cancels_waiters_for_future_requests()
    {
        using var server = new FaultyProvider(FaultyReply.Status(204));
        var pending = server.WaitForRequestsAsync(timeout: TimeSpan.FromMinutes(1), cancellationToken: Ct);

        server.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(15), Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static ServiceProvider Ziarno(FaultyProvider server, int maxRetries = 0, int idleSeconds = 30)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = maxRetries;
            o.Retry.BaseDelayMs = 1;
            o.Retry.MaxDelayMs = 5;
            o.Providers["openai"] = new()
            {
                Type = "OpenAI", Endpoint = server.Url, ApiKey = "klucz-testu", TimeoutSeconds = 30,
                Settings = { ["StreamIdleTimeoutSeconds"] = idleSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            };
            o.Models["sol"] = new() { Provider = "openai", Model = "gpt-6.1-sol-eu", Reasoning = "low" };
            o.Tasks["default"] = new() { Model = "sol" };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Silence_counts_connections_and_records_the_request()
    {
        await using var server = new FaultyProvider(FaultyReply.Silent());
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var content = new StringContent("""{"pytanie":"zażółć"}""", Encoding.UTF8, "application/json");
        var pending = http.PostAsync(server.Url + "v1/responses?x=1", content, cancel.Token);
        try
        {
            // Silence is checked after the request has arrived. A short timeout before the TCP connection is made would test the scheduler at random.
            var request = Assert.Single(await server.WaitForRequestsAsync(cancellationToken: Ct));
            Assert.False(pending.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<TaskCanceledException>(() => pending);
            Assert.Equal(1, server.Connections);
            Assert.Equal(("POST", "/v1/responses?x=1", """{"pytanie":"zażółć"}"""), (request.Method, request.Path, request.Body));
            Assert.Equal("application/json; charset=utf-8", request.Headers["Content-Type"]);
            Assert.False(request.IsWebSocket);
        }
        finally { cancel.Cancel(); }
    }

    [Fact]
    public async Task Silence_after_the_headers()
    {
        await using var server = new FaultyProvider(FaultyReply.SilentAfterHeaders());
        using var http = new HttpClient();
        using var response = await http.GetAsync(server.Url, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        await using var stream = await response.Content.ReadAsStreamAsync(Ct);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        wait.CancelAfter(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.ReadExactlyAsync(new byte[16], wait.Token));
    }

    [Fact]
    public async Task Dropped_connection_without_a_response()
    {
        await using var server = new FaultyProvider(FaultyReply.Drop());
        using var http = new HttpClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(server.Url, Ct));
        Assert.Equal(1, server.Connections);
    }

    [Theory]
    [InlineData(400, LlmErrorKind.InvalidRequest)]
    [InlineData(401, LlmErrorKind.Unauthorized)]
    [InlineData(500, LlmErrorKind.ServerError)]
    [InlineData(503, LlmErrorKind.Unavailable)]   // Ziarno treats 503 as unavailability (retried, then failover)
    public async Task Error_codes_through_the_Ziarno_pipeline(int status, LlmErrorKind kind)
    {
        await using var server = new FaultyProvider(FaultyReply.Status(status));
        await using var host = Ziarno(server);
        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Hej, sprawdzam", cancellationToken: Ct));
        Assert.Equal((kind, status), (error.Kind, error.StatusCode));
        Assert.Equal(1, server.Connections);
        Assert.Contains("Hej, sprawdzam", Assert.Single(server.Bodies), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rate_limit_with_Retry_After()
    {
        await using var server = new FaultyProvider(FaultyReply.RateLimited(TimeSpan.FromSeconds(7)));
        await using var host = Ziarno(server);
        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Hej, sprawdzam", cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.RateLimited, error.Kind);
        Assert.Equal(TimeSpan.FromSeconds(7), error.RetryAfter);
    }

    [Fact]
    public async Task Scenario_429_then_a_recorded_response()
    {
        await using var server = new FaultyProvider(FaultyReply.RateLimited(TimeSpan.Zero), FaultyReply.FromFile(Fixture("responses-cache-write.json")));
        await using var host = Ziarno(server, maxRetries: 2);
        var response = await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Cześć", cancellationToken: Ct);
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.Equal(2, server.Connections);
        Assert.Equal(2, server.Bodies.Count);
    }

    [Fact]
    public async Task Whole_stream_from_a_recording()
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(Fixture("responses-text-stream.sse")));
        await using var host = Ziarno(server);
        var text = new StringBuilder();
        await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Cześć", cancellationToken: Ct))
        {
            text.Append(update.Text);
        }

        Assert.True(text.Length > 10);
    }

    [Fact]
    public async Task Stream_broken_after_the_first_fragment()
    {
        // Event 5 of the recording is the first text fragment (response.output_text.delta).
        await using var server = new FaultyProvider(FaultyReply.FromFile(Fixture("responses-text-stream.sse"), breakAfter: 5, then: StreamEnd.Drop));
        await using var host = Ziarno(server);
        var text = new StringBuilder();
        await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Cześć", cancellationToken: Ct))
            {
                text.Append(update.Text);
            }
        });
        Assert.True(text.Length > 0);
    }

    [Fact]
    public async Task Stream_goes_silent_after_the_first_fragment()
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(Fixture("responses-text-stream.sse"), breakAfter: 5, then: StreamEnd.Hold));
        await using var host = Ziarno(server, idleSeconds: 1);
        var text = new StringBuilder();
        var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Cześć", cancellationToken: Ct))
            {
                text.Append(update.Text);
            }
        });
        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.True(text.Length > 0);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Stream_trickles_with_pauses_and_a_slow_response()
    {
        var recorded = await File.ReadAllTextAsync(Fixture("responses-text-stream.sse"), Ct);
        await using var server = new FaultyProvider(
            FaultyReply.Stream(recorded, breakAfter: 3, then: StreamEnd.End, chunkDelay: TimeSpan.FromMilliseconds(150)),
            FaultyReply.BadRequest().After(TimeSpan.FromMilliseconds(400)));
        using var http = new HttpClient();
        var watch = Stopwatch.StartNew();
        var body = await http.GetStringAsync(server.Url, Ct);
        Assert.Equal(3, body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(400), $"{watch.Elapsed}");

        watch.Restart();
        using var slow = await http.GetAsync(server.Url, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, slow.StatusCode);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(380), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task WebSocket_messages_after_a_client_message_and_close()
    {
        await using var server = new FaultyProvider(FaultyReply.WebSocket(["""{"type":"session.updated"}""", """{"type":"drugi"}"""], afterClientMessages: 1, breakAfter: 1, then: StreamEnd.End));
        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri(server.WebSocketUrl + "v1/realtime?model=gpt-realtime"), Ct);
        await client.SendAsync(Encoding.UTF8.GetBytes("""{"type":"session.update"}"""), WebSocketMessageType.Text, true, Ct);
        var buffer = new byte[4096];
        var first = await client.ReceiveAsync(buffer, Ct);
        Assert.Equal("""{"type":"session.updated"}""", Encoding.UTF8.GetString(buffer, 0, first.Count));
        var close = await client.ReceiveAsync(buffer, Ct);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);

        var request = Assert.Single(server.Requests);
        Assert.True(request.IsWebSocket);
        Assert.Equal("/v1/realtime?model=gpt-realtime", request.Path);
        Assert.Equal(["""{"type":"session.update"}"""], request.Messages);
    }

    [Fact]
    public async Task WebSocket_silent_after_connecting_refusal_and_dropped_connection()
    {
        await using var server = new FaultyProvider(
            FaultyReply.WebSocket(),
            FaultyReply.Unauthorized(),
            FaultyReply.WebSocket(["""{"type":"session.created"}"""], then: StreamEnd.Drop));
        var buffer = new byte[4096];

        using (var silent = new ClientWebSocket())
        {
            await silent.ConnectAsync(new Uri(server.WebSocketUrl), Ct);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            wait.CancelAfter(300);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => silent.ReceiveAsync(buffer, wait.Token));
        }

        using (var rejected = new ClientWebSocket())
        {
            await Assert.ThrowsAsync<WebSocketException>(() => rejected.ConnectAsync(new Uri(server.WebSocketUrl), Ct));
        }

        using var dropped = new ClientWebSocket();
        await dropped.ConnectAsync(new Uri(server.WebSocketUrl), Ct);
        var message = await dropped.ReceiveAsync(buffer, Ct);
        Assert.Equal("""{"type":"session.created"}""", Encoding.UTF8.GetString(buffer, 0, message.Count));
        await Assert.ThrowsAsync<WebSocketException>(() => dropped.ReceiveAsync(buffer, Ct));
        Assert.Equal(3, server.Connections);
    }

    [Fact]
    public void Scenario_must_have_a_response_and_a_stream_a_non_negative_limit()
    {
        Assert.Throws<ArgumentException>(() => new FaultyProvider());
        Assert.Throws<ArgumentOutOfRangeException>(() => FaultyReply.Stream("event: x\n\n", breakAfter: -1));
        Assert.Throws<ArgumentException>(() => FaultyReply.FromFile(Fixture("responses-cache-write.json"), breakAfter: 1));
    }

    /// <summary>After the final event the response is complete: a connection that nobody closed must not turn it into an error.</summary>
    [Theory]
    [InlineData(OpenAIProvider.OpenAIType, "responses-text-stream.sse")]
    [InlineData("Anthropic", "anthropic-text.sse")]
    [InlineData(OpenAICompatibleProvider.Type, "chat-completions/openrouter-gemini-tool-call.sse")]
    public async Task Silence_after_the_final_event_does_not_break_the_response(string type, string fixture)
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(Fixture(fixture), breakAfter: int.MaxValue, then: StreamEnd.Hold));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = type, Endpoint = server.Url, ApiKey = "klucz-testu", TimeoutSeconds = 30, Settings = { ["StreamIdleTimeoutSeconds"] = "2" } };
            o.Models["m"] = new() { Provider = "p", Model = type == "Anthropic" ? "claude-haiku-5-5" : "gpt-6-luna" };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddOpenAI().AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();

        var response = await ai.Chat().GetStreamingResponseAsync("Cześć", cancellationToken: Ct).ToChatResponseAsync(Ct);

        Assert.Contains(response.Messages.SelectMany(m => m.Contents), c => c is TextContent { Text.Length: > 0 } or FunctionCallContent);
        Assert.NotNull(response.Usage);
        Assert.NotEmpty(response.Messages[^1].AdditionalProperties!);   // the turn record arrives with the last update
        Assert.All(ai.ModelStatuses(), s => Assert.Equal(0, s.ConsecutiveFailures));
    }

    /// <summary>The line <c>done:true</c> ends an Ollama response: a connection held by a proxy must not turn it into a timeout error.</summary>
    [Fact]
    public async Task Silence_after_the_done_line_does_not_break_an_Ollama_response()
    {
        await using var server = new FaultyProvider(
            FaultyReply.FromFile(Fixture("ollama-stream.ndjson"), breakAfter: int.MaxValue, then: StreamEnd.Hold));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new()
            {
                Type = "Ollama", Endpoint = server.Url.TrimEnd('/'), TimeoutSeconds = 30, Settings = { ["StreamIdleTimeoutSeconds"] = "2" },
            };
            o.Models["m"] = new() { Provider = "p", Model = "gemma4:26b" };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddOllama();
        await using var host = services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();

        var response = await ai.Chat().GetStreamingResponseAsync("Cześć", cancellationToken: Ct).ToChatResponseAsync(Ct);

        Assert.NotEmpty(response.Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal(98, response.Usage?.OutputTokenCount);
        Assert.All(ai.ModelStatuses(), s => Assert.Equal(0, s.ConsecutiveFailures));
    }
}
