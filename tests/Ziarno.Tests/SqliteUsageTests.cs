using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Usage.Sqlite;

namespace Ziarno.Tests;

/// <summary>Usage records in a real SQLite file.</summary>
public sealed class SqliteUsageTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ziarno-usage-sqlite-");

    [Fact]
    public async Task Totals_keep_exact_amounts_per_currency_within_the_period_and_the_tenant()
    {
        var sink = await CreatedAsync();
        await sink.RecordAsync(Record("a", "user-a", 0.000000125m, "USD"), Ct);
        await sink.RecordAsync(Record("a", "user-a", 0.000000125m, "USD"), Ct);
        await sink.RecordAsync(Record("a", "user-a", 0.0000007m, "EUR"), Ct);
        await sink.RecordAsync(Record("a", "user-a", null, "USD") with { Success = false }, Ct);
        await sink.RecordAsync(Record("a", "user-a", 0.03m, " "), Ct);
        await sink.RecordAsync(Record("a", "user-a", 4m, "USD") with { Timestamp = At.AddTicks(1) }, Ct);
        await sink.RecordAsync(Record("b", "user-b", 5m, "USD"), Ct);
        await sink.RecordAsync(Record(null, null, 6m, "USD"), Ct);

        var reopened = Sink();
        var totals = await reopened.GetTotalsAsync("a", At, At.AddTicks(1), Ct);

        Assert.Equal((5, 1, 50, 15, 2), (totals.Records, totals.Failures, totals.InputTokens, totals.OutputTokens, totals.RecordsWithoutPrice));
        Assert.Equal(0.00000025m, totals.CostsByCurrency["USD"]);
        Assert.Equal(0.0000007m, totals.CostsByCurrency["EUR"]);
        Assert.Equal(6, (await reopened.GetOperationAsync("a", "one-op", Ct)).Count);
        Assert.Single(await reopened.GetOperationAsync("b", "one-op", Ct));
        Assert.Single(await reopened.GetOperationAsync(null, "one-op", Ct));
        Assert.Empty(await reopened.GetOperationAsync("other", "one-op", Ct));
    }

    [Fact]
    public async Task Removing_a_user_clears_the_identifier_role_and_team_in_one_tenant_and_keeps_the_cost()
    {
        var sink = await CreatedAsync();
        await sink.RecordAsync(Record("a", "same-user", 0.02m, "USD") with { Role = "manager", Team = "purchasing" }, Ct);
        await sink.RecordAsync(Record("b", "same-user", 0.03m, "USD") with { Role = "manager", Team = "purchasing" }, Ct);

        Assert.Equal(1, await sink.AnonymizeUserAsync("a", "same-user", Ct));
        Assert.Equal(0, await sink.AnonymizeUserAsync("a", "same-user", Ct));

        var erased = Assert.Single(await Sink().GetOperationAsync("a", "one-op", Ct));
        Assert.Equal((null, null, null, 0.02m, "one-op"), (erased.User, erased.Role, erased.Team, erased.Cost, erased.AiOperation?.Id));
        var other = Assert.Single(await sink.GetOperationAsync("b", "one-op", Ct));
        Assert.Equal(("same-user", "manager", "purchasing"), (other.User, other.Role, other.Team));
    }

    [Fact]
    public async Task A_removed_identifier_is_gone_from_the_file_and_its_log()
    {
        var sink = await CreatedAsync();
        var marker = "sqlite-erase-" + Guid.NewGuid().ToString("N");
        await sink.RecordAsync(Record(null, marker, 0.001m, "USD"), Ct);
        await sink.RecordAsync(Record("tenant", "someone-else", 0.002m, "USD"), Ct);

        Assert.Equal(1, await sink.AnonymizeUserAsync(null, marker, Ct));

        Assert.Null(Assert.Single(await sink.GetOperationAsync(null, "one-op", Ct)).User);
        Assert.Equal("someone-else", Assert.Single(await sink.GetOperationAsync("tenant", "one-op", Ct)).User);
        var file = Path.Combine(_directory.FullName, "usage.db");
        foreach (var path in new[] { file, file + "-wal" }.Where(File.Exists))
        {
            Assert.Equal(-1, (await File.ReadAllBytesAsync(path, Ct)).AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)));
        }
    }

    [Fact]
    public async Task Two_instances_writing_at_once_lose_no_record()
    {
        var one = await CreatedAsync();
        var two = Sink();
        await Parallel.ForEachAsync(Enumerable.Range(0, 24), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
            (index, token) => (index % 2 == 0 ? one : two).RecordAsync(Record("a", null, 0.00001m, "USD"), token));

        var totals = await Sink().GetTotalsAsync("a", At, At.AddSeconds(1), Ct);
        Assert.Equal(24, totals.Records);
        Assert.Equal(0.00024m, totals.CostsByCurrency["USD"]);
    }

    [Fact]
    public async Task A_record_without_a_time_is_dated_now()
    {
        var sink = await CreatedAsync();
        var before = DateTimeOffset.UtcNow.AddHours(-1);

        await sink.RecordAsync(Record("a", null, 0.5m, "USD") with { Timestamp = default }, Ct);

        var after = DateTimeOffset.UtcNow.AddHours(1);
        Assert.Equal(0.5m, (await sink.GetTotalsAsync("a", before, after, Ct)).CostsByCurrency["USD"]);
        Assert.InRange(Assert.Single(await sink.GetOperationAsync("a", "one-op", Ct)).Timestamp, before, after);
    }

    [Fact]
    public void Registering_twice_does_not_write_records_twice()
    {
        var options = new SqliteUsageOptions { FilePath = Path.Combine(_directory.FullName, "usage.db") };
        using var provider = new ServiceCollection().AddZiarnoUsageSqlite(options).AddZiarnoUsageSqlite(options).BuildServiceProvider();
        Assert.Same(provider.GetRequiredService<SqliteUsageSink>(), Assert.Single(provider.GetServices<ILlmUsageSink>()));

        using var manual = new ServiceCollection().AddSingleton<ILlmUsageSink, SqliteUsageSink>().AddZiarnoUsageSqlite(options).BuildServiceProvider();
        Assert.IsType<SqliteUsageSink>(Assert.Single(manual.GetServices<ILlmUsageSink>()));
    }

    [Fact]
    public async Task Usage_by_tenant_adds_up_every_kind_of_token_and_puts_the_most_expensive_first()
    {
        var sink = await WithThreeTenantsAsync();

        var byTenant = await Sink().ByTenantAsync(From, To, Ct);

        Assert.Equal(["beta", "alpha", SqliteUsageSink.NoTenant], byTenant.Select(row => row.Key));
        var alpha = byTenant[1];
        Assert.Equal((3, 1, 1, 1), (alpha.Calls, alpha.Failures, alpha.Abandoned, alpha.RecordsWithoutPrice));
        Assert.Equal((1800, 700, 200), (alpha.InputTokens, alpha.CachedInputTokens, alpha.CacheWriteInputTokens));
        Assert.Equal((200, 40, 10, 5), (alpha.OutputTokens, alpha.ReasoningTokens, alpha.InputAudioTokens, alpha.OutputAudioTokens));
        Assert.Equal((0.004m, 0.004m, 0.001m, 0m, 0m), (alpha.CostIn(), alpha.CostIn("USD"), alpha.CostIn("EUR"), alpha.CostIn("PLN"), alpha.CostIn("")));
        Assert.Equal("currency", Assert.Throws<ArgumentNullException>(() => alpha.CostIn(null!)).ParamName);
        Assert.NotNull(sink);
    }

    [Fact]
    public async Task Usage_by_model_and_by_day_covers_one_tenant_and_counts_days_in_UTC()
    {
        var sink = await WithThreeTenantsAsync();

        var models = await sink.ByModelAsync("alpha", From, To, Ct);
        Assert.Equal(["haiku / read", "flash / summarize"], models.Select(row => row.Key));
        Assert.Equal((2, 1), (models[0].Calls, models[1].RecordsWithoutPrice));
        var noTenant = Assert.Single(await sink.ByModelAsync(null, From, To, Ct));
        Assert.Equal(("local / test", 0.002m), (noTenant.Key, noTenant.CostIn("USD")));

        var days = await sink.ByDayAsync("alpha", From, To, Ct);   // 00:30+02:00 on the 21st is still the 20th in UTC
        Assert.Equal([("2026-11-20", 2L), ("2026-11-21", 1L)], days.Select(row => (row.Key, row.Calls)));
        Assert.Equal([("2026-11-20", 2L), ("2026-11-21", 3L)], (await sink.ByDayAsync(From, To, Ct)).Select(row => (row.Key, row.Calls)));
    }

    [Fact]
    public async Task An_empty_period_is_empty_a_reversed_one_is_refused_and_cancellation_is_respected()
    {
        var sink = await CreatedAsync();
        Assert.Empty(await sink.ByTenantAsync(From, From, Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sink.ByTenantAsync(From, From, new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sink.ByTenantAsync(To, From, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sink.ByModelAsync("alpha", To, From, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sink.ByDayAsync("alpha", To, From, Ct));
    }

    [Fact]
    public async Task A_tenant_named_like_the_label_is_not_mixed_with_records_without_a_tenant()
    {
        var sink = await CreatedAsync();
        await sink.RecordAsync(Record(null, null, 0.002m, "USD") with { Model = "without" }, Ct);
        await sink.RecordAsync(Record(SqliteUsageSink.NoTenant, null, 0.002m, "USD") with { Model = "literal" }, Ct);

        var rows = await sink.ByTenantAsync(From, To, Ct);

        Assert.All(rows, row => Assert.Equal(SqliteUsageSink.NoTenant, row.Key));
        var literal = Assert.Single(rows, row => row.Tenant is not null);
        var without = Assert.Single(rows, row => row.Tenant is null);
        Assert.Equal("literal / test", Assert.Single(await sink.ByModelAsync(literal.Tenant, From, To, Ct)).Key);
        Assert.Equal("without / test", Assert.Single(await sink.ByModelAsync(without.Tenant, From, To, Ct)).Key);
    }

    [Fact]
    public async Task The_largest_amounts_in_two_currencies_do_not_overflow_the_order()
    {
        var sink = await CreatedAsync();
        await sink.RecordAsync(Record("largest", null, decimal.MaxValue, "USD"), Ct);
        await sink.RecordAsync(Record("largest", null, 1m, "EUR"), Ct);
        await sink.RecordAsync(Record("tie_b", null, 5m, "USD"), Ct);
        await sink.RecordAsync(Record("tie_a", null, 5m, "USD"), Ct);

        var rows = await sink.ByTenantAsync(At, At.AddSeconds(1), Ct);

        Assert.Equal(["largest", "tie_a", "tie_b"], rows.Select(row => row.Key));
        Assert.Equal((decimal.MaxValue, 1m), (rows[0].CostIn("USD"), rows[0].CostIn("EUR")));
    }

    [Fact]
    public async Task A_file_without_the_time_index_works_before_and_after_the_schema_call()
    {
        var file = Path.Combine(_directory.FullName, "older.db");
        using (var connection = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE ziarno_usage_record (
                    id INTEGER PRIMARY KEY, tenant TEXT, user_id TEXT, operation_id TEXT,
                    time_utc_ticks INTEGER NOT NULL, payload TEXT NOT NULL CHECK (json_valid(payload)));
                """;
            command.ExecuteNonQuery();
        }

        var sink = new SqliteUsageSink(new SqliteUsageOptions { FilePath = file });
        await sink.RecordAsync(Record("older", null, 0.01m, "USD"), Ct);
        Assert.Equal("older", Assert.Single(await sink.ByTenantAsync(At, At.AddSeconds(1), Ct)).Key);
        await sink.EnsureCreatedAsync(Ct);
        Assert.Equal("older", Assert.Single(await sink.ByTenantAsync(At, At.AddSeconds(1), Ct)).Key);
    }

    /// <summary>The whole record is stored, so a property added to it later cannot be lost here.</summary>
    [Fact]
    public async Task A_record_comes_back_with_every_property()
    {
        var sink = await CreatedAsync();
        var record = Record("a", "user", 0.001m, "USD") with
        {
            Provider = "vertex-ranking", Operation = "rerank", TokenSource = UsageTokenSource.UnitBilled, Role = "clerk", Team = "invoices",
            CachedInputTokens = 4, CacheWriteInputTokens = 3, ReasoningTokens = 2, InputAudioTokens = 1, OutputAudioTokens = 1,
        };

        await sink.RecordAsync(record, Ct);

        var loaded = await sink.GetOperationAsync("a", "one-op", Ct);
        Assert.Equal(record, Assert.Single(loaded));
        var breakdown = UsageCostBreakdown.FromRecords(loaded);
        Assert.True(breakdown.AllCostsKnown && breakdown.AllTelemetryConfirmed);
        Assert.Equal((0.001m, 1), (breakdown.AuxiliaryCost, breakdown.UnitBilledSourceRecords));
    }

    private async Task<SqliteUsageSink> WithThreeTenantsAsync()
    {
        var sink = await CreatedAsync();
        await sink.RecordAsync(Record("alpha", "u1", 0.004m, "USD") with
        {
            Model = "haiku", Task = "read", InputTokens = 1000, CachedInputTokens = 600, CacheWriteInputTokens = 200,
            OutputTokens = 120, ReasoningTokens = 40, InputAudioTokens = 10, OutputAudioTokens = 5,
            Timestamp = new DateTimeOffset(2026, 11, 20, 23, 30, 0, TimeSpan.Zero),
        }, Ct);
        await sink.RecordAsync(Record("alpha", "u1", 0.001m, "EUR") with
        {
            Model = "haiku", Task = "read", Operation = "abandoned", Success = false, InputTokens = 500, CachedInputTokens = 100, OutputTokens = 30,
            Timestamp = new DateTimeOffset(2026, 11, 21, 0, 30, 0, TimeSpan.FromHours(2)),
        }, Ct);
        await sink.RecordAsync(Record("alpha", "u2", null, "USD") with
        {
            Model = "flash", Task = "summarize", InputTokens = 300, OutputTokens = 50, Timestamp = new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero),
        }, Ct);
        await sink.RecordAsync(Record("beta", "u3", 0.025m, "USD") with
        {
            Model = "sol", Task = "report", InputTokens = 2000, OutputTokens = 400, Timestamp = new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero),
        }, Ct);
        await sink.RecordAsync(Record(null, null, 0.002m, "USD") with { Timestamp = new DateTimeOffset(2026, 11, 21, 10, 0, 0, TimeSpan.Zero) }, Ct);
        await sink.RecordAsync(Record("beta", "u3", 99m, "USD") with { Timestamp = To }, Ct);   // exactly the end of the period, so outside it
        return sink;
    }

    private async Task<SqliteUsageSink> CreatedAsync()
    {
        var sink = Sink();
        await sink.EnsureCreatedAsync(Ct);
        return sink;
    }

    private SqliteUsageSink Sink() => new(new SqliteUsageOptions { FilePath = Path.Combine(_directory.FullName, "usage.db") });

    private static LlmUsageRecord Record(string? tenant, string? user, decimal? cost, string? currency) => new()
    {
        Tenant = tenant, User = user, Task = "test", Model = "local", Provider = "test", Timestamp = At,
        Cost = cost, Currency = currency, InputTokens = 10, OutputTokens = 3, AiOperation = new AiOperationContext("one-op", "measure"),
    };

    public void Dispose() => _directory.Delete(recursive: true);
}
