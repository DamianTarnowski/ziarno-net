using Ziarno.Budgets;

namespace Ziarno.Tests;

/// <summary>Shared budget reservation for chat, embeddings, decisions and reranking: the rules, without model calls.</summary>
public sealed class BudgetCoverageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ModelPricing Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 2m };

    [Fact]
    public async Task Missing_payer_when_a_payer_is_required_fails_before_the_call_with_a_hint()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await BudgetGuard.ReserveAsync(budget, null, true, "Embeddings default", "embeddings", "m", Pricing, () => (100, 0), Ct));

        Assert.StartsWith("Embeddings default has no payer", error.Message, StringComparison.Ordinal);
        Assert.Contains("ZiarnoContext", error.Message, StringComparison.Ordinal);
        Assert.Contains("BudgetSubject(\"application\")", error.Message, StringComparison.Ordinal);   // calls outside any tenant
    }

    [Fact]
    public async Task No_reservation_without_pricing_or_without_a_payer()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));

        var estimated = false;
        Assert.Null(await BudgetGuard.ReserveAsync(budget, new BudgetSubject("firma-a"), true, "x", "t", "m", null, Estimate, Ct));
        Assert.Null(await BudgetGuard.ReserveAsync(budget, null, false, "x", "t", "m", Pricing, Estimate, Ct));
        Assert.Null(await BudgetGuard.ReserveAsync(budget, null, false, "x", "rerank", "m", 0.001m, "USD", Ct));
        Assert.False(estimated);   // the estimate (a pass over history and tool schemas) runs only when a reservation is created
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await BudgetGuard.ReserveAsync(budget, null, true, "Reranking", "rerank", "m", 0.001m, "USD", Ct));   // a fixed cost also enforces the payer

        (long, long) Estimate()
        {
            estimated = true;
            return (100, 0);
        }
    }

    [Fact]
    public async Task Estimate_is_reserved_and_settled_once_with_the_actual_cost()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));
        var reservation = await BudgetGuard.ReserveAsync(budget, new BudgetSubject("firma-a"), false, "x", "t", "m", Pricing, () => (1_000_000, 0), Ct);

        Assert.Equal(1m, reservation!.Request.EstimatedCost);   // one million input tokens at 1 USD
        await BudgetGuard.SettleAsync(budget, reservation, 0.25m, null);
        await BudgetGuard.SettleAsync(budget, reservation, 0.25m, null);   // second settlement (for example a cancellation after the end) is skipped

        Assert.Equal(0.25m, budget.Spent("firma-a").Today);
    }

    [Fact]
    public async Task Fixed_reranker_cost_exceeds_the_limit_before_the_call()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.0015m));
        var first = await BudgetGuard.ReserveAsync(budget, new BudgetSubject("firma-a"), false, "Reranking", "rerank", "ranker", 0.001m, "USD", Ct);
        await BudgetGuard.SettleAsync(budget, first!, 0.001m, null);

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
            await BudgetGuard.ReserveAsync(budget, new BudgetSubject("firma-a"), false, "Reranking", "rerank", "ranker", 0.001m, "USD", Ct));

        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
    }
}
