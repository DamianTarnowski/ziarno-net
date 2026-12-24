using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Details of an exceeded budget on <see cref="LlmException.Budget"/>: counter, spend, limit, currency, estimate and payer from both
/// overloads of <c>LlmBudget.Exceeded</c>, the exception text, and the path through the Ziarno pipeline (chat, stream, embeddings).
/// The budget rejects the call before it is sent, so the (local) provider receives no request.
/// </summary>
public sealed class BudgetExceededDetailsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BudgetRequest Request(string tenant, string? user, decimal estimate) =>
        new(new BudgetSubject(tenant, user), "rag.kontekst", "luna", estimate, "USD");

    [Fact]
    public async Task InMemory_user_counter_with_details_and_stable_message()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m, UserDaily: 0.05m));
        var first = await budget.ReserveAsync(Request("firma-a", "jan", 0.04m), Ct);
        await budget.SettleAsync(first, 0.04m, Ct);

        var error = await Assert.ThrowsAsync<LlmException>(async () => await budget.ReserveAsync(Request("firma-a", "jan", 0.02m), Ct));

        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.Equal(
            new BudgetExceededDetails(new BudgetSubject("firma-a", "jan"), BudgetCounter.UserDaily, 0.04m, 0.05m, "USD", 0.02m, "rag.kontekst", "luna")
            {
                CounterName = "user daily",
            },
            error.Budget);
        Assert.True(error.Budget!.IsUserCounter);
        Assert.False(error.Budget.IsMonthly);
        // The technical text is stable (application logs may search for it).
        Assert.Equal("Budget limit 'user daily' exhausted for firma-a/jan: spent 0.04 of 0.05 USD, call to luna estimated at 0.02.", error.Message);
        Assert.Equal("luna", error.ModelAlias);
    }

    [Fact]
    public async Task InMemory_tenant_monthly_counter()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 0m));

        var error = await Assert.ThrowsAsync<LlmException>(async () => await budget.ReserveAsync(Request("firma-a", null, 0.01m), Ct));

        Assert.Equal(BudgetCounter.TenantMonthly, error.Budget!.Counter);
        Assert.True(error.Budget.IsMonthly);
        Assert.False(error.Budget.IsUserCounter);
        Assert.Equal(new BudgetSubject("firma-a"), error.Budget.Subject);
        Assert.Equal("Budget limit 'tenant monthly' exhausted for firma-a: spent 0 of 0 USD, call to luna estimated at 0.01.", error.Message);
    }

    [Theory]
    [InlineData("tenant daily", BudgetCounter.TenantDaily)]
    [InlineData("tenant monthly", BudgetCounter.TenantMonthly)]
    [InlineData("user daily", BudgetCounter.UserDaily)]
    [InlineData("user monthly", BudgetCounter.UserMonthly)]
    [InlineData("UserMonthly", BudgetCounter.UserMonthly)]
    [InlineData("department yearly", null)]
    public void Legacy_overload_with_a_name_fills_in_what_it_can(string name, BudgetCounter? counter)
    {
        var error = LlmBudget.Exceeded(Request("firma-a", "jan", 0.5m), name, 2m, 2m);

        Assert.Equal(counter, error.Budget!.Counter);
        Assert.Equal(name, error.Budget.CounterName);
        Assert.Equal((2m, 2m, 0.5m, "USD"), (error.Budget.Spent, error.Budget.Limit, error.Budget.EstimatedCost, error.Budget.Currency));
        Assert.StartsWith($"Budget limit '{name}' exhausted for firma-a/jan:", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(BudgetCounter.TenantDaily)]
    [InlineData(BudgetCounter.TenantMonthly)]
    [InlineData(BudgetCounter.UserDaily)]
    [InlineData(BudgetCounter.UserMonthly)]
    public void Typed_overload_gives_the_same_text_as_the_Ziarno_name(BudgetCounter counter)
    {
        var request = Request("firma-a", "jan", 0.5m);
        var typed = LlmBudget.Exceeded(request, counter, 1m, 2m);
        var named = LlmBudget.Exceeded(request, typed.Budget!.CounterName!, 1m, 2m);

        Assert.Equal(named.Message, typed.Message);
        Assert.Equal(named.Budget, typed.Budget);
    }

    [Fact]
    public async Task Details_pass_through_the_chat_stream_and_embeddings_pipeline()
    {
        await using var server = new FaultyProvider(FaultyReply.ServerError());
        var services = new ServiceCollection();
        services.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m, UserMonthly: 0m)));
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = server.Url, ApiKey = "klucz-testu", TimeoutSeconds = 30 };
            o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna", Pricing = new() { InputPerMillion = 0.2m, OutputPerMillion = 0.8m } };
            o.Models["zapas"] = new() { Provider = "openai", Model = "gpt-6-luna-mini", Pricing = new() { InputPerMillion = 0.1m, OutputPerMillion = 0.4m } };
            o.Tasks["default"] = new() { Model = "luna", Fallback = ["zapas"] };
            o.Embeddings["default"] = new()
            {
                Provider = "openai", Model = "text-embedding-3-small", Pricing = new() { InputPerMillion = 0.02m },
            };
        }).AddOpenAI();
        await using var provider = services.BuildServiceProvider();
        var ai = provider.GetRequiredService<IZiarno>();
        using var payer = LlmBudget.For(new BudgetSubject("firma-a", "jan"));

        var chat = await Assert.ThrowsAsync<LlmException>(() => ai.Chat().GetResponseAsync("Dzień dobry", cancellationToken: Ct));
        var stream = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in ai.Chat().GetStreamingResponseAsync("Dzień dobry", cancellationToken: Ct))
            {
            }
        });
        var embeddings = await Assert.ThrowsAsync<LlmException>(() => ai.Embeddings().GenerateAsync(["tekst"], cancellationToken: Ct));

        foreach (var error in new[] { chat, stream })
        {
            // After the fallback model (also over budget): details of the last refusal, with its model.
            Assert.Equal(BudgetCounter.UserMonthly, error.Budget!.Counter);
            Assert.Equal(new BudgetSubject("firma-a", "jan"), error.Budget.Subject);
            Assert.Equal("zapas", error.Budget.Model);
            Assert.Equal("default", error.Budget.Task);
        }

        Assert.Equal(BudgetCounter.UserMonthly, embeddings.Budget!.Counter);
        Assert.Equal(0, server.Connections);
    }
}
