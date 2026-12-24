using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;

namespace Ziarno.Tests;

/// <summary>The SDK metadata protocol, offline and without substitute model responses.</summary>
public sealed class StrictGrammarBudgetScopeTests
{
    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    [Theory]
    [InlineData("claude-haiku-5-5", "claude-sonnet-5-5")]
    [InlineData("claude-sonnet-5-5", "claude-haiku-5-5")]
    public void Changing_the_model_does_not_take_over_the_grammar_budget_of_the_previous_turn(string previousModel, string nextModel)
    {
        var (_, previous) = Build(previousModel, []);
        var history = Remember(previous.Fingerprint!);

        var (body, current) = Build(nextModel, history);

        Assert.Equal(2, StrictCount(body));
        Assert.Null(current.WeightBudget);
        Assert.NotEqual(previous.Fingerprint, current.Fingerprint);
    }

    [Fact]
    public void Same_model_keeps_the_budget_after_metadata_is_saved_to_JSON()
    {
        const string model = "claude-haiku-5-5";
        var (_, original) = Build(model, []);
        var remembered = Remember(original.Fingerprint!);
        var json = JsonSerializer.Serialize(remembered[0].AdditionalProperties);
        var metadata = JsonSerializer.Deserialize<AdditionalPropertiesDictionary>(json)!;
        ChatMessage[] restored = [new(ChatRole.Assistant, []) { AdditionalProperties = metadata }];

        var (body, current) = Build(model, restored);

        Assert.Equal(0, StrictCount(body));
        Assert.Equal(0, current.WeightBudget);
        Assert.Equal(original.Fingerprint, current.Fingerprint);
    }

    [Fact]
    public void Fingerprint_of_the_same_model_does_not_depend_on_streaming_or_the_applied_budget()
    {
        var (_, first) = Build("claude-haiku-5-5", []);
        var (_, next) = Build("claude-haiku-5-5", Remember(first.Fingerprint!), stream: true);

        Assert.Equal(first.Fingerprint, next.Fingerprint);
        Assert.Equal(0, next.WeightBudget);
    }

    private static ChatMessage[] Remember(string fingerprint) =>
    [
        // This is metadata written by the SDK, without generated text or a substitute response.
        new(ChatRole.Assistant, [])
        {
            AdditionalProperties = new()
            {
                [AnthropicRequest.ContentProviderKey] = "anthropic",
                [AnthropicStrictGrammar.BudgetKey] = AnthropicStrictGrammar.Marker(fingerprint, 0),
            },
        },
    ];

    private static (JsonObject Body, StrictComplexityReport Report) Build(string model, ChatMessage[] history, bool stream = false)
    {
        using var document = JsonDocument.Parse("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"],"additionalProperties":false}""");
        var schema = document.RootElement.Clone();
        var options = new ChatOptions
        {
            ModelId = model,
            Tools = [AIFunctionFactory.CreateDeclaration("odczyt_a", "Odczyt A.", schema), AIFunctionFactory.CreateDeclaration("odczyt_b", "Odczyt B.", schema)],
        };
        var report = new StrictComplexityReport();
        var body = AnthropicRequest.Build([.. history, new ChatMessage(ChatRole.User, "Test schematu.")], options, Settings,
            stream, useFallback: false, strictReport: report,
            strictWeightBudget: fingerprint => AnthropicStrictGrammar.BudgetFromHistory(history, "anthropic", fingerprint));
        return (body, report);
    }

    private static int StrictCount(JsonObject body) => body["tools"]!.AsArray().Count(tool => tool?["strict"]?.GetValue<bool>() == true);
}
