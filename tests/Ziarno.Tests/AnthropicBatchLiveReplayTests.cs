using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Batch;
using Ziarno.Budgets;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>An authentic max_tokens/tool_use recording, replayed unchanged through the real Batch transport.</summary>
public sealed class AnthropicBatchLiveReplayTests
{
    private const string Tenant = "replay-tenant", Actor = "replay-actor", Operation = "replay-operation";
    private const string BatchId = "msgbatch_019PW71ykGSW46ogeCvSXpEG";
    private const decimal AnswerUsd = .00000295m, CutUsd = .00002990m, KnownUsd = AnswerUsd + CutUsd;

    [Fact]
    public async Task Authentic_tool_cut_is_refused_but_billed_and_false_does_not_settle()
    {
        var request = Fixture("submit.request.json", "9057f2d69d562bf813d14c6ca646f5f9d650d2b077b82687083dd552f07a65f2");
        var status = Fixture("ended.response.json", "9b80f053a93acd818038341454ac776c92c468c6861af06ed315c8e44f8dc2e8");
        var results = Fixture("results.response.jsonl", "a43e7e281a679e7f221af48823337369d8bcc4c84f6bb9d82ac83fbecfe0a543");
        VerifyCapture(request, status, results);
        // The historical request is only a label. There is no Submit/POST; both responses are the original bytes.
        var stateReply = FaultyReply.Body(status);
        var resultReply = FaultyReply.Body(results, "application/x-ndjson");
        await using var server = new FaultyProvider(stateReply, resultReply, stateReply, resultReply, stateReply, resultReply);
        var boundary = new LoopbackBoundary(new(server.Url));
        var budget = new ReplayBudget();
        var sink = new BatchUsageCollector();
        await using var host = Host(server, boundary, budget, sink);
        using var ambient = LlmBudget.For(new("replay-other-tenant", "replay-other-actor"));
        using var operation = AiOperationScope.Begin("batch-captured-replay", Operation);
        using var usage = UsageScope.Begin();
        var batch = host.GetRequiredService<IZiarno>().Batch("capture");

        var before = await batch.GetResultsAsync(Handle(), recordUsage: false, TestContext.Current.CancellationToken);
        CheckResults(before);
        Assert.Empty(usage.Records);
        Assert.Empty(sink.Records);
        Assert.Empty(budget.Requests);
        Assert.Empty(budget.Settled);
        Assert.Equal(0m, budget.Inner.Spent(Tenant).Today);
        Assert.Equal(2, server.Requests.Count);

        var recorded = await batch.GetResultsAsync(Handle(), cancellationToken: TestContext.Current.CancellationToken);
        CheckResults(recorded);
        Assert.Equal(2, usage.Records.Count);
        Assert.Equal<LlmUsageRecord>(usage.Records, sink.Records);
        var normal = Assert.Single(usage.Records, record => record.Success);
        Assert.Equal("batch", normal.Operation);
        Assert.Equal(UsageTokenSource.Provider, normal.TokenSource);
        Assert.Equal((24L, 7L, 0L, 0L, 0L),
            (normal.InputTokens, normal.OutputTokens, normal.CachedInputTokens, normal.CacheWriteInputTokens, normal.ReasoningTokens));
        Assert.Equal(AnswerUsd, normal.Cost);
        var partial = Assert.Single(usage.Records, record => !record.Success);
        Assert.Equal("abandoned", partial.Operation);
        Assert.Equal((UsageTokenSource.Provider, 593L, 1L, CutUsd), (partial.TokenSource, partial.InputTokens, partial.OutputTokens, partial.Cost));
        Assert.All(usage.Records, record =>
        {
            Assert.Equal(Tenant, record.Tenant);
            Assert.Equal(Actor, record.User);
            Assert.Equal(Operation, record.AiOperation?.Id);
            Assert.Equal(("capture", "haiku", "capture", "USD"), (record.Task, record.Model, record.Provider, record.Currency));
        });
        var reservation = Assert.Single(budget.Requests);
        Assert.Equal((Tenant, Actor), (reservation.Subject.Tenant, reservation.Subject.User));
        Assert.Equal(0m, reservation.EstimatedCost);
        Assert.Equal(KnownUsd, Assert.Single(budget.Settled));
        Assert.Equal(KnownUsd, budget.Inner.Spent(Tenant).Today);
        Assert.Equal(KnownUsd, usage.Records.Sum(record => record.Cost ?? 0m));
        Assert.Equal(0m, budget.Inner.Spent("replay-other-tenant").Today);
        Assert.Equal(4, server.Requests.Count);

        var after = await batch.GetResultsAsync(Handle(), recordUsage: false, TestContext.Current.CancellationToken);
        CheckResults(after);
        Assert.Equal(2, usage.Records.Count);
        Assert.Equal<LlmUsageRecord>(usage.Records, sink.Records);
        Assert.Single(budget.Requests);
        Assert.Equal(KnownUsd, Assert.Single(budget.Settled));
        Assert.Equal(KnownUsd, budget.Inner.Spent(Tenant).Today);
        Assert.Equal(0m, budget.Inner.Spent("replay-other-tenant").Today);
        Assert.Equal(6, server.Requests.Count);
        Assert.Equal(6, server.Connections);
        Assert.Equal(6, boundary.Requests);
        Assert.Equal(0, boundary.Refused);
        Assert.All(server.Requests, sent => Assert.Equal("GET", sent.Method));
    }

    private static void VerifyCapture(byte[] request, byte[] status, byte[] results)
    {
        using var submitted = JsonDocument.Parse(request);
        var requests = submitted.RootElement.GetProperty("requests");
        Assert.Equal(2, requests.GetArrayLength());
        Assert.Equal("normal", requests[0].GetProperty("custom_id").GetString());
        Assert.Equal(64, requests[0].GetProperty("params").GetProperty("max_tokens").GetInt32());
        Assert.Equal("tool-cut", requests[1].GetProperty("custom_id").GetString());
        var cutRequest = requests[1].GetProperty("params");
        Assert.Equal(1, cutRequest.GetProperty("max_tokens").GetInt32());
        Assert.Equal("capture_payload", cutRequest.GetProperty("tool_choice").GetProperty("name").GetString());
        Assert.True(cutRequest.GetProperty("tool_choice").GetProperty("disable_parallel_tool_use").GetBoolean());
        using var ended = JsonDocument.Parse(status);
        Assert.Equal(BatchId, ended.RootElement.GetProperty("id").GetString());
        Assert.Equal("ended", ended.RootElement.GetProperty("processing_status").GetString());
        var counts = ended.RootElement.GetProperty("request_counts");
        Assert.Equal(2, counts.GetProperty("succeeded").GetInt32());
        foreach (var name in new[] { "processing", "errored", "canceled", "expired" })
            Assert.Equal(0, counts.GetProperty(name).GetInt32());
        var rows = Encoding.UTF8.GetString(results).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, rows.Length);
        using var normal = JsonDocument.Parse(rows[0]);
        using var cut = JsonDocument.Parse(rows[1]);
        Assert.Equal("normal", normal.RootElement.GetProperty("custom_id").GetString());
        Assert.Equal("tool-cut", cut.RootElement.GetProperty("custom_id").GetString());
        Assert.Equal("succeeded", normal.RootElement.GetProperty("result").GetProperty("type").GetString());
        Assert.Equal("succeeded", cut.RootElement.GetProperty("result").GetProperty("type").GetString());
        var normalMessage = normal.RootElement.GetProperty("result").GetProperty("message");
        var cutMessage = cut.RootElement.GetProperty("result").GetProperty("message");
        Assert.Equal("end_turn", normalMessage.GetProperty("stop_reason").GetString());
        Assert.Equal("Warszawa", Assert.Single(normalMessage.GetProperty("content").EnumerateArray()).GetProperty("text").GetString());
        Assert.Equal("max_tokens", cutMessage.GetProperty("stop_reason").GetString());
        var tool = Assert.Single(cutMessage.GetProperty("content").EnumerateArray());
        Assert.Equal("tool_use", tool.GetProperty("type").GetString());
        Assert.Equal("capture_payload", tool.GetProperty("name").GetString());
        Assert.Empty(tool.GetProperty("input").EnumerateObject());
        Assert.Equal((24L, 7L), RawTokens(normalMessage));
        Assert.Equal((593L, 1L), RawTokens(cutMessage));
        Assert.Equal("claude-haiku-5-5", normalMessage.GetProperty("model").GetString());
        Assert.Equal("claude-haiku-5-5", cutMessage.GetProperty("model").GetString());
        // An independent historical price list; these raw amounts become neither an SDK known cost nor a provider invoice.
        Assert.Equal(AnswerUsd, (24m * .10m + 7m * .50m) / 1_000_000m * .5m);
        Assert.Equal(CutUsd, (593m * .10m + 1m * .50m) / 1_000_000m * .5m);
        Assert.Equal(KnownUsd, (617m * .10m + 8m * .50m) / 1_000_000m * .5m);
    }

    private static (long Input, long Output) RawTokens(JsonElement message) =>
        (message.GetProperty("usage").GetProperty("input_tokens").GetInt64(), message.GetProperty("usage").GetProperty("output_tokens").GetInt64());

    private static void CheckResults(BatchResults results)
    {
        Assert.Equal(BatchId, results.Job.ProviderBatchId);
        Assert.Equal(BatchStatus.Completed, results.Job.Status);
        Assert.Equal(new BatchCounts(2, 2, 0, 0), results.Job.Counts);
        Assert.Equal(2, results.Items.Count);
        Assert.Equal(1, results.Succeeded);
        Assert.Equal(1, results.Failed);
        Assert.Equal(KnownUsd, results.Cost);
        Assert.Equal("USD", results.Currency);
        var normal = Assert.Single(results.Items, item => item.CustomId == "normal");
        Assert.True(normal.Succeeded);
        Assert.Equal(BatchChargeability.PotentiallyBillable, normal.Chargeability);
        Assert.Null(normal.Error);
        Assert.NotNull(normal.Response);
        Assert.Equal("Warszawa", normal.Response.Text);
        Assert.Equal<long?>(24L, normal.Response.Usage?.InputTokenCount);
        Assert.Equal<long?>(7L, normal.Response.Usage?.OutputTokenCount);
        Assert.Equal<long?>(31L, normal.Response.Usage?.TotalTokenCount);
        Assert.Equal(AnswerUsd, normal.Cost);
        Assert.Equal(AnswerUsd, normal.Response.GetCost());
        var partial = Assert.Single(results.Items, item => item.CustomId == "tool-cut");
        Assert.Equal(BatchItemOutcome.Failed, partial.Outcome);
        Assert.Equal(BatchChargeability.PotentiallyBillable, partial.Chargeability);
        Assert.Equal(LlmErrorKind.OutputTruncated, partial.Error?.Kind);
        Assert.Null(partial.Response);
        Assert.Equal(CutUsd, partial.Cost);
    }

    private static byte[] Fixture(string name, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "batch-live", name));
        Assert.Equal(expected, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static string Handle()
    {
        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"zb1:capture:haiku:{BatchId}:{Encode(Tenant)}:{Encode(Actor)}";
    }

    private static ServiceProvider Host(FaultyProvider server, LoopbackBoundary boundary, ReplayBudget budget, BatchUsageCollector sink)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Providers["capture"] = new() { Type = "Anthropic", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture", TimeoutSeconds = 5 };
            options.Models["haiku"] = new()
            {
                Provider = "capture", Model = "claude-haiku-5-5",
                Pricing = new() { Currency = "USD", InputPerMillion = .10m, CachedInputPerMillion = .01m,
                    CacheWriteInputPerMillion = .125m, OutputPerMillion = .50m, BatchMultiplier = .5m },
            };
            options.Tasks["capture"] = new() { Model = "haiku" };
        }).AddAnthropic();
        services.AddSingleton<ILlmBudget>(budget);
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddHttpClient(ProviderContext.HttpClientNameFor("capture")).ConfigurePrimaryHttpMessageHandler(() => boundary);
        return services.BuildServiceProvider();
    }

    private sealed class ReplayBudget : ILlmBudget
    {
        internal InMemoryLlmBudget Inner { get; } = new(new(TenantDaily: 1m, TenantMonthly: 1m));
        internal List<BudgetRequest> Requests { get; } = [];
        internal List<decimal> Settled { get; } = [];
        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Inner.ReserveAsync(request, cancellationToken);
        }
        public async ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
        {
            await Inner.SettleAsync(reservation, actualCost, cancellationToken);
            Settled.Add(actualCost);
        }
    }

    private sealed class LoopbackBoundary(Uri endpoint) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        private int _requests, _refused;
        internal int Requests => Volatile.Read(ref _requests);
        internal int Refused => Volatile.Read(ref _refused);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = "/v1/messages/batches/" + BatchId;
            if (request.Method != HttpMethod.Get || request.RequestUri is not { Scheme: "http", IsLoopback: true } uri
                || uri.Host != endpoint.Host || uri.Port != endpoint.Port || uri.Query.Length != 0
                || (uri.AbsolutePath != path && uri.AbsolutePath != path + "/results"))
            {
                Interlocked.Increment(ref _refused);
                throw new InvalidOperationException("Refused: only the test's own GET status/results replay is allowed.");
            }
            if (Interlocked.Increment(ref _requests) > 6) throw new InvalidOperationException("Unexpected extra replay read.");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
