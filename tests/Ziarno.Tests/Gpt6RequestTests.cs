using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>
/// Requests for the GPT-6 family: reasoning levels, sampling parameters and disabled cache writes. The rules come from a probe of the real
/// API in December 2026.
/// </summary>
public sealed class Gpt6RequestTests
{
    private static readonly OpenAISettings Settings = new("openai", false, new Uri("https://api.openai.com/v1/"), "k", false, true, true,
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));

    private static JsonObject Body(string model, string? effort, float? temperature = null) => ResponsesRequest.Build(
        [new ChatMessage(ChatRole.User, "x")],
        new ChatOptions { ModelId = model, Temperature = temperature, TopP = temperature, AdditionalProperties = effort is null ? null : new() { [ZiarnoKeys.Effort] = effort } },
        Settings, stream: false);

    [Theory]
    [InlineData("gpt-6.2-sol", "none", "low")]
    [InlineData("gpt-6.3-astra", "none", "low")]
    [InlineData("gpt-6.1-sol-eu", "minimal", "low")]
    [InlineData("gpt-6-luna", "none", "none")]
    [InlineData("gpt-6.1-terra", "minimal", "low")]
    [InlineData("gpt-6.2-sol", "max", "max")]
    [InlineData("my-deployment", "max", "xhigh")]
    [InlineData("my-deployment", "none", "none")]
    public void Reasoning_level_is_one_that_the_model_accepts(string model, string effort, string expected) =>
        Assert.Equal(expected, (string?)Body(model, effort)["reasoning"]!["effort"]);

    [Theory]
    [InlineData("gpt-6.2-sol", null, false)]
    [InlineData("gpt-6.2-sol", "none", false)]
    [InlineData("gpt-6-luna", null, false)]
    [InlineData("gpt-6-luna", "low", false)]
    [InlineData("gpt-6-luna", "none", true)]
    [InlineData("my-deployment", "low", true)]
    public void Sampling_parameters_are_sent_only_where_the_model_accepts_them(string model, string? effort, bool sent)
    {
        var body = Body(model, effort, 0.2f);
        Assert.Equal(sent, body.ContainsKey("temperature"));
        Assert.Equal(sent, body.ContainsKey("top_p"));
    }

    /// <summary><c>PromptCacheTtl: off</c>: the explicit mode without breakpoints, so nothing is written to the cache.</summary>
    [Theory]
    [InlineData("gpt-6.2-sol", "off", true)]
    [InlineData("gpt-6.2-sol", "5m", false)]
    [InlineData("gpt-6.2-sol", null, false)]
    [InlineData("my-deployment", "off", false)]
    public void Disabled_prompt_cache_is_the_explicit_mode_without_breakpoints(string model, string? ttl, bool sent)
    {
        var options = new ChatOptions { ModelId = model };
        if (ttl is not null)
        {
            options = options.WithPromptCacheTtl(ttl);
        }

        var body = ResponsesRequest.Build([new(ChatRole.System, "Instructions."), new(ChatRole.User, "x")], options, Settings, stream: false);

        Assert.Equal(sent ? "explicit" : null, (string?)body["prompt_cache_options"]?["mode"]);
        Assert.DoesNotContain("prompt_cache_breakpoint", body.ToJsonString(), StringComparison.Ordinal);
    }
}
