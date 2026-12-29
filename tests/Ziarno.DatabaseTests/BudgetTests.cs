using Npgsql;
using Ziarno.Budgets;
using Ziarno.Usage.PostgreSql;

namespace Ziarno.DatabaseTests;

/// <summary>Limits, reservations and settlements shared by several instances through one database.</summary>
public sealed class BudgetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BudgetRequest Request(decimal cost, string tenant = "tenant-a", string? user = null) =>
        new(new BudgetSubject(tenant, user), "chat", "model", cost, "USD");

    private static async Task<PostgresLlmBudget> BudgetAsync(TestSchema schema, BudgetLimits limits, TimeProvider? time = null, Action<PostgresBudgetOptions>? configure = null)
    {
        var options = new PostgresBudgetOptions { ConnectionString = schema.ConnectionString, Schema = schema.Name, Limits = limits };
        configure?.Invoke(options);
        var budget = new PostgresLlmBudget(options, time);
        await budget.EnsureCreatedAsync(Ct);
        return budget;
    }

    [Fact]
    public async Task An_open_reservation_counts_and_a_settlement_replaces_it()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 0.10m));

        var first = await budget.ReserveAsync(Request(0.06m), Ct);
        var refused = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.05m), Ct).AsTask());
        Assert.Equal((LlmErrorKind.BudgetExceeded, BudgetCounter.TenantDaily), (refused.Kind, refused.Budget?.Counter));
        Assert.Equal(0.06m, (await budget.SpentAsync("tenant-a", Ct)).Today);

        await budget.SettleAsync(first, 0.01m, Ct);
        Assert.Equal((0.01m, 0.01m), await budget.SpentAsync("tenant-a", Ct));
        await budget.ReserveAsync(Request(0.05m), Ct);
    }

    [Fact]
    public async Task Two_instances_at_once_never_exceed_the_limit()
    {
        await using var schema = new TestSchema();
        await using var a = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 0.10m));
        await using var b = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 0.10m));

        var accepted = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
        {
            try
            {
                await (i % 2 == 0 ? a : b).ReserveAsync(Request(0.01m), Ct);
                return true;
            }
            catch (LlmException error) when (error.Kind == LlmErrorKind.BudgetExceeded)
            {
                return false;
            }
        }));

        Assert.Equal(10, accepted.Count(static ok => ok));
        Assert.Equal(0.10m, (await a.SpentAsync("tenant-a", Ct)).Today);
    }

    [Fact]
    public async Task The_reservation_of_a_dead_process_expires()
    {
        await using var schema = new TestSchema();
        var time = new TestClock();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 0.10m), time);

        var abandoned = await budget.ReserveAsync(Request(0.09m), Ct);
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.05m), Ct).AsTask());
        time.Shift = TimeSpan.FromMinutes(16);
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.05m), Ct), 0.05m, Ct);

        // The process was only slow: its cost is real, so it is charged after all.
        await budget.SettleAsync(abandoned, 0.02m, Ct);
        Assert.Equal(0.07m, (await budget.SpentAsync("tenant-a", Ct)).ThisMonth);
    }

    [Fact]
    public async Task Users_have_their_own_limit_and_a_tenant_can_have_a_plan()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(UserDaily: 0.02m),
            configure: o => o.TenantLimits = static tenant => tenant == "tenant-pro" ? new BudgetLimits(UserDaily: 1m) : null);

        await budget.ReserveAsync(Request(0.015m, user: "user-1"), Ct);
        var refused = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.01m, user: "user-1"), Ct).AsTask());
        Assert.Equal(BudgetCounter.UserDaily, refused.Budget?.Counter);
        await budget.ReserveAsync(Request(0.01m, user: "user-2"), Ct);
        await budget.ReserveAsync(Request(0.5m, "tenant-pro", "user-1"), Ct);
    }

    [Fact]
    public async Task A_new_day_resets_the_daily_limit_but_not_the_monthly_one()
    {
        await using var schema = new TestSchema();
        var time = new TestClock(new DateTimeOffset(2026, 11, 4, 23, 0, 0, TimeSpan.Zero));
        await using var budget = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 0.10m, TenantMonthly: 0.15m), time);

        await budget.SettleAsync(await budget.ReserveAsync(Request(0.09m), Ct), 0.09m, Ct);
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.05m), Ct).AsTask());

        time.Shift = TimeSpan.FromHours(2);
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.05m), Ct), 0.05m, Ct);
        var refused = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.05m), Ct).AsTask());
        Assert.Equal(BudgetCounter.TenantMonthly, refused.Budget?.Counter);
        Assert.Equal((0.05m, 0.14m), await budget.SpentAsync("tenant-a", Ct));
    }

    [Fact]
    public async Task A_cost_already_incurred_passes_an_exhausted_limit()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 0.05m, UserDaily: 0.05m));
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.05m, user: "user-1"), Ct), 0.05m, Ct);
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.02m, user: "user-1"), Ct).AsTask());

        await budget.SettleAsync(await budget.ReserveAsync(Request(0.02m, user: "user-1") with { AlreadyIncurred = true }, Ct), 0.02m, Ct);

        Assert.Equal((0.07m, 0.07m), await budget.SpentAsync("tenant-a", Ct));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Another_currency_is_refused_and_a_monitoring_tier_only_reports_it(bool incurred, bool unknown)
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(TenantMonthly: 1m));
        var request = Request(unknown ? 0m : 0.02m, user: "user-1") with { Currency = "EUR", AlreadyIncurred = incurred, CostUnknown = unknown };
        var refused = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(request, Ct).AsTask());
        Assert.Equal((LlmErrorKind.InvalidRequest, LlmException.BudgetCurrencyMismatchCode), (refused.Kind, refused.ProviderCode));

        var events = new List<BudgetTierMonitorEvent>();
        var primary = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 1m));
        var composite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("database", budget, BudgetTierMode.Monitor, (notice, _) => { events.Add(notice); return ValueTask.CompletedTask; }),
            BudgetTier.PassThrough("tenant", primary),
        ]);
        await composite.SettleAsync(await composite.ReserveAsync(request, Ct), 0.02m, Ct);

        Assert.Equal(LlmErrorKind.InvalidRequest, Assert.Single(events).Exception.Kind);
        Assert.Equal((0m, 0m), await budget.SpentAsync("tenant-a", Ct));
        Assert.Equal((0.02m, 0.02m), primary.Spent("tenant-a", "user-1"));
    }

    [Fact]
    public async Task Removing_a_user_keeps_the_spending_of_the_tenant()
    {
        await using var schema = new TestSchema();
        var limits = new BudgetLimits(TenantDaily: 1m, UserDaily: 0.05m);
        await using var a = await BudgetAsync(schema, limits);
        await using var b = await BudgetAsync(schema, limits);
        await a.SettleAsync(await a.ReserveAsync(Request(0.04m, user: "user-1"), Ct), 0.04m, Ct);
        await a.SettleAsync(await a.ReserveAsync(Request(0.02m, user: "user-2"), Ct), 0.02m, Ct);
        await a.SettleAsync(await a.ReserveAsync(Request(0.03m, "tenant-b", "user-1"), Ct), 0.03m, Ct);
        var inFlight = await b.ReserveAsync(Request(0.01m, user: "user-1"), Ct);

        var removed = await a.AnonymizeUserAsync("tenant-a", "user-1", Ct);
        await b.SettleAsync(inFlight, 0.005m, Ct);   // the call of the other instance ends after the removal

        Assert.Equal(new BudgetAnonymization(Counters: 2, Reservations: 2), removed);   // the day and the month
        Assert.Equal((0.065m, 0.065m), await a.SpentAsync("tenant-a", Ct));
        Assert.Equal(new BudgetAnonymization(0, 0), await b.AnonymizeUserAsync("tenant-a", "user-1", Ct));
        Assert.Equal(["tenant-a:user-2", "tenant-b:user-1"], await UserRowsAsync(schema));
    }

    [Fact]
    public async Task Removing_a_user_covers_the_scopes_of_the_tenant_only()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, new BudgetLimits());
        var own = BudgetTier.EncodeScopeTenant("tenant-a", "project-1", "project");
        var foreign = BudgetTier.EncodeScopeTenant("tenant-b", "project-1", "project");
        foreach (var tenant in new[] { "tenant-a", own, foreign })
        {
            await budget.SettleAsync(await budget.ReserveAsync(Request(0.01m, tenant, "user-1"), Ct), 0.01m, Ct);
        }

        Assert.Equal(new BudgetAnonymization(Counters: 4, Reservations: 0), await budget.AnonymizeUserAsync("tenant-a", "user-1", Ct));

        Assert.Equal([foreign + ":user-1"], await UserRowsAsync(schema));
        Assert.Equal((0.01m, 0.01m), await budget.SpentAsync(own, Ct));
    }

    /// <summary>The counter of a first call is not committed yet, so a plain DELETE would neither see it nor wait for it.</summary>
    [Fact]
    public async Task Removing_a_user_waits_for_the_first_reservation_in_progress()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, new BudgetLimits());
        await using var connection = await schema.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var reserving = new NpgsqlCommand($"""
            SELECT pg_advisory_xact_lock_shared(hashtext('ziarno.budget.user.{schema.Name}'), hashtext('user-9'));
            INSERT INTO {schema.Name}.llm_budget_spent (scope, tenant, user_id, period) VALUES ('user', 'tenant-a', 'user-9', '2026-11-20');
            INSERT INTO {schema.Name}.llm_budget_reservations (id, scope, tenant, user_id, period, amount, expires_at)
            VALUES (gen_random_uuid(), 'user', 'tenant-a', 'user-9', '2026-11-20', 0.01, now() + interval '15 minutes');
            """, connection, transaction))
        {
            await reserving.ExecuteNonQueryAsync(Ct);
        }

        var removing = budget.AnonymizeUserAsync("tenant-a", "user-9", Ct);
        await Task.Delay(500, Ct);
        Assert.False(removing.IsCompleted);
        await transaction.CommitAsync(Ct);

        Assert.Equal(new BudgetAnonymization(Counters: 1, Reservations: 1), await removing);
        Assert.Empty(await UserRowsAsync(schema));
    }

    [Fact]
    public async Task Thresholds_are_reported_after_a_settlement_also_through_a_restored_handle()
    {
        await using var schema = new TestSchema();
        var crossed = new List<BudgetThresholdCrossing>();
        var asked = new List<BudgetSubject>();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(), configure: o =>
        {
            o.SubjectLimits = (subject, _) =>
            {
                asked.Add(subject);
                return ValueTask.FromResult<BudgetLimits?>(new BudgetLimits(TenantDaily: 1m, UserDaily: 0.5m));
            };
            o.ThresholdAlerts = new BudgetThresholdOptions
            {
                Thresholds = [0.8m, 1.0m],
                OnThresholdCrossed = (crossing, _) => { crossed.Add(crossing); return ValueTask.CompletedTask; },
            };
        });
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.45m, user: "user-1"), Ct), 0.45m, Ct);
        var first = Assert.Single(crossed);
        Assert.Equal((BudgetCounter.UserDaily, "user-1", 0.8m, 0.45m), (first.Counter, first.Subject.User, first.Threshold, first.Spent));

        // The user was removed between the reservation and the settlement: the tenant pays, and nobody asks for the limits of that user again.
        ILlmBudget durable = budget;
        var reserved = await budget.ReserveAsync(Request(0.40m, user: "user-2"), Ct);
        var handle = durable.ExportDurableState(reserved)!;
        await budget.AnonymizeUserAsync("tenant-a", "user-2", Ct);
        asked.Clear();
        Assert.Equal(BudgetSettlement.Settled, await durable.SettleDurableAsync(durable.RestoreDurableReservation(reserved.Request, handle)!, 0.40m, Ct));

        Assert.DoesNotContain(asked, static subject => subject.User == "user-2");
        Assert.Equal(2, crossed.Count);
        Assert.Equal((BudgetCounter.TenantDaily, (string?)null, 0.8m, 0.85m), (crossed[1].Counter, crossed[1].Subject.User, crossed[1].Threshold, crossed[1].Spent));
    }

    [Fact]
    public async Task Failing_limits_of_the_application_do_not_undo_a_settlement()
    {
        await using var schema = new TestSchema();
        var broken = false;
        var crossed = new List<BudgetThresholdCrossing>();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 1m), configure: o =>
        {
            o.Currency = "EUR";
            o.TenantLimits = _ => broken ? throw new InvalidOperationException("the application's own database") : null;
            o.ThresholdAlerts = new BudgetThresholdOptions { OnThresholdCrossed = (crossing, _) => { crossed.Add(crossing); return ValueTask.CompletedTask; } };
        });
        ILlmBudget durable = budget;
        var request = Request(1m) with { Currency = "EUR" };
        var restored = durable.RestoreDurableReservation(request, durable.ExportDurableState(await budget.ReserveAsync(request, Ct))!)!;

        broken = true;
        Assert.Equal(BudgetSettlement.Settled, await durable.SettleDurableAsync(restored, 1m, Ct));
        Assert.NotEmpty(crossed);

        broken = false;
        var refused = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0m), Ct).AsTask());   // a free model priced in USD
        Assert.Equal(("EUR", 1m, 1m), (refused.Budget!.Currency, refused.Budget.Spent, refused.Budget.Limit));
    }

    [Fact]
    public async Task A_handle_works_only_for_its_payer_and_period()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 10m));
        ILlmBudget durable = budget;
        var request = Request(0.40m, user: "user-1");
        var handle = durable.ExportDurableState(await budget.ReserveAsync(request, Ct))!;
        var parts = handle.Split('|');
        Assert.Equal(4, parts.Length);

        Assert.Null(durable.RestoreDurableReservation(Request(0.40m, "tenant-b", "user-1"), handle));
        Assert.Null(durable.RestoreDurableReservation(Request(0.40m, user: "user-2"), handle));
        Assert.Null(durable.RestoreDurableReservation(Request(0.40m), handle));
        Assert.Null(durable.RestoreDurableReservation(request, $"{parts[0]}|1999-01-01|1999-01|{parts[3]}"));
        Assert.Null(durable.RestoreDurableReservation(request, string.Join('|', parts[..3])));

        await using var other = await BudgetAsync(schema, new BudgetLimits(TenantDaily: 10m));
        var restored = ((ILlmBudget)other).RestoreDurableReservation(request, handle)!;
        Assert.Equal(BudgetSettlement.Settled, await ((ILlmBudget)other).SettleDurableAsync(restored, 0.25m, Ct));
        Assert.Equal(BudgetSettlement.AlreadySettled, await durable.SettleDurableAsync(restored, 0.25m, Ct));
        Assert.Equal((0.25m, 0.25m), await budget.SpentAsync("tenant-a", Ct));
    }

    /// <summary>A price for a minute gives a cost with 28 decimal places. Added to a larger amount it once stopped fitting in decimal.</summary>
    [Fact]
    public async Task A_cost_with_28_decimal_places_does_not_block_the_budget()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, new BudgetLimits(TenantMonthly: 100m));
        var minute = 0.017m * (4321m / 60_000m);

        await budget.SettleAsync(await budget.ReserveAsync(Request(minute), Ct), minute, Ct);
        await budget.SettleAsync(await budget.ReserveAsync(Request(8m), Ct), 8m, Ct);
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.01m), Ct), 0m, Ct);

        Assert.Equal(8.001224m, Math.Round((await budget.SpentAsync("tenant-a", Ct)).ThisMonth, 6));
    }

    private static Task<string[]> UserRowsAsync(TestSchema schema) => schema.RowsAsync($"""
        SELECT DISTINCT tenant, user_id FROM (
            SELECT tenant, user_id FROM {schema.Name}.llm_budget_spent WHERE scope = 'user'
            UNION ALL SELECT tenant, user_id FROM {schema.Name}.llm_budget_reservations WHERE scope = 'user') u
        ORDER BY 1, 2
        """);
}
