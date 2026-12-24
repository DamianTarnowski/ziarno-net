using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Limits of strict tools depend on the Claude model: up to 5.5 there are 20 tools, 16 fields with a union and 24 optional fields, on later
/// models 256 tools without field limits. A configured value wins on every model.
/// </summary>
public sealed class AnthropicStrictLimitsByModelTests
{
    private const string Later = "claude-opus-5-6";

    private static readonly AnthropicSettings Claude = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "key", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    /// <summary>260 tools, each with one field with a union and one optional field.</summary>
    private static List<AITool> Catalog()
    {
        var schema = JsonDocument.Parse(
            """{"type":"object","properties":{"id":{"type":["string","null"]},"year":{"type":"integer"}},"required":["id"],"additionalProperties":false}""").RootElement.Clone();
        return [.. Enumerable.Range(1, 260).Select(i => (AITool)AIFunctionFactory.CreateDeclaration($"n{i:000}", $"Tool {i}", schema))];
    }

    private static (List<string> Strict, List<string> Demoted) Tools(string model, AnthropicSettings? settings = null, AdditionalPropertiesDictionary? properties = null)
    {
        var demoted = new List<string>();
        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")],
            new ChatOptions { ModelId = model, Tools = Catalog(), AdditionalProperties = properties }, settings ?? Claude,
            stream: false, useFallback: false, strictDemoted: demoted);
        return ([.. body["tools"]!.AsArray().Where(t => t?["strict"]?.GetValue<bool>() == true).Select(t => t!["name"]!.GetValue<string>())], demoted);
    }

    [Fact]
    public void Later_models_take_256_strict_tools_without_field_limits()
    {
        Assert.Equal(16, Tools("claude-sonnet-5-5").Strict.Count);   // 16 fields with a union

        var (strict, demoted) = Tools("claude-sonnet-5-6");
        Assert.Equal(256, strict.Count);
        Assert.Equal(["n257", "n258", "n259", "n260"], demoted);
    }

    [Fact]
    public void Configured_limit_wins_on_later_models()
    {
        Assert.Equal(5, Tools(Later, Claude with { MaxStrictTools = 5 }).Strict.Count);
        Assert.Equal(16, Tools(Later, Claude with { MaxStrictUnionParameters = 16 }).Strict.Count);
        Assert.Equal(24, Tools(Later, Claude with { MaxStrictOptionalParameters = 24 }).Strict.Count);
        Assert.Equal(5, Tools(Later, properties: new() { [ZiarnoKeys.MaxStrictTools] = 5 }).Strict.Count);
    }

    [Fact]
    public void Limits_from_provider_settings_and_the_defaults_of_the_model()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        AnthropicSettings From(Dictionary<string, string> values)
        {
            var options = new ProviderOptions { Type = AnthropicProvider.Type, ApiKey = "k" };
            foreach (var (key, value) in values)
            {
                options.Settings[key] = value;
            }

            return AnthropicSettings.From(new ProviderContext("claude", options, services));
        }

        var defaults = From([]);
        Assert.Equal((20, 16, 24), defaults.StrictLimits("claude-haiku-5-5"));
        Assert.Equal((256, 0, 0), defaults.StrictLimits(Later));

        // The value 20 written in the configuration is a choice and not the default, so it also holds on later models.
        var configured = From(new() { ["MaxStrictTools"] = "20", ["MaxStrictUnionParameters"] = "8" });
        Assert.Equal((20, 8, 24), configured.StrictLimits("claude-haiku-5-5"));
        Assert.Equal((20, 8, 0), configured.StrictLimits(Later));
    }
}
