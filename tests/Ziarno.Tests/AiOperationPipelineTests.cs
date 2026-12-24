using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>An application operation in the real HTTP pipeline: response recordings, interruption and the payer boundary of a worker.</summary>
public sealed class AiOperationPipelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consecutive_pipeline_calls_can_belong_to_one_operation_without_sending_it_to_the_provider(bool streaming)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", streaming ? "responses-text-stream.sse" : "responses-cache-write.json");
        await using var server = new FaultyProvider(FaultyReply.FromFile(fixture));
        var sink = new Collector();
        using var provider = Build(server.Url, sink);
        var chat = provider.GetRequiredService<IZiarno>().Chat();
        AiOperationContext expected;
        using (AiOperationScope.Begin("odczyt-dokumentu", "operation-private-id", "v2"))
        {
            expected = AiOperationScope.Current!;
            using var payer = LlmBudget.For(new BudgetSubject("firma-a"));
            using var usage = UsageScope.Begin();
            for (var i = 0; i < 2; i++)
            {
                if (streaming)
                {
                    await foreach (var _ in chat.GetStreamingResponseAsync("Wymień miasta.", cancellationToken: Ct))
                    {
                    }
                }
                else
                {
                    await chat.GetResponseAsync("Wymień miasta.", cancellationToken: Ct);
                }
            }

            Assert.Equal(2, usage.Records.Count);
            Assert.All(usage.Records, r => Assert.Equal(expected, r.AiOperation));
        }

        Assert.Equal(2, sink.Records.Count);
        Assert.All(sink.Records, r =>
        {
            Assert.Equal(expected, r.AiOperation);
            Assert.Equal("firma-a", r.Tenant);
            Assert.True(r.Success);
            Assert.Equal(streaming, r.Streaming);
        });
        Assert.All(server.Bodies, body => Assert.DoesNotContain(expected.Id, body, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Abandoned_stream_keeps_the_operation_in_the_cost_record()
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-text-stream.sse")));
        var sink = new Collector();
        using var provider = Build(server.Url, sink);
        AiOperationContext expected;
        using (AiOperationScope.Begin("rozmowa", "stopped"))
        {
            expected = AiOperationScope.Current!;
            await foreach (var update in provider.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Wymień miasta.", cancellationToken: Ct))
            {
                if (update.Text.Length > 0)
                {
                    break;
                }
            }
        }

        var record = Assert.Single(sink.Records);
        Assert.Equal(expected, record.AiOperation);
        Assert.Equal("abandoned", record.Operation);
        Assert.False(record.Success);
        Assert.True(record.InputTokens > 0);
    }

    [Fact]
    public async Task Worker_without_a_payer_does_not_inherit_another_tenant_and_stops_the_task_before_HTTP()
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest());
        using var provider = Build(server.Url, new Collector(), requirePayer: true);
        using var previousPayer = LlmBudget.For(new BudgetSubject("cudza-firma"));
        using var operation = AiOperationScope.Begin("zadanie-z-kolejki", "job");
        var saved = new ZiarnoContext(null) { AiOperation = AiOperationScope.Current };
        using (saved.Use())
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                provider.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Odczytaj dokument.", cancellationToken: Ct));
            Assert.Contains("payer", error.Message, StringComparison.Ordinal);
        }

        Assert.Empty(server.Requests);
        Assert.Equal("cudza-firma", LlmBudget.Subject!.Tenant);
    }

    private static ServiceProvider Build(string endpoint, Collector sink, bool requirePayer = false)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = endpoint, ApiKey = "nieistotny" };
            o.Models["luna"] = new()
            {
                Provider = "openai", Model = "gpt-6-luna", Reasoning = "low",
                Pricing = new() { InputPerMillion = 0.1m, OutputPerMillion = 0.5m },
            };
            o.Tasks["default"] = new() { Model = "luna" };
            o.Retry.MaxRetries = 0;
            o.Telemetry = false;
        }).AddOpenAI();
        services.AddSingleton<ILlmUsageSink>(sink);
        if (requirePayer)
        {
            services.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m)));
            services.AddSingleton(new BudgetOptions { RequireSubject = true });
        }

        return services.BuildServiceProvider();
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
}
