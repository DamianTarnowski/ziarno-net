using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// An unreadable provider response (a truncated body, a gateway HTML page with status 200, an empty body, a root that is not an object,
/// a stream event that is truncated or has invalid JSON) gives an <see cref="LlmException"/> with <see cref="LlmErrorKind.ServerError"/>,
/// the provider, the model and the original exception for four providers (OpenAI Responses, Gemini API, Anthropic, Ollama). The pipeline
/// then moves to the fallback model and records the failed call. A raw <see cref="JsonException"/> would bypass retries, failover,
/// the circuit breaker and the record of the interrupted call. The responses are real recordings from <c>Fixtures</c>, damaged in transit
/// (as by a proxy or a dropped connection) by the local <see cref="FaultyProvider"/>.
/// </summary>
public sealed class UnreadableResponseTests
{
    private const string GatewayHtml =
        "<!DOCTYPE html><html><head><title>502 Bad Gateway</title></head><body><h1>502 Bad Gateway</h1></body></html>";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>Provider type, model and recordings: a non-streaming response and a stream (SSE or NDJSON).</summary>
    private static (string Type, string Model, string Json, string Stream, string StreamType) Recording(string provider) => provider switch
    {
        "openai" => ("OpenAI", "gpt-6.1-sol", "responses-cache-write.json", "responses-text-stream.sse", "text/event-stream"),
        "google" => (GoogleProvider.GeminiApiType, "gemini-3.8-flash", "gemini-api/text.json", "gemini-text-after-tools.sse", "text/event-stream"),
        "anthropic" => ("Anthropic", "claude-haiku-5-5", "anthropic-fable-5-2.json", "anthropic-thinking-tool.sse", "text/event-stream"),
        "ollama" => ("Ollama", "gemma4:26b", "ollama-tool-call.json", "ollama-stream.ndjson", "application/x-ndjson"),
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    private static ServiceProvider Host(string provider, FaultyProvider primary, FaultyProvider? spare = null, int retries = 0)
    {
        var (type, model, _, _, _) = Recording(provider);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = retries;
            o.Retry.BaseDelayMs = 1;
            o.Retry.MaxDelayMs = 5;
            o.Providers["glowny"] = new()
            {
                Type = type,
                Endpoint = type == GoogleProvider.GeminiApiType ? primary.Url + "v1beta" : type == "Anthropic" ? primary.Url.TrimEnd('/') : primary.Url,
                ApiKey = type == "Ollama" ? null : "offline-fixture",
                TimeoutSeconds = 10,
            };
            o.Models["glowny"] = new() { Provider = "glowny", Model = model, Reasoning = type == "OpenAI" ? "low" : null };
            o.Tasks["sam"] = new() { Model = "glowny" };
            if (spare is not null)
            {
                o.Providers["zapas"] = new() { Type = "OpenAI", Endpoint = spare.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
                o.Models["zapas"] = new() { Provider = "zapas", Model = "gpt-6.1-sol", Reasoning = "low" };
                o.Tasks["z-zapasem"] = new() { Model = "glowny", Fallback = ["zapas"] };
            }
        }).AddOpenAI().AddGoogle().AddAnthropic().AddOllama();
        return services.BuildServiceProvider();
    }

    /// <summary>A damaged non-streaming response built from a real provider recording.</summary>
    private static FaultyReply BrokenBody(string what, string json) => what switch
    {
        "uciete" => FaultyReply.Body(json[..(json.Length / 2)]),
        "html" => FaultyReply.Body(GatewayHtml, "text/html"),
        "pusty" => FaultyReply.Body(""),
        "nie-obiekt" => FaultyReply.Body("[" + json + "]"),
        _ => throw new ArgumentOutOfRangeException(nameof(what)),
    };

    /// <summary>Events of a recorded stream: SSE up to an empty line, NDJSON line by line.</summary>
    private static List<string> Events(string recorded, string contentType)
    {
        var normalized = recorded.Replace("\r\n", "\n", StringComparison.Ordinal);
        return contentType.Contains("event-stream", StringComparison.Ordinal)
            ? [.. normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(e => e + "\n\n")]
            : [.. normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l + "\n")];
    }

    /// <summary>
    /// A damaged stream built from a recording. "zdarzenie-uciete": the connection ends normally in the middle of the first event (the last
    /// data has no line ending). "zdarzenie-niepoprawne": the first event has truncated JSON and the rest of the recording follows.
    /// </summary>
    private static FaultyReply BrokenStream(string what, string recorded, string contentType)
    {
        var events = Events(recorded, contentType);
        var first = events[0].TrimEnd('\n');
        var cut = first[..(first.Length - 15)];
        return what switch
        {
            "zdarzenie-uciete" => FaultyReply.Body(cut, contentType),
            "zdarzenie-niepoprawne" => FaultyReply.Stream(
                string.Concat(events.Skip(1).Prepend(cut + (contentType.Contains("event-stream", StringComparison.Ordinal) ? "\n\n" : "\n"))),
                contentType),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
    }

    private static async Task<ChatResponse> CallAsync(IChatClient chat, bool streaming) =>
        streaming
            ? await chat.GetStreamingResponseAsync("Wymień trzy polskie miasta.", cancellationToken: Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("Wymień trzy polskie miasta.", cancellationToken: Ct);

    [Theory]
    [InlineData("openai", "uciete")]
    [InlineData("openai", "html")]
    [InlineData("openai", "pusty")]
    [InlineData("openai", "nie-obiekt")]
    [InlineData("google", "uciete")]
    [InlineData("google", "html")]
    [InlineData("google", "pusty")]
    [InlineData("google", "nie-obiekt")]
    [InlineData("anthropic", "uciete")]
    [InlineData("anthropic", "html")]
    [InlineData("anthropic", "pusty")]
    [InlineData("anthropic", "nie-obiekt")]
    [InlineData("ollama", "uciete")]
    [InlineData("ollama", "html")]
    [InlineData("ollama", "pusty")]
    [InlineData("ollama", "nie-obiekt")]
    public async Task Unreadable_non_streaming_response_is_a_provider_error(string provider, string what)
    {
        var recording = Recording(provider);
        await using var primary = new FaultyProvider(BrokenBody(what, Fixture(recording.Json)));
        await using var host = Host(provider, primary);

        var error = await Assert.ThrowsAsync<LlmException>(() => CallAsync(host.GetRequiredService<IZiarno>().Chat("sam"), streaming: false));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.True(error.IsTransient);
        Assert.Equal("glowny", error.Provider);
        Assert.Equal(recording.Model, error.ProviderModel);
        Assert.Equal("glowny", error.ModelAlias);
        if (what is "uciete" or "html")
        {
            Assert.IsAssignableFrom<JsonException>(error.InnerException);
        }

        Assert.Single(primary.Requests);
    }

    [Theory]
    [InlineData("openai", "zdarzenie-uciete")]
    [InlineData("openai", "zdarzenie-niepoprawne")]
    [InlineData("google", "zdarzenie-uciete")]
    [InlineData("google", "zdarzenie-niepoprawne")]
    [InlineData("anthropic", "zdarzenie-uciete")]
    [InlineData("anthropic", "zdarzenie-niepoprawne")]
    [InlineData("ollama", "zdarzenie-uciete")]
    [InlineData("ollama", "zdarzenie-niepoprawne")]
    public async Task Stream_with_a_damaged_event_is_a_provider_error(string provider, string what)
    {
        var recording = Recording(provider);
        await using var primary = new FaultyProvider(BrokenStream(what, Fixture(recording.Stream), recording.StreamType));
        await using var host = Host(provider, primary);

        var error = await Assert.ThrowsAsync<LlmException>(() => CallAsync(host.GetRequiredService<IZiarno>().Chat("sam"), streaming: true));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Equal("glowny", error.Provider);
        Assert.Equal(recording.Model, error.ProviderModel);
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
        Assert.Single(primary.Requests);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    [InlineData("ollama")]
    public async Task Stream_cut_between_events_ends_with_a_connection_error(string provider)
    {
        var recording = Recording(provider);
        var events = Events(Fixture(recording.Stream), recording.StreamType);
        await using var primary = new FaultyProvider(FaultyReply.Stream(Fixture(recording.Stream), recording.StreamType,
            breakAfter: Math.Min(3, events.Count - 1), then: StreamEnd.End));
        await using var host = Host(provider, primary);

        var error = await Assert.ThrowsAsync<LlmException>(() => CallAsync(host.GetRequiredService<IZiarno>().Chat("sam"), streaming: true));

        // A normal end before the final event means that the stream ended before the end of the response.
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Equal(recording.Model, error.ProviderModel);
    }

    [Theory]
    [InlineData("openai", false, "uciete")]
    [InlineData("openai", true, "zdarzenie-uciete")]
    [InlineData("google", false, "html")]
    [InlineData("google", true, "zdarzenie-niepoprawne")]
    [InlineData("anthropic", false, "uciete")]
    [InlineData("anthropic", true, "zdarzenie-uciete")]
    [InlineData("ollama", false, "pusty")]
    [InlineData("ollama", true, "zdarzenie-niepoprawne")]
    public async Task Unreadable_response_switches_to_the_fallback_model_and_leaves_a_record(string provider, bool streaming, string what)
    {
        var recording = Recording(provider);
        await using var primary = new FaultyProvider(streaming
            ? BrokenStream(what, Fixture(recording.Stream), recording.StreamType)
            : BrokenBody(what, Fixture(recording.Json)));
        await using var spare = new FaultyProvider(streaming
            ? FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-text-stream.sse"))
            : FaultyReply.Body(Fixture("responses-cache-write.json")));
        await using var host = Host(provider, primary, spare);
        using var scope = UsageScope.Begin();

        var response = await CallAsync(host.GetRequiredService<IZiarno>().Chat("z-zapasem"), streaming);

        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.Equal("zapas", response.GetModelAlias());
        Assert.Single(primary.Requests);
        Assert.Single(spare.Requests);
        // Only the fallback records a success. The primary model has a record of the interrupted call with the error kind where the accounting
        // rules provide for one (Anthropic: usage seen during the call; the others fail before the first chunk, as with 5xx, so no record).
        Assert.Equal("zapas", Assert.Single(scope.Records, r => r.Success).Model);
        Assert.All(scope.Records.Where(r => r.Model == "glowny"), r => Assert.Equal(("abandoned", LlmErrorKind.ServerError), (r.Operation, r.Error)));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    [InlineData("anthropic")]
    [InlineData("ollama")]
    public async Task Stream_cut_midway_leaves_a_record_of_the_interrupted_call_with_the_error_kind(string provider)
    {
        var recording = Recording(provider);
        var events = Events(Fixture(recording.Stream), recording.StreamType);
        var middle = events.Count / 2;
        var cut = events[middle].TrimEnd('\n');
        await using var primary = new FaultyProvider(FaultyReply.Body(string.Concat(events.Take(middle)) + cut[..(cut.Length - 15)], recording.StreamType));
        await using var host = Host(provider, primary);
        using var scope = UsageScope.Begin();
        var updates = 0;

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in host.GetRequiredService<IZiarno>().Chat("sam").GetStreamingResponseAsync("Wymień trzy polskie miasta.", cancellationToken: Ct))
            {
                updates++;
            }
        });

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.True(updates > 0, "part of the response arrived before the damaged event");
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal(("glowny", false, LlmErrorKind.ServerError, true), (record.Model, record.Success, record.Error, record.Streaming));
        Assert.DoesNotContain(scope.Records, r => r.Success);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("google")]
    public async Task Truncated_response_is_retried_on_the_same_model(string provider)
    {
        var json = Fixture(Recording(provider).Json);
        await using var primary = new FaultyProvider(BrokenBody("uciete", json), FaultyReply.Body(json));
        await using var host = Host(provider, primary, retries: 1);

        var response = await CallAsync(host.GetRequiredService<IZiarno>().Chat("sam"), streaming: false);

        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.Equal(2, primary.Requests.Count);
    }

    [Theory]
    [InlineData("openai", "uciete")]
    [InlineData("openai", "html")]
    [InlineData("google", "uciete")]
    [InlineData("google", "pusty")]
    [InlineData("ollama", "html")]
    [InlineData("ollama", "pusty")]
    public async Task Embeddings_with_an_unreadable_response_are_a_provider_error(string provider, string what)
    {
        var json = provider switch
        {
            "openai" => Fixture("openai-embeddings/azure-three.json"),
            "google" => Fixture("gemini-api/embed-batch.json"),
            _ => "",   // there is no /api/embed recording; the gateway HTML and the empty body need no model content
        };
        await using var server = new FaultyProvider(BrokenBody(what, json));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["glowny"] = provider switch
            {
                "openai" => new() { Type = "OpenAI", Endpoint = server.Url + "v1", ApiKey = "offline-fixture" },
                "google" => new() { Type = GoogleProvider.GeminiApiType, Endpoint = server.Url + "v1beta", ApiKey = "offline-fixture" },
                _ => new() { Type = "Ollama", Endpoint = server.Url },
            };
            o.Embeddings["default"] = provider switch
            {
                "openai" => new() { Provider = "glowny", Model = "text-embedding-3-large", Dimensions = 1024 },
                "google" => new() { Provider = "glowny", Model = "gemini-embedding-2", Dimensions = 1536 },
                _ => new() { Provider = "glowny", Model = "embeddinggemma" },
            };
        }).AddOpenAI().AddGoogle().AddOllama();
        await using var host = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["Gdzie drzemie kot?"], cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Equal("glowny", error.Provider);
        Assert.Single(server.Requests);
    }

    [Fact]
    public void ParseJson_passes_LlmException_and_program_errors_through_and_turns_a_wrong_shape_into_a_provider_error()
    {
        var json = Fixture("gemini-api/text.json");

        // A field of a different type than the API promises (InvalidOperationException from JsonElement) and a missing field (KeyNotFoundException).
        var shape = Assert.Throws<LlmException>(() => ProviderHttp.ParseJson(json, "p", "m", root => root.GetProperty("candidates").GetString()));
        Assert.Equal(LlmErrorKind.ServerError, shape.Kind);
        Assert.IsType<InvalidOperationException>(shape.InnerException);
        var missing = Assert.Throws<LlmException>(() => ProviderHttp.ParseJson(json, "p", "m", root => root.GetProperty("brak")));
        Assert.IsType<KeyNotFoundException>(missing.InnerException);

        // A value out of range: a timestamp in milliseconds instead of seconds (an OpenAI-compatible proxy) and a numeric overflow.
        var range = Assert.Throws<LlmException>(() => ProviderHttp.ParseJson(json, "p", "m", _ => DateTimeOffset.FromUnixTimeSeconds(1_740_000_000_000_000)));
        Assert.IsType<ArgumentOutOfRangeException>(range.InnerException);
        var overflow = Assert.Throws<LlmException>(() => ProviderHttp.ParseJson("{\"n\":99999999999}", "p", "m", root => int.Parse(root.GetProperty("n").GetRawText(), System.Globalization.CultureInfo.InvariantCulture)));
        Assert.IsType<OverflowException>(overflow.InnerException);

        // An error from the response content (such as a content filter) passes through unchanged; a program error does not pose as a provider error.
        var own = new LlmException(LlmErrorKind.ContentFiltered, "filtr", "p", "m");
        Assert.Same(own, Assert.Throws<LlmException>(() => ProviderHttp.ParseJson<int>(json, "p", "m", _ => throw own)));
        Assert.Throws<ObjectDisposedException>(() => ProviderHttp.ParseJson<int>(json, "p", "m", _ => throw new ObjectDisposedException("x")));
        Assert.Throws<NullReferenceException>(() => ProviderHttp.ParseJson<int>(json, "p", "m", _ => throw new NullReferenceException()));

        var stream = Assert.Throws<LlmException>(() => ProviderHttp.ParseStreamEvent("{\"a\":", "p", "m", data =>
        {
            using var document = JsonDocument.Parse(data);
            return new[] { 1 };
        }));
        Assert.Equal((LlmErrorKind.ServerError, "p", "m"), (stream.Kind, stream.Provider, stream.ProviderModel));
        Assert.Equal(new[] { 1, 2 }, ProviderHttp.ParseStreamEvent("x", "p", "m", _ => Iterate()));

        static IEnumerable<int> Iterate()
        {
            yield return 1;
            yield return 2;
        }
    }
}
