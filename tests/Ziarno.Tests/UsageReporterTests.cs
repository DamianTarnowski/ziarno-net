using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;

namespace Ziarno.Tests;

/// <summary>
/// Usage of components outside the chat pipeline: a record passed to <see cref="ILlmUsageReporter"/> reaches the usage sinks from DI
/// and the current scope, with the payer of the current flow; an error in one sink does not stop the others. No models.
/// </summary>
public sealed class UsageReporterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Record_from_outside_the_pipeline_reaches_the_sinks_and_the_scope_with_the_payer()
    {
        var collector = new Collector();
        var services = new ServiceCollection();
        services.AddZiarno(_ => { });
        services.AddSingleton<ILlmUsageSink>(new Failing());
        services.AddSingleton<ILlmUsageSink>(new TimingOut());
        services.AddSingleton<ILlmUsageSink>(collector);
        await using var host = services.BuildServiceProvider();
        var reporter = host.GetRequiredService<ILlmUsageReporter>();

        using var scope = UsageScope.Begin();
        using (LlmBudget.For(new BudgetSubject("firma-a", "ola")))
        {
            await reporter.ReportAsync(new LlmUsageRecord
            {
                Task = "decision", Model = "decision-1-eu", Provider = "azure", Operation = "decision", InputTokens = 200, Cost = 0.0000084m,
            }, Ct);
        }

        var recorded = Assert.Single(collector.Records);
        Assert.Equal(("firma-a", "ola", "decision"), (recorded.Tenant, recorded.User, recorded.Operation));
        Assert.Equal(0.0000084m, scope.TotalCost);
    }

    private sealed class Collector : ILlmUsageSink
    {
        public ConcurrentQueue<LlmUsageRecord> Records { get; } = new();

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            Records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The sink's own timeout (HttpClient, database driver): TaskCanceledException without the caller cancelling.</summary>
    private sealed class TimingOut : ILlmUsageSink
    {
        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("timeout while writing to the database");
    }

    private sealed class Failing : ILlmUsageSink
    {
        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("the usage database is unavailable");
    }
}
