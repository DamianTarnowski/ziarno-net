using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Unreadable tool call arguments: the shared <see cref="ZiarnoJson.CreateFunctionCall(string, string, string?)"/>
/// with the raw text under <see cref="ZiarnoKeys.RawToolArguments"/>, truncated Anthropic <c>tool_use</c> blocks (recordings of
/// claude-haiku-5-5 from November 2026: <c>max_tokens</c> in the middle of the arguments, with and without <c>strict</c>), Gemini with
/// <c>MAX_TOKENS</c> before the call, the Responses API on a gpt-6.1-sol-eu recording with mechanically cut arguments (a cut recording, not
/// a new model response; not confirmed live for the Responses API), the Ziarno tool loop (a call with an argument error never
/// runs), and an application's own loop on declarations only.
/// </summary>
public sealed class ToolArgumentsRawTests
{
    private const string Model = "claude-haiku-5-5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>The raw text: a <c>string</c> in memory, a <c>JsonElement</c> after the history is serialized.</summary>
    private static string? Raw(FunctionCallContent call) => call.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.RawToolArguments) switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    // A gpt-6.1-sol-eu recording: a call to otworz_skrzynke with the arguments {"litera":"B"}. The cut is mechanical: the end of the argument
    // text is removed the way the output limit would remove it.
    private const string RecordedArguments = """{\"litera\":\"B\"}""";
    private const string CutArguments = """{\"litera\":\"B""";

    private static string CutResponsesJson()
    {
        var root = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!;
        var call = root["output"]!.AsArray().Single(i => (string?)i!["type"] == "function_call")!;
        Assert.Equal("""{"litera":"B"}""", (string?)call["arguments"]);
        call["arguments"] = """{"litera":"B""";
        return root.ToJsonString();
    }

    private static string CutResponsesSse()
    {
        var sse = Fixture("responses-reasoning-function-call.sse");
        Assert.Contains(RecordedArguments, sse, StringComparison.Ordinal);
        return sse.Replace(RecordedArguments, CutArguments, StringComparison.Ordinal);
    }

    // ---- ZiarnoJson.CreateFunctionCall ----

    [Fact]
    public void Valid_arguments_carry_no_raw_text()
    {
        var call = ZiarnoJson.CreateFunctionCall("c1", "otworz_skrzynke", """{"litera":"B"}""");

        Assert.Null(call.Exception);
        Assert.Equal("B", call.Arguments!["litera"]!.ToString());
        Assert.Null(call.AdditionalProperties);

        var empty = ZiarnoJson.CreateFunctionCall("c2", "bez_argumentow", null);
        Assert.Null(empty.Exception);
        Assert.Empty(empty.Arguments!);
    }

    [Fact]
    public void Truncated_arguments_give_an_error_and_the_raw_text()
    {
        var call = ZiarnoJson.CreateFunctionCall("c1", "otworz_skrzynke", """{"litera":"B""");

        Assert.NotNull(call.Exception);
        Assert.IsType<JsonException>(call.Exception.InnerException, exactMatch: false);
        Assert.Null(call.Arguments);
        Assert.Equal("""{"litera":"B""", Raw(call));
    }

    [Fact]
    public void Element_that_is_not_an_object_gives_an_error_and_the_element_text()
    {
        using var document = JsonDocument.Parse("""["B"]""");
        var call = ZiarnoJson.CreateFunctionCall("c1", "otworz_skrzynke", document.RootElement);

        Assert.NotNull(call.Exception);
        Assert.Null(call.Arguments);
        Assert.Equal("""["B"]""", Raw(call));

        var missing = ZiarnoJson.CreateFunctionCall("c2", "bez_argumentow", default(JsonElement));
        Assert.Null(missing.Exception);
        Assert.Empty(missing.Arguments!);
    }

    [Fact]
    public void Long_raw_text_is_truncated_with_a_marker_without_splitting_a_surrogate_pair()
    {
        // The last kept position falls on the first half of an emoji, which must not be left alone.
        var raw = "{\"tresc\":\"" + new string('a', ZiarnoJson.MaxRawToolArgumentsChars - 11) + "😀" + new string('b', 10_000);
        var call = ZiarnoJson.CreateFunctionCall("c1", "zapisz_notatke", raw);

        var kept = Raw(call)!;
        var marker = kept.IndexOf(ZiarnoJson.RawToolArgumentsTruncatedMarker, StringComparison.Ordinal);
        Assert.Equal(ZiarnoJson.MaxRawToolArgumentsChars - 1, marker);
        Assert.False(char.IsHighSurrogate(kept[marker - 1]));
        Assert.EndsWith($"full length {raw.Length} characters]", kept, StringComparison.Ordinal);
        Assert.StartsWith(raw[..1000], kept, StringComparison.Ordinal);
    }

    [Fact]
    public void Call_with_an_error_and_no_arguments_has_empty_raw_text()
    {
        var call = ZiarnoJson.CreateUnreadableFunctionCall("c1", "zapisz_notatke", null, new InvalidOperationException("urwane"));

        Assert.Null(call.Arguments);
        Assert.Equal("urwane", call.Exception!.Message);
        Assert.Equal("", Raw(call));
    }

    // ---- Anthropic: recordings from November 2026 ----

    private static async Task<(AnthropicStreamState State, List<ChatResponseUpdate> Updates)> StreamAsync(string sse)
    {
        string? messageId = null;
        AnthropicStreamState? state = null;
        state = new AnthropicStreamState("anthropic", Model, () => messageId ??= state!.Segment.Id ?? "x");
        var updates = new List<ChatResponseUpdate>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "anthropic", Model, Ct))
        {
            updates.AddRange(state.Apply(data));
        }

        Assert.True(state.Completed);
        return (state, updates);
    }

    /// <summary>
    /// A stream without <c>strict</c>: the API sent the beginning of the arguments, <c>{"tytul": "Historia Polski"</c>, then <c>max_tokens</c>
    /// without <c>content_block_stop</c>. The block must not silently get <c>input: {}</c>: its content in the segment is a call
    /// with an error and the raw text, the replay has a valid <c>input</c> without the marker, and the response ends with
    /// <see cref="LlmErrorKind.OutputTruncated"/>, as without streaming, with no call in the updates. The same stream ended
    /// differently (a mechanical change of the recording: <c>stop_reason: refusal</c>) yields the same call with an error at the end of the message.
    /// </summary>
    [Fact]
    public async Task Anthropic_stream_cut_inside_the_arguments()
    {
        var (state, updates) = await StreamAsync(Fixture("anthropic-truncated-tool-use.sse"));

        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal("max_tokens", state.Segment.StopReason);
        var block = Assert.Single(state.Segment.Blocks);
        var call = Assert.IsType<FunctionCallContent>(AnthropicParser.Content(block));
        Assert.NotNull(call.Exception);
        Assert.Null(call.Arguments);
        Assert.Equal("{\"tytul\": \"Historia Polski\"", Raw(call));

        var replay = Assert.Single(AnthropicParser.ReplayBlocks(state.Segment.Blocks))!.AsObject();
        Assert.Equal("{}", replay["input"]!.ToJsonString());
        Assert.False(replay.ContainsKey(AnthropicParser.UnreadableInputKey));
        Assert.Equal(["type", "id", "name", "input", "caller"], replay.Select(p => p.Key));

        var error = Assert.Throws<LlmException>(() => AnthropicChatClient.BuildResponse([state.Segment], "anthropic", Model));
        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);

        var (refused, refusedUpdates) = await StreamAsync(Fixture("anthropic-truncated-tool-use.sse")
            .Replace("\"stop_reason\":\"max_tokens\"", "\"stop_reason\":\"refusal\"", StringComparison.Ordinal));
        var streamed = Assert.Single(refusedUpdates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        var built = Assert.Single(AnthropicChatClient.BuildResponse([refused.Segment], "anthropic", Model).Messages
            .SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        foreach (var cut in new[] { streamed, built })
        {
            Assert.NotNull(cut.Exception);
            Assert.Null(cut.Arguments);
            Assert.Equal(Raw(call), Raw(cut));
        }
    }

    /// <summary>With <c>strict: true</c> the API sent no part of the arguments, so the truncated call has empty raw text.</summary>
    [Fact]
    public async Task Anthropic_strict_stream_cut_before_the_arguments()
    {
        var (state, updates) = await StreamAsync(Fixture("anthropic-truncated-tool-use-strict.sse"));

        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        var call = Assert.IsType<FunctionCallContent>(AnthropicParser.Content(Assert.Single(state.Segment.Blocks)));
        Assert.NotNull(call.Exception);
        Assert.Equal("", Raw(call));
        Assert.Equal("{}", AnthropicParser.ReplayBlocks(state.Segment.Blocks)[0]!["input"]!.ToJsonString());
    }

    /// <summary>
    /// Without streaming the API puts only complete fields in <c>input</c> (<c>{"tytul":"Historia Polski"}</c>, without the required <c>tresc</c>).
    /// The last block of a response with <c>max_tokens</c> is marked as truncated: a call with an error, and a replay with the API's <c>input</c>.
    /// </summary>
    [Fact]
    public void Anthropic_without_streaming_cut_inside_the_arguments()
    {
        using var document = JsonDocument.Parse(Fixture("anthropic-truncated-tool-use.json"));
        var segment = AnthropicSegment.FromJson(document.RootElement);

        var call = Assert.IsType<FunctionCallContent>(AnthropicParser.Content(Assert.Single(segment.Blocks)));
        Assert.NotNull(call.Exception);
        Assert.Null(call.Arguments);
        Assert.Equal("""{"tytul":"Historia Polski"}""", Raw(call));

        var replay = AnthropicParser.ReplayBlocks(segment.Blocks)[0]!.AsObject();
        Assert.Equal("""{"tytul":"Historia Polski"}""", replay["input"]!.ToJsonString());
        Assert.False(replay.ContainsKey(AnthropicParser.UnreadableInputKey));

        var error = Assert.Throws<LlmException>(() => AnthropicChatClient.BuildResponse([segment], "anthropic", Model));
        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
    }

    /// <summary>
    /// An <c>input</c> that is not an object (a mechanical change of the recording: <c>null</c> and an array) gives a call with an error, and
    /// a valid <c>{}</c> for the replay (the API rejects any other <c>input</c>).
    /// </summary>
    [Theory]
    [InlineData("null", "null")]
    [InlineData("[\"Historia Polski\"]", "[\"Historia Polski\"]")]
    public void Anthropic_without_streaming_input_is_not_an_object(string input, string raw)
    {
        var root = JsonNode.Parse(Fixture("anthropic-truncated-tool-use.json"))!;
        root["stop_reason"] = "tool_use";
        root["content"]![0]!["input"] = JsonNode.Parse(input);
        using var document = JsonDocument.Parse(root.ToJsonString());
        var segment = AnthropicSegment.FromJson(document.RootElement);

        var response = AnthropicChatClient.BuildResponse([segment], "anthropic", Model);
        var call = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.NotNull(call.Exception);
        Assert.Null(call.Arguments);
        Assert.Equal(input == "null" ? "" : raw, Raw(call));
        Assert.Equal("{}", AnthropicParser.ReplayBlocks(segment.Blocks)[0]!["input"]!.ToJsonString());
    }

    /// <summary>
    /// A block closed despite unreadable JSON (a mechanical change of the recording without <c>strict</c>: added <c>content_block_stop</c>
    /// and <c>stop_reason: tool_use</c>, which is what broken JSON from the model without truncation would look like). The stream update and the
    /// response built from the segment give the same call with an error and the raw text; the turn stored for replay has <c>input: {}</c>.
    /// </summary>
    [Fact]
    public async Task Anthropic_closed_block_with_unreadable_JSON_gives_the_same_result_on_both_paths()
    {
        var sse = Fixture("anthropic-truncated-tool-use.sse");
        var delta = sse.IndexOf("event: message_delta", StringComparison.Ordinal);
        sse = sse[..delta] + "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n" + sse[delta..];
        sse = sse.Replace("\"stop_reason\":\"max_tokens\"", "\"stop_reason\":\"tool_use\"", StringComparison.Ordinal);

        var (state, updates) = await StreamAsync(sse);
        var streamed = Assert.Single(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        var response = AnthropicChatClient.BuildResponse([state.Segment], "anthropic", Model);
        var built = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());

        foreach (var call in new[] { streamed, built })
        {
            Assert.NotNull(call.Exception);
            Assert.Null(call.Arguments);
            Assert.Equal(Raw(streamed), Raw(call));
            Assert.StartsWith("{\"tytul\": \"Historia Polski\"", Raw(call), StringComparison.Ordinal);
        }

        Assert.Equal(streamed.CallId, built.CallId);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        var recorded = JsonNode.Parse((string)response.Messages[0].AdditionalProperties![AnthropicRequest.ContentKey]!)!.AsArray();
        Assert.Equal("{}", recorded[0]!["input"]!.ToJsonString());
        Assert.DoesNotContain(AnthropicParser.UnreadableInputKey, recorded.ToJsonString(), StringComparison.Ordinal);

        // Next round: the tool_use block goes back to the API with a valid input object and no foreign fields.
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Zapisz notatkę."),
            .. response.Messages,
            new(ChatRole.Tool, [new FunctionResultContent(built.CallId, "Błąd: argumenty nie są poprawnym JSON-em.")]),
        ];
        var settings = new AnthropicSettings(
            "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
            PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
            TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));
        var body = AnthropicRequest.Build(history, new ChatOptions { ModelId = Model }, settings, stream: false, useFallback: true);
        var toolUse = body["messages"]!.AsArray()[1]!["content"]!.AsArray().Single(b => (string?)b!["type"] == "tool_use")!.AsObject();
        Assert.Equal("{}", toolUse["input"]!.ToJsonString());
        Assert.Equal(["type", "id", "name", "input", "caller"], toolUse.Select(p => p.Key));
    }

    // ---- Gemini (Vertex): MAX_TOKENS before the call ----

    /// <summary>Gemini returns arguments as an object and with <c>MAX_TOKENS</c> returned no call at all (recorded in November 2026).</summary>
    [Fact]
    public void Gemini_max_tokens_without_a_call()
    {
        using var document = JsonDocument.Parse(Fixture("gemini-tool-max-tokens.json"));
        var response = GeminiParser.Parse(document.RootElement, "vertex", "gemini-3.6-flash");

        Assert.Empty(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
    }

    // ---- Responses API: a recording with mechanically cut arguments ----

    /// <summary>The stateless route through LiteLLM: a truncated response carries the usage counted by the provider, also after it becomes an error without retries.</summary>
    [Fact]
    public void Truncated_Responses_reply_on_the_LiteLLM_route_carries_usage()
    {
        // A real recording; only the completion state is changed.
        var root = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!;
        root["status"] = "incomplete";
        root["incomplete_details"] = new JsonObject { ["reason"] = "max_output_tokens" };
        using var document = JsonDocument.Parse(root.ToJsonString());

        var error = Assert.Throws<LlmException>(() => ResponsesParser.Parse(document.RootElement, "litellm", "model", "r1"));
        error = error.WithoutRecovery();

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
        var usage = Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]);
        Assert.Equal((long)root["usage"]!["output_tokens"]!, usage.OutputTokenCount);
        Assert.True(usage.OutputTokenCount > 0);
    }

    [Fact]
    public void Responses_truncated_arguments_without_streaming()
    {
        using var document = JsonDocument.Parse(CutResponsesJson());
        var response = ResponsesParser.Parse(document.RootElement, "azure", "gpt-6.1-sol-eu");

        var call = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.NotNull(call.Exception);
        Assert.Null(call.Arguments);
        Assert.Equal("""{"litera":"B""", Raw(call));
    }

    [Fact]
    public async Task Responses_truncated_arguments_in_a_stream()
    {
        var state = new ResponsesStreamState("azure", "gpt-6.1-sol-eu");
        var updates = new List<ChatResponseUpdate>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(CutResponsesSse()));
        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "azure", "gpt-6.1-sol-eu", Ct))
        {
            updates.AddRange(state.Apply(data));
        }

        var call = Assert.Single(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.NotNull(call.Exception);
        Assert.Equal("""{"litera":"B""", Raw(call));
    }

    // ---- The Ziarno tool loop and an application's own loop ----

    private static ServiceProvider Build(FaultyProvider server, Action<TaskOptions>? task = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["glowny"] = new()
            {
                Type = "OpenAI", Endpoint = server.Url, ApiKey = "nieistotny", TimeoutSeconds = 30,
                Settings = { ["HeadersTimeoutSeconds"] = "30", ["StreamIdleTimeoutSeconds"] = "30" },
            };
            o.Models["glowny"] = new() { Provider = "glowny", Model = "gpt-6.1-sol-eu", Reasoning = "low" };
            var options = new TaskOptions { Model = "glowny" };
            task?.Invoke(options);
            o.Tasks["default"] = options;
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static FaultyReply CutCall(bool streaming) =>
        FaultyReply.Body(streaming ? CutResponsesSse() : CutResponsesJson(), streaming ? "text/event-stream" : "application/json");

    private static FaultyReply Text(bool streaming) => streaming
        ? FaultyReply.Body(Fixture("responses-text-stream.sse"), "text/event-stream")
        : FaultyReply.Body(Fixture("responses-cache-write.json"));

    private static async Task<ChatResponse> RunAsync(IChatClient chat, ChatOptions options, bool streaming) => streaming
        ? await chat.GetStreamingResponseAsync("Otwórz skrzynkę B.", options, Ct).ToChatResponseAsync(Ct)
        : await chat.GetResponseAsync("Otwórz skrzynkę B.", options, Ct);

    /// <summary>A tool with an optional argument: with empty arguments it would run without a parameter binding error.</summary>
    private sealed class Skrzynka
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public AIFunction Tool() => AIFunctionFactory.Create(
            (string? litera = null) =>
            {
                Interlocked.Increment(ref _calls);
                return $"Skrzynka {litera ?? "(bez litery)"}: kartka.";
            },
            "otworz_skrzynke",
            "Otwiera skrzynkę o podanej literze.");
    }

    /// <summary>
    /// Normal mode: a call with unreadable arguments does not run the tool (MEAI would run it with empty arguments),
    /// the model gets a notice about the argument error as the result, and the turn ends with a text response.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ziarno_loop_does_not_run_a_tool_with_unreadable_arguments(bool streaming)
    {
        await using var server = new FaultyProvider(CutCall(streaming), Text(streaming));
        using var host = Build(server);
        var skrzynka = new Skrzynka();

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming);

        Assert.Equal(0, skrzynka.Calls);
        Assert.Equal(2, server.Bodies.Count);
        var output = JsonNode.Parse(server.Bodies[1])!["input"]!.AsArray()
            .Single(i => (string?)i!["type"] == "function_call_output")!["output"]!.GetValue<string>();
        Assert.Equal(ToolLoopChatClient.InvalidArgumentsNotice, output);
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        var result = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Equal(ToolLoopChatClient.InvalidArgumentsNotice, result.Result);
    }

    /// <summary>Fail mode: <see cref="ToolCallException"/> with <see cref="ToolCallFailure.InvalidArguments"/>, and the tool does not run.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ziarno_loop_in_Fail_mode_ends_the_turn_with_an_argument_error(bool streaming)
    {
        await using var server = new FaultyProvider(CutCall(streaming), Text(streaming));
        using var host = Build(server, t => t.ToolErrors = ToolErrorMode.Fail);
        var skrzynka = new Skrzynka();

        var error = await Assert.ThrowsAsync<ToolCallException>(
            () => RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming));

        Assert.Equal(ToolCallFailure.InvalidArguments, error.Reason);
        Assert.Equal(0, skrzynka.Calls);
        Assert.Single(server.Bodies);
    }

    /// <summary>
    /// A call from serialized history loses its <c>Exception</c> (MEAI does not store it), but the raw text remains, so approving
    /// such a call in Suggest mode does not run it either.
    /// </summary>
    [Fact]
    public async Task Approved_call_with_raw_text_does_not_run_after_serialization()
    {
        await using var server = new FaultyProvider(Text(streaming: false));
        using var host = Build(server);
        var skrzynka = new Skrzynka();
        var cut = ZiarnoJson.CreateFunctionCall("call_1", "otworz_skrzynke", """{"litera":"B""");
        var json = JsonSerializer.Serialize<AIContent>(cut, AIJsonUtilities.DefaultOptions);
        var restored = Assert.IsType<FunctionCallContent>(JsonSerializer.Deserialize<AIContent>(json, AIJsonUtilities.DefaultOptions));
        Assert.Null(restored.Exception);
        Assert.Equal("""{"litera":"B""", Raw(restored));

        var tool = new ApprovalRequiredAIFunction(skrzynka.Tool());
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Otwórz skrzynkę B."),
            new(ChatRole.Assistant, [new ToolApprovalRequestContent("r1", restored)]),
            new(ChatRole.User, [new ToolApprovalResponseContent("r1", true, restored)]),
        ];

        await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync(history, new ChatOptions { Tools = [tool] }, Ct);

        Assert.Equal(0, skrzynka.Calls);
        var output = JsonNode.Parse(server.Bodies[0])!["input"]!.AsArray()
            .Single(i => (string?)i!["type"] == "function_call_output")!["output"]!.GetValue<string>();
        Assert.Equal(ToolLoopChatClient.InvalidArgumentsNotice, output);
    }

    /// <summary>
    /// An application's own loop: declarations only. The call returns to the caller in the same response: one request, nothing
    /// run, no exception, no <c>tool_choice: none</c> despite <c>MaxToolRounds: 1</c> and <c>MaxToolCalls: 1</c>; a call
    /// with unreadable arguments carries the error and the raw text, also in the <c>ToolErrors: Model</c> mode.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Application_loop_receives_the_call_of_a_declaration(bool streaming, bool cut)
    {
        var call = streaming
            ? FaultyReply.Body(cut ? CutResponsesSse() : Fixture("responses-reasoning-function-call.sse"), "text/event-stream")
            : FaultyReply.Body(cut ? CutResponsesJson() : Fixture("responses-reasoning-function-call.json"));
        await using var server = new FaultyProvider(call, Text(streaming));
        using var host = Build(server, t =>
        {
            t.MaxToolRounds = 1;
            t.MaxToolCalls = 1;
        });
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"litera":{"type":"string"}},"required":["litera"]}""");
        var options = new ChatOptions { Tools = [AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.", schema.RootElement.Clone())] };

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), options, streaming);

        var returned = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Empty(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Single(server.Bodies);
        Assert.NotEqual("none", (string?)JsonNode.Parse(server.Bodies[0])!["tool_choice"]);
        if (cut)
        {
            Assert.NotNull(returned.Exception);
            Assert.Equal("""{"litera":"B""", Raw(returned));
        }
        else
        {
            Assert.Null(returned.Exception);
            Assert.Equal("B", returned.Arguments!["litera"]!.ToString());
        }
    }

    // ---- Half of a character (for example a cut emoji, \ud83d) in a model response ----

    /// <summary>
    /// The model sent half of a surrogate pair in the arguments. The JSON is valid, but .NET can neither read nor write such text, so
    /// the call in the history would block every following request of the conversation. The tool gets the replacement character and the conversation goes on.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Half_a_character_in_the_arguments_does_not_block_the_conversation(bool streaming)
    {
        const string Broken = """{\"litera\":\"B\\ud83d\"}""";
        var first = streaming
            ? FaultyReply.Body(Fixture("responses-reasoning-function-call.sse").Replace(RecordedArguments, Broken, StringComparison.Ordinal), "text/event-stream")
            : FaultyReply.Body(BrokenJson());
        await using var server = new FaultyProvider(first, Text(streaming));
        using var host = Build(server);
        string? received = null;
        var tool = AIFunctionFactory.Create(Open, "otworz_skrzynke", "Otwiera skrzynkę o podanej literze.");

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [tool] }, streaming);

        Assert.Equal("B\uFFFD", received);
        Assert.Equal(2, server.Bodies.Count);
        Assert.False(string.IsNullOrWhiteSpace(response.Text));

        string Open(string litera)
        {
            received = litera;
            return "kartka";
        }

        static string BrokenJson()
        {
            var root = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!;
            root["output"]!.AsArray().Single(i => (string?)i!["type"] == "function_call")!["arguments"] = """{"litera":"B\ud83d"}""";
            return root.ToJsonString();
        }
    }

    [Fact]
    public async Task Half_a_character_from_Anthropic_and_Gemini_is_replayed_in_the_history()
    {
        var (state, _) = await StreamAsync(Fixture("anthropic-thinking-tool.sse").Replace("""a\": \"B\"}""", """a\": \"B\\ud83d\"}""", StringComparison.Ordinal));
        var claude = AnthropicChatClient.BuildResponse([state.Segment], "anthropic", Model);
        Assert.Equal("B\uFFFD", Letter(claude));
        var claudeBody = AnthropicRequest.Build(Next(claude), new ChatOptions { ModelId = Model },
            new AnthropicSettings("anthropic", new Uri("https://api.anthropic.com/"), "test-key", "2026-10-21",
                PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
                TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)), stream: false, useFallback: false).ToJsonString();
        Assert.Contains("litera", claudeBody, StringComparison.Ordinal);

        var gemini = ProviderHttp.ParseJson(
            Fixture("gemini-function-call.json").Replace("\"litera\": \"B\"", "\"litera\": \"B\\ud83d\"", StringComparison.Ordinal),
            "vertex", "gemini-3.8-flash", root => GeminiParser.Parse(root, "vertex", "gemini-3.8-flash"));
        Assert.Equal("B\uFFFD", Letter(gemini));
        var geminiBody = GeminiRequest.Build(Next(gemini), new ChatOptions { ModelId = "gemini-3.8-flash" }, "vertex").ToJsonString();
        Assert.Contains("litera", geminiBody, StringComparison.Ordinal);

        static string? Letter(ChatResponse response) =>
            ((JsonElement)Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).Arguments!["litera"]!).GetString();

        static List<ChatMessage> Next(ChatResponse response) =>
        [
            new(ChatRole.User, "Otwórz skrzynkę."),
            .. response.Messages,
            new(ChatRole.Tool, [new FunctionResultContent(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single().CallId, "kartka")]),
        ];
    }

    [Theory]
    [InlineData("""{"a":"x\ud83d"}""", """{"a":"x\uFFFD"}""")]
    [InlineData("""{"a":"\ude00x"}""", """{"a":"\uFFFDx"}""")]
    [InlineData("""{"a":"\ud83d\ud83d\ude00"}""", """{"a":"\uFFFD\ud83d\ude00"}""")]
    [InlineData("""{"a":"\uD83D\uDE00"}""", """{"a":"\uD83D\uDE00"}""")]   // a whole pair
    [InlineData("""{"a":"C:\\ud83d"}""", """{"a":"C:\\ud83d"}""")]       // a backslash in the content, not a character code
    [InlineData("""{"a":"\ud8""", """{"a":"\ud8""")]                     // cut JSON stays for the usual error
    public void Only_halves_of_characters_are_repaired(string json, string expected) =>
        Assert.Equal(expected, ZiarnoJson.ReplaceUnpairedSurrogates(json));

    [Fact]
    public void Tool_result_with_half_a_character_can_be_sent()
    {
        using var document = JsonDocument.Parse("""{"text":"x\ud83d","alone":"\ud83d"}""");

        Assert.Equal("{\"text\":\"x\uFFFD\",\"alone\":\"\uFFFD\"}", ZiarnoJson.ToolResultToString(document.RootElement));
        Assert.Equal("\uFFFD", ZiarnoJson.ToolResultToString(document.RootElement.GetProperty("alone")));
    }

    /// <summary>A tool result as a <see cref="JsonNode"/>: half of a character from a code in the JSON and from a text cut in the application.</summary>
    [Fact]
    public void JSON_node_with_half_a_character_can_be_sent()
    {
        const string Expected = "{\"text\":\"x\uFFFD\"}";
        var parsed = JsonNode.Parse("""{"text":"x\ud83d"}""")!;
        var built = new JsonObject { ["text"] = "x\uD83D" };

        Assert.Equal(Expected, ZiarnoJson.ToolResultToString(parsed));
        Assert.Equal("x\uFFFD", (string?)JsonNode.Parse(ZiarnoJson.ToolResultToString(built))!["text"]);
        Assert.Equal("x\uFFFD", (string?)ZiarnoJson.ArgumentsToNode(new Dictionary<string, object?> { ["a"] = parsed })["a"]!["text"]);
        Assert.Equal("x\uFFFD", (string?)ZiarnoJson.ArgumentsToNode(new Dictionary<string, object?> { ["a"] = built })["a"]!["text"]);
        Assert.Equal("""{"letter":"é","text":"a\"b"}""", ZiarnoJson.ToolResultToString(new JsonObject { ["letter"] = "é", ["text"] = "a\"b" }));
    }

    /// <summary>A raw half in the JSON text (arguments from the history of the application), not the code <c>\ud83d</c>.</summary>
    [Fact]
    public void A_raw_half_in_the_arguments_does_not_throw()
    {
        var call = ZiarnoJson.CreateFunctionCall("c1", "echo", "{\"a\":\"x\uD83D\",\"b\":\"\uD83D\uDE00\"}");

        Assert.Null(call.Exception);
        Assert.Equal("x\uFFFD", ((JsonElement)call.Arguments!["a"]!).GetString());
        Assert.Equal("\uD83D\uDE00", ((JsonElement)call.Arguments!["b"]!).GetString());
    }
}
