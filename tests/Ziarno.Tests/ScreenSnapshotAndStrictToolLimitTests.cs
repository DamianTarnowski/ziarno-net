using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Assistant;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Testing;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Without a model: cascades of decision models do not fall through to a more expensive path once the budget is exceeded
/// (for a rejected key this is a setting), the screen snapshot without an exception (<see cref="AssistantContextSnapshot.TryFrom"/>),
/// the strict tool limit and enumerations that allow null in an Anthropic request. Live tests cover the behavior of the models.
/// </summary>
public sealed class ScreenSnapshotAndStrictToolLimitTests
{

    [Fact]
    public void Screen_snapshot_TryFrom_without_an_exception()
    {
        var bare = new ToolContext("firma-1", "jan", ToolWriteMode.Suggest);
        Assert.False(AssistantContextSnapshot.TryFrom(bare, out var none));
        Assert.Null(none);
        Assert.False(AssistantContextSnapshot.TryFrom(null, out _));
        Assert.Throws<InvalidOperationException>(() => AssistantContextSnapshot.From(bare));

        using var data = JsonDocument.Parse("""{"rola":"kierownik"}""");
        using var claimData = JsonDocument.Parse("{}");
        var snapshot = new AssistantContextSnapshot(new AssistantContextClaim("faktury.lista", "ui-1", claimData.RootElement), "srv-1", data.RootElement, []);
        var bound = snapshot.Bind(bare);
        Assert.True(AssistantContextSnapshot.TryFrom(bound, out var found));
        Assert.Same(snapshot, found);
        Assert.Same(snapshot, AssistantContextSnapshot.From(bound));
    }

    private static readonly AnthropicSettings Claude = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private const string IdSchema = """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""";

    private static AIFunctionDeclaration Declaration(string name, string schema = IdSchema) =>
        AIFunctionFactory.CreateDeclaration(name, "Narzędzie " + name, JsonDocument.Parse(schema).RootElement.Clone());

    private static (JsonArray Tools, List<string> Demoted) Tools(IList<AITool> tools, AdditionalPropertiesDictionary? properties = null, AnthropicSettings? settings = null)
    {
        var demoted = new List<string>();
        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")],
            new ChatOptions { ModelId = "claude-haiku-5-5", Tools = tools, AdditionalProperties = properties }, settings ?? Claude,
            stream: false, useFallback: false, strictDemoted: demoted);
        return (body["tools"]!.AsArray(), demoted);
    }

    private static List<string> StrictNames(JsonArray tools) =>
        [.. tools.Where(t => t?["strict"]?.GetValue<bool>() == true).Select(t => t!["name"]!.GetValue<string>())];

    [Fact]
    public void Anthropic_strict_tool_limit_of_20_with_priority()
    {
        var catalog = Enumerable.Range(1, 27).Select(i => (AITool)Declaration($"n{i:00}")).ToList();

        // Default: the first 20 in catalog order; the order and schemas of the tools do not change.
        var (tools, demoted) = Tools(catalog);
        Assert.Equal(27, tools.Count);
        Assert.Equal([.. Enumerable.Range(1, 27).Select(i => $"n{i:00}")], tools.Select(t => t!["name"]!.GetValue<string>()));
        Assert.Equal([.. Enumerable.Range(1, 20).Select(i => $"n{i:00}")], StrictNames(tools));
        Assert.Equal([.. Enumerable.Range(21, 7).Select(i => $"n{i:00}")], demoted);
        Assert.Equal(tools[0]!["input_schema"]!.ToJsonString(), tools[26]!["input_schema"]!.ToJsonString());

        // The list from the options (an array or comma-separated text) goes before tools marked on the tool itself, then the rest.
        var withMarker = catalog.Select(t => t.Name == "n24"
            ? (AITool)new MarkedDeclaration((AIFunctionDeclaration)t)
            : t).ToList();
        var (prioritized, _) = Tools(withMarker, new() { [ZiarnoKeys.StrictToolPriority] = "n27, n26" });
        var strict = StrictNames(prioritized);
        Assert.Equal(20, strict.Count);
        Assert.Contains("n27", strict);
        Assert.Contains("n26", strict);
        Assert.Contains("n24", strict);
        Assert.Contains("n17", strict);          // after the three with priority: the first 17 of the catalog (n01…n17)
        Assert.DoesNotContain("n18", strict);

        // The limit from the options and from the provider settings; 0 means no limit.
        Assert.Equal(5, StrictNames(Tools(catalog, new() { [ZiarnoKeys.MaxStrictTools] = 5 }).Tools).Count);
        Assert.Equal(27, StrictNames(Tools(catalog, new() { [ZiarnoKeys.MaxStrictTools] = "0" }).Tools).Count);
        Assert.Equal(27, StrictNames(Tools(catalog, settings: Claude with { MaxStrictTools = 30 }).Tools).Count);
        Assert.Empty(Tools(catalog, new() { [ZiarnoKeys.StrictTools] = false }).Demoted);   // without strict there is nothing to limit
    }

    /// <summary>A declaration that marks strict priority on the tool itself (<see cref="ZiarnoKeys.StrictToolPriority"/> = true).</summary>
    private sealed class MarkedDeclaration(AIFunctionDeclaration inner) : AIFunctionDeclaration
    {
        public override string Name => inner.Name;

        public override string Description => inner.Description;

        public override JsonElement JsonSchema => inner.JsonSchema;

        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } =
            new Dictionary<string, object?> { [ZiarnoKeys.StrictToolPriority] = true };
    }

    private const string NullableEnumSchema = """
        {"type":"object","properties":{
          "id":{"type":"string"},
          "reason":{"description":"Powód","type":["string","null"],"enum":["OutOfScope","TooSmall",null],"default":null},
          "lista":{"type":"array","items":{"type":["string","null"],"enum":["A",null]}},
          "dzien":{"type":["string","null"],"format":"date","enum":["2026-11-13",null]},
          "nic":{"type":["string","null"],"enum":[null]}
        },"required":["id"],"additionalProperties":false}
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Enumeration_with_null_becomes_anyOf_for_Anthropic_in_strict_mode(bool strict)
    {
        var (tools, _) = Tools([Declaration("odrzuc", NullableEnumSchema)], new() { [ZiarnoKeys.StrictTools] = strict });
        var tool = tools.Single()!;
        Assert.Equal(strict, tool["strict"]?.GetValue<bool>() == true);
        if (!strict)
        {
            // Without strict, Anthropic accepts an array of types next to enum, so the schema stays as declared.
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NullableEnumSchema), tool["input_schema"]));
            return;
        }

        var reason = tool["input_schema"]!["properties"]!["reason"]!.AsObject();

        Assert.False(reason.ContainsKey("type"));
        Assert.False(reason.ContainsKey("enum"));
        Assert.Equal("""[{"type":"string","enum":["OutOfScope","TooSmall"]},{"type":"null"}]""", reason["anyOf"]!.ToJsonString());
        Assert.Equal("Powód", reason["description"]!.GetValue<string>()[..5]);
        Assert.Equal("""{"anyOf":[{"type":"string","enum":["A"]},{"type":"null"}]}""", tool["input_schema"]!["properties"]!["lista"]!["items"]!.ToJsonString());
        var properties = tool["input_schema"]!["properties"]!;
        Assert.Equal("""[{"type":"string","enum":["2026-11-13"],"format":"date"},{"type":"null"}]""", properties["dzien"]!["anyOf"]!.ToJsonString());
        Assert.Equal("null", properties["nic"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Enumeration_with_null_in_Anthropic_structured_outputs()
    {
        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions
        {
            ModelId = "claude-haiku-5-5",
            ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(NullableEnumSchema).RootElement.Clone(), "Odrzucenie"),
        }, Claude, stream: false, useFallback: false);

        var reason = body["output_config"]!["format"]!["schema"]!["properties"]!["reason"]!;
        Assert.Equal("""[{"type":"string","enum":["OutOfScope","TooSmall"]},{"type":"null"}]""", reason["anyOf"]!.ToJsonString());
    }
}
