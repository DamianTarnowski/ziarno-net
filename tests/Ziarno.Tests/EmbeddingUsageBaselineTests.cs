using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Activities;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Usage regression that uses only the basic API (no token source enum or helper), on a mutation of a real Azure recording.</summary>
public sealed class EmbeddingUsageBaselineTests
{
    [Fact]
    public async Task OpenAI_missing_usage_does_not_become_confirmed_zero()
    {
        var response = EmbeddingUsageFixture.Response();
        response.Remove("usage");
        await using var server = new FaultyProvider(FaultyReply.Body(response.ToJsonString()));
        var budget = new EmbeddingUsageBudget();
        using var host = EmbeddingUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("embedding-presence", "caller"));
        using var scope = UsageScope.Begin();
        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(
            EmbeddingUsageFixture.Inputs(), cancellationToken: TestContext.Current.CancellationToken);
        var record = Assert.Single(scope.Records);
        TestContext.Current.TestOutputHelper!.WriteLine($"Embedding presence: MEAI input={result.Usage?.InputTokenCount?.ToString() ?? "null"}, SDK cost={record.Cost}, settled={budget.SettledCost}.");
        Assert.Null(result.Usage?.InputTokenCount);
        Assert.True(record.InputTokens > 0);
        Assert.True(record.Cost > 0m);
        Assert.NotNull(budget.Request);
        Assert.Equal(budget.Request.EstimatedCost, record.Cost);
        Assert.Equal(record.Cost, budget.SettledCost);
        Assert.Equal(1, budget.Settlements);
    }

#pragma warning disable ZIARNO026 // Próba życia operacji w eksperymentalnym rejestrze.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Embedding_keeps_the_activity_open_until_usage_is_written(bool failAcknowledgement)
    {
        await using var server = new FaultyProvider(FaultyReply.Body(EmbeddingUsageFixture.Response().ToJsonString()));
        var sink = new GatedEmbeddingSink();
        await using var host = EmbeddingUsageFixture.Host(server, sink: sink);
        var failure = failAcknowledgement ? new InvalidOperationException("The acknowledgement was not saved.") : null;
        await using var activity = new TestActivity(failure);
        var embeddings = host.GetRequiredService<IZiarno>().Embeddings();
        var cancellationToken = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(10);
        Task<GeneratedEmbeddings<Embedding<float>>> pending;
        using (activity.Use())
            pending = embeddings.GenerateAsync(EmbeddingUsageFixture.Inputs(), cancellationToken: cancellationToken);

        try
        {
            var reached = await Task.WhenAny(sink.Recorded.Task, pending).WaitAsync(timeout, cancellationToken);
            if (ReferenceEquals(reached, pending)) await pending;
            Assert.Same(sink.Recorded.Task, reached);
            var record = await sink.Recorded.Task;
            Assert.Equal("embeddings", record.Operation);
            Assert.True(record.Cost > 0m);
            await activity.DisposeAsync().AsTask().WaitAsync(timeout, cancellationToken);
            Assert.False(activity.Completion.IsCompleted);
        }
        finally { sink.Release.TrySetResult(); }

        Assert.Equal(3, (await pending.WaitAsync(timeout, cancellationToken)).Count);
        var completion = activity.Completion.WaitAsync(timeout, cancellationToken);
        if (failure is null) await completion;
        else Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => completion));
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Losing_the_activity_cancels_the_embedding_and_releases_the_share(bool beforeRequest)
    {
        await using var server = new FaultyProvider(FaultyReply.Silent());
        await using var host = EmbeddingUsageFixture.Host(server);
        await using var activity = new TestActivity();
        var embeddings = host.GetRequiredService<IZiarno>().Embeddings();
        var cancellationToken = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(10);
        if (beforeRequest) activity.Cancel();
        Task<GeneratedEmbeddings<Embedding<float>>> pending;
        using (activity.Use())
            pending = embeddings.GenerateAsync(EmbeddingUsageFixture.Inputs(), cancellationToken: cancellationToken);

        try
        {
            if (!beforeRequest) await server.WaitForRequestsAsync(timeout: timeout, cancellationToken: cancellationToken);
        }
        finally { activity.Cancel(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout, cancellationToken));
        Assert.Equal(beforeRequest ? 0 : 1, server.Connections);
        await activity.DisposeAsync().AsTask().WaitAsync(timeout, cancellationToken);
        await activity.Completion.WaitAsync(timeout, cancellationToken);
    }

    private sealed class TestActivity(Exception? failure = null) : AiActivity(new AiActivityOwner("test-app", "test-person"))
    {
        public void Cancel() => RequestCancellation();
        protected override ValueTask OnCompletedAsync() =>
            failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);
    }
#pragma warning restore ZIARNO026

    private sealed class GatedEmbeddingSink : ILlmUsageSink
    {
        public TaskCompletionSource<LlmUsageRecord> Recorded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken = default)
        {
            Recorded.TrySetResult(record);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }
}

internal static class EmbeddingUsageFixture
{
    private static string PathFor(string file) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "openai-embeddings", file);
    public static JsonObject Response() => JsonNode.Parse(File.ReadAllText(PathFor("azure-three.json")))!.AsObject();
    public static string[] Inputs() => JsonNode.Parse(File.ReadAllText(PathFor("azure-three.request.json")))!["input"]!
        .AsArray().Select(value => value!.GetValue<string>()).ToArray();

    public static ServiceProvider Host(FaultyProvider server, ILlmBudget? budget = null, string providerType = "OpenAI",
        int batchSize = 100, ILlmUsageSink? sink = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Providers["capture"] = new() { Type = providerType, ApiKey = "offline-fixture", Endpoint =
                providerType == "AzureOpenAI" ? server.Url.TrimEnd('/') : server.Url + "v1" };
            options.Embeddings["default"] = new() { Provider = "capture", Model = "text-embedding-3-large", Dimensions = 1024,
                BatchSize = batchSize, Pricing = new() { Currency = "USD", InputPerMillion = 1m } };
        }).AddOpenAI();
        if (budget is not null) services.AddSingleton(budget);
        if (sink is not null) services.AddSingleton(sink);
        return services.BuildServiceProvider();
    }
}

/// <summary>Observes the real protocol of the in-memory budget; it does not replace a model.</summary>
internal sealed class EmbeddingUsageBudget : ILlmBudget
{
    private readonly InMemoryLlmBudget _inner = new(new(TenantDaily: 1m));
    public BudgetRequest? Request { get; private set; }
    public decimal? SettledCost { get; private set; }
    public int Settlements { get; private set; }
    public Action? OnReserved { get; init; }

    public async ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken ct)
    {
        var reservation = await _inner.ReserveAsync(request, ct);
        Request = request;
        OnReserved?.Invoke();
        return reservation;
    }

    public async ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken ct)
    {
        await _inner.SettleAsync(reservation, actualCost, ct);
        SettledCost = actualCost;
        Settlements++;
    }
}
