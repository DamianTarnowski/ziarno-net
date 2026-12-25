using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Offline (recordings of real Claude Haiku 5.5 responses from November 2026 through <see cref="FaultyProvider"/>): Anthropic rejecting
/// the grammar of strict schemas. Covers classification of all variants of the 400, weight and order of the strict set (the position of
/// a tool in the catalog does not matter), <c>Recover</c> mode (half of the weight, a quarter, no strict, no response schema; memory
/// in the process and in the conversation history; counters in usage and in the record) and <c>Fail</c> mode (an exception with the
/// names of the strict tools).
/// </summary>
public sealed class AnthropicStrictGrammarRecoveryTests
{
    [Theory]
    [InlineData("tool", false)]
    [InlineData("any", false)]
    [InlineData("auto", true)]
    [InlineData("none", true)]
    public void The_final_raw_tool_choice_controls_prefix_mismatch_recovery(string choice, bool automatic)
    {
        using var client = new AnthropicChatClient(Claude, null!);
        var selected = new JsonObject { ["type"] = choice };
        if (choice == "tool") selected["name"] = "lookup";
        var options = new ChatOptions
        {
            ModelId = "claude-sonnet-5-5",
            Tools = [Tool("lookup")],
            ToolMode = automatic ? ChatToolMode.RequireAny : ChatToolMode.Auto,
            RawRepresentationFactory = _ => new JsonObject { ["tool_choice"] = selected.DeepClone() },
        };

        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "Read.")], options, Claude, false, false, client, prefixMismatchBehavior: "error");

        Assert.Equal(choice, (string?)body["tool_choice"]!["type"]);
        Assert.Equal(automatic ? "error" : null, (string?)body["thinking"]?["block_binding"]?["prefix_mismatch_behavior"]);
        Assert.Equal(automatic, body["thinking"] is not null);
    }

    [Theory]
    [InlineData("tool", false)]
    [InlineData("any", false)]
    [InlineData("auto", true)]
    [InlineData("none", true)]
    public void The_final_raw_tool_choice_controls_automatic_reasoning(string choice, bool expectedThinking)
    {
        using var client = new AnthropicChatClient(Claude, null!);
        var selected = new JsonObject { ["type"] = choice };
        if (choice == "tool") selected["name"] = "lookup";
        var options = new ChatOptions
        {
            ModelId = Model,
            Tools = [Tool("lookup")],
            ToolMode = expectedThinking ? ChatToolMode.RequireAny : ChatToolMode.Auto,
            Reasoning = new ReasoningOptions { Output = ReasoningOutput.Summary },
            RawRepresentationFactory = _ => new JsonObject
            {
                ["tool_choice"] = selected.DeepClone(),
                ["tools"] = new JsonArray(new JsonObject { ["name"] = "lookup", ["input_schema"] = JsonNode.Parse(Strings("x").GetRawText()) }),
            },
        };

        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "Read.")], options, Claude, false, false, client);

        Assert.Equal(choice, (string?)body["tool_choice"]!["type"]);
        Assert.Equal(expectedThinking, body["thinking"] is not null);
    }

    [Fact]
    public async Task Raw_strict_tools_in_fail_mode_do_not_retry()
    {
        await using var server = new FaultyProvider(TooLarge());
        await using var host = Services(server, mode: "Fail");
        var options = new ChatOptions
        {
            RawRepresentationFactory = _ => new JsonObject
            {
                ["tools"] = new JsonArray(new JsonObject { ["name"] = "invoice", ["strict"] = true,
                    ["input_schema"] = JsonNode.Parse(Strings("number").GetRawText()) }),
            },
        };

        var failure = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Read.", options, Ct));

        Assert.Contains("invoice", failure.Message, StringComparison.Ordinal);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task Raw_strict_tools_take_part_in_recovery_and_keep_the_application_catalog(bool withTypedTools, bool streaming, bool withHosted = false)
    {
        var request = new JsonObject
        {
            ["tools"] = new JsonArray(
                new JsonObject { ["name"] = "read", ["strict"] = true, ["input_schema"] = JsonNode.Parse(Strings("a", "b", "c").GetRawText()) },
                new JsonObject { ["name"] = Writes[0], ["strict"] = true, ["input_schema"] = JsonNode.Parse(Strings("pozycja", "ilosc", "uzasadnienie").GetRawText()) },
                new JsonObject { ["name"] = "extra", ["input_schema"] = JsonNode.Parse(Strings("a").GetRawText()) }),
        };
        var original = request.ToJsonString();
        var options = new ChatOptions
        {
            Tools = withTypedTools ? [Tool("replaced")] : withHosted ? [new HostedWebSearchTool()] : null,
            RawRepresentationFactory = _ => request,
            AdditionalProperties = new() { [ZiarnoKeys.StrictToolPriority] = new[] { Writes[0] } },
        };
        await using var server = new FaultyProvider(TooLarge(), FaultyReply.FromFile(FixturePath(streaming ? "anthropic-strict-tool-use.sse" : "anthropic-strict-tool-use.json")),
            FaultyReply.FromFile(FixturePath(streaming ? "anthropic-strict-tool-use.sse" : "anthropic-strict-tool-use.json")));
        await using var host = Services(server);
        var chat = host.GetRequiredService<IZiarno>().Chat();

        Task<ChatResponse> Ask(string question) => streaming
            ? chat.GetStreamingResponseAsync(question, options, Ct).ToChatResponseAsync(Ct)
            : chat.GetResponseAsync(question, options, Ct);
        var reply = await Ask("Try the requested change.");
        await Ask("Repeat.");

        Assert.Contains(reply.Messages.SelectMany(m => m.Contents), item => item is FunctionCallContent call && call.Name == Writes[0]);

        Assert.Equal(3, server.Requests.Count);
        Assert.Equal(["read", Writes[0]], Strict(Body(server, 0)));
        Assert.Equal([Writes[0]], Strict(Body(server, 1)));
        Assert.Equal([Writes[0]], Strict(Body(server, 2)));
        Assert.Equal(["read", Writes[0], "extra"], Body(server, 1)["tools"]!.AsArray().Select(t => (string?)t!["name"]));
        Assert.Equal(1, reply.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarRetries));
        Assert.Equal(1, reply.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarDemotedTools));
        Assert.Equal(original, request.ToJsonString());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""[{"name":"lookup","input_schema":{"type":"object"},"strict":false}]""")]
    public void Replacing_the_catalog_does_not_report_discarded_strict_tools(string raw)
    {
        using var client = new AnthropicChatClient(Claude, null!);
        var report = new StrictComplexityReport();
        var options = new ChatOptions
        {
            ModelId = Model,
            Tools = [Tool("discarded")],
            RawRepresentationFactory = _ => new JsonObject { ["tools"] = JsonNode.Parse(raw) },
        };

        _ = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "Read.")], options, Claude, false, false, client, strictReport: report);

        Assert.Empty(report.StrictTools);
        Assert.Null(report.Fingerprint);
        Assert.Equal(0, report.StrictWeight);
    }

    private const string Model = "claude-haiku-5-5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static string Fixture(string name) => File.ReadAllText(FixturePath(name));

    private static readonly AnthropicSettings Claude = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static JsonElement Strings(params string[] names) => JsonDocument.Parse(
        $$"""{"type":"object","properties":{{{string.Join(",", names.Select(n => $"\"{n}\":{{\"type\":\"string\"}}"))}}},"required":[{{string.Join(",", names.Select(n => $"\"{n}\""))}}],"additionalProperties":false}""")
        .RootElement.Clone();

    private static AIFunctionDeclaration Tool(string name, params string[] fields) =>
        AIFunctionFactory.CreateDeclaration(name, "Narzędzie " + name, Strings(fields.Length == 0 ? ["identyfikator", "zakres", "uwagi"] : fields));

    /// <summary>Catalog: 20 tools with three text fields each (weight 4 each, 80 in total), six write tools with priority.</summary>
    private static readonly string[] Writes = ["kosztorys_pozycja_zmien", "kosztorys_wariant", "kosztorys_wariant_przyjmij", "pamiec_zapisz", "wiedza_dodaj", "radar_decyzja"];

    private static List<AITool> Catalog() =>
    [
        .. Writes.Concat([
            "dziennik_ostatnie", "energia_analiza", "harmonogram_terminy", "katalog_pozycja", "kosztorys_pozycje", "kosztorys_sumy", "lejek_szanse",
            "pamiec_lista", "postepowanie_szczegoly", "radar_lista", "terminarz_dzien", "wiedza_szukaj", "wyceny_lista", "zamienniki_szukaj"])
            .Order(StringComparer.Ordinal)
            .Select(n => (AITool)(n == "kosztorys_pozycja_zmien" ? Tool(n, "pozycja", "ilosc", "uzasadnienie") : Tool(n))),
    ];

    private static ChatOptions Options(AdditionalPropertiesDictionary? extra = null, ChatResponseFormat? format = null)
    {
        var properties = new AdditionalPropertiesDictionary { [ZiarnoKeys.StrictToolPriority] = Writes };
        foreach (var (key, value) in extra ?? [])
        {
            properties[key] = value;
        }

        return new ChatOptions { Tools = Catalog(), AdditionalProperties = properties, ResponseFormat = format };
    }

    private static ServiceProvider Services(FaultyProvider server, string? mode = null, string model = Model, bool? refusalFallback = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            if (mode is not null)
            {
                o.Providers["anthropic"].Settings["StrictGrammarTooLarge"] = mode;
            }
            if (refusalFallback is { } enabled)
            {
                o.Providers["anthropic"].Settings["RefusalFallback"] = enabled ? "true" : "false";
            }

            o.Models["claude"] = new() { Provider = "anthropic", Model = model, Pricing = new() { InputPerMillion = 0.10m, OutputPerMillion = 0.50m } };
            o.Tasks["default"] = new() { Model = "claude" };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    private static JsonObject Body(FaultyProvider server, int index) => JsonNode.Parse(server.Requests[index].Body)!.AsObject();

    private static List<string> Strict(JsonObject body) =>
        [.. (body["tools"] as JsonArray ?? []).Where(t => t?["strict"]?.GetValue<bool>() == true).Select(t => t!["name"]!.GetValue<string>())];

    private static FaultyReply TooLarge() => FaultyReply.BadRequest(Fixture("anthropic-strict-grammar-too-large.json"));

    [Theory]
    [InlineData("anthropic-strict-grammar-too-large.json")]
    [InlineData("anthropic-strict-too-complex.json")]
    [InlineData("anthropic-strict-too-many-optional.json")]
    [InlineData("anthropic-strict-too-many-strict.json")]
    [InlineData("anthropic-strict-too-many-unions.json")]
    public void Every_recorded_grammar_rejection_has_a_code_and_is_not_a_rejection_of_another_parameter(string fixture)
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
        var error = AnthropicErrors.FromHttp(400, response.Headers, Fixture(fixture), "anthropic", Model);

        Assert.Equal(LlmException.StrictGrammarTooLargeCode, error.ProviderCode);
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Equal("invalid_request_error", error.ProviderStatus);
        Assert.True(AnthropicStrictGrammar.IsRejected(error));
        Assert.True(AnthropicErrors.IsSchemaTooComplex(error));
        Assert.False(AnthropicErrors.IsFallbackRejected(error) || AnthropicErrors.IsSpeedRejected(error));
    }

    [Fact]
    public void Other_400_rejections_are_not_grammar_rejections()
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
        var binding = AnthropicErrors.FromHttp(400, response.Headers, Fixture("anthropic-thinking-binding-400.json"), "anthropic", Model);
        var other = AnthropicErrors.FromHttp(400, response.Headers,
            """{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens: must be positive"}}""", "anthropic", Model);

        Assert.False(AnthropicStrictGrammar.IsRejected(binding));
        Assert.Equal(LlmException.ThinkingPrefixMismatchCode, binding.ProviderCode);
        Assert.False(AnthropicStrictGrammar.IsRejected(other));
    }

    [Fact]
    public void Strict_schema_weight_is_twice_the_fields_plus_unions_minus_two_and_at_least_one()
    {
        Assert.Equal(4, AnthropicStrictGrammar.Weight(JsonNode.Parse(Strings("a", "b", "c").GetRawText())));
        Assert.Equal(1, AnthropicStrictGrammar.Weight(JsonNode.Parse(Strings("a").GetRawText())));
        Assert.Equal(1, AnthropicStrictGrammar.Weight(JsonNode.Parse("""{"type":"object","properties":{},"additionalProperties":false}""")));

        // An array of objects with a field that allows null: fields "lista", "a", "b" and one union give 2·3 + 1 − 2 = 5.
        Assert.Equal(5, AnthropicStrictGrammar.Weight(JsonNode.Parse("""
            {"type":"object","properties":{"lista":{"type":"array","items":{"type":"object","properties":{"a":{"type":"string"},
            "b":{"type":["number","null"]}},"required":["a","b"],"additionalProperties":false}}},"required":["lista"],"additionalProperties":false}
            """)));

        // Enumeration values do not count (the API accepts 20 tools with an enumeration of 200 values).
        var values = string.Join(",", Enumerable.Range(0, 200).Select(i => $"\"v{i}\""));
        Assert.Equal(1, AnthropicStrictGrammar.Weight(JsonNode.Parse(
            "{\"type\":\"object\",\"properties\":{\"e\":{\"type\":\"string\",\"enum\":[" + values + "]}},\"required\":[\"e\"],\"additionalProperties\":false}")));
    }

    /// <summary>
    /// If the rest of the catalog became strict in catalog order, a tool added in the middle of the list would push out another one.
    /// Instead the priority list goes first in its own order, then tools from the smallest weight, and by name when weights are equal:
    /// a large tool added in the middle does not change the strict set, and the catalog order in the request stays.
    /// </summary>
    [Fact]
    public void Tool_added_in_the_middle_of_the_catalog_does_not_shift_the_strict_set()
    {
        var catalog = Enumerable.Range(1, 22).Select(i => (AITool)Tool($"n{i:00}")).ToList();
        var before = Strict(Build(new ChatOptions { Tools = catalog }).Body);

        var big = Tool("duze_narzedzie", "a", "b", "c", "d", "e", "f");
        var withBig = catalog.Take(3).Append(big).Concat(catalog.Skip(3)).ToList();
        var (body, _) = Build(new ChatOptions { Tools = withBig });

        Assert.Equal([.. Enumerable.Range(1, 20).Select(i => $"n{i:00}")], before);
        Assert.Equal(before, Strict(body));
        Assert.Equal("duze_narzedzie", body["tools"]![3]!["name"]!.GetValue<string>());

        // A smaller tool added at the end goes before larger ones; the priority list still wins over weight.
        var small = Tool("zz_male", "a");
        var withSmall = catalog.Append(small).ToList();
        Assert.Contains("zz_male", Strict(Build(new ChatOptions { Tools = withSmall }).Body));
        var prioritized = Strict(Build(new ChatOptions { Tools = withBig, AdditionalProperties = new() { [ZiarnoKeys.StrictToolPriority] = "duze_narzedzie" } }).Body);
        Assert.Contains("duze_narzedzie", prioritized);
        Assert.Equal(20, prioritized.Count);
    }

    private static (JsonObject Body, StrictComplexityReport Report) Build(ChatOptions options, Func<string, int?>? budget = null)
    {
        options.ModelId = Model;
        var report = new StrictComplexityReport();
        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], options, Claude, stream: false, useFallback: false,
            strictReport: report, strictWeightBudget: budget);
        return (body, report);
    }

    [Fact]
    public void Weight_budget_keeps_priority_first_then_the_smallest_and_zero_removes_everything()
    {
        var (full, fullReport) = Build(Options());
        Assert.Equal(20, Strict(full).Count);
        Assert.Equal(80, fullReport.StrictWeight);
        Assert.NotNull(fullReport.Fingerprint);
        Assert.Null(fullReport.WeightBudget);

        var (half, halfReport) = Build(Options(), _ => 40);
        var kept = Strict(half);
        Assert.Equal(10, kept.Count);
        Assert.All(Writes, w => Assert.Contains(w, kept));
        Assert.Equal(["dziennik_ostatnie", "energia_analiza", "harmonogram_terminy", "katalog_pozycja"], kept.Except(Writes));
        Assert.Equal(10, halfReport.GrammarDemoted.Count);
        Assert.Equal(40, halfReport.StrictWeight);
        Assert.Equal(fullReport.Fingerprint, halfReport.Fingerprint);   // the fingerprint describes the candidates, not the result of the budget

        var (none, noneReport) = Build(Options(), _ => 0);
        Assert.Empty(Strict(none));
        Assert.Equal(20, noneReport.GrammarDemoted.Count);

        // Tools without strict keep their original schema; order and names in the request do not change.
        Assert.Equal(full["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()), none["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Recover_without_streaming_halves_the_weight_and_remembers_in_the_process_and_in_the_history()
    {
        await using var server = new FaultyProvider(TooLarge(), FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.json")));
        ChatResponse first;
        List<LlmUsageRecord> records;
        await using (var host = Services(server))
        {
            var chat = host.GetRequiredService<IZiarno>().Chat();
            using (var turn = UsageScope.Begin())
            {
                first = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Zmień ilość pozycji 1.3 na 12.")], Options(), Ct);
                records = [.. turn.Records.Where(r => r.Operation == "chat")];
            }

            Assert.Equal(2, server.Requests.Count);
            Assert.Equal(20, Strict(Body(server, 0)).Count);
            var kept = Strict(Body(server, 1));
            Assert.Equal(10, kept.Count);
            Assert.Contains(first.Messages[0].Contents, c => c is FunctionCallContent { Name: "kosztorys_pozycja_zmien" });
            Assert.Equal(1, first.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarRetries));
            Assert.Equal(10, first.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarDemotedTools));
            var record = Assert.Single(records);
            Assert.Equal(1, record.StrictGrammarRetries);
            Assert.Equal(10, record.StrictGrammarDemotedTools);
            Assert.True(record.Cost > 0m);   // the cost of the round is the cost of the retry; a rejection has no usage
            var marker = AnthropicRequest.AsString(first.Messages[0].AdditionalProperties?[AnthropicStrictGrammar.BudgetKey]);
            Assert.EndsWith(":40", marker, StringComparison.Ordinal);

            // Process memory: a new conversation with the same catalog starts with the reduced set, without a rejection; the counter of demoted
            // tools stays.
            var again = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Inne pytanie.")], Options(), Ct);
            Assert.Equal(3, server.Requests.Count);
            Assert.Equal(Body(server, 1)["tools"]!.ToJsonString(), Body(server, 2)["tools"]!.ToJsonString());
            Assert.False(again.Usage?.AdditionalCounts?.ContainsKey(ZiarnoKeys.StrictGrammarRetries) == true);
            Assert.Equal(10, again.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarDemotedTools));

            // A different catalog (an added tool) has a different fingerprint: the full set and its own recovery.
            var other = Options();
            other.Tools!.Add(Tool("nowe_narzedzie", "a"));
            await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], other, Ct);
            Assert.Equal(20, Strict(Body(server, 3)).Count);
        }

        // A new process (empty memory) with the history of a saved thread: the set comes from the marker in the assistant message,
        // without a rejection.
        var call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Zmień ilość pozycji 1.3 na 12."),
            .. first.Messages,
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "Zmieniono.")]),
        ];
        var saved = JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(List<ChatMessage>)));
        history = (List<ChatMessage>)JsonSerializer.Deserialize(saved, AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(List<ChatMessage>)))!;
        var before = server.Requests.Count;
        await using (var restarted = Services(server))
        {
            await restarted.GetRequiredService<IZiarno>().Chat().GetResponseAsync(history, Options(), Ct);
        }

        Assert.Equal(before + 1, server.Requests.Count);
        Assert.Equal(Body(server, 1)["tools"]!.ToJsonString(), Body(server, before)["tools"]!.ToJsonString());
    }

    /// <summary>
    /// Process memory applies to new conversations: a conversation whose earlier turn went through with the full set (an assistant message
    /// without a marker) stays with the full set, otherwise the beginning of the request would change.
    /// </summary>
    [Fact]
    public async Task Ongoing_conversation_without_a_marker_does_not_take_the_set_from_process_memory()
    {
        await using var server = new FaultyProvider(TooLarge(), FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.json")));
        await using var host = Services(server);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], Options(), Ct);
        Assert.Equal(10, Strict(Body(server, 1)).Count);

        List<ChatMessage> ongoing =
        [
            new(ChatRole.User, "Pierwsze pytanie."),
            new(ChatRole.Assistant, "Odpowiedź z pełnym zestawem.") { AdditionalProperties = new() { [AnthropicRequest.ContentProviderKey] = "anthropic" } },
            new(ChatRole.User, "Drugie pytanie."),
        ];
        await chat.GetResponseAsync(ongoing, Options(), Ct);

        Assert.Equal(20, Strict(Body(server, 2)).Count);
    }

    [Fact]
    public async Task Recover_while_streaming_from_a_recording()
    {
        await using var server = new FaultyProvider(TooLarge(), FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.sse")));
        await using var host = Services(server);
        var response = await host.GetRequiredService<IZiarno>().Chat()
            .GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Zmień ilość pozycji 1.3 na 12.")], Options(), Ct).ToChatResponseAsync(Ct);

        Assert.Equal(2, server.Requests.Count);
        Assert.True(Body(server, 1)["stream"]!.GetValue<bool>());
        Assert.Equal(10, Strict(Body(server, 1)).Count);
        Assert.Contains(response.Messages.SelectMany(m => m.Contents), c => c is FunctionCallContent { Name: "kosztorys_pozycja_zmien" });
        Assert.Equal(1, response.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarRetries));
        Assert.EndsWith(":40", AnthropicRequest.AsString(response.Messages.Last().AdditionalProperties?[AnthropicStrictGrammar.BudgetKey]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(null, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task RefusalFallback_reflects_the_setting_before_and_after_a_grammar_rejection(bool? configured, bool stream, bool expected)
    {
        var fixture = stream ? "anthropic-strict-tool-use.sse" : "anthropic-strict-tool-use.json";
        await using var server = new FaultyProvider(TooLarge(), FaultyReply.FromFile(FixturePath(fixture)));
        await using var host = Services(server, model: "claude-opus-5-5", refusalFallback: configured);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        ChatMessage[] messages = [new(ChatRole.User, "Zmień ilość pozycji 1.3 na 12.")];
        if (stream)
        {
            await chat.GetStreamingResponseAsync(messages, Options(), Ct).ToChatResponseAsync(Ct);
        }
        else
        {
            await chat.GetResponseAsync(messages, Options(), Ct);
        }

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(20, Strict(Body(server, 0)).Count);
        Assert.Equal(10, Strict(Body(server, 1)).Count);
        Assert.All(server.Requests, request =>
        {
            var body = JsonNode.Parse(request.Body)!.AsObject();
            Assert.Equal(expected ? "default" : null, body["fallbacks"]?.GetValue<string>());
            Assert.Equal(expected, request.Headers.TryGetValue("anthropic-beta", out var beta)
                && beta.Split(',', StringSplitOptions.TrimEntries).Contains(AnthropicSettings.FallbackBeta, StringComparer.Ordinal));
        });
    }

    /// <summary>
    /// Consecutive rejections: half of the weight (10 tools), the priority list alone (6), no strict (0), then no response schema (a format
    /// instruction) and an exception with a code, the number of retries and information about the response schema. The number of steps is
    /// limited; there is no loop.
    /// </summary>
    [Fact]
    public async Task Consecutive_rejections_shrink_the_strict_set_to_zero_then_drop_the_response_schema_and_throw()
    {
        await using var server = new FaultyProvider(TooLarge());   // every request gets the same 400
        await using var host = Services(server);
        var format = ChatResponseFormat.ForJsonSchema(Strings("odpowiedz"), "wynik");
        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat()
            .GetResponseAsync([new ChatMessage(ChatRole.User, "x")], Options(format: format), Ct));

        Assert.Equal(5, server.Requests.Count);
        // The second step does not go below the weight of the six write tools with priority (24 > half of 40): the list alone, not 5 tools.
        Assert.Equal([20, 10, 6, 0, 0], Enumerable.Range(0, 5).Select(i => Strict(Body(server, i)).Count));
        Assert.All(Enumerable.Range(0, 4), i => Assert.NotNull(Body(server, i)["output_config"]?["format"]));
        Assert.Null(Body(server, 4)["output_config"]?["format"]);
        Assert.Equal(LlmException.StrictGrammarTooLargeCode, error.ProviderCode);
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Contains("Retries with a smaller strict set: 4, without success (strict tools in the last request: 0)", error.Message, StringComparison.Ordinal);
        Assert.Contains("Strict tools in the first rejected request (20): ", error.Message, StringComparison.Ordinal);
        Assert.Contains("The request also had a response schema", error.Message, StringComparison.Ordinal);
        Assert.StartsWith("The compiled grammar is too large", error.ProviderMessage, StringComparison.Ordinal);
    }

    /// <summary>
    /// A set that went through only without strict tools and without a response schema is remembered together with the dropped schema
    /// (marker <c>:-1</c>), so the next call uses this shape right away, without four rejections.
    /// </summary>
    [Fact]
    public async Task Dropped_response_schema_is_remembered_together_with_the_set()
    {
        await using var server = new FaultyProvider(TooLarge(), TooLarge(), TooLarge(), TooLarge(), FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.json")));
        await using var host = Services(server);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var format = ChatResponseFormat.ForJsonSchema(Strings("odpowiedz"), "wynik");
        var first = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], Options(format: format), Ct);

        Assert.Equal(5, server.Requests.Count);
        Assert.Equal(4, first.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarRetries));
        Assert.EndsWith(":-1", AnthropicRequest.AsString(first.Messages[0].AdditionalProperties?[AnthropicStrictGrammar.BudgetKey]), StringComparison.Ordinal);

        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "y")], Options(format: format), Ct);
        Assert.Equal(6, server.Requests.Count);
        Assert.Empty(Strict(Body(server, 5)));
        Assert.Null(Body(server, 5)["output_config"]?["format"]);
        Assert.Equal(Body(server, 4)["tools"]!.ToJsonString(), Body(server, 5)["tools"]!.ToJsonString());
        Assert.Equal(Body(server, 4)["system"]!.ToJsonString(), Body(server, 5)["system"]!.ToJsonString());
    }

    /// <summary>
    /// The counter of tools demoted by the grammar does not include tools over <c>MaxStrictTools</c>: the set with a budget is a subset of
    /// the set without one, and tools over the count limit stay in the count limit list. The fingerprint also covers tools without strict.
    /// </summary>
    [Fact]
    public void Budget_does_not_count_tools_over_the_count_limit_and_the_fingerprint_sees_tools_without_strict()
    {
        var catalog = Enumerable.Range(1, 30).Select(i => (AITool)Tool($"n{i:00}")).ToList();
        var overCount = new List<string>();
        var report = new StrictComplexityReport();
        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = Model, Tools = catalog }, Claude,
            stream: false, useFallback: false, strictDemoted: overCount, strictReport: report, strictWeightBudget: _ => 40);

        Assert.Equal(10, Strict(body).Count);
        Assert.Equal(10, report.GrammarDemoted.Count);
        Assert.Equal(10, overCount.Count);
        Assert.Equal([.. Enumerable.Range(21, 10).Select(i => $"n{i:00}")], overCount);

        // Complexity limits: 10 tools with 2 nullable fields each; 16 fields with a union hold 8 tools. With a budget of half the weight 4 stay,
        // and the same 2 as without a budget are dropped for complexity (tools demoted by the grammar keep their part of the limit).
        var nullable = JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":["string","null"]},"b":{"type":["number","null"]}},"required":["a","b"],"additionalProperties":false}""").RootElement.Clone();
        var unions = Enumerable.Range(1, 10).Select(i => (AITool)AIFunctionFactory.CreateDeclaration($"u{i:00}", "Narzędzie", nullable)).ToList();
        var (fullUnions, fullUnionsReport) = Build(new ChatOptions { Tools = unions });
        var (halfUnions, halfUnionsReport) = Build(new ChatOptions { Tools = unions }, _ => fullUnionsReport.StrictWeight / 2);
        Assert.Equal(8, Strict(fullUnions).Count);
        Assert.Equal(4, Strict(halfUnions).Count);
        Assert.Equal(fullUnionsReport.DemotedTools, halfUnionsReport.DemotedTools);
        Assert.Equal(4, halfUnionsReport.GrammarDemoted.Count);
        Assert.Empty(Strict(halfUnions).Except(Strict(fullUnions)));

        var withSearch = catalog.Append(new HostedWebSearchTool()).ToList();
        var (_, plain) = Build(new ChatOptions { Tools = catalog });
        var (_, searching) = Build(new ChatOptions { Tools = withSearch });
        Assert.NotEqual(plain.Fingerprint, searching.Fingerprint);
    }

    [Fact]
    public async Task Fail_without_a_retry_throws_with_the_names_of_the_strict_tools()
    {
        await using var server = new FaultyProvider(TooLarge());
        await using var host = Services(server, "Fail");
        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat()
            .GetResponseAsync([new ChatMessage(ChatRole.User, "x")], Options(), Ct));

        Assert.Single(server.Requests);
        Assert.Equal(LlmException.StrictGrammarTooLargeCode, error.ProviderCode);
        Assert.Contains("Strict tools in the first rejected request (20): ", error.Message, StringComparison.Ordinal);
        Assert.Contains("zamienniki_szukaj", error.Message, StringComparison.Ordinal);
        Assert.Contains("Settings:StrictGrammarTooLarge is set to Fail, so there were no retries", error.Message, StringComparison.Ordinal);

        // A single call can switch the mode with a key in the options (here back to Recover).
        await using var recovering = new FaultyProvider(TooLarge(), FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.json")));
        await using var host2 = Services(recovering, "Fail");
        await host2.GetRequiredService<IZiarno>().Chat().GetResponseAsync([new ChatMessage(ChatRole.User, "x")],
            Options(new() { [ZiarnoKeys.StrictGrammarTooLarge] = "Recover" }), Ct);
        Assert.Equal(2, recovering.Requests.Count);
    }

    [Fact]
    public void Mode_setting_and_validation()
    {
        var provider = new AnthropicProvider();
        Assert.Contains(provider.Validate("claude", new ProviderOptions { Type = AnthropicProvider.Type, Settings = { ["StrictGrammarTooLarge"] = "Zawsze" } }),
            e => e.Contains("StrictGrammarTooLarge", StringComparison.Ordinal));
        Assert.Empty(provider.Validate("claude", new ProviderOptions { Type = AnthropicProvider.Type, Settings = { ["StrictGrammarTooLarge"] = "fail" } }));
        Assert.Equal(StrictGrammarMode.Recover, Claude.StrictGrammarTooLarge);
        var settings = AnthropicSettings.From(new ProviderContext("claude",
            new ProviderOptions { Type = AnthropicProvider.Type, ApiKey = "k", Settings = { ["StrictGrammarTooLarge"] = "Fail" } },
            new ServiceCollection().BuildServiceProvider()));
        Assert.Equal(StrictGrammarMode.Fail, settings.StrictGrammarTooLarge);
        Assert.True(AnthropicStrictGrammar.TryParseMarker("abc:40", out var fp, out var budget) && fp == "abc" && budget == 40);
        Assert.False(AnthropicStrictGrammar.TryParseMarker("abc", out _, out _));
    }

    /// <summary>
    /// A tool that lost strict still has its full schema in the request, and Ziarno checks the call arguments against that schema in the
    /// tool loop (a missing required field, a wrong type, a field outside the schema with <c>additionalProperties: false</c>).
    /// </summary>
    [Fact]
    public void Tool_without_strict_keeps_its_schema_and_the_tool_loop_checks_the_arguments()
    {
        var (body, _) = Build(Options(), _ => 0);
        var demoted = body["tools"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == "zamienniki_szukaj")!;
        Assert.Null(demoted["strict"]);
        Assert.Equal(3, demoted["input_schema"]!["required"]!.AsArray().Count);

        var declaration = (AIFunctionDeclaration)Catalog().Single(t => t.Name == "zamienniki_szukaj");
        Assert.True(Ziarno.Tools.ToolArguments.IsBasicValid(declaration, new FunctionCallContent("c1", "zamienniki_szukaj",
            new Dictionary<string, object?> { ["identyfikator"] = "1", ["zakres"] = "z", ["uwagi"] = "u" })));
        Assert.False(Ziarno.Tools.ToolArguments.IsBasicValid(declaration, new FunctionCallContent("c2", "zamienniki_szukaj",
            new Dictionary<string, object?> { ["identyfikator"] = "1" })));
        Assert.False(Ziarno.Tools.ToolArguments.IsBasicValid(declaration, new FunctionCallContent("c3", "zamienniki_szukaj",
            new Dictionary<string, object?> { ["identyfikator"] = "1", ["zakres"] = "z", ["uwagi"] = "u", ["obce"] = "x" })));
    }

    [Fact]
    public void Round_sums_the_grammar_retries()
    {
        var round = new UsageRound(1,
        [
            new LlmUsageRecord { Task = "t", Model = "m", Provider = "p", StrictGrammarRetries = 2, StrictGrammarDemotedTools = 7 },
            new LlmUsageRecord { Task = "t", Model = "m", Provider = "p", Operation = "abandoned" },
        ]);

        Assert.Equal(2, round.StrictGrammarRetries);
    }
}
