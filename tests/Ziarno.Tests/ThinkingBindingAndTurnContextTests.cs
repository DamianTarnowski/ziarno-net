using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Assistant;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Offline (recordings of real Claude Haiku 5.5 responses from November 2026 through <see cref="FaultyProvider"/>): Anthropic's check
/// that thinking blocks belong to the conversation (modes, beta header, trace of a dropped block, a recognizable 400, Recover,
/// fingerprint of the beginning of the request), turn context of the application (<see cref="TurnContext"/>) and backward
/// compatibility with threads saved before turn context existed.
/// </summary>
public sealed class ThinkingBindingAndTurnContextTests
{
    private const string Model = "claude-haiku-5-5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static ServiceProvider Services(FaultyProvider server, string? mode, string model = Model)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            if (mode is not null)
            {
                o.Providers["anthropic"].Settings["ThinkingPrefixMismatch"] = mode;
            }

            o.Models["claude"] = new() { Provider = "anthropic", Model = model, Pricing = new() { InputPerMillion = 0.10m, OutputPerMillion = 0.50m } };
            o.Tasks["default"] = new() { Model = "claude" };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    /// <summary>History with a thinking block (Haiku recording: thinking + tool_use), a tool result and a new question.</summary>
    private static List<ChatMessage> HistoryWithThinking()
    {
        using var document = JsonDocument.Parse(Fixture("anthropic-thinking-tool.json"));
        var first = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", Model);
        var call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        return
        [
            new(ChatRole.User, "Otwórz skrzynkę B."),
            first.Messages[0],
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "Otwarto skrzynkę B.")]),
            new(ChatRole.User, "A ile to groszy?"),
        ];
    }

    private static string? Behavior(string body) =>
        JsonNode.Parse(body)?["thinking"]?["block_binding"]?["prefix_mismatch_behavior"]?.GetValue<string>();

    private static string Beta(FaultyRequest request) => request.Headers.TryGetValue("anthropic-beta", out var value) ? value : "";

    // ---- Request ----

    [Fact]
    public void Block_binding_field_only_on_models_with_preserved_thinking_and_with_adaptive_thinking()
    {
        JsonObject Build(string model, string? behavior, ChatOptions? options = null)
        {
            options ??= new ChatOptions();
            options.ModelId = model;
            return AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], options, Settings, stream: false, useFallback: false, prefixMismatchBehavior: behavior);
        }

        // Without a mode the request is unchanged (no thinking field).
        Assert.Null(Build(Model, null)["thinking"]);

        // Haiku 5.5 without configured thinking: the adaptive type (the default anyway) is added together with the field.
        var haiku = Build(Model, "drop_block")["thinking"]!.AsObject();
        Assert.Equal("""{"type":"adaptive","block_binding":{"prefix_mismatch_behavior":"drop_block"}}""", haiku.ToJsonString());

        // The thinking summary stays, the field is added.
        var summarized = Build("claude-opus-5-5", "error", new ChatOptions { Reasoning = new() { Output = ReasoningOutput.Summary } })["thinking"]!;
        Assert.Equal("summarized", summarized["display"]!.GetValue<string>());
        Assert.Equal("error", summarized["block_binding"]!["prefix_mismatch_behavior"]!.GetValue<string>());

        // Thinking disabled (Haiku with effort none): the field would cause a 400, so it is left out.
        var disabled = Build(Model, "error", new ChatOptions { Reasoning = new() { Effort = ReasoningEffort.None } })["thinking"]!;
        Assert.Equal("""{"type":"disabled"}""", disabled.ToJsonString());

        // A forced tool without explicit thinking: the request is unchanged (no added thinking and no field).
        var tool = AIFunctionFactory.CreateDeclaration("zapisz", "Zapisuje.", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement);
        var forced = Build(Model, "error", new ChatOptions { Tools = [tool], ToolMode = ChatToolMode.RequireAny });
        Assert.Equal("any", forced["tool_choice"]!["type"]!.GetValue<string>());
        Assert.Null(forced["thinking"]);

        // A model without preserved thinking (Opus 5, Haiku 4.5): no field and no added thinking.
        Assert.Null(Build("claude-opus-5", "error")["thinking"]);
        Assert.Null(Build("claude-haiku-4-5", "drop_block")["thinking"]);

        // A model outside the table, added in the provider settings.
        var extra = Settings with { PreservedThinkingModels = AnthropicModels.ParseList("claude-nowy-6") };
        var future = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "claude-nowy-6" }, extra, false, false, prefixMismatchBehavior: "error");
        Assert.Equal("error", future["thinking"]!["block_binding"]!["prefix_mismatch_behavior"]!.GetValue<string>());
    }

    [Fact]
    public void Provider_setting_and_call_key()
    {
        foreach (var (text, expected) in new[]
        {
            ("", ThinkingBindingMode.Default), ("default", ThinkingBindingMode.Default), ("Observe", ThinkingBindingMode.Observe),
            ("ERROR", ThinkingBindingMode.Error), ("DropBlock", ThinkingBindingMode.DropBlock), ("drop_block", ThinkingBindingMode.DropBlock),
            ("Recover", ThinkingBindingMode.Recover),
        })
        {
            Assert.True(AnthropicThinkingBinding.TryParse(text, out var mode), text);
            Assert.Equal(expected, mode);
        }

        Assert.False(AnthropicThinkingBinding.TryParse("drop", out _));
        var bad = new ProviderOptions { Type = AnthropicProvider.Type, ApiKey = "k", Settings = { ["ThinkingPrefixMismatch"] = "drop" } };
        Assert.Contains("ThinkingPrefixMismatch", Assert.Single(new AnthropicProvider().Validate("claude", bad)), StringComparison.Ordinal);
        var good = new ProviderOptions { Type = AnthropicProvider.Type, ApiKey = "k", Settings = { ["ThinkingPrefixMismatch"] = "Recover" } };
        Assert.Empty(new AnthropicProvider().Validate("claude", good));
        Assert.Equal(ThinkingBindingMode.Recover, AnthropicSettings.From(new ProviderContext("claude", good, new ServiceCollection().BuildServiceProvider())).ThinkingPrefixMismatch);

        // The call key replaces the provider setting; an unreadable value falls back to the provider setting.
        var options = new ChatOptions { AdditionalProperties = new() { [ZiarnoKeys.ThinkingPrefixMismatch] = "DropBlock" } };
        Assert.Equal(ThinkingBindingMode.DropBlock, AnthropicThinkingBinding.Resolve(options, ThinkingBindingMode.Error));
        options.AdditionalProperties[ZiarnoKeys.ThinkingPrefixMismatch] = "cokolwiek";
        Assert.Equal(ThinkingBindingMode.Error, AnthropicThinkingBinding.Resolve(options, ThinkingBindingMode.Error));
        Assert.Equal(ThinkingBindingMode.Observe, AnthropicThinkingBinding.Resolve(null, ThinkingBindingMode.Observe));
    }

    // ---- Responses and errors from recordings ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DropBlock_response_with_a_dropped_block_leaves_a_trace(bool streaming)
    {
        await using var server = new FaultyProvider(streaming
            ? FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-thinking-dropped.sse"))
            : FaultyReply.Body(Fixture("anthropic-thinking-dropped.json")));
        await using var host = Services(server, "DropBlock");
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var response = streaming
            ? await chat.GetStreamingResponseAsync(HistoryWithThinking(), cancellationToken: Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync(HistoryWithThinking(), cancellationToken: Ct);

        var request = Assert.Single(server.Requests);
        Assert.Contains(AnthropicThinkingBinding.Beta, Beta(request), StringComparison.Ordinal);
        Assert.Equal("drop_block", Behavior(request.Body));
        var trace = response.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.ThinkingTransformations) as string
            ?? response.Messages.Select(m => m.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.ThinkingTransformations) as string).First(t => t is not null);
        var entries = JsonNode.Parse(trace!)!.AsArray();
        Assert.All(entries, e => Assert.Equal(("thinking_dropped", "prefix_binding_mismatch"), (e!["type"]!.GetValue<string>(), e["reason"]!.GetValue<string>())));
        Assert.Equal(entries.Count, response.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.ThinkingDroppedBlocks));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Error")]
    public async Task Error_400_bound_to_a_different_conversation_has_a_code_and_a_hint(string? mode)
    {
        // Without the beta header the API adds a sentence about the required header; both are recordings from November 2026.
        await using var server = new FaultyProvider(FaultyReply.BadRequest(Fixture(mode is null ? "anthropic-thinking-binding-400-no-header.json" : "anthropic-thinking-binding-400.json")));
        await using var host = Services(server, mode);
        var history = HistoryWithThinking();

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat()
            .GetResponseAsync(history, new ChatOptions { Instructions = "Inny prompt systemowy." }, Ct));

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Equal(LlmException.ThinkingPrefixMismatchCode, error.ProviderCode);
        Assert.Equal("invalid_request_error", error.ProviderStatus);
        Assert.Contains("bound to a different conversation", error.ProviderMessage, StringComparison.Ordinal);
        Assert.Contains("the system prompt, the tool set or an earlier message has changed", error.Message, StringComparison.Ordinal);
        Assert.Contains("Settings:ThinkingPrefixMismatch", error.Message, StringComparison.Ordinal);
        var request = Assert.Single(server.Requests);   // no retry and no fallback model
        Assert.Equal(mode is null ? null : "error", Behavior(request.Body));
        Assert.Equal(mode is not null, Beta(request).Contains(AnthropicThinkingBinding.Beta, StringComparison.Ordinal));
        // The hint must not look like a rejection of another parameter (the client would then retry the request without it).
        Assert.False(AnthropicErrors.IsFallbackRejected(error) || AnthropicErrors.IsSpeedRejected(error) || AnthropicErrors.IsSchemaTooComplex(error));
    }

    [Fact]
    public async Task Recover_after_400_retries_once_with_dropping_and_remembers_it_in_the_conversation()
    {
        await using var server = new FaultyProvider(
            FaultyReply.BadRequest(Fixture("anthropic-thinking-binding-400.json")),
            FaultyReply.Body(Fixture("anthropic-thinking-dropped.json")),
            FaultyReply.Body(Fixture("anthropic-thinking-dropped.json")));
        await using var host = Services(server, "Recover");
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var history = HistoryWithThinking();

        var response = await chat.GetResponseAsync(history, cancellationToken: Ct);

        Assert.Equal(["error", "drop_block"], server.Requests.Select(r => Behavior(r.Body)));
        Assert.Equal("drop_block", response.Messages[0].AdditionalProperties?["ziarno.anthropic.thinking_binding"]);

        // The next turn with this history (also after saving and loading) drops blocks right away, without a 400.
        history.AddRange(response.Messages);
        history.Add(new ChatMessage(ChatRole.User, "Dziękuję."));
        var restored = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        await chat.GetResponseAsync(restored, cancellationToken: Ct);
        Assert.Equal("drop_block", Behavior(server.Requests[2].Body));
    }

    [Fact]
    public async Task Fingerprint_of_the_request_beginning_shows_prompt_and_tool_changes_before_sending()
    {
        await using var server = new FaultyProvider(
            FaultyReply.Body(Fixture("anthropic-thinking-tool.json")),
            FaultyReply.BadRequest(Fixture("anthropic-thinking-binding-400.json")));
        await using var host = Services(server, null);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var tool = AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.", JsonDocument.Parse("""{"type":"object","properties":{"litera":{"type":"string"}},"required":["litera"]}""").RootElement);

        // Turn 1: the message with a thinking block gets a fingerprint of the system prompt and tools from the moment it was created.
        List<ChatMessage> history = [new(ChatRole.User, "Otwórz skrzynkę B.")];
        var first = await chat.GetResponseAsync(history, new ChatOptions { Instructions = "Prompt A.", Tools = [tool] }, Ct);
        var fingerprint = Assert.IsType<string>(first.Messages[0].AdditionalProperties?["ziarno.anthropic.prefix"]);
        Assert.Matches("^s=[0-9a-f]{12};t=[0-9a-f]{12}$", fingerprint);

        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(first.Messages[0].Contents.OfType<FunctionCallContent>().Single().CallId, "ok")]));
        Assert.Null(AnthropicThinkingBinding.DescribeChange(history, "anthropic", fingerprint, out _));
        var changed = Fingerprint("Prompt B.", [tool]);
        Assert.Equal("the system prompt", AnthropicThinkingBinding.DescribeChange(history, "anthropic", changed, out var stored));
        Assert.Equal(fingerprint, stored);
        Assert.Equal("the system prompt and the tool set", AnthropicThinkingBinding.DescribeChange(history, "anthropic", Fingerprint("Prompt B.", []), out _));
        Assert.Equal("the tool set", AnthropicThinkingBinding.DescribeChange(history, "anthropic", Fingerprint("Prompt A.", []), out _));

        // A later turn with a block under prompt B: compared with the newest fingerprint (a recent change) and, when that matches, with
        // the older one.
        List<ChatMessage> later = [.. history, new(ChatRole.Assistant, "x")
        {
            AdditionalProperties = new() { ["ziarno.anthropic.prefix"] = changed, [AnthropicRequest.ContentProviderKey] = "anthropic" },
        }];
        Assert.Equal("the tool set", AnthropicThinkingBinding.DescribeChange(later, "anthropic", Fingerprint("Prompt B.", []), out var latest));
        Assert.Equal(changed, latest);
        Assert.Equal("the system prompt", AnthropicThinkingBinding.DescribeChange(later, "anthropic", changed, out var older));
        Assert.Equal(fingerprint, older);

        // Moved cache markers do not change the fingerprint (the API does not compare them).
        var body = JsonNode.Parse(server.Bodies[0])!.AsObject();
        body["system"]![0]!.AsObject().Remove("cache_control");
        Assert.Equal(fingerprint, AnthropicThinkingBinding.Fingerprint(body));

        // Turn 2 with a different prompt: a 400 with Ziarno's hint about what changed.
        var error = await Assert.ThrowsAsync<LlmException>(() => chat.GetResponseAsync(history, new ChatOptions { Instructions = "Prompt B.", Tools = [tool] }, Ct));
        Assert.Contains("Ziarno sees a change since the turn with that block: the system prompt.", error.Message, StringComparison.Ordinal);

        string Fingerprint(string instructions, IList<AITool> tools) => AnthropicThinkingBinding.Fingerprint(AnthropicRequest.Build(
            history, new ChatOptions { ModelId = Model, Instructions = instructions, Tools = tools }, Settings, stream: false, useFallback: false));
    }

    // ---- Turn context of the application ----

    [Fact]
    public void TurnContext_is_saved_with_the_question_and_inserted_at_the_same_place()
    {
        var old = new ChatMessage(ChatRole.User, "Wcześniejsze pytanie");
        var question = new ChatMessage(ChatRole.User, "Ile mam faktur?");
        List<ChatMessage> history = [old, new(ChatRole.Assistant, "Odpowiedź."), question];

        Assert.False(TurnContext.TryGet(question, out _));
        TurnContext.Set(question, ["Dziś: 14.11.2026.", "Pamięć: „lubi krótko”\n— „cytat”"]);
        Assert.True(TurnContext.TryGet(question, out var texts));
        Assert.Equal(["Dziś: 14.11.2026.", "Pamięć: „lubi krótko”\n— „cytat”"], texts);
        Assert.IsType<string>(question.Contents[0].AdditionalProperties![TurnContext.Key]);   // text, so it survives every serializer

        var expanded = TurnContext.Expand(history);
        Assert.Equal(4, expanded.Count);
        Assert.Same(old, expanded[0]);                       // a question without saved content does not change
        Assert.True(TurnContext.IsGenerated(expanded[2]));
        Assert.Equal(["Dziś: 14.11.2026.", "Pamięć: „lubi krótko”\n— „cytat”"], expanded[2].Contents.OfType<TextContent>().Select(t => t.Text));
        Assert.Same(question, expanded[3]);
        Assert.Equal(4, TurnContext.Expand(expanded).Count);   // the history is already expanded, so there is no second copy

        // After saving and loading (JsonElement): the same bytes at the same place.
        var restored = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(expanded[2].Contents.OfType<TextContent>().Select(t => t.Text), TurnContext.Expand(restored)[2].Contents.OfType<TextContent>().Select(t => t.Text));

        // An empty decision and a damaged record: nothing is inserted.
        var empty = new ChatMessage(ChatRole.User, "x");
        TurnContext.Set(empty, null);
        Assert.True(TurnContext.TryGet(empty, out var none) && none.Count == 0);
        var broken = new ChatMessage(ChatRole.User, "y");
        broken.Contents[0].AdditionalProperties = new() { [TurnContext.Key] = "{nie json" };
        Assert.Single(TurnContext.Expand([broken]));
        Assert.Throws<ArgumentException>(() => TurnContext.Set(empty, [" "]));
        Assert.Throws<ArgumentException>(() => TurnContext.Set(empty, [new string('a', TurnContext.MaxChars + 1)]));
    }

    [Fact]
    public async Task TurnContextChatClient_runs_once_per_turn_and_never_backward()
    {
        await using var server = new FaultyProvider(
            FaultyReply.Body(Fixture("anthropic-thinking-dropped.json")),
            FaultyReply.Body(Fixture("anthropic-thinking-dropped.json")),
            FaultyReply.Body(Fixture("anthropic-thinking-dropped.json")));
        await using var host = Services(server, null);
        var calls = 0;
        using var chat = new TurnContextChatClient(host.GetRequiredService<IZiarno>().Chat(), (request, _) =>
        {
            calls++;
            return ValueTask.FromResult<IReadOnlyList<string>?>([$"Zdarzenie {calls}: {request.Question.Text}"]);
        });

        // A conversation from before the layer was enabled: an answered question gets no content afterward, the new question does.
        List<ChatMessage> history = [new(ChatRole.User, "Stare pytanie"), new(ChatRole.Assistant, "Stara odpowiedź."), new(ChatRole.User, "Nowe pytanie")];
        var first = await chat.GetResponseAsync(history, cancellationToken: Ct);
        Assert.Equal(1, calls);
        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.User, "Kolejne"));
        await chat.GetResponseAsync(history, cancellationToken: Ct);
        Assert.Equal(2, calls);

        // Another call for the same turn (e.g. after a tool approval) uses the saved content without calling the application again.
        await chat.GetResponseAsync(history, cancellationToken: Ct);
        Assert.Equal(2, calls);

        static List<string> Users(string body) => [.. JsonNode.Parse(body)!["messages"]!.AsArray()
            .Where(m => m!["role"]!.GetValue<string>() == "user")
            .SelectMany(m => m!["content"]!.AsArray().Select(c => c!["text"]?.GetValue<string>() ?? ""))];
        Assert.Equal(["Stare pytanie", "Zdarzenie 1: Nowe pytanie", "Nowe pytanie"], Users(server.Bodies[0]));
        Assert.Equal(["Stare pytanie", "Zdarzenie 1: Nowe pytanie", "Nowe pytanie", "Zdarzenie 2: Kolejne", "Kolejne"], Users(server.Bodies[1]));
        Assert.Equal(server.Bodies[1], server.Bodies[2]);
    }

#if NET11_0_OR_GREATER
    /// <summary>Request messages without cache markers.</summary>
    private static JsonArray Messages(string body)
    {
        var copy = JsonNode.Parse(body)!["messages"]!.DeepClone().AsArray();
        Strip(copy);
        return copy;

        static void Strip(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                obj.Remove("cache_control");
                foreach (var (_, child) in obj.ToList())
                {
                    Strip(child);
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    Strip(item);
                }
            }
        }
    }

#endif
}
