using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Pipeline;

namespace Ziarno.Tests;

/// <summary>Metrics of authentic recordings only; these tests do not claim a pause_turn call.</summary>
public sealed class AnthropicPartialUsageTests
{
    [Fact]
    public void With_a_server_fallback_the_following_HTTP_still_gets_its_own_output_reservation()
    {
        var progress = new ProviderUsageProgress("p", "claude-haiku-5-5");
        using var entered = progress.Enter();
        var invocation = ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!;
        var first = SseUsage();
        var continuation = JsonUsage();
        continuation.OutputTokenCount = null;
        continuation.ReasoningTokenCount = null;
        continuation.TotalTokenCount = null;
        invocation.BeginHttp().UpdateBilledAttempts([("claude-haiku-5-5", first)], completed: true);
        invocation.BeginHttp().Update(continuation, "claude-haiku-5-5", completed: true);
        invocation.Return();

        var route = Model();
        var whole = ChatUsageAccounting.Resolve(route, progress.ReturnedUsage, 800, 600);
        var cost = progress.Returned(route, whole, 800, 600, useConfiguredPricing: false)!.Value;

        Assert.Equal(UsageTokenSource.Mixed, cost.Source);
        Assert.Equal(719L + 14655, cost.Input);
        Assert.Equal(first.OutputTokenCount + 600, cost.Output);
        Assert.Equal(route.Pricing!.Calculate(first) + route.Pricing.Calculate(14655, 2861, 600, 11788), cost.Cost);
    }

    [Fact]
    public void Completed_segment_and_rejected_HTTP_keep_the_exact_known_cost()
    {
        var progress = new ProviderUsageProgress("p", "claude-haiku-5-5");
        using var entered = progress.Enter();
        var invocation = ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!;
        invocation.BeginHttp().Update(JsonUsage(), "claude-haiku-5-5", completed: true);
        invocation.BeginHttp().Reject();
        var billing = progress.FailedUsage(Model(), 800, 128, 0, 0, previousOnly: false)!.Value;
        Assert.Equal(UsageTokenSource.Provider, billing.Source);
        Assert.Equal(14655, billing.Input);
        Assert.Equal(722, billing.Output);
        Assert.Equal(2861, billing.Cached);
        Assert.Equal(11788, billing.Written);
        Assert.Equal(18637.1m / 1_000_000m, billing.Cost);
    }

    [Fact]
    public void Completed_HTTP_200_without_usage_does_not_disappear_before_a_rejected_continuation()
    {
        var raw = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-web-search.json"))!;
        raw.AsObject().Remove("usage"); // The only mutation of the recording; stop_reason stays original.
        using var document = JsonDocument.Parse(raw.ToJsonString());
        var segment = AnthropicSegment.FromJson(document.RootElement);
        var progress = new ProviderUsageProgress("p", "claude-haiku-5-5");
        using var entered = progress.Enter();
        var invocation = ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!;
        var first = invocation.BeginHttp(); first.Accept();
        first.Update(Usage(segment), segment.Model, completed: true);
        invocation.BeginHttp().Reject();
        var billing = progress.FailedUsage(Model(), 800, 128, 0, 0, previousOnly: false)!.Value;
        Assert.Equal(UsageTokenSource.Estimate, billing.Source);
        Assert.Equal(800, billing.Input); Assert.Equal(128, billing.Output);
        Assert.Equal(1440m / 1_000_000m, billing.Cost);
        Assert.NotNull(progress.FailedUsage(Model(), 800, 128, 0, 0, previousOnly: true));
    }

    [Fact]
    public void Unknown_second_HTTP_adds_only_its_own_estimate_and_success_does_not_duplicate_the_last_invocation()
    {
        var progress = new ProviderUsageProgress("p", "claude-haiku-5-5");
        using var entered = progress.Enter();
        var failed = ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!;
        failed.BeginHttp().Update(JsonUsage(), "claude-haiku-5-5", completed: true);
        failed.BeginHttp(); // Sent without a conclusive response: this is not a rejected HTTP call.
        var success = ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!;
        success.BeginHttp().Update(SseUsage(), "claude-haiku-5-5", completed: true);
        success.Return();
        var prior = progress.FailedUsage(Model(), 800, 128, 0, 0, previousOnly: true)!.Value;
        Assert.Equal(15455, prior.Input); Assert.Equal(722, prior.Output);
        Assert.Equal(UsageTokenSource.Mixed, prior.Source);
        var current = ChatUsageAccounting.Resolve(Model(), SseUsage(), 800, 128);
        var sum = ProviderUsageProgress.Combine(prior, current);
        Assert.Equal(16174, sum.Input); Assert.Equal(1008, sum.Output);
        Assert.Equal(12503, sum.Written);
        Assert.Equal(21764.85m / 1_000_000m, sum.Cost);
    }

    [Fact]
    public void Unfinished_output_counter_is_a_floor_and_does_not_disable_the_text_estimate()
    {
        var progress = new ProviderUsageProgress("p", "claude-haiku-5-5");
        using var entered = progress.Enter();
        var request = ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!.BeginHttp();
        request.Update(SseUsage(), "claude-haiku-5-5", completed: false);
        var billing = progress.FailedUsage(Model(), 10, 128, 800, request.Id, previousOnly: false)!.Value;
        Assert.Equal(UsageTokenSource.Mixed, billing.Source);
        Assert.Equal(719, billing.Input); Assert.Equal(715, billing.Written); Assert.Equal(800, billing.Output);
        Assert.Equal(4897.75m / 1_000_000m, billing.Cost);
    }

    [Fact]
    public void Last_timeout_of_a_new_invocation_does_not_disappear_behind_an_earlier_paid_prefix()
    {
        var progress = new ProviderUsageProgress("p", "claude-haiku-5-5");
        using var entered = progress.Enter();
        var first = ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!;
        first.BeginHttp().Update(JsonUsage(), "claude-haiku-5-5", completed: true);
        first.BeginHttp();
        ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!.BeginHttp();
        var billing = progress.FailedUsage(Model(), 800, 128, 0, 0, false)!.Value;
        Assert.Equal(16255, billing.Input); Assert.Equal(722, billing.Output);
        Assert.Equal(UsageTokenSource.Mixed, billing.Source);
        Assert.Equal(20237.1m / 1_000_000m, billing.Cost);
    }

    [Fact]
    public void Successive_snapshots_replace_the_state_instead_of_adding_the_same_tokens()
    {
        var progress = new ProviderUsageProgress("p", "claude-haiku-5-5");
        using var entered = progress.Enter();
        var request = ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!.BeginHttp();
        request.Update(SseUsage(), "claude-haiku-5-5", completed: true);
        request.Update(SseUsage(), "claude-haiku-5-5", completed: true);
        var billing = progress.FailedUsage(Model(), 10, 128, 0, 0, previousOnly: false)!.Value;
        Assert.Equal(719, billing.Input); Assert.Equal(286, billing.Output);
        Assert.Equal(2327.75m / 1_000_000m, billing.Cost);
    }

    [Fact]
    public async Task Nested_and_concurrent_scopes_do_not_add_their_segments_to_the_parent()
    {
        var outer = new ProviderUsageProgress("p", "claude-haiku-5-5");
        using (outer.Enter())
        {
            ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!.BeginHttp().Update(JsonUsage(), "claude-haiku-5-5", true);
            async Task Child()
            {
                var child = new ProviderUsageProgress("p", "claude-haiku-5-5");
                using var entered = child.Enter();
                await Task.Yield();
                ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5")!.BeginHttp().Update(SseUsage(), "claude-haiku-5-5", true);
                Assert.Equal(719, child.FailedUsage(Model(), 10, 128, 0, 0, false)!.Value.Input);
            }
            await Task.WhenAll(Child(), Child());
            Assert.Equal(14655, outer.FailedUsage(Model(), 10, 128, 0, 0, false)!.Value.Input);
        }
        Assert.Null(ProviderUsageProgress.BeginInvocation("p", "claude-haiku-5-5"));
    }

    private static ModelRoute Model() => new("model", "p", "Anthropic", "claude-haiku-5-5", null, null, 128, null, null, false,
        new() { Currency = "USD", InputPerMillion = 1m, CachedInputPerMillion = .1m, CacheWriteInputPerMillion = 1.25m, OutputPerMillion = 5m });
    private static UsageDetails JsonUsage()
    {
        using var document = JsonDocument.Parse(ProviderUsageFixture.Read("anthropic-web-search.json"));
        return Usage(AnthropicSegment.FromJson(document.RootElement));
    }
    private static UsageDetails SseUsage()
    {
        var state = new AnthropicStreamState("p", "claude-haiku-5-5", () => "fixture");
        foreach (var line in AnthropicPartialUsageBaselineTests.Recording().Split('\n'))
            if (line.StartsWith("data: ", StringComparison.Ordinal)) _ = state.Apply(line[6..]);
        Assert.True(state.Completed);
        return Usage(state.Segment);
    }
    private static UsageDetails Usage(AnthropicSegment value) => AnthropicParser.Usage(value.Input, value.CacheRead, value.CacheWrite, value.Output,
        value.KnownInput, value.KnownOutput, value.KnownWrite, value.KnownRead);
}
