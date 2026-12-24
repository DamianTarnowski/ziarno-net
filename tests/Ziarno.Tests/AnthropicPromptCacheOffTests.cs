using Microsoft.Extensions.AI;
using Ziarno.Anthropic;

namespace Ziarno.Tests;

/// <summary><c>PromptCacheTtl: off</c> for Claude: a request without automatic cache markers, for prompts sent only once.</summary>
public sealed class AnthropicPromptCacheOffTests
{
    private const string Model = "claude-sonnet-5-6";

    private static readonly AnthropicSettings Claude = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "key", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static ChatMessage[] Messages => [new(ChatRole.System, "Instructions."), new(ChatRole.User, "x")];

    private static ChatOptions Off => new ChatOptions { ModelId = Model }.WithPromptCacheTtl("off");

    [Fact]
    public void Off_removes_the_automatic_markers()
    {
        Assert.Contains("cache_control",
            AnthropicRequest.Build(Messages, new ChatOptions { ModelId = Model }, Claude, stream: false, useFallback: false).ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("cache_control",
            AnthropicRequest.Build(Messages, Off, Claude, stream: false, useFallback: false).ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Markers_set_by_the_application_stay()
    {
        var marked = new TextContent("A long document.") { AdditionalProperties = new() { [ZiarnoKeys.CacheBreakpoint] = true } };
        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, [marked, new TextContent("A question")])], Off, Claude, stream: false, useFallback: false);
        Assert.NotNull(body["messages"]![0]!["content"]![0]!["cache_control"]);
        Assert.Null(body["cache_control"]);

        var stable = new TextContent("The stable part.") { AdditionalProperties = new() { [ZiarnoKeys.CacheBreakpoint] = true } };
        var system = AnthropicRequest.Build(
            [new ChatMessage(ChatRole.System, [stable]), new(ChatRole.System, "The changing part."), new(ChatRole.User, "x")],
            Off, Claude, stream: false, useFallback: false)["system"]!.AsArray();
        Assert.NotNull(system[0]!["cache_control"]);
        Assert.Null(system[^1]!["cache_control"]);
    }
}
