using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Complexity limits of Anthropic strict schemas: 16 fields with a union and 24 optional fields in total across all strict schemas of
/// a request. Ziarno does not send a request that would come back as 400: a response schema over the limit is sent as a format
/// instruction, a tool is sent without strict; a 400 about complexity (internal API limits) leads to retries with a smaller strict set.
/// The limits were measured on Haiku 5.5.
/// </summary>
public sealed class AnthropicStrictComplexityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly AnthropicSettings Claude = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static string NullableFields(int count, string prefix = "f") =>
        string.Join(",", Enumerable.Range(0, count).Select(i => $"\"{prefix}{i}\":{{\"type\":[\"string\",\"null\"]}}"));

    private static string Names(int count, string prefix = "f") => string.Join(",", Enumerable.Range(0, count).Select(i => $"\"{prefix}{i}\""));

    private static JsonElement Schema(string properties, string required) =>
        JsonDocument.Parse($"{{\"type\":\"object\",\"properties\":{{{properties}}},\"required\":[{required}],\"additionalProperties\":false}}").RootElement.Clone();

    private static JsonElement Nullable(int count, string prefix = "f") => Schema(NullableFields(count, prefix), Names(count, prefix));

    private static AIFunctionDeclaration Tool(string name, JsonElement schema) => AIFunctionFactory.CreateDeclaration(name, "Zapisuje rekord " + name, schema);

    private static (JsonObject Body, StrictComplexityReport Report) Build(ChatOptions options, AnthropicSettings? settings = null)
    {
        options.ModelId = "claude-haiku-5-5";
        var report = new StrictComplexityReport();
        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], options, settings ?? Claude, stream: false, useFallback: false,
            strictReport: report);
        return (body, report);
    }

    private static string SystemText(JsonObject body) =>
        string.Join("\n", (body["system"] as JsonArray ?? []).Select(b => b?["text"]?.GetValue<string>()));

    // A union of two object cases with nullable fields inside the cases, and a list with nullable items: the API accepted it next to
    // 12 nullable fields (measured in November 2026), so it counts as 4 fields with a union: u, a, a2, b (not array items, not the root).
    private const string UnionProperties = "\"u\":{\"anyOf\":["
        + "{\"type\":\"object\",\"properties\":{\"case\":{\"type\":\"string\",\"enum\":[\"A\"]},\"a\":{\"type\":[\"string\",\"null\"]},\"a2\":{\"type\":[\"number\",\"null\"]}},\"required\":[\"case\",\"a\",\"a2\"],\"additionalProperties\":false},"
        + "{\"type\":\"object\",\"properties\":{\"case\":{\"type\":\"string\",\"enum\":[\"B\"]},\"b\":{\"anyOf\":[{\"type\":\"string\",\"enum\":[\"x\",\"y\"]},{\"type\":\"null\"}]}},\"required\":[\"case\",\"b\"],\"additionalProperties\":false}"
        + "]},\"lista\":{\"type\":\"array\",\"items\":{\"type\":[\"string\",\"null\"]}},\"opis\":{\"type\":\"string\"}";

    [Fact]
    public void Complexity_is_counted_as_in_the_API()
    {
        var complexity = AnthropicRequest.Complexity(JsonNode.Parse(Schema(UnionProperties, "\"u\",\"lista\"").GetRawText()));

        Assert.Equal(4, complexity.Unions);
        Assert.Equal(1, complexity.Optional);   // "opis" is not in required
        Assert.Equal(new StrictComplexity(16, 0), AnthropicRequest.Complexity(JsonNode.Parse(Nullable(16).GetRawText())));
    }

    [Fact]
    public void Response_schema_over_the_union_limit_becomes_an_instruction_and_within_the_limit_a_structured_output()
    {
        var (within, withinReport) = Build(new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(Nullable(16), "wynik") });
        Assert.NotNull(within["output_config"]?["format"]);
        Assert.False(withinReport.Any);

        var (over, report) = Build(new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(Nullable(17), "wynik") });
        Assert.Null(over["output_config"]?["format"]);
        Assert.Contains("Respond only with valid JSON that conforms to this JSON schema", SystemText(over), StringComparison.Ordinal);
        Assert.Contains("\"f16\"", SystemText(over), StringComparison.Ordinal);
        Assert.Equal(new StrictComplexity(17, 0), report.DemotedFormat);
    }

    [Fact]
    public void Response_schema_over_the_optional_field_limit_becomes_an_instruction()
    {
        var optional = string.Join(",", Enumerable.Range(0, 25).Select(i => $"\"o{i}\":{{\"type\":\"string\"}}"));
        var (body, report) = Build(new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(Schema(optional, ""), "wynik") });

        Assert.Null(body["output_config"]?["format"]);
        Assert.Equal(25, report.DemotedFormat?.Optional);
    }

    [Fact]
    public void Limit_is_counted_jointly_for_the_response_and_strict_tools()
    {
        // Measured: 9 + 9 in structured output and a strict tool, or in two strict tools, gives 400 "18 parameters".
        var (body, report) = Build(new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(Nullable(9), "wynik"),
            Tools = [Tool("zapisz_a", Nullable(9, "g")), Tool("zapisz_b", Nullable(7, "h"))],
        });

        Assert.NotNull(body["output_config"]?["format"]);
        var tools = body["tools"]!.AsArray();
        Assert.Null(tools[0]?["strict"]);                       // 9 + 9 > 16
        Assert.True(tools[1]?["strict"]?.GetValue<bool>());     // 9 + 7 = 16, which fits
        Assert.Equal(["zapisz_a"], report.DemotedTools);
        Assert.Contains("\"g0\"", tools[0]!["input_schema"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Strict_priority_decides_at_the_complexity_limit()
    {
        var options = new ChatOptions
        {
            Tools = [Tool("zapisz_a", Nullable(9)), Tool("zapisz_b", Nullable(9, "g"))],
            AdditionalProperties = new() { [ZiarnoKeys.StrictToolPriority] = "zapisz_b" },
        };

        var (body, report) = Build(options);

        var tools = body["tools"]!.AsArray();
        Assert.Null(tools[0]?["strict"]);
        Assert.True(tools[1]?["strict"]?.GetValue<bool>());
        Assert.Equal(["zapisz_a"], report.DemotedTools);
    }

    [Fact]
    public void Tool_rejected_for_complexity_does_not_take_a_slot_in_the_count_limit()
    {
        // 21 tools: the first has 17 nullable fields (over the limit of 16), the others are simple, so the 20 simple ones become strict.
        // The complex tool has priority so that it is checked first: the rest go from the smallest weight, so without priority the largest
        // tool would come last and be dropped by the count limit instead of by complexity.
        List<AITool> tools = [Tool("zlozone", Nullable(17)), .. Enumerable.Range(1, 20).Select(i => (AITool)Tool($"n{i:00}", Nullable(0)))];
        var demotedByCount = new List<string>();
        var report = new StrictComplexityReport();

        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions
            {
                ModelId = "claude-haiku-5-5", Tools = tools, AdditionalProperties = new() { [ZiarnoKeys.StrictToolPriority] = "zlozone" },
            },
            Claude, stream: false, useFallback: false, strictDemoted: demotedByCount, strictReport: report);

        var strict = body["tools"]!.AsArray().Where(t => t?["strict"] is not null).Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(20, strict.Count);
        Assert.DoesNotContain("zlozone", strict);
        Assert.Equal(["zlozone"], report.DemotedTools);
        Assert.Empty(demotedByCount);
    }

    [Fact]
    public void Tools_without_strict_do_not_count_toward_the_limit_and_a_setting_of_zero_disables_it()
    {
        var (loose, looseReport) = Build(new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(Nullable(16), "wynik"),
            Tools = [Tool("zapisz", Nullable(30))],
            AdditionalProperties = new() { [ZiarnoKeys.StrictTools] = false },
        });
        Assert.NotNull(loose["output_config"]?["format"]);
        Assert.False(looseReport.Any);

        var (unlimited, report) = Build(new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(Nullable(40), "wynik") },
            Claude with { MaxStrictUnionParameters = 0, MaxStrictOptionalParameters = 0 });
        Assert.NotNull(unlimited["output_config"]?["format"]);
        Assert.False(report.Any);
    }

    [Fact]
    public void Provider_settings_of_the_complexity_limits()
    {
        var options = new ProviderOptions
        {
            Type = AnthropicProvider.Type, ApiKey = "klucz",
            Settings = { ["MaxStrictUnionParameters"] = "8", ["MaxStrictOptionalParameters"] = "0" },
        };

        var settings = AnthropicSettings.From(new Ziarno.Providers.ProviderContext("claude", options, new ServiceCollection().BuildServiceProvider()));

        Assert.Equal(8, settings.MaxStrictUnionParameters);
        Assert.Equal(0, settings.MaxStrictOptionalParameters);
        Assert.Equal(AnthropicSettings.DefaultMaxStrictUnionParameters, Claude.MaxStrictUnionParameters);
        Assert.Equal(24, Claude.MaxStrictOptionalParameters);
    }

    /// <summary>
    /// A 400 about complexity (internal API limits): first a smaller set of strict tools (here the only tool is sent without strict), and
    /// only when no strict tools are left is the response schema sent as a format instruction.
    /// </summary>
    [Fact]
    public async Task Complexity_400_first_drops_strict_from_tools_and_then_the_response_schema()
    {
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-fable-5-2.json"));
        var tooComplex = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-strict-too-complex.json"));
        await using var provider = new FaultyProvider(
            FaultyReply.BadRequest(tooComplex),
            FaultyReply.BadRequest(tooComplex),
            FaultyReply.Body(fixture));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["claude"] = new() { Type = AnthropicProvider.Type, Endpoint = provider.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["haiku"] = new() { Provider = "claude", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();

        await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync([new ChatMessage(ChatRole.User, "x")],
            new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(Nullable(3), "wynik"), Tools = [Tool("zapisz", Nullable(2, "g"))] }, Ct);

        Assert.Equal(3, provider.Requests.Count);
        var first = JsonNode.Parse(provider.Requests[0].Body)!.AsObject();
        var second = JsonNode.Parse(provider.Requests[1].Body)!.AsObject();
        var third = JsonNode.Parse(provider.Requests[2].Body)!.AsObject();
        Assert.NotNull(first["output_config"]?["format"]);
        Assert.True(first["tools"]![0]!["strict"]?.GetValue<bool>());
        Assert.NotNull(second["output_config"]?["format"]);
        Assert.Null(second["tools"]![0]!["strict"]);
        Assert.Null(third["output_config"]?["format"]);
        Assert.Null(third["tools"]![0]!["strict"]);
        Assert.Contains("Respond only with valid JSON", SystemText(third), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_400_response_is_not_retried()
    {
        await using var provider = new FaultyProvider(
            FaultyReply.BadRequest("""{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens: must be positive"}}"""));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["claude"] = new() { Type = AnthropicProvider.Type, Endpoint = provider.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["haiku"] = new() { Provider = "claude", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();

        await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat().GetResponseAsync([new ChatMessage(ChatRole.User, "x")],
            new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(Nullable(3), "wynik") }, Ct));
        Assert.Single(provider.Requests);
    }

    /// <summary>A tool with no schema gets an empty object schema next to a strict tool.</summary>
    [Fact]
    public void A_tool_without_a_schema_can_follow_a_strict_one()
    {
        var (body, _) = Build(new ChatOptions { Tools = [Tool("save", Nullable(1)), Tool("refresh", default)] });

        Assert.Equal(true, body["tools"]![0]!["strict"]?.GetValue<bool>());
        Assert.Equal("object", body["tools"]![1]!["input_schema"]!["type"]!.GetValue<string>());
    }
}
