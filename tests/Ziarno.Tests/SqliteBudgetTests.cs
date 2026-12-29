using System.Collections.Concurrent;
using System.Text;
using Microsoft.Data.Sqlite;
using Ziarno.Budgets;
using Ziarno.Usage.Sqlite;

namespace Ziarno.Tests;

/// <summary>Limits, reservations and settlements in a real SQLite file.</summary>
public sealed class SqliteBudgetTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 11, 20, 23, 59, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ziarno-budget-sqlite-");
    private readonly Clock _time = new(At);

    [Fact]
    public async Task Two_instances_accept_one_reservation_and_settle_it_once()
    {
        var first = await CreatedAsync();
        var second = await CreatedAsync();
        var request = Request("tenant", "user", 0.006m);

        async Task<BudgetReservation?> TryAsync(SqliteLlmBudget budget)
        {
            try { return await budget.ReserveAsync(request, Ct); }
            catch (LlmException error) when (error.Kind == LlmErrorKind.BudgetExceeded) { return null; }
        }

        var offered = await Task.WhenAll(Task.Run(() => TryAsync(first), Ct), Task.Run(() => TryAsync(second), Ct));
        var reservation = Assert.Single(offered.OfType<BudgetReservation>());
        Assert.Equal((0.006m, 0.006m), await second.SpentAsync("tenant", "user", Ct));
        ILlmBudget reopened = Budget();
        var handle = ((ILlmBudget)first).ExportDurableState(reservation);
        Assert.NotNull(handle);
        var recovered = reopened.RestoreDurableReservation(request, handle);
        Assert.NotNull(recovered);
        const decimal cost = 0.00400000125m;
        var states = await Task.WhenAll(
            Task.Run(async () => await reopened.SettleDurableAsync(recovered, cost, Ct), Ct),
            Task.Run(async () => await ((ILlmBudget)second).SettleDurableAsync(recovered, cost, Ct), Ct));
        Assert.Contains(BudgetSettlement.Settled, states);
        Assert.Contains(BudgetSettlement.AlreadySettled, states);
        Assert.Equal((cost, cost), await Budget().SpentAsync("tenant", "user", Ct));
        Assert.Equal((cost, cost), await Budget().SpentAsync("tenant", cancellationToken: Ct));
    }

    /// <summary>One file for usage and the budget, many calls at once and a short wait: no reservation and no settlement may be lost.</summary>
    [Fact]
    public async Task Many_settlements_at_once_in_a_shared_file_lose_no_cost()
    {
        const int calls = 600;
        const decimal cost = 0.001m;
        var path = Path.Combine(_directory.FullName, "shared.db");
        var budget = new SqliteLlmBudget(new SqliteBudgetOptions { FilePath = path, BusyTimeoutSeconds = 1 }, _time);
        var usage = new SqliteUsageSink(new SqliteUsageOptions { FilePath = path, BusyTimeoutSeconds = 1 });
        await Task.WhenAll(Task.Run(() => budget.EnsureCreatedAsync(Ct), Ct), Task.Run(() => usage.EnsureCreatedAsync(Ct), Ct));
        var errors = new ConcurrentBag<Exception>();

        await Parallel.ForEachAsync(Enumerable.Range(0, calls), new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = Ct }, async (_, ct) =>
        {
            await Task.Yield();
            try
            {
                await budget.SettleAsync(await budget.ReserveAsync(Request("tenant", null, cost), ct), cost, ct);
                await usage.RecordAsync(new LlmUsageRecord
                {
                    Tenant = "tenant", Task = "test", Model = "local", Provider = "test", Timestamp = At, Cost = cost, Currency = "USD",
                }, ct);
            }
            catch (SqliteException error)
            {
                errors.Add(error);
            }
        });

        Assert.Empty(errors);
        Assert.Equal((calls * cost, calls * cost), await budget.SpentAsync("tenant", cancellationToken: Ct));
        Assert.Equal(calls, (await usage.GetTotalsAsync("tenant", At.AddMinutes(-1), At.AddMinutes(1), Ct)).Records);
    }

    [Fact]
    public async Task An_expired_reservation_settled_late_is_charged_to_its_own_day()
    {
        var budget = await CreatedAsync();
        var held = await budget.ReserveAsync(Request("tenant", null, 0.006m) with { TimeToLive = TimeSpan.FromMinutes(1) }, Ct);
        _time.Now = At.AddMinutes(3);
        Assert.Equal((0m, 0m), await budget.SpentAsync("tenant", cancellationToken: Ct));

        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await ((ILlmBudget)Budget()).SettleDurableAsync(held, 0.003m, Ct));

        Assert.Equal((0m, 0.003m), await budget.SpentAsync("tenant", cancellationToken: Ct));
        _time.Now = At;
        Assert.Equal((0.003m, 0.003m), await budget.SpentAsync("tenant", cancellationToken: Ct));
        Assert.Equal(BudgetSettlement.AlreadySettled, await ((ILlmBudget)budget).SettleDurableAsync(held, 0.009m, Ct));
    }

    [Fact]
    public async Task Removing_a_user_detaches_reservations_and_keeps_the_cost_of_the_tenant()
    {
        var budget = await CreatedAsync();
        var first = await budget.ReserveAsync(Request("a", "user", 0.004m), Ct);
        var second = await budget.ReserveAsync(Request("b", "user", 0.004m), Ct);

        await Budget().AnonymizeUserAsync("a", "user", Ct);

        Assert.Equal((0m, 0m), await budget.SpentAsync("a", "user", Ct));
        Assert.Equal((0.004m, 0.004m), await budget.SpentAsync("a", cancellationToken: Ct));
        ILlmBudget restarted = Budget();
        var handle = restarted.ExportDurableState(first)!;
        Assert.Null(restarted.RestoreDurableReservation(Request("a", "another-user", 0.004m), handle));
        await restarted.SettleAsync(restarted.RestoreDurableReservation(first.Request, handle)!, 0.003m, Ct);
        await Budget().SettleAsync(second, 0.002m, Ct);
        Assert.Equal((0m, 0m), await budget.SpentAsync("a", "user", Ct));
        Assert.Equal((0.003m, 0.003m), await budget.SpentAsync("a", cancellationToken: Ct));
        Assert.Equal((0.002m, 0.002m), await budget.SpentAsync("b", "user", Ct));
    }

    [Fact]
    public async Task Removing_a_user_covers_the_cost_scopes_of_the_tenant_but_not_of_others()
    {
        var budget = await CreatedAsync();
        var own = BudgetTier.EncodeScopeTenant("a", "case-1", "case");
        var foreign = BudgetTier.EncodeScopeTenant("b", "case-1", "case");
        var held = await budget.ReserveAsync(Request(own, "user", 0.004m), Ct);
        await SpendAsync(budget, own, "user", 0.002m);
        await SpendAsync(budget, foreign, "user", 0.002m);

        await budget.AnonymizeUserAsync("a", "user", Ct);
        await budget.SettleAsync(held, 0.003m, Ct);

        Assert.Equal((0m, 0m), await budget.SpentAsync(own, "user", Ct));
        Assert.Equal((0.005m, 0.005m), await budget.SpentAsync(own, cancellationToken: Ct));
        Assert.Equal((0.002m, 0.002m), await budget.SpentAsync(foreign, "user", Ct));
    }

    /// <summary>Another open connection keeps the write-ahead log alive, so only the explicit checkpoint can remove the identifier from it.</summary>
    [Fact]
    public async Task A_removed_identifier_is_gone_from_the_log_despite_another_open_connection()
    {
        const string user = "user-to-remove-99182";
        var budget = await CreatedAsync();
        var file = Path.Combine(_directory.FullName, "budget.db");
        using var keeper = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        keeper.Open();
        using (var touch = keeper.CreateCommand())
        {
            touch.CommandText = "SELECT count(*) FROM ziarno_budget_config;";
            touch.ExecuteScalar();
        }

        await SpendAsync(budget, "tenant", user, 0.002m);
        await budget.ReserveAsync(Request("tenant", user, 0.003m), Ct);
        var needle = Encoding.UTF8.GetBytes(user);
        Assert.True((await ReadOpenFileAsync(file + "-wal")).AsSpan().IndexOf(needle) >= 0);

        await budget.AnonymizeUserAsync("tenant", user, Ct);

        Assert.Equal((0m, 0m), await budget.SpentAsync("tenant", user, Ct));
        Assert.Equal((0.005m, 0.005m), await budget.SpentAsync("tenant", cancellationToken: Ct));
        Assert.Equal(0L, new FileInfo(file + "-wal").Length);
        foreach (var path in new[] { file, file + "-shm" }.Where(File.Exists))
        {
            Assert.Equal(-1, (await ReadOpenFileAsync(path)).AsSpan().IndexOf(needle));
        }
    }

    [Fact]
    public async Task A_cost_already_incurred_passes_an_exhausted_limit_and_counts_as_spending()
    {
        var budget = await CreatedAsync();
        await SpendAsync(budget, "tenant", "user", 0.01m);
        var late = Request("tenant", "user", 0.004m);
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(late, Ct).AsTask());

        await budget.SettleAsync(await budget.ReserveAsync(late with { AlreadyIncurred = true }, Ct), 0.004m, Ct);

        Assert.Equal((0.014m, 0.014m), await budget.SpentAsync("tenant", cancellationToken: Ct));
        Assert.Equal((0.014m, 0.014m), await budget.SpentAsync("tenant", "user", Ct));
    }

    [Fact]
    public async Task A_file_has_one_currency_and_a_free_call_is_allowed_in_any()
    {
        var budget = await CreatedAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Budget("EUR").EnsureCreatedAsync(Ct));
        var refused = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request("a", null, 0.01m) with { Currency = "EUR" }, Ct).AsTask());
        Assert.Equal((LlmErrorKind.InvalidRequest, LlmException.BudgetCurrencyMismatchCode), (refused.Kind, refused.ProviderCode));
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request("d", null, 0m) with { Currency = "EUR", CostUnknown = true }, Ct).AsTask());
        await budget.SettleAsync(await budget.ReserveAsync(Request("c", null, 0.01m) with { Currency = "usd" }, Ct), 0.01m, Ct);
        Assert.Equal((0.01m, 0.01m), await budget.SpentAsync("c", cancellationToken: Ct));

        var free = await budget.ReserveAsync(Request("d", null, 0m) with { Currency = "EUR" }, Ct);
        await Assert.ThrowsAsync<LlmException>(() => budget.SettleAsync(free, 0.01m, Ct).AsTask());
        await budget.SettleAsync(free, 0m, Ct);
        Assert.Equal((0m, 0m), await budget.SpentAsync("d", cancellationToken: Ct));
    }

    [Fact]
    public async Task A_reservation_cannot_be_settled_for_another_payer()
    {
        var budget = await CreatedAsync();
        var request = Request("a", null, 0.003m);
        var other = Request("b", null, 0.003m);
        var reservation = await budget.ReserveAsync(request, Ct);
        ILlmBudget restarted = Budget();

        Assert.Null(restarted.RestoreDurableReservation(other, restarted.ExportDurableState(reservation)!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.SettleAsync(new BudgetReservation(other, reservation.State), 0.001m, Ct).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.SettleAsync(new BudgetReservation(request), 0.001m, Ct).AsTask());

        Assert.Equal((0.003m, 0.003m), await budget.SpentAsync("a", cancellationToken: Ct));
        Assert.Equal((0m, 0m), await budget.SpentAsync("b", cancellationToken: Ct));
    }

    [Fact]
    public async Task Restoring_a_reservation_of_unknown_cost_checks_its_currency()
    {
        ILlmBudget budget = await CreatedAsync();
        var handle = budget.ExportDurableState(await budget.ReserveAsync(Request("tenant", null, 0.001m), Ct))!;
        var unknown = Request("tenant", null, 0m) with { Currency = "EUR", CostUnknown = true };

        foreach (var state in new[] { handle, "not a handle" })
        {
            var refused = Assert.Throws<LlmException>(() => budget.RestoreDurableReservation(unknown, state));
            Assert.Equal((LlmErrorKind.InvalidRequest, LlmException.BudgetCurrencyMismatchCode, ChatRecoveryMode.Stop),
                (refused.Kind, refused.ProviderCode, refused.ChatRecovery));
        }

        Assert.Null(budget.RestoreDurableReservation(unknown with { CostUnknown = false }, "not a handle"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_currency_is_refused_by_the_file_and_only_reported_by_a_monitoring_tier(bool incurred)
    {
        var file = Budget("PLN");
        await file.EnsureCreatedAsync(Ct);
        var request = Request("tenant", "user", 0.001m) with { AlreadyIncurred = incurred };
        Assert.Equal(LlmErrorKind.InvalidRequest, (await Assert.ThrowsAsync<LlmException>(() => file.ReserveAsync(request, Ct).AsTask())).Kind);
        var tenant = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 1m));
        var events = new List<BudgetTierMonitorEvent>();
        var composite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("file", file, BudgetTierMode.Monitor, (notice, _) => { events.Add(notice); return ValueTask.CompletedTask; }),
            BudgetTier.PassThrough("tenant", tenant),
        ]);

        await composite.SettleAsync(await composite.ReserveAsync(request, Ct), 0.001m, Ct);

        Assert.Equal(LlmErrorKind.InvalidRequest, Assert.Single(events).Exception.Kind);
        Assert.Equal((0m, 0m), await file.SpentAsync("tenant", "user", Ct));
        Assert.Equal((0.001m, 0.001m), tenant.Spent("tenant", "user"));
    }

    [Fact]
    public async Task A_refusal_states_the_limit_in_the_currency_of_the_budget()
    {
        var budget = new SqliteLlmBudget(new SqliteBudgetOptions
        {
            FilePath = Path.Combine(_directory.FullName, "pln.db"), Limits = new BudgetLimits(TenantDaily: 50m), Currency = "PLN",
        }, _time);
        await budget.EnsureCreatedAsync(Ct);
        await budget.SettleAsync(await budget.ReserveAsync(Request("tenant", null, 50m) with { Currency = "PLN" }, Ct), 50m, Ct);

        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request("tenant", null, 0m), Ct).AsTask());   // a free model priced in USD

        Assert.Equal(("PLN", 50m, 50m), (error.Budget!.Currency, error.Budget.Spent, error.Budget.Limit));
    }

    [Fact]
    public async Task Spending_of_many_tenants_matches_the_single_reads_across_midnight()
    {
        var budget = await CreatedAsync();
        await SpendAsync(budget, "tenant_a", "u1", 0.002m);
        await budget.ReserveAsync(Request("tenant_a", "u2", 0.003m) with { TimeToLive = TimeSpan.FromMinutes(10) }, Ct);   // still active after midnight
        await budget.AnonymizeUserAsync("tenant_a", "u2", Ct);
        await budget.ReserveAsync(Request("tenant_b", null, 0.005m) with { TimeToLive = TimeSpan.FromMinutes(3) }, Ct);   // expires exactly now
        _time.Now = At.AddMinutes(3);
        await budget.ReserveAsync(Request("tenant_a", null, 0.001m), Ct);
        await SpendAsync(budget, "tenant_c", null, 0.004m);
        await SpendAsync(budget, "tenant_0445", "u9", 0.002m);
        await budget.ReserveAsync(Request("tenant_0445", "u9", 0.003m), Ct);

        string[] named = ["tenant_a", "tenant_b", "tenant_c", "nothing_spent", "tenant_0445"];
        var many = await Budget().SpentByTenantsAsync([.. named, "tenant_a", .. Enumerable.Range(0, 446).Select(i => $"tenant_{i:D4}")], Ct);

        Assert.Equal(450, many.Count);   // more than one batch of 400, and a repeated tenant counts once
        Assert.Equal([(0.001m, 0.006m), (0m, 0m), (0.004m, 0.004m), (0m, 0m), (0.005m, 0.005m)], named.Select(name => many[name]));
        foreach (var name in named)
        {
            Assert.Equal(await budget.SpentAsync(name, cancellationToken: Ct), many[name]);
        }
    }

    [Fact]
    public async Task Spending_of_many_tenants_checks_its_arguments()
    {
        var budget = await CreatedAsync();
        Assert.Empty(await budget.SpentByTenantsAsync([], Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => budget.SpentByTenantsAsync([], new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => budget.SpentByTenantsAsync(null!, Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => budget.SpentByTenantsAsync(["ok", null!], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => budget.SpentByTenantsAsync(["ok", " "], Ct));
    }

    [Fact]
    public async Task A_month_begins_in_the_time_zone_of_the_budget()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 30, 21, 55, 0, TimeSpan.Zero));   // 23:55 on 30 November in UTC+2
        var budget = new SqliteLlmBudget(new SqliteBudgetOptions
        {
            FilePath = Path.Combine(_directory.FullName, "zone.db"),
            TimeZone = TimeZoneInfo.CreateCustomTimeZone("UTC+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2"),
            Limits = new BudgetLimits(TenantDaily: 1m),
        }, clock);
        await budget.EnsureCreatedAsync(Ct);
        await budget.ReserveAsync(Request("tenant", null, 0.007m) with { TimeToLive = TimeSpan.FromMinutes(15) }, Ct);
        Assert.Equal((0.007m, 0.007m), await budget.SpentAsync("tenant", cancellationToken: Ct));

        clock.Now = clock.Now.AddMinutes(10);

        Assert.Equal((0m, 0m), await budget.SpentAsync("tenant", cancellationToken: Ct));
        Assert.Equal((0m, 0m), (await budget.SpentByTenantsAsync(["tenant"], Ct))["tenant"]);
    }

    [Fact]
    public async Task Threshold_alerts_come_after_the_commit_and_survive_a_failing_observer()
    {
        var events = new List<BudgetThresholdCrossing>();
        decimal? seen = null;
        SqliteLlmBudget? budget = null;
        budget = new SqliteLlmBudget(new SqliteBudgetOptions
        {
            FilePath = Path.Combine(_directory.FullName, "alerts.db"),
            Limits = new BudgetLimits(TenantDaily: 1.00m, TenantMonthly: 2.00m, UserDaily: 0.60m),
            ThresholdAlerts = new BudgetThresholdOptions
            {
                Thresholds = [0.8m, 1.0m],
                Observer = new ThrowingObserver(),
                OnThresholdCrossed = async (crossing, ct) =>
                {
                    events.Add(crossing);
                    seen = (await budget!.SpentAsync(crossing.Subject.Tenant, cancellationToken: ct)).Today;
                },
            },
        }, _time);
        await budget.EnsureCreatedAsync(Ct);

        await SpendAsync(budget, "tenant", "eve", 0.50m);
        var first = Assert.Single(events);
        Assert.Equal((BudgetCounter.UserDaily, "eve", 0.8m, 0.50m, 0.50m), (first.Counter, first.Subject.User, first.Threshold, first.Spent, seen));

        var held = await budget.ReserveAsync(Request("tenant", "eve", 0.10m), Ct);
        await budget.AnonymizeUserAsync("tenant", "eve", Ct);
        await budget.SettleAsync(held, 0.35m, Ct);
        Assert.Equal((2, BudgetCounter.TenantDaily, null, 0.8m, 0.85m),
            (events.Count, events[^1].Counter, events[^1].Subject.User, events[^1].Threshold, events[^1].Spent));

        ILlmBudget durable = budget;   // a restored reservation does not know its limits and reads them from the settings
        var last = await budget.ReserveAsync(Request("tenant", null, 0.15m), Ct);
        var restored = durable.RestoreDurableReservation(last.Request, durable.ExportDurableState(last)!)!;
        Assert.Equal(BudgetSettlement.Settled, await durable.SettleDurableAsync(restored, 0.15m, Ct));
        Assert.Equal((3, 1.0m, 1.00m, true), (events.Count, events[^1].Threshold, events[^1].Spent, events[^1].IsExhausted));
    }

    [Fact]
    public async Task A_removed_user_is_never_looked_up_again_and_a_failing_lookup_falls_back_to_the_common_limits()
    {
        var events = new List<BudgetThresholdCrossing>();
        var lookups = new List<BudgetSubject>();
        var fail = false;
        var budget = new SqliteLlmBudget(new SqliteBudgetOptions
        {
            FilePath = Path.Combine(_directory.FullName, "lookup.db"),
            Limits = new BudgetLimits(TenantDaily: 1.00m, UserDaily: 0.50m),
            SubjectLimits = (subject, _) =>
            {
                lookups.Add(subject);
                return fail ? throw new InvalidOperationException("The application database is down.") : ValueTask.FromResult<BudgetLimits?>(null);
            },
            ThresholdAlerts = new BudgetThresholdOptions
            {
                Thresholds = [0.8m], OnThresholdCrossed = (crossing, _) => { events.Add(crossing); return ValueTask.CompletedTask; },
            },
        }, _time);
        await budget.EnsureCreatedAsync(Ct);
        ILlmBudget durable = budget;
        var held = await budget.ReserveAsync(Request("tenant", "peter", 0.45m), Ct);
        var handle = durable.ExportDurableState(held)!;
        lookups.Clear();
        await budget.AnonymizeUserAsync("tenant", "peter", Ct);
        fail = true;

        Assert.Equal(BudgetSettlement.Settled, await durable.SettleDurableAsync(durable.RestoreDurableReservation(held.Request, handle)!, 0.85m, Ct));

        Assert.DoesNotContain(lookups, subject => subject.User is not null);
        var crossing = Assert.Single(events);
        Assert.Equal((BudgetCounter.TenantDaily, null, 0.8m, 0.85m), (crossing.Counter, crossing.Subject.User, crossing.Threshold, crossing.Spent));
    }

    private static async Task SpendAsync(SqliteLlmBudget budget, string tenant, string? user, decimal cost) =>
        await budget.SettleAsync(await budget.ReserveAsync(Request(tenant, user, cost), Ct), cost, Ct);

    private async Task<SqliteLlmBudget> CreatedAsync()
    {
        var budget = Budget();
        await budget.EnsureCreatedAsync(Ct);
        return budget;
    }

    private SqliteLlmBudget Budget(string currency = "USD") => new(new SqliteBudgetOptions
    {
        FilePath = Path.Combine(_directory.FullName, "budget.db"), Currency = currency, Limits = new BudgetLimits(TenantDaily: 0.01m),
    }, _time);

    private static BudgetRequest Request(string tenant, string? user, decimal estimate) => new(new BudgetSubject(tenant, user), "task", "test", estimate, "USD");

    // On Windows a file that SQLite holds open can only be read when the reader allows writing by others.
    private static async Task<byte[]> ReadOpenFileAsync(string path)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        await file.CopyToAsync(copy, Ct);
        return copy.ToArray();
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class Clock(DateTimeOffset seed) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = seed;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ThrowingObserver : IBudgetThresholdObserver
    {
        public ValueTask OnThresholdCrossedAsync(BudgetThresholdCrossing crossing, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The observer failed.");
    }
}
