using Microsoft.Extensions.Logging;
using Npgsql;
using Ziarno.Usage.PostgreSql;

namespace Ziarno.DatabaseTests;

/// <summary>Usage records written with COPY and read back, reports, and tables created by an older version.</summary>
public sealed class UsageTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 8, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LlmUsageRecord Record(string task, AiOperationContext operation, UsageTokenSource source = UsageTokenSource.Provider) => new()
    {
        Timestamp = At, Tenant = "tenant-a", User = "user-1", Task = task, Model = "model", Provider = "provider", ProviderModelId = "model-version",
        Operation = "chat", InputTokens = 11, TokenSource = source, AiOperation = operation, Round = 1, Cost = 0.000000013579m, Currency = "USD", Success = true,
    };

    private static async Task<PostgresUsageSink> SinkAsync(TestSchema schema, TestLog? log = null)
    {
        var sink = new PostgresUsageSink(new() { ConnectionString = schema.ConnectionString, Schema = schema.Name }, log);
        await sink.EnsureCreatedAsync(Ct);
        return sink;
    }

    private static async Task WriteAsync(PostgresUsageSink sink, params LlmUsageRecord[] records)
    {
        foreach (var record in records)
        {
            await sink.RecordAsync(record, Ct);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        await sink.FlushAsync(limit.Token);
        Assert.Equal(0, sink.Dropped);
    }

    [Fact]
    public async Task Another_instance_reads_the_same_records()
    {
        await using var schema = new TestSchema();
        var operation = new AiOperationContext("token-sources", "embeddings");
        UsageTokenSource[] sources = [UsageTokenSource.Provider, UsageTokenSource.Estimate, UsageTokenSource.Mixed, UsageTokenSource.UnitBilled, UsageTokenSource.Unknown];
        var expected = sources.Select(source => Record(source.ToString(), operation, source)).ToArray();
        await using (var writer = await SinkAsync(schema))
        {
            await WriteAsync(writer, expected);
        }

        await using var reader = await SinkAsync(schema);
        Assert.Equal(expected, await reader.GetOperationAsync("tenant-a", operation.Id, Ct));
        Assert.Empty(await reader.GetOperationAsync("tenant-b", operation.Id, Ct));
        var total = Assert.Single(await reader.ByTenantAsync(At, At.AddMinutes(1), Ct));
        Assert.Equal((5L, 5 * expected[0].Cost!.Value), (total.Calls, total.CostIn()));

        // A value written by a newer version must not be read as counts confirmed by the provider.
        await schema.ExecuteAsync($"UPDATE {schema.Name}.llm_usage SET token_source = 'FromTheFuture' WHERE task = 'Unknown'");
        Assert.Equal(expected, await reader.GetOperationAsync("tenant-a", operation.Id, Ct));
    }

    /// <summary>Npgsql refuses half of a surrogate pair with an ordinary exception, so such a batch would come back forever and block the next ones.</summary>
    [Fact]
    public async Task An_emoji_cut_in_half_does_not_block_the_next_records()
    {
        await using var schema = new TestSchema();
        await using var sink = await SinkAsync(schema);
        await WriteAsync(sink,
            Record("chat", new AiOperationContext("high", "Ask \uD83D")),
            Record("chat", new AiOperationContext("low", "\uDE00 and a whole \uD83D\uDE00")),
            Record("chat", new AiOperationContext("valid", "summary")));

        async Task<string?> NameAsync(string id) => Assert.Single(await sink.GetOperationAsync("tenant-a", id, Ct)).AiOperation!.Name;
        Assert.Equal(("Ask \uFFFD", "\uFFFD and a whole \uD83D\uDE00", "summary"), (await NameAsync("high"), await NameAsync("low"), await NameAsync("valid")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_table_of_an_older_version_gets_its_missing_columns(bool ensure)
    {
        await using var schema = new TestSchema();
        var operation = new AiOperationContext("upgrade", "chat");
        var old = Record("old", operation);
        await using (var before = await SinkAsync(schema))
        {
            await WriteAsync(before, old);
        }

        await schema.ExecuteAsync($"ALTER TABLE {schema.Name}.llm_usage DROP COLUMN token_source, DROP COLUMN input_audio_tokens, DROP COLUMN output_audio_tokens");
        await using var sink = new PostgresUsageSink(new() { ConnectionString = schema.ConnectionString, Schema = schema.Name });
        if (ensure)
        {
            await sink.EnsureCreatedAsync(Ct);
        }

        var current = Record("current", operation, UsageTokenSource.Estimate) with { InputAudioTokens = 3, OutputAudioTokens = 7 };
        await WriteAsync(sink, current);
        await sink.EnsureCreatedAsync(Ct);

        Assert.Equal([old with { TokenSource = UsageTokenSource.Unknown }, current], await sink.GetOperationAsync("tenant-a", operation.Id, Ct));
        Assert.True(await schema.ScalarAsync<bool>($"SELECT token_source IS NULL AND input_audio_tokens = 0 FROM {schema.Name}.llm_usage WHERE task = 'old'"));
    }

    [Fact]
    public async Task Reports_add_up_to_the_records_and_never_join_tenants()
    {
        await using var schema = new TestSchema();
        var operation = new AiOperationContext("dimensions", "review");
        var first = Record("review", operation) with { Role = "analyst", Team = "purchasing", DataClass = "confidential", Cost = 0m };
        var second = first with { Timestamp = At.AddMinutes(1), Role = "manager", Team = "finance", DataClass = "public", Cost = 0.000000321m };
        var unlabelled = first with { Timestamp = At.AddSeconds(1), Role = null, Team = null, DataClass = null, Cost = null, Currency = "GBP" };
        var until = At.AddMinutes(3);
        await using var sink = await SinkAsync(schema);
        await WriteAsync(sink, first, second, unlabelled, second with { Tenant = "tenant-b" }, second with { Timestamp = until });

        Task<IReadOnlyList<UsageTotals>> Report(UsageDimension dimension) => sink.ByDimensionAsync("tenant-a", dimension, At, until, Ct);
        async Task<string[]> Keys(UsageDimension dimension) => [.. (await Report(dimension)).Select(static row => row.Key).Order(StringComparer.Ordinal)];
        static (string, long, long, decimal, long) Totals(UsageTotals row) => (row.Key, row.Calls, row.InputTokens, row.CostIn(), row.CallsWithoutKnownCost);

        Assert.Equal(("user-1", 3L, 33L, 0.000000321m, 1L), Totals(Assert.Single(await Report(UsageDimension.User))));
        var byFunction = Assert.Single(await Report(UsageDimension.Function));
        Assert.Equal(("review", 3L, 33L, 0.000000321m, 1L), Totals(byFunction));
        Assert.False(byFunction.Cost.ContainsKey("GBP"));
        Assert.Equal(["", "analyst", "manager"], await Keys(UsageDimension.Role));
        Assert.Equal(["", "finance", "purchasing"], await Keys(UsageDimension.Team));
        Assert.Equal(["", "confidential", "public"], await Keys(UsageDimension.DataClass));

        Assert.Equal(4, await sink.AnonymizeUserAsync("tenant-a", "user-1", Ct));
        Assert.Equal(0, await sink.AnonymizeUserAsync("tenant-a", "user-1", Ct));
        Assert.Equal(("", 3L, 33L, 0.000000321m, 1L), Totals(Assert.Single(await Report(UsageDimension.Role))));
        Assert.Equal("finance", Assert.Single(await sink.ByDimensionAsync("tenant-b", UsageDimension.Team, At, until, Ct)).Key);
    }

    /// <summary>A failed call has the currency of its price list and no cost. A report must not turn that into a confirmed 0.</summary>
    [Fact]
    public async Task An_unknown_cost_is_not_reported_as_zero()
    {
        await using var schema = new TestSchema();
        await using var sink = await SinkAsync(schema);
        var failed = Record("chat", new AiOperationContext("no-cost", "chat")) with { Cost = null, Success = false };
        await WriteAsync(sink, failed, failed with { Tenant = "tenant-free", Cost = 0m, Success = true }, failed with { Tenant = null, Cost = 1m });
        var to = At.AddMinutes(1);

        foreach (var totals in new[] { await sink.ByModelAsync("tenant-a", At, to, Ct), await sink.ByDayAsync("tenant-a", At, to, Ct) })
        {
            var row = Assert.Single(totals);
            Assert.Equal((1L, 1L, 1L), (row.Calls, row.Failures, row.CallsWithoutKnownCost));
            Assert.Empty(row.Cost);
        }

        Assert.Equal(new Dictionary<string, decimal> { ["USD"] = 0m }, Assert.Single(await sink.ByModelAsync("tenant-free", At, to, Ct)).Cost);
        Assert.Equal(1m, Assert.Single(await sink.ByModelAsync(PostgresUsageSink.NoTenant, At, to, Ct)).CostIn());
        Assert.Equal([PostgresUsageSink.NoTenant, "tenant-a", "tenant-free"],
            (await sink.ByTenantAsync(At, to, Ct)).Select(static row => row.Key).Order(StringComparer.Ordinal));
    }

    /// <summary>With 28 decimal places in every row, the sum of an application's own query would not fit in decimal.</summary>
    [Fact]
    public async Task Sums_of_long_fractions_fit_in_decimal()
    {
        await using var schema = new TestSchema();
        await using var sink = await SinkAsync(schema);
        var first = Record("transcription", new AiOperationContext("minutes", "transcription")) with { Cost = 0.017m * (4321m / 60_000m) };
        await WriteAsync(sink, first, first with { Cost = 8m });

        Assert.Equal(8.001224m, Math.Round(Assert.Single(await sink.ByTenantAsync(At, At.AddMinutes(1), Ct)).CostIn(), 6));
        Assert.Equal(800122.4283333m, Math.Round(await schema.ScalarAsync<decimal>($"SELECT sum(cost) * 100000 FROM {schema.Name}.llm_usage"), 7));
    }

    /// <summary>CREATE SCHEMA IF NOT EXISTS waits for the other transaction and then fails with 23505, although the schema exists.</summary>
    [Fact]
    public async Task A_schema_created_by_someone_else_at_the_same_moment_is_not_an_error()
    {
        await using var schema = new TestSchema();
        await using var other = await schema.OpenAsync();
        await using var creating = await other.BeginTransactionAsync(Ct);
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema.Name}", other, creating))
        {
            await create.ExecuteNonQueryAsync(Ct);
        }

        var named = new NpgsqlConnectionStringBuilder(schema.ConnectionString) { ApplicationName = schema.Name }.ConnectionString;
        await using var sink = new PostgresUsageSink(new() { ConnectionString = named, Schema = schema.Name });
        var ensure = sink.EnsureCreatedAsync(Ct);
        while (!ensure.IsCompleted
            && await schema.ScalarAsync<long>($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{schema.Name}' AND wait_event = 'transactionid'") == 0)
        {
            await Task.Delay(20, Ct);
        }

        Assert.False(ensure.IsCompleted);
        await creating.CommitAsync(Ct);
        await ensure.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, await schema.ScalarAsync<long>($"SELECT count(*) FROM pg_tables WHERE schemaname = '{schema.Name}'"));
    }
}
