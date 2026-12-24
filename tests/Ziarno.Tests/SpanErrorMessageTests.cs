using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Anthropic;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// The status description of a span is the error kind, not the exception message (see <see cref="ZiarnoTelemetry"/>): MEAI 11 puts
/// <see cref="Exception.Message"/> there, and it may contain data from a tool or a provider response. The description is read at the moment
/// the span ends, as an exporter sees it. Model responses come from recordings.
/// </summary>
public sealed class SpanErrorMessageTests : IDisposable
{
    private const string Secret = "Employee Jan Kowalski not found, PESEL 44051401359";

    private static readonly string ProviderError =
        $$$"""{"type":"error","error":{"type":"invalid_request_error","message":"{{{Secret}}}"}}""";

    private readonly ConcurrentQueue<(Activity Span, string? Description)> _stopped = new();
    private readonly ActivityListener _listener;
    private readonly Activity _root = new Activity("test-error-message").Start();

    public SpanErrorMessageTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == ZiarnoTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => _stopped.Enqueue((a, a.StatusDescription)),
        };
        ActivitySource.AddActivityListener(_listener);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    /// <summary>Spans of this test (the listener is global for the process).</summary>
    private List<(Activity Span, string? Description)> Spans(string prefix) =>
        [.. _stopped.Where(s => s.Span.TraceId == _root.TraceId && s.Span.OperationName.StartsWith(prefix, StringComparison.Ordinal))];

    private void AssertNoSecret() => Assert.DoesNotContain(_stopped.Where(s => s.Span.TraceId == _root.TraceId), s =>
        s.Description?.Contains("PESEL", StringComparison.Ordinal) == true
        || s.Span.TagObjects.Concat(s.Span.Events.SelectMany(e => e.Tags)).Any(t => t.Value?.ToString()?.Contains("PESEL", StringComparison.Ordinal) == true));

    private static ServiceProvider Host(FaultyProvider server, LogLevel? logs = null)
    {
        var services = new ServiceCollection();
        if (logs is { } level)
        {
            services.AddLogging(b => b.AddProvider(new SinkProvider()).SetMinimumLevel(level));
        }

        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["a"] = new() { Type = "Anthropic", Endpoint = server.Url, ApiKey = "unused" };
            o.Providers["o"] = new() { Type = "OpenAI", Endpoint = server.Url, ApiKey = "unused" };
            o.Models["haiku"] = new() { Provider = "a", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "haiku" };
            o.Embeddings["default"] = new() { Provider = "o", Model = "text-embedding-3-small" };
        }).AddAnthropic().AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static FaultyProvider ToolServer(bool streaming) => streaming
        ? new(FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.sse")), FaultyReply.FromFile(FixturePath("anthropic-text.sse")))
        : new(FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.json")), FaultyReply.FromFile(FixturePath("anthropic-cache-1h-read.json")));

    private static AIFunction Tool(Func<Exception> error) => AIFunctionFactory.Create(
        string (string pozycja, string ilosc) => throw error(), "kosztorys_pozycja_zmien", "Changes the quantity of an item.");

    private static Task<ChatResponse> AskAsync(IChatClient chat, bool streaming, params AITool[] tools)
    {
        var options = new ChatOptions { Tools = tools.Length == 0 ? null : [.. tools] };
        return streaming
            ? chat.GetStreamingResponseAsync("Change the quantity of item 1.3 to 12.", options, Ct).ToChatResponseAsync(Ct)
            : chat.GetResponseAsync("Change the quantity of item 1.3 to 12.", options, Ct);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, LogLevel.None)]
    [InlineData(true, LogLevel.Trace)]
    public async Task Tool_exception_in_a_span_is_the_error_kind(bool streaming, LogLevel? logs)
    {
        await using var server = ToolServer(streaming);
        await using var host = Host(server, logs);

        var response = await AskAsync(host.GetRequiredService<IZiarno>().Chat(), streaming, Tool(() => new InvalidOperationException(Secret)));

        var (span, description) = Assert.Single(Spans("execute_tool"));
        Assert.Equal((ActivityStatusCode.Error, "InvalidOperationException"), (span.Status, description));
        Assert.Equal("System.InvalidOperationException", span.GetTagItem("error.type"));
        Assert.Equal(2, Spans("chat").Count);
        AssertNoSecret();

        // The application still gets the full exception in the tool result.
        var result = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Equal(Secret, result.Exception?.Message);
    }

    [Fact]
    public async Task Toolbox_tool_exception_has_no_content_in_both_spans()
    {
        await using var server = ToolServer(streaming: false);
        await using var host = Host(server);
        var toolbox = new Toolbox().Read(Tool(() => new InvalidOperationException(Secret)));

        await AskAsync(host.GetRequiredService<IZiarno>().Chat(), false, [.. toolbox.For(new ToolContext("firma-a"))]);

        Assert.Equal(["InvalidOperationException", "InvalidOperationException"], Spans("execute_tool").Select(s => s.Description));
        AssertNoSecret();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LLM_error_and_cancellation_in_a_tool_are_the_error_kind(bool canceled)
    {
        await using var server = ToolServer(streaming: false);
        await using var host = Host(server, LogLevel.Warning);

        await AskAsync(host.GetRequiredService<IZiarno>().Chat(), false,
            Tool(() => canceled ? new OperationCanceledException(Secret) : new LlmException(LlmErrorKind.RateLimited, Secret)));

        Assert.Equal(canceled ? "OperationCanceledException" : "RateLimited", Assert.Single(Spans("execute_tool")).Description);
        AssertNoSecret();
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, LogLevel.None)]
    [InlineData(true, LogLevel.Trace)]
    public async Task Provider_error_text_does_not_reach_the_chat_span(bool streaming, LogLevel? logs)
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest(ProviderError));
        await using var host = Host(server, logs);

        var error = await Assert.ThrowsAsync<LlmException>(() => AskAsync(host.GetRequiredService<IZiarno>().Chat(), streaming));

        Assert.Contains("PESEL", error.Message, StringComparison.Ordinal);   // the exception for the application is unchanged
        var (span, description) = Assert.Single(Spans("chat"));
        Assert.Equal((ActivityStatusCode.Error, error.Kind.ToString()), (span.Status, description));
        Assert.Equal(typeof(LlmException).FullName, span.GetTagItem("error.type"));
        AssertNoSecret();
    }

    [Fact]
    public async Task Broken_stream_has_the_error_kind_in_the_span()
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(FixturePath("anthropic-text.sse"), breakAfter: 4));
        await using var host = Host(server);

        var error = await Assert.ThrowsAsync<LlmException>(() => AskAsync(host.GetRequiredService<IZiarno>().Chat(), streaming: true));

        Assert.Equal(error.Kind.ToString(), Assert.Single(Spans("chat")).Description);
    }

    [Fact]
    public async Task Provider_error_text_does_not_reach_the_embeddings_span()
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest(ProviderError));
        await using var host = Host(server);

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["text"], cancellationToken: Ct));

        Assert.Contains("PESEL", error.Message, StringComparison.Ordinal);
        Assert.Equal(error.Kind.ToString(), Assert.Single(Spans("embeddings")).Description);
        AssertNoSecret();
    }

    [Fact]
    public async Task Deliberately_enabled_content_keeps_the_full_error_description()
    {
        await using var server = ToolServer(streaming: false);
        await using var failing = new FaultyProvider(FaultyReply.BadRequest(ProviderError));
        await using var host = Host(server);
        await using var failingHost = Host(failing);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var failingChat = failingHost.GetRequiredService<IZiarno>().Chat();
        chat.GetService<OpenTelemetryChatClient>()!.EnableSensitiveData = true;
        failingChat.GetService<OpenTelemetryChatClient>()!.EnableSensitiveData = true;

        await AskAsync(chat, false, Tool(() => new InvalidOperationException(Secret)));
        await Assert.ThrowsAsync<LlmException>(() => AskAsync(failingChat, false));

        Assert.Equal(Secret, Assert.Single(Spans("execute_tool")).Description);
        Assert.Contains(Spans("chat"), s => s.Description?.Contains("PESEL", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Tool_exception_in_voice_is_the_error_kind()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IZiarnoProvider>(new VoiceReplay());
        services.AddZiarno(o =>
        {
            o.Providers["openai"] = new() { Type = VoiceReplay.Type, ApiKey = "k" };
            o.Models["rt"] = new() { Provider = "openai", Model = "gpt-realtime-2.1" };
            o.Realtime.Tasks["voice"] = new() { Model = "rt", Voice = "marin" };
        });
        await using var host = services.BuildServiceProvider();
        var weather = AIFunctionFactory.Create(string (string miasto) => throw new InvalidOperationException(Secret), "pogoda", "Weather in a city.");

        await using (var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [weather] }, Ct))
        {
            await foreach (var _ in session.GetStreamingResponseAsync(Ct))
            {
            }
        }

        Assert.Equal("InvalidOperationException", Assert.Single(Spans("execute_tool")).Description);
        AssertNoSecret();
    }

    public void Dispose()
    {
        _root.Dispose();
        _listener.Dispose();
    }

    private sealed class SinkProvider : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>A recorded voice session with a call of the tool <c>pogoda</c> (as in <c>RealtimeTests</c>).</summary>
    private sealed class VoiceReplay : IZiarnoProvider, IRealtimeClient, IRealtimeClientSession
    {
        public const string Type = "Replay";

        IReadOnlyCollection<string> IZiarnoProvider.Types => [Type];

        public RealtimeSessionOptions? Options { get; private set; }

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();

        public bool SupportsRealtime(ProviderOptions options) => true;

        public IRealtimeClient CreateRealtimeClient(ProviderContext context) => this;

        public Task<IRealtimeClientSession> CreateSessionAsync(RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
        {
            Options = options;
            return Task.FromResult<IRealtimeClientSession>(this);
        }

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var line in File.ReadLines(FixturePath("realtime-tool-call.jsonl")).Where(line => line.Length > 0))
            {
                await Task.Yield();
                using var document = JsonDocument.Parse(line);
                yield return OpenAIRealtimeProtocol.ServerMessage(document.RootElement);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Dispose()
        {
        }
    }
}
