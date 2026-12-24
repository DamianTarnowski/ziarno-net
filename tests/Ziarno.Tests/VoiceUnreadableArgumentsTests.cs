using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Realtime voice and unreadable tool call arguments. The recording of a real gpt-realtime-2.1 session (<c>realtime-tool-call.jsonl</c>:
/// a call to <c>pogoda</c> with <c>{"miasto":"Kraków"}</c>) has mechanically truncated arguments (<c>{"miasto":"Kra</c>); this is a changed
/// recording, not a new model response. The OpenAI Realtime parser then returns a call with <see cref="FunctionCallContent.Exception"/>.
/// The MEAI loop alone (<see cref="FunctionInvokingRealtimeClient"/>) runs the tool with empty arguments; the Ziarno voice loop does
/// not (the model gets an argument error, as in chat). Gemini Live: arguments that are not an object (a changed
/// <c>gemini-live-tool-call.jsonl</c> recording) give a call with an error instead of an empty dictionary.
/// </summary>
public sealed class VoiceUnreadableArgumentsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    // In the JSONL line: "arguments":"{\"miasto\":\"Kraków\"}" → "arguments":"{\"miasto\":\"Kra" (the end of the arguments is cut off).
    private const string RecordedArguments = "\"arguments\":\"{\\\"miasto\\\":\\\"Kraków\\\"}\"";
    private const string CutArguments = "\"arguments\":\"{\\\"miasto\\\":\\\"Kra\"";

    private static List<RealtimeServerMessage> CutSession()
    {
        var lines = File.ReadLines(FixturePath("realtime-tool-call.jsonl")).Where(line => line.Length > 0).ToList();
        Assert.Contains(lines, line => line.Contains(RecordedArguments, StringComparison.Ordinal));
        return [.. lines.Select(line =>
        {
            using var document = JsonDocument.Parse(line.Replace(RecordedArguments, CutArguments, StringComparison.Ordinal));
            return OpenAIRealtimeProtocol.ServerMessage(document.RootElement);
        })];
    }

    /// <summary>A tool with an optional argument: with empty arguments it would run without a parameter binding error.</summary>
    private sealed class Pogoda
    {
        public List<string> Calls { get; } = [];

        public AIFunction Tool() => AIFunctionFactory.Create(
            (string? miasto = null) =>
            {
                lock (Calls)
                {
                    Calls.Add(miasto ?? "(bez miasta)");
                }

                return "Kraków: 17 stopni.";
            },
            "pogoda",
            "Pogoda w mieście.");
    }

    [Fact]
    public void OpenAI_Realtime_parser_returns_a_call_with_an_argument_error()
    {
        // The completed call (response.output_item.done, response.done) has an argument error; the "in_progress" entries with empty
        // arguments (output_item.added) are the same in the recording as without truncation.
        var done = CutSession()
            .Where(m => m.Type == RealtimeServerMessageType.ResponseOutputItemDone || m.Type == RealtimeServerMessageType.ResponseDone)
            .SelectMany(Calls)
            .ToList();

        Assert.NotEmpty(done);
        Assert.All(done, call => Assert.True(ToolArguments.IsUnreadable(call)));
    }

    private static IEnumerable<FunctionCallContent> Calls(RealtimeServerMessage message) => message switch
    {
        ResponseOutputItemRealtimeServerMessage item => item.Item?.Contents.OfType<FunctionCallContent>() ?? [],
        ResponseCreatedRealtimeServerMessage done => done.Items?.SelectMany(i => i.Contents).OfType<FunctionCallContent>() ?? [],
        _ => [],
    };

    [Fact]
    public async Task MEAI_loop_alone_runs_the_tool_with_empty_arguments()
    {
        var replay = new ReplayProvider(CutSession());
        var pogoda = new Pogoda();
        var loop = new FunctionInvokingRealtimeClient(replay);

        await using var session = await loop.CreateSessionAsync(new RealtimeSessionOptions { Tools = [pogoda.Tool()] }, Ct);
        await foreach (var _ in session.GetStreamingResponseAsync(Ct))
        {
        }

        Assert.Equal(["(bez miasta)"], pogoda.Calls);
    }

    [Fact]
    public async Task Ziarno_voice_loop_does_not_run_the_tool_and_returns_an_argument_error()
    {
        var replay = new ReplayProvider(CutSession());
        var services = new ServiceCollection();
        services.AddSingleton<IZiarnoProvider>(replay);
        services.AddZiarno(o =>
        {
            o.Providers["openai"] = new() { Type = ReplayProvider.Type, ApiKey = "k" };
            o.Models["rt"] = new() { Provider = "openai", Model = "gpt-realtime-2.1" };
            o.Realtime.Tasks["glos"] = new() { Model = "rt", Voice = "marin" };
        });
        using var host = services.BuildServiceProvider();
        var pogoda = new Pogoda();

        await using var session = await host.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [pogoda.Tool()] }, Ct);
        await foreach (var _ in session.GetStreamingResponseAsync(Ct))
        {
        }

        Assert.Empty(pogoda.Calls);
        var output = Assert.Single(replay.Sent.OfType<CreateConversationItemRealtimeClientMessage>()
            .SelectMany(m => m.Item.Contents).OfType<FunctionResultContent>());
        Assert.Equal(ToolLoopChatClient.InvalidArgumentsNotice, output.Result?.ToString());
    }

    [Fact]
    public void Gemini_Live_arguments_that_are_not_an_object_give_a_call_with_an_error()
    {
        var lines = File.ReadLines(FixturePath("gemini-live-tool-call.jsonl")).Where(line => line.Length > 0).ToList();
        const string recorded = "\"args\":{\"miasto\":\"Kraków\"}";
        var line = Assert.Single(lines, l => l.Contains(recorded, StringComparison.Ordinal));

        static FunctionCallContent Translate(string text)
        {
            using var document = JsonDocument.Parse(text);
            return new GeminiLiveTranslator().Translate(document.RootElement).SelectMany(Calls).First();
        }

        var valid = Translate(line);
        Assert.Null(valid.Exception);
        Assert.Equal("Kraków", valid.Arguments!["miasto"]!.ToString());

        var cut = Translate(line.Replace(recorded, "\"args\":\"Kraków\"", StringComparison.Ordinal));
        Assert.True(ToolArguments.IsUnreadable(cut));
        Assert.Null(cut.Arguments);
        Assert.Equal("\"Kraków\"", cut.AdditionalProperties![ZiarnoKeys.RawToolArguments]);
        Assert.NotNull(cut.RawRepresentation);

        var none = Translate(line.Replace(recorded, "\"args\":null", StringComparison.Ordinal));
        Assert.Null(none.Exception);
        Assert.Empty(none.Arguments!);
    }

    /// <summary>A provider that replays a recorded session and stores what was sent.</summary>
    private sealed class ReplayProvider(List<RealtimeServerMessage> messages) : IZiarnoProvider, IRealtimeClient, IRealtimeClientSession
    {
        public const string Type = "Replay";

        public List<RealtimeClientMessage> Sent { get; } = [];

        private bool _disposed;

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

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            lock (Sent)
            {
                Sent.Add(message);
            }

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var message in messages)
            {
                await Task.Yield();
                if (_disposed)
                {
                    yield break;
                }

                yield return message;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
