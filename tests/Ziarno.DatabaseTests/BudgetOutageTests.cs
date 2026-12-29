using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Ziarno.Budgets;
using Ziarno.Usage.PostgreSql;

namespace Ziarno.DatabaseTests;

/// <summary>
/// A budget whose connection breaks at a chosen moment. The answer to COMMIT that got lost matters most: only then can a second attempt charge the
/// same cost twice.
/// </summary>
public sealed class BudgetOutageTests : IAsyncLifetime
{
    private readonly TestSchema _schema = new();
    private FaultProxy _wire = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using (var owner = new PostgresLlmBudget(new() { ConnectionString = _schema.ConnectionString, Schema = _schema.Name }))
        {
            await owner.EnsureCreatedAsync(Ct);
        }

        _wire = new FaultProxy(_schema.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await _wire.DisposeAsync();
        await _schema.DisposeAsync();
    }

    private static BudgetRequest Request(string tenant = "tenant-a", decimal estimate = 0.05m, string? user = "private-user") =>
        new(new BudgetSubject(tenant, user), "chat", "model", estimate, "USD");

    private PostgresLlmBudget Budget(TestLog? log = null, TestClock? time = null, bool failOpen = false, BudgetThresholdOptions? alerts = null, string settings = "") =>
        new(new()
        {
            ConnectionString = _wire.ConnectionString + settings, Schema = _schema.Name, FailOpen = failOpen, ThresholdAlerts = alerts,
            Limits = new BudgetLimits(TenantDaily: 1m, UserDaily: 1m),
        }, time, log);

    /// <summary>The counters of today for the tenant and its users, and the open reservations, straight from the tables.</summary>
    private async Task<string> StateAsync(string tenant) => Assert.Single(await _schema.RowsAsync($"""
        SELECT coalesce((SELECT sum(spent) FROM {_schema.Name}.llm_budget_spent WHERE tenant = '{tenant}' AND scope = 'tenant' AND length(period) = 10), 0)::numeric(12, 4),
               coalesce((SELECT sum(spent) FROM {_schema.Name}.llm_budget_spent WHERE tenant = '{tenant}' AND scope = 'user' AND length(period) = 10), 0)::numeric(12, 4),
               (SELECT count(*) FROM {_schema.Name}.llm_budget_reservations WHERE tenant = '{tenant}')
        """));

    private static string State(decimal tenant, decimal user, int reservations) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{tenant:0.0000}:{user:0.0000}:{reservations}");

    private async Task ExpectAsync(string expected, string tenant = "tenant-a")
    {
        for (var i = 0; i < 100 && await StateAsync(tenant) != expected; i++)
        {
            await Task.Delay(50, Ct);
        }

        await Task.Delay(300, Ct);   // a late second transaction would show up here
        Assert.Equal(expected, await StateAsync(tenant));
    }

    [Theory]
    [InlineData(Fault.LoseReply)]
    [InlineData(Fault.CutBeforeCommit)]
    [InlineData(Fault.CommitLater)]
    public async Task A_settlement_charges_the_cost_once(Fault fault)
    {
        await using var budget = Budget();
        var reservation = await budget.ReserveAsync(Request(), Ct);

        _wire.Next(fault);
        await budget.SettleAsync(reservation, 0.02m, new CancellationToken(canceled: true));   // a cancelled request still settles its cost
        await ExpectAsync(State(0.02m, 0.02m, 0));
        Assert.Equal((1, 0L), (_wire.Hits, budget.Unsettled));

        await budget.SettleAsync(reservation, 0.02m, Ct);
        await ExpectAsync(State(0.02m, 0.02m, 0));
    }

    /// <summary>The estimate takes 0.9 of the limit of 1.0, so counting it twice would refuse the call.</summary>
    [Theory]
    [InlineData(Fault.LoseReply)]
    [InlineData(Fault.CutBeforeCommit)]
    [InlineData(Fault.CommitLater)]
    public async Task A_reservation_gets_through_and_counts_once(Fault fault)
    {
        await using var budget = Budget();
        _wire.Next(fault);
        var reservation = await budget.ReserveAsync(Request(estimate: 0.9m), Ct);
        await ExpectAsync(State(0m, 0m, 4));   // the tenant and the user, a day and a month each
        Assert.Equal(1, _wire.Hits);

        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(estimate: 0.2m), Ct).AsTask());
        await budget.SettleAsync(reservation, 0.02m, Ct);
        await ExpectAsync(State(0.02m, 0.02m, 0));
    }

    [Fact]
    public async Task A_refusal_on_the_second_attempt_releases_the_reservation_of_the_first()
    {
        await using var budget = Budget();
        _wire.Next(Fault.LoseReply, then: () =>
            _schema.ExecuteAsync($"UPDATE {_schema.Name}.llm_budget_spent SET spent = 0.5").GetAwaiter().GetResult());   // someone else took the limit

        var refused = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(estimate: 0.9m), Ct).AsTask());

        Assert.Equal((LlmErrorKind.BudgetExceeded, 1), (refused.Kind, _wire.Hits));
        await ExpectAsync(State(0.5m, 0.5m, 0));
    }

    [Fact]
    public async Task A_locked_counter_of_one_tenant_does_not_hold_up_the_others()
    {
        await using var budget = Budget(settings: ";Command Timeout=1");
        var first = await budget.ReserveAsync(Request("tenant-locked"), Ct);
        var second = await budget.ReserveAsync(Request(), Ct);
        await using (var connection = await _schema.OpenAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using var hold = new NpgsqlCommand($"SELECT 1 FROM {_schema.Name}.llm_budget_spent WHERE tenant = 'tenant-locked' FOR UPDATE", connection, transaction);
            await hold.ExecuteNonQueryAsync(Ct);

            await budget.SettleAsync(first, 0.02m, Ct);
            await budget.SettleAsync(second, 0.03m, Ct);
            await ExpectAsync(State(0.03m, 0.03m, 0));
            Assert.Equal(State(0m, 0m, 4), await StateAsync("tenant-locked"));
        }

        await ExpectAsync(State(0.02m, 0.02m, 0), "tenant-locked");
    }

    [Fact]
    public async Task A_callback_that_never_returns_stops_neither_the_queue_nor_closing()
    {
        var asked = 0;
        var budget = Budget(alerts: new BudgetThresholdOptions
        {
            OnThresholdCrossed = (_, _) => { Interlocked.Increment(ref asked); return new ValueTask(new TaskCompletionSource().Task); },
        });
        var loud = await budget.ReserveAsync(Request("tenant-loud", 0.9m), Ct);
        var quiet = await budget.ReserveAsync(Request(), Ct);
        _wire.Down = true;
        await budget.SettleAsync(loud, 0.85m, Ct);
        await budget.SettleAsync(quiet, 0.02m, Ct);
        _wire.Down = false;
        await ExpectAsync(State(0.85m, 0.85m, 0), "tenant-loud");
        await ExpectAsync(State(0.02m, 0.02m, 0));
        Assert.Equal(1, asked);

        var watch = Stopwatch.StartNew();
        await budget.DisposeAsync();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"Closing took {watch.Elapsed.TotalSeconds:0.0} s.");
    }

    [Fact]
    public async Task Repeating_a_settlement_through_a_composite_budget_does_not_charge_twice()
    {
        await using var budget = Budget();
        var composite = new CompositeLlmBudget([new BudgetTier("tenant", budget)]);
        var reservation = await composite.ReserveAsync(Request(), Ct);

        _wire.Next(Fault.LoseReply, times: 2);
        _ = await Record.ExceptionAsync(() => composite.SettleAsync(reservation, 0.02m, Ct).AsTask());
        await composite.SettleAsync(reservation, 0.02m, Ct);

        await ExpectAsync(State(0.02m, 0.02m, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_longer_outage_holds_up_no_answer_and_loses_no_cost(bool failOpen)
    {
        await using var budget = Budget(failOpen: failOpen);
        var reservations = new List<BudgetReservation>();
        for (var i = 0; i < 5; i++)
        {
            reservations.Add(await budget.ReserveAsync(Request(), Ct));
        }

        _wire.Down = true;
        var watch = Stopwatch.StartNew();
        await Task.WhenAll(reservations.Select(reservation => budget.SettleAsync(reservation, 0.01m, Ct).AsTask()));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Five settlements without a database took {watch.Elapsed.TotalMilliseconds:0} ms.");
        await Task.Delay(1500, Ct);
        _wire.Down = false;

        await ExpectAsync(State(0.05m, 0.05m, 0));
    }

    [Fact]
    public async Task Closing_the_application_writes_postponed_settlements()
    {
        var budget = Budget();
        var reservation = await budget.ReserveAsync(Request(), Ct);
        _wire.Down = true;
        await budget.SettleAsync(reservation, 0.02m, Ct);
        _wire.Down = false;
        await budget.DisposeAsync();

        Assert.Equal(State(0.02m, 0.02m, 0), await StateAsync("tenant-a"));
        Assert.Equal(0, budget.Unsettled);
    }

    /// <summary>
    /// Once a reservation has expired, its absence proves nothing: another call may have cleaned it up. The amount is not guessed; it goes to the log
    /// with the tenant and without the user.
    /// </summary>
    [Fact]
    public async Task An_uncertain_settlement_after_expiry_goes_to_the_log()
    {
        var log = new TestLog();
        var time = new TestClock();
        await using var budget = Budget(log, time);
        var reservation = await budget.ReserveAsync(Request(), Ct);
        _wire.Next(Fault.LoseReply, then: () => time.Shift = TimeSpan.FromHours(1));

        await budget.SettleAsync(reservation, 0.0213m, Ct);

        await ExpectAsync(State(0.0213m, 0.0213m, 0));
        Assert.Equal(1, budget.Unsettled);
        var line = Assert.Single(log.At(LogLevel.Error));
        Assert.Contains("tenant-a", line, StringComparison.Ordinal);
        Assert.Contains("0.0213", line.Replace(',', '.'), StringComparison.Ordinal);
        Assert.DoesNotContain("private-user", string.Join('\n', log.Lines), StringComparison.Ordinal);
    }

    /// <summary>A row that is still there after expiry proves that the first transaction was rolled back.</summary>
    [Fact]
    public async Task A_settlement_that_was_rolled_back_is_charged_after_expiry()
    {
        var time = new TestClock();
        await using var budget = Budget(time: time);
        var reservation = await budget.ReserveAsync(Request(), Ct);
        _wire.Next(Fault.CutBeforeCommit, then: () => time.Shift = TimeSpan.FromMinutes(20));

        await budget.SettleAsync(reservation, 0.02m, Ct);

        await ExpectAsync(State(0.02m, 0.02m, 0));
    }

    [Fact]
    public async Task A_postponed_settlement_does_not_bring_back_a_removed_user()
    {
        await using var budget = Budget();
        await using var other = new PostgresLlmBudget(new() { ConnectionString = _schema.ConnectionString, Schema = _schema.Name });
        var cut = await budget.ReserveAsync(Request(), Ct);
        var lost = await budget.ReserveAsync(Request(), Ct);
        _wire.Next(Fault.CutBeforeCommit, then: () => _wire.Down = true);
        await budget.SettleAsync(cut, 0.02m, Ct);
        await budget.SettleAsync(lost, 0.01m, Ct);
        await other.AnonymizeUserAsync("tenant-a", "private-user", Ct);
        _wire.Down = false;

        await ExpectAsync(State(0.03m, 0m, 0));
        Assert.Equal(0, await _schema.ScalarAsync<long>($"SELECT count(*) FROM {_schema.Name}.llm_budget_spent WHERE user_id <> ''"));
    }

    [Theory]
    [InlineData(Fault.LoseReply)]
    [InlineData(Fault.CutBeforeCommit)]
    public async Task A_threshold_is_reported_once(Fault fault)
    {
        var crossed = new ConcurrentQueue<BudgetThresholdCrossing>();
        await using var budget = Budget(alerts: new BudgetThresholdOptions { OnThresholdCrossed = (crossing, _) => { crossed.Enqueue(crossing); return default; } });
        var reservation = await budget.ReserveAsync(Request(estimate: 0.9m, user: null), Ct);
        _wire.Next(fault);
        await budget.SettleAsync(reservation, 0.85m, Ct);
        await ExpectAsync(State(0.85m, 0m, 0));
        await budget.SettleAsync(await budget.ReserveAsync(Request(estimate: 0.01m, user: null), Ct), 0.01m, Ct);

        Assert.Single(crossed);
    }

    /// <summary>"Settled elsewhere" would make the caller skip the usage record, so our own settlement with a lost answer must not say that.</summary>
    [Theory]
    [InlineData(Fault.LoseReply)]
    [InlineData(Fault.CutBeforeCommit)]
    [InlineData(Fault.CommitLater)]
    public async Task A_durable_reservation_settles_once_and_says_that_it_was_here(Fault fault)
    {
        await using var owner = Budget();
        ILlmBudget budget = owner;
        var reservation = await budget.ReserveAsync(Request(), Ct);
        var handle = budget.ExportDurableState(reservation)!;

        _wire.Next(fault);
        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(reservation, 0.02m, Ct));
        Assert.Equal(BudgetSettlement.AlreadySettled, await budget.SettleDurableAsync(reservation, 0.02m, Ct));
        Assert.Equal(BudgetSettlement.AlreadySettled, await budget.SettleDurableAsync(budget.RestoreDurableReservation(Request(), handle)!, 0.02m, Ct));

        await ExpectAsync(State(0.02m, 0.02m, 0));
    }

    /// <summary>A handle can be collected again, so the database error goes to the caller instead of the queue.</summary>
    [Fact]
    public async Task A_durable_reservation_without_a_database_returns_the_error_and_can_be_repeated()
    {
        await using var owner = Budget();
        ILlmBudget budget = owner;
        var reservation = await budget.ReserveAsync(Request(), Ct);
        _ = budget.ExportDurableState(reservation);
        _wire.Down = true;
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => budget.SettleDurableAsync(reservation, 0.02m, Ct).AsTask());
        _wire.Down = false;

        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(reservation, 0.02m, Ct));
        await ExpectAsync(State(0.02m, 0.02m, 0));
    }

    /// <summary>Ninety settlements of one tenant at once, and every third connection breaks at a different moment.</summary>
    [Fact]
    public async Task Settlements_at_once_with_broken_connections_add_up_exactly()
    {
        await using var budget = Budget();
        var reservations = new List<BudgetReservation>();
        for (var i = 0; i < 90; i++)
        {
            reservations.Add(await budget.ReserveAsync(Request(estimate: 0.001m, user: "user-" + (i % 7)), Ct));
        }

        var number = 0;
        _wire.Each(() => (Interlocked.Increment(ref number) % 9) switch
        {
            0 => Fault.LoseReply,
            3 => Fault.CutBeforeCommit,
            6 => Fault.CommitLater,
            _ => Fault.None,
        });
        await Task.WhenAll(reservations.Select((reservation, i) => budget.SettleAsync(reservation, 0.001m * (i + 1), Ct).AsTask()));

        await ExpectAsync(State(4.095m, 4.095m, 0));
        Assert.True(_wire.Hits > 20, $"Only {_wire.Hits} broken connections.");
    }
}
