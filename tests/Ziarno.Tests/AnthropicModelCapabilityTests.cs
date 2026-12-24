using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;

namespace Ziarno.Tests;

/// <summary>
/// Claude model capability table (<see cref="AnthropicModels"/>) according to the Anthropic documentation as of November 12, 2026: fast mode
/// with and without a beta header, the effort ladder, forced <c>tool_choice</c>, server-side <c>fallbacks</c>. Requests only, no network.
/// </summary>
public sealed class AnthropicModelCapabilityTests
{
    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static readonly DateTimeOffset Nov12 = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LastFastDayOpus48 = new(2026, 11, 30, 23, 59, 59, TimeSpan.Zero);
    private static readonly DateTimeOffset Dec1 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static JsonObject Build(string model, ChatOptions options, AnthropicSettings? settings = null, DateTimeOffset? now = null)
    {
        options.ModelId = model;
        return AnthropicRequest.Build([new ChatMessage(ChatRole.User, "Cześć.")], options, settings ?? Settings, stream: false, useFallback: true, now: now ?? Nov12);
    }

    [Theory]
    [InlineData("claude-fable-5-2", "claude-fable-5-2")]
    [InlineData("models/claude-fable-5-2-20261110", "claude-fable-5-2")]
    [InlineData("publishers/anthropic/models/claude-opus-5-5@20261101", "claude-opus-5-5")]
    [InlineData("Claude-Haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData("claude-opus-4-8", "claude-opus-4-8")]
    public void Identifier_without_the_path_Vertex_version_and_snapshot_date(string model, string expected) =>
        Assert.Equal(expected, AnthropicModels.Normalize(model));

    [Theory]
    [InlineData("claude-opus-5-5", "Native")]
    [InlineData("claude-fable-5-2", "Native")]
    [InlineData("claude-mythos-5-2", "Native")]
    [InlineData("claude-opus-5", "Beta")]
    [InlineData("claude-opus-4-8", "Beta")]
    [InlineData("claude-sonnet-5-5", "None")]
    [InlineData("claude-opus-5-6", "None")]
    [InlineData("claude-sonnet-5-6", "None")]
    [InlineData("claude-sonnet-5", "None")]
    [InlineData("claude-haiku-5-5", "None")]
    [InlineData("claude-fable-5", "None")]
    [InlineData("claude-fable-5-1", "None")]
    [InlineData("claude-mythos-5-1", "None")]
    [InlineData("claude-opus-4-7", "None")]
    [InlineData("claude-opus-4-6", "None")]
    public void Fast_mode_follows_the_exact_table(string model, string expected) =>
        Assert.Equal(expected, AnthropicModels.FastModeFor(model, Nov12).ToString());

    [Fact]
    public void Opus_4_8_loses_fast_mode_at_the_end_of_November_30()
    {
        Assert.Equal(AnthropicModels.FastMode.Beta, AnthropicModels.FastModeFor("claude-opus-4-8", LastFastDayOpus48));
        Assert.Equal(AnthropicModels.FastMode.None, AnthropicModels.FastModeFor("claude-opus-4-8", Dec1));
        Assert.Equal(AnthropicModels.FastMode.Beta, AnthropicModels.FastModeFor("claude-opus-5", Dec1));

        Assert.Equal("fast", Build("claude-opus-4-8", new ChatOptions().WithSpeed("fast"), now: LastFastDayOpus48)["speed"]!.GetValue<string>());
        Assert.Null(Build("claude-opus-4-8", new ChatOptions().WithSpeed("fast"), now: Dec1)["speed"]);
    }

    [Fact]
    public void Speed_field_only_when_fast_is_requested_on_a_model_with_fast_mode()
    {
        Assert.Equal("fast", Build("claude-opus-5-5", new ChatOptions().WithSpeed("fast"))["speed"]!.GetValue<string>());
        Assert.Equal("fast", Build("claude-fable-5-2", new ChatOptions().WithSpeed("FAST"))["speed"]!.GetValue<string>());

        // No request or "standard": no field (also on models with fast mode).
        Assert.Null(Build("claude-opus-5-5", new ChatOptions())["speed"]);
        Assert.Null(Build("claude-opus-5-5", new ChatOptions().WithSpeed("standard"))["speed"]);
        Assert.Null(Build("claude-haiku-5-5", new ChatOptions().WithSpeed("standard"))["speed"]);

        // Models without fast mode: no speed field (instead of a 400 and a retry).
        foreach (var model in new[] { "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-1", "claude-opus-4-7", "claude-opus-4-6" })
        {
            Assert.Null(Build(model, new ChatOptions().WithSpeed("fast"))["speed"]);
        }

        // A retry after a rejection (safety net) disables the field also on a model with fast mode.
        var options = new ChatOptions { ModelId = "claude-opus-5-5" }.WithSpeed("fast");
        Assert.Null(AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], options, Settings, stream: false, useFallback: true, allowSpeed: false)["speed"]);
    }

    [Fact]
    public void Configuration_escape_hatch_adds_a_model_with_fast_mode()
    {
        var settings = Settings with { FastModeModels = AnthropicModels.ParseList(" claude-sonnet-6 ; models/claude-haiku-6-20270101 ") };

        Assert.Equal(AnthropicModels.FastMode.Native, AnthropicModels.FastModeFor("claude-sonnet-6", Nov12, settings.FastModeModels));
        Assert.Equal("fast", Build("claude-haiku-6", new ChatOptions().WithSpeed("fast"), settings)["speed"]!.GetValue<string>());
        Assert.Null(Build("claude-haiku-6", new ChatOptions().WithSpeed("fast"))["speed"]);
    }

    [Fact]
    public void Fast_mode_beta_header_next_to_the_fallback_header()
    {
        using var both = Settings.CreateRequest("{}", stream: false, fallbackBeta: true, fastModeBeta: true);
        Assert.Equal([AnthropicSettings.FallbackBeta, AnthropicModels.FastModeBeta], both.Headers.GetValues("anthropic-beta"));

        using var none = Settings.CreateRequest("{}", stream: false, fallbackBeta: false);
        Assert.False(none.Headers.Contains("anthropic-beta"));
    }

    [Theory]
    [InlineData("claude-fable-5-2", "max", "max")]
    [InlineData("claude-fable-5", "max", "max")]
    [InlineData("claude-opus-5-5", "max", "max")]
    [InlineData("claude-opus-5-6", "max", "max")]
    [InlineData("claude-sonnet-5-6", "max", "max")]
    [InlineData("claude-sonnet-5-5", "max", "max")]
    [InlineData("claude-haiku-5-5", "max", "max")]
    [InlineData("claude-haiku-5-5", "xhigh", "xhigh")]
    [InlineData("claude-opus-4-6", "max", "max")]
    [InlineData("claude-opus-4-6", "xhigh", "high")]
    [InlineData("claude-sonnet-4-6", "xhigh", "high")]
    [InlineData("claude-opus-4-5", "max", "high")]
    [InlineData("claude-opus-4-5", "xhigh", "high")]
    [InlineData("claude-opus-4-5", "medium", "medium")]
    [InlineData("claude-opus-6", "max", "xhigh")]
    [InlineData("claude-opus-6", "high", "high")]
    public void Effort_is_adjusted_to_the_model(string model, string requested, string expected) =>
        Assert.Equal(expected, AnthropicModels.Effort(model, requested));

    [Fact]
    public void Effort_in_the_request_for_models_without_effort_and_without_xhigh()
    {
        // Sonnet 4.5 and Haiku 4.5 reject effort, so the field is not sent at all (neither from ReasoningEffort nor from "max").
        Assert.Null(Build("claude-haiku-4-5", new ChatOptions().WithReasoning(ReasoningEffort.High))["output_config"]);
        Assert.Null(Build("claude-sonnet-4-5-20250929", new ChatOptions().WithMaxEffort())["output_config"]);

        // ExtraHigh on Opus 4.6 becomes "high" (xhigh is a 400 there), while "max" stays.
        Assert.Equal("high", Build("claude-opus-4-6", new ChatOptions().WithReasoning(ReasoningEffort.ExtraHigh))["output_config"]!["effort"]!.GetValue<string>());
        Assert.Equal("max", Build("claude-opus-4-6", new ChatOptions().WithMaxEffort())["output_config"]!["effort"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("claude-fable-5-2", "auto")]
    [InlineData("claude-fable-5-1", "auto")]
    [InlineData("claude-mythos-5-2", "auto")]
    [InlineData("claude-mythos-5-1", "auto")]
    [InlineData("claude-opus-5-5", "auto")]
    [InlineData("claude-opus-5-6", "auto")]
    [InlineData("claude-sonnet-5-6", "auto")]
    [InlineData("claude-sonnet-5-5", "auto")]
    [InlineData("claude-fable-5", "tool")]
    [InlineData("claude-mythos-5", "tool")]
    [InlineData("claude-opus-5", "tool")]
    [InlineData("claude-haiku-5-5", "tool")]
    public void Forced_tool_choice_only_where_the_model_accepts_it(string model, string expected)
    {
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create((string plik) => "ok", "sprawdz", "Sprawdza plik.")],
            ToolMode = ChatToolMode.RequireSpecific("sprawdz"),
        };

        Assert.Equal(expected, Build(model, options)["tool_choice"]!["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("claude-fable-5-2", true)]
    [InlineData("claude-fable-5-1", true)]
    [InlineData("claude-opus-5-5", true)]
    [InlineData("claude-opus-5-6", true)]
    [InlineData("claude-sonnet-5-6", true)]
    [InlineData("claude-opus-5", true)]
    [InlineData("claude-sonnet-5-5", true)]
    [InlineData("claude-fable-5", false)]
    [InlineData("claude-mythos-5-2", false)]
    [InlineData("claude-sonnet-5", false)]
    [InlineData("claude-haiku-5-5", false)]
    public void Server_side_fallbacks_follow_the_model_list(string model, bool expected) =>
        Assert.Equal(expected, Build(model, new ChatOptions()).ContainsKey("fallbacks"));

    [Theory]
    [InlineData("claude-fable-5", "web_search_20260209")]
    [InlineData("claude-mythos-5-2", "web_search_20260209")]
    [InlineData("claude-opus-5-5", "web_search_20260209")]
    [InlineData("claude-opus-5-6", "web_search_20260209")]
    [InlineData("claude-sonnet-5-6", "web_search_20260209")]
    [InlineData("claude-sonnet-4-6", "web_search_20260209")]
    [InlineData("claude-haiku-5-5", "web_search_20250305")]
    [InlineData("claude-sonnet-4-5", "web_search_20250305")]
    public void Web_search_version(string model, string expected) =>
        Assert.Equal(expected, Build(model, new ChatOptions { Tools = [new HostedWebSearchTool()] })["tools"]![0]!["type"]!.GetValue<string>());
}
