using Microsoft.Extensions.AI;
using Ziarno.Budgets;
using Ziarno.Tokens;
using Ziarno.Pipeline;

namespace Ziarno.Tests;

/// <summary>In-memory budget, input estimate and model circuit breaker, without models.</summary>
public sealed class BudgetTests
{
    [Theory]
    [InlineData(30)]
    [InlineData(8)]
    public async Task A_clock_adjustment_after_midnight_does_not_lose_an_open_charge(int day)
    {
        var before = new DateTimeOffset(2026, 11, day, 23, 59, 59, TimeSpan.Zero);
        var clock = new Clock(before);
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 5m), clock);
        var open = await budget.ReserveAsync(Request(0m) with { CostUnknown = true, TimeToLive = TimeSpan.FromSeconds(1) }, Ct);
        clock.Now = before.AddSeconds(3);
        await budget.SettleAsync(await budget.ReserveAsync(Request(1m), Ct), 1m, Ct);
        clock.Now = before;

        await budget.SettleAsync(open, 2m, Ct);
        clock.Now = before.AddSeconds(5);

        Assert.Equal((3m, 3m), budget.Spent("firma-a"));
        Assert.Equal((3m, 3m), budget.Spent("firma-a", "user:1"));
    }

    [Theory]
    [InlineData(30, true, true)]
    [InlineData(30, true, false)]
    [InlineData(30, false, false)]
    [InlineData(14, true, false)]
    [InlineData(14, false, false)]
    public async Task A_voice_charge_after_midnight_reaches_the_current_period_once(int day, bool otherCall, bool erase)
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, day, 23, 59, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 4m, TenantMonthly: 5m), clock);
        var request = Request(0m) with { Task = "voice", CostUnknown = true };
        var first = await memory.ReserveAsync(request, Ct);
        var second = await memory.ReserveAsync(request, Ct);
        clock.Now = clock.Now.AddMinutes(2);
        if (otherCall)
        {
            await memory.SettleAsync(await memory.ReserveAsync(Request(1m, "other"), Ct), 1m, Ct);
        }
        if (erase) memory.AnonymizeUser("firma-a", "user:1");

        await memory.SettleAsync(first, 1m, Ct);
        await memory.SettleAsync(first, 1m, Ct);
        await memory.SettleAsync(second, 2m, Ct);

        Assert.Equal((3m, 3m), memory.Spent("firma-a"));
        Assert.Equal(erase ? (0m, 0m) : (3m, 3m), memory.Spent("firma-a", "user:1"));
        await Assert.ThrowsAsync<LlmException>(() => memory.ReserveAsync(Request(2m), Ct).AsTask());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_incurred_charge_bypasses_the_amount_limit_only_in_the_counters_currency(bool unknown)
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 1m));
        await budget.SettleAsync(await budget.ReserveAsync(Request(1m), Ct), 1m, Ct);
        var request = Request(unknown ? 0m : 2m) with { AlreadyIncurred = true, CostUnknown = unknown };

        var mismatch = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(request with { Currency = "PLN" }, Ct).AsTask());

        Assert.Equal(LlmErrorKind.InvalidRequest, mismatch.Kind);
        Assert.Equal(0m, budget.Spent("firma-a", null, "PLN").ThisMonth);
        await budget.SettleAsync(await budget.ReserveAsync(request, Ct), 2m, Ct);
        Assert.Equal(3m, budget.Spent("firma-a").ThisMonth);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(31, false)]
    [InlineData(31, true)]
    public async Task Midnight_read_releases_an_export_but_keeps_an_open_voice_charge(int day, bool erase)
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, day, 23, 59, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m, TenantMonthly: 20m), clock);
        ILlmBudget budget = memory;
        var voice = await budget.ReserveAsync(Request(0m) with { CostUnknown = true, Task = "voice" }, Ct);
        var export = await budget.ReserveAsync(Request(4m) with { TimeToLive = TimeSpan.FromMinutes(1) }, Ct);
        Assert.NotNull(budget.ExportDurableState(export));

        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal((0m, 0m), memory.Spent("firma-a"));
        if (erase) memory.AnonymizeUser("firma-a", "user:1");
        await budget.SettleAsync(voice, 2m, Ct);
        await budget.SettleAsync(voice, 2m, Ct);
        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await budget.SettleDurableAsync(export, 1m, Ct));
        Assert.Equal(BudgetSettlement.AlreadySettled, await budget.SettleDurableAsync(export, 1m, Ct));

        var expected = (2m, day == 31 ? 2m : 3m);
        Assert.Equal(expected, memory.Spent("firma-a"));
        Assert.Equal(erase ? (0m, 0m) : expected, memory.Spent("firma-a", "user:1"));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(31)]
    public async Task A_balance_read_is_enough_to_keep_a_response_on_the_latest_observed_day(int day)
    {
        var before = new DateTimeOffset(2026, 5, day, 23, 59, 0, TimeSpan.Zero);
        var clock = new Clock(before);
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m), clock);
        var voice = await memory.ReserveAsync(Request(0m) with { CostUnknown = true, Task = "voice" }, Ct);

        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Equal((0m, 0m), memory.Spent("firma-a", "user:1", "USD"));
        clock.Now = before;
        await memory.SettleAsync(voice, 2m, Ct);
        clock.Now += TimeSpan.FromMinutes(3);

        Assert.Equal((2m, 2m), memory.Spent("firma-a"));
        Assert.Equal((2m, 2m), memory.Spent("firma-a", "user:1"));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("user:1", "firma-b", "user:1")]
    [InlineData("user:1", "firma-a", "user:2")]
    [InlineData("user:1", "firma-a", null)]
    [InlineData(null, "firma-b", null)]
    [InlineData(null, "firma-a", "user:1")]
    public async Task Releasing_an_expired_reservation_does_not_change_its_payer(string? originalUser, string tenant, string? user)
    {
        var time = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m), time);
        ILlmBudget budget = memory;
        var request = Request(1.50m, "firma-a", originalUser) with { TimeToLive = TimeSpan.FromMinutes(15) };
        var state = budget.ExportDurableState(await budget.ReserveAsync(request, Ct))!;
        time.Now += TimeSpan.FromHours(3);
        Assert.Equal(0m, memory.Spent("firma-a").Today);

        Assert.Null(budget.RestoreDurableReservation(Request(1.50m, tenant, user), state));

        var restored = Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(request, state));
        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await budget.SettleDurableAsync(restored, 0.30m, Ct));
        Assert.Equal((0.30m, 0m), (memory.Spent("firma-a").Today, memory.Spent("firma-b").Today));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Anonymized_expired_handles_still_belong_to_the_original_tenant(bool eraseFirst)
    {
        var time = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m), time);
        ILlmBudget budget = memory;
        var request = Request(1.50m) with { TimeToLive = TimeSpan.FromMinutes(15) };
        var state = budget.ExportDurableState(await budget.ReserveAsync(request, Ct))!;
        if (eraseFirst) memory.AnonymizeUser("firma-a", "user:1");
        time.Now += TimeSpan.FromHours(3);
        Assert.Equal(0m, memory.Spent("firma-a").Today);
        if (!eraseFirst) memory.AnonymizeUser("firma-a", "user:1");

        Assert.Null(budget.RestoreDurableReservation(Request(1.50m, "firma-b"), state));
        var restored = Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(request, state));
        await budget.SettleDurableAsync(restored, 0.30m, Ct);
        Assert.Equal(0.30m, memory.Spent("firma-a").Today);
        Assert.Equal(0m, memory.Spent("firma-a", "user:1").Today);
    }

    private sealed class Clock(DateTimeOffset now, TimeZoneInfo? zone = null) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => zone ?? TimeZoneInfo.Utc;
    }

    private static BudgetRequest Request(decimal cost, string tenant = "firma-a", string? user = "user:1") =>
        new(new BudgetSubject(tenant, user), "default", "flash", cost, "USD");

    [Theory]
    [InlineData("ordinary")]
    [InlineData("expired")]
    [InlineData("restored")]
    [InlineData("pending")]
    public async Task Reopening_a_day_does_not_clear_a_new_unknown_cost_when_an_old_one_ends(string finish)
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 4, 23, 55, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m), clock);
        ILlmBudget budget = memory;
        var ttl = TimeSpan.FromMinutes(finish == "pending" ? 10 : 1);
        var request = Request(0m) with { CostUnknown = true, TimeToLive = ttl };
        var first = await budget.ReserveAsync(request, Ct);

        clock.Now += TimeSpan.FromMinutes(6);
        _ = memory.Spent("firma-a");
        clock.Now -= TimeSpan.FromMinutes(3);
        var current = await budget.ReserveAsync(request with { Currency = "PLN" }, Ct);

        if (finish == "ordinary")
        {
            await budget.SettleAsync(first, 0m, Ct);
        }
        else
        {
            var handle = Assert.IsType<string>(budget.ExportDurableState(first));
            if (finish == "expired")
            {
                _ = memory.Spent("firma-a");
            }
            else
            {
                var receipt = Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(request, handle));
                var expected = finish == "pending" ? BudgetSettlement.Settled : BudgetSettlement.SettledWithoutReservation;
                Assert.Equal(expected, await budget.SettleDurableAsync(receipt, 0m, Ct));
            }
        }

        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(1m), Ct).AsTask());
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        await budget.SettleAsync(current, 0m, Ct);
        var next = await budget.ReserveAsync(Request(1m), Ct);
        await budget.SettleAsync(next, 1m, Ct);
        Assert.Equal(1m, memory.Spent("firma-a").Today);
    }

    [Fact]
    public async Task Restoring_a_pending_call_uses_the_original_unknown_cost_flag()
    {
        ILlmBudget budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        var request = Request(0m) with { CostUnknown = true };
        var pending = await budget.ReserveAsync(request, Ct);
        var handle = Assert.IsType<string>(budget.ExportDurableState(pending));
        var receipt = Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(Request(4m), handle));
        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(receipt, 0m, Ct));
        var next = await budget.ReserveAsync(Request(1m) with { Currency = "PLN" }, Ct);
        await budget.SettleAsync(next, 1m, Ct);
    }

    [Fact]
    public async Task Restoring_a_known_cost_does_not_clear_the_currency_of_a_pending_unknown_cost()
    {
        ILlmBudget budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        var request = Request(0m);
        var original = await budget.ReserveAsync(request, Ct);
        var handle = Assert.IsType<string>(budget.ExportDurableState(original));
        var unknown = request with { CostUnknown = true };
        var other = await budget.ReserveAsync(unknown, Ct);
        var receipt = Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(unknown, handle));

        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(receipt, 0m, Ct));
        var payment = Request(1m) with { Currency = "PLN" };
        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(payment, Ct).AsTask());
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        await budget.SettleAsync(other, 0m, Ct);
        var next = await budget.ReserveAsync(payment, Ct);
        await budget.SettleAsync(next, 1m, Ct);
    }

    [Fact]
    public async Task Reservation_within_the_limit_passes_and_over_the_limit_ends_with_a_budget_error()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.10m));

        var first = await budget.ReserveAsync(Request(0.06m), Ct);
        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.05m), Ct).AsTask());

        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.Contains("tenant daily", error.Message, StringComparison.Ordinal);
        await budget.SettleAsync(first, 0.01m, Ct);
        Assert.Equal(0.01m, budget.Spent("firma-a").Today);
        await budget.ReserveAsync(Request(0.05m), Ct);
    }

    [Fact]
    public async Task Anonymizing_a_user_removes_their_counters_and_keeps_the_tenant_spend()
    {
        // GDPR: after an account is deleted the user limit starts from zero (the counters are gone), while the tenant keeps counting.
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m, UserDaily: 0.05m));
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.04m, user: "user:ola"), Ct), 0.04m, Ct);
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.02m, user: "user:jan"), Ct), 0.02m, Ct);
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.03m, tenant: "firma-b", user: "user:ola"), Ct), 0.03m, Ct);
        var inFlight = await budget.ReserveAsync(Request(0.01m, user: "user:ola"), Ct);   // call in progress at the moment the account is deleted

        Assert.Equal(2, budget.AnonymizeUser("firma-a", "user:ola"));   // day and month
        await budget.SettleAsync(inFlight, 0.005m, Ct);                   // settlement after anonymization goes only to the tenant

        Assert.Equal(0.065m, budget.Spent("firma-a").Today);              // 0.04 + 0.02 + 0.005: the tenant spend is unchanged
        Assert.Equal(0, budget.AnonymizeUser("firma-a", "user:ola"));     // idempotent: the settlement did not recreate the counter
        await budget.ReserveAsync(Request(0.049m, user: "user:ola"), Ct); // the user counter starts from zero (previously 0.045 of 0.05)
        var jan = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.04m, user: "user:jan"), Ct).AsTask());
        Assert.Contains("user daily", jan.Message, StringComparison.Ordinal);  // another user is untouched
        var other = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.03m, tenant: "firma-b", user: "user:ola"), Ct).AsTask());
        Assert.Contains("user daily", other.Message, StringComparison.Ordinal); // the same identifier in another tenant is untouched
        Assert.Equal(4, budget.AnonymizeUser(null, "user:ola"));          // null means all tenants: firma-b and the new counters of firma-a
    }

    [Fact]
    public async Task Zero_limit_blocks_and_a_negative_estimate_does_not_lower_the_spend()
    {
        var blocked = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0m));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.10m));

        await Assert.ThrowsAsync<LlmException>(() => blocked.ReserveAsync(Request(0m), Ct).AsTask()); // limit 0: no AI for the tenant
        await budget.ReserveAsync(Request(-5m), Ct);                                                  // a negative estimate counts as 0
        await budget.ReserveAsync(Request(0.10m), Ct);
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0m), Ct).AsTask());  // exhausted: a zero estimate is rejected too

        Assert.Equal(0.10m, budget.Spent("firma-a").Today);
    }

    [Fact]
    public async Task User_limit_and_per_tenant_limits()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(UserDaily: 0.02m))
        {
            TenantLimits = tenant => tenant == "firma-vip" ? new BudgetLimits(UserDaily: 1m) : null,
        };

        await budget.ReserveAsync(Request(0.015m), Ct);
        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.01m), Ct).AsTask());
        await budget.ReserveAsync(Request(0.01m, user: "user:2"), Ct);
        await budget.ReserveAsync(Request(0.5m, tenant: "firma-vip"), Ct);

        Assert.Contains("user", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_day_resets_the_daily_limit_but_not_the_monthly_one()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 4, 23, 0, 0, TimeSpan.Zero));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.10m, TenantMonthly: 0.15m), clock);
        await budget.ReserveAsync(Request(0.09m), Ct);

        clock.Now = clock.Now.AddHours(2);
        await budget.ReserveAsync(Request(0.05m), Ct);
        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.05m), Ct).AsTask());

        Assert.Contains("monthly", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_reservation_across_a_period_boundary_does_not_erase_newer_counters(bool monthBoundary)
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, monthBoundary ? 30 : 8, 23, 59, 0, TimeSpan.Zero));
        var limits = monthBoundary ? new BudgetLimits(TenantMonthly: 1m) : new BudgetLimits(TenantDaily: 1m);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var callbackCalls = 0;
        var budget = new InMemoryLlmBudget(limits, clock)
        {
            TenantLimits = tenant =>
            {
                if (tenant == "firma-a" && Interlocked.Increment(ref callbackCalls) == 1)
                {
                    entered.TrySetResult();
                    release.Wait(Ct);
                }
                return null;
            },
        };
        var timeout = TimeSpan.FromSeconds(10);
        // A is held in a callback from before midnight. B must be able to reserve funds, so the callback must not hold _lock.
        var delayed = Task.Run(async () => await budget.ReserveAsync(Request(0.6m), Ct), Ct);
        Task<BudgetReservation>? current = null;
        try
        {
            await entered.Task.WaitAsync(timeout, Ct);
            clock.Now = clock.Now.AddMinutes(2);
            current = Task.Run(async () => await budget.ReserveAsync(Request(0.6m), Ct), Ct);
            var b = await current.WaitAsync(timeout, Ct);
            var other = await budget.ReserveAsync(Request(0.7m, tenant: "firma-b"), Ct);
            Assert.Equal((0.6m, 0.6m), budget.Spent("firma-a"));
            Assert.Equal((0.7m, 0.7m), budget.Spent("firma-b"));

            release.Set();
            var delayedError = await Record.ExceptionAsync(async () => await delayed.WaitAsync(timeout, Ct));
            var afterDelayed = budget.Spent("firma-a");
            var otherAfterDelayed = budget.Spent("firma-b");
            var nextError = await Record.ExceptionAsync(async () => await budget.ReserveAsync(Request(0.6m), Ct));

            // Merely waiting for the callback must not move the period back or remove an already committed reservation of B or another tenant.
            Assert.Equal((0.6m, 0.6m), afterDelayed);
            Assert.Equal((0.7m, 0.7m), otherAfterDelayed);
            Assert.Equal(LlmErrorKind.BudgetExceeded, Assert.IsType<LlmException>(delayedError).Kind);
            Assert.Equal(LlmErrorKind.BudgetExceeded, Assert.IsType<LlmException>(nextError).Kind);
            Assert.Equal((0.6m, 0.6m), budget.Spent("firma-a"));

            await budget.SettleAsync(b, 0.2m, Ct);
            await budget.SettleAsync(other, 0.4m, Ct);
            Assert.Equal((0.2m, 0.2m), budget.Spent("firma-a"));
            Assert.Equal((0.4m, 0.4m), budget.Spent("firma-b"));
            var remaining = await budget.ReserveAsync(Request(0.8m), Ct);
            Assert.Equal((1m, 1m), budget.Spent("firma-a"));
            await budget.SettleAsync(remaining, 0.1m, Ct);
            Assert.Equal((0.3m, 0.3m), budget.Spent("firma-a"));
            Assert.Equal((0.4m, 0.4m), budget.Spent("firma-b"));
        }
        finally
        {
            release.Set();
            // Observe both of our own operations even after a failed assertion; do not leave a callback on the thread pool.
            await Record.ExceptionAsync(async () => await delayed.WaitAsync(timeout, CancellationToken.None));
            if (current is not null)
                await Record.ExceptionAsync(async () => await current.WaitAsync(timeout, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Tenant_and_user_are_separate_in_the_counter_key()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(UserDaily: 0.02m));

        await budget.ReserveAsync(new BudgetRequest(new BudgetSubject("firma", "oddzial/jan"), "t", "m", 0.015m, "USD"), Ct);
        await budget.ReserveAsync(new BudgetRequest(new BudgetSubject("firma/oddzial", "jan"), "t", "m", 0.015m, "USD"), Ct);
    }

    [Fact]
    public void Image_has_a_fixed_cost_in_the_estimate_instead_of_its_byte_count()
    {
        ChatMessage[] messages = [new(ChatRole.User, [new DataContent(new byte[12_000_000], "image/png")])];

        // Image 1600 + the request and message overhead of the GPT profile.
        Assert.Equal(1600 + 2 + 4, new TokenEstimator(TokenProfile.OpenAI, tokenizer: null).EstimateForBudget(messages, null));
    }

    [Fact]
    public void Input_estimate_counts_texts_instructions_and_tools()
    {
        var tool = AIFunctionFactory.Create((string miasto) => "słonecznie", "pogoda", "Pogoda w mieście.");
        ChatMessage[] messages = [new(ChatRole.User, new string('a', 300))];

        var estimator = new TokenEstimator(TokenProfile.OpenAI, tokenizer: null);
        var plain = estimator.EstimateForBudget(messages, null);
        var full = estimator.EstimateForBudget(messages, new ChatOptions { Instructions = new string('b', 300), Tools = [tool] });

        Assert.Equal(2 + 4 + estimator.EstimateText(new string('a', 300)), plain);
        Assert.True(full > plain + estimator.EstimateText(new string('b', 300)) + TokenProfile.OpenAI.ToolsOverhead, full.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Exceeded_budget_does_not_disable_the_model_for_others()
    {
        var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 1, BreakSeconds = 60 }, TimeProvider.System);

        health.Failure("flash", new LlmException(LlmErrorKind.BudgetExceeded, "budget"));
        Assert.False(health.IsOpen("flash"));
        health.Failure("flash", new LlmException(LlmErrorKind.QuotaExhausted, "provider limit"));
        Assert.True(health.IsOpen("flash"));
    }

    [Fact]
    public void Text_attachment_has_the_same_estimate_as_the_same_text_in_a_message()
    {
        var text = string.Concat(Enumerable.Repeat("Najemca płaci czynsz do dziesiątego dnia miesiąca. ", 2000));
        var estimator = new TokenEstimator(TokenProfile.Claude, tokenizer: null, calibrate: false);

        var asText = estimator.EstimateRequest([new ChatMessage(ChatRole.User, text)], null);
        var asFile = estimator.EstimateRequest(
            [new ChatMessage(ChatRole.User, [new DataContent(System.Text.Encoding.UTF8.GetBytes(text), "text/plain")])], null);

        Assert.Equal(asText, asFile);   // text files are not estimated by size like binary files
    }

    /// <summary>The settlement of a call that started before the anonymization does not reduce the counters of a user who came back.</summary>
    [Fact]
    public async Task Settlement_after_anonymization_does_not_touch_the_new_counters_of_the_same_user()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m, UserDaily: 1m));
        var inFlight = await budget.ReserveAsync(Request(0.50m), Ct);
        budget.AnonymizeUser("firma-a", "user:1");
        await budget.SettleAsync(await budget.ReserveAsync(Request(0.40m), Ct), 0.40m, Ct);   // the same identifier starts again

        await budget.SettleAsync(inFlight, 0m, Ct);

        Assert.Equal(0.40m, budget.Spent("firma-a", "user:1").Today);
        Assert.Equal(0.40m, budget.Spent("firma-a").Today);
    }

    [Fact]
    public async Task Counter_with_a_limit_does_not_add_up_two_currencies()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        await budget.SettleAsync(await budget.ReserveAsync(Request(2m), Ct), 1m, Ct);

        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(2m) with { Currency = "PLN" }, Ct).AsTask());

        Assert.Equal((LlmErrorKind.InvalidRequest, "flash"), (error.Kind, error.ModelAlias));
        Assert.Contains("USD", error.Message, StringComparison.Ordinal);
        Assert.Contains("PLN", error.Message, StringComparison.Ordinal);
        Assert.Equal(1m, budget.Spent("firma-a").Today);
        await budget.ReserveAsync(Request(2m) with { Currency = "usd" }, Ct);
        await budget.ReserveAsync(Request(0m) with { Currency = "PLN" }, Ct);                       // a call without a cost has nothing to add
        var unknown = await Assert.ThrowsAsync<LlmException>(() =>
            budget.ReserveAsync(Request(0m) with { Currency = "PLN", CostUnknown = true }, Ct).AsTask());   // zero that is not free
        Assert.Equal(LlmErrorKind.InvalidRequest, unknown.Kind);
        await budget.ReserveAsync(Request(2m, tenant: "firma-b") with { Currency = "PLN" }, Ct);    // another tenant, its own currency

        var unlimited = new InMemoryLlmBudget(new BudgetLimits());
        await unlimited.ReserveAsync(Request(2m), Ct);
        await unlimited.ReserveAsync(Request(2m) with { Currency = "PLN" }, Ct);                     // without a limit nothing is compared
        Assert.Equal((2m, 2m), unlimited.Spent("firma-a"));                                          // and nothing is added up either
    }

    /// <summary>9 USD of a limit of 10 and a call for 2 PLN: the reason is the currency, not "spent 9 PLN of 10".</summary>
    [Fact]
    public async Task Another_currency_is_named_as_the_reason_before_the_limit_is_compared()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m, TenantMonthly: 10m), clock) { TenantLimits = t => t == "firma-b" ? new(TenantDaily: 10m) : null };
        await budget.SettleAsync(await budget.ReserveAsync(Request(1m), Ct), 9m, Ct);
        await budget.SettleAsync(await budget.ReserveAsync(Request(1m, tenant: "firma-b"), Ct), 10m, Ct);
        // An exhausted counter refuses also a call without a cost, and names its own currency.
        var exhausted = await Assert.ThrowsAsync<LlmException>(() =>
            budget.ReserveAsync(Request(0m, tenant: "firma-b") with { Currency = "PLN" }, Ct).AsTask());
        Assert.Equal((LlmErrorKind.BudgetExceeded, "USD", 10m), (exhausted.Kind, exhausted.Budget!.Currency, exhausted.Budget.Spent));

        clock.Now = clock.Now.AddDays(1);   // the daily counter is empty, the monthly one holds USD

        var other = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(2m) with { Currency = "PLN" }, Ct).AsTask());

        Assert.Equal(LlmErrorKind.InvalidRequest, other.Kind);
        Assert.Contains("tenant monthly", other.Message, StringComparison.Ordinal);
    }

    /// <summary>A cost that is already incurred cannot be refused: it is kept, but not in a sum with the currency of the counter.</summary>
    [Fact]
    public async Task Cost_incurred_in_another_currency_is_not_added_to_the_counter()
    {
        var crossings = new List<BudgetThresholdCrossing>();
        InMemoryLlmBudget Budget() => new(new BudgetLimits(TenantDaily: 10m, UserDaily: 10m))
        {
            ThresholdAlerts = new() { OnThresholdCrossed = (c, _) => { crossings.Add(c); return ValueTask.CompletedTask; } },
        };
        var budget = Budget();
        ILlmBudget durable = budget;
        var foreign = Request(0m) with { Currency = "PLN" };
        var early = await budget.ReserveAsync(foreign, Ct);                 // reserved before the counter has a currency
        var usd = await budget.ReserveAsync(Request(5m), Ct);
        var late = await budget.ReserveAsync(foreign, Ct);

        await budget.SettleAsync(early, 2m, Ct);
        await budget.SettleAsync(usd, 7m, Ct);
        await budget.SettleAsync(late, 2m, Ct);

        // A reservation from before a restart, settled in the counters that hold USD by now.
        ILlmBudget before = Budget();
        var request = Request(1m) with { Currency = "PLN" };
        var state = before.ExportDurableState(await before.ReserveAsync(request, Ct))!;
        Assert.Equal(BudgetSettlement.SettledWithoutReservation,
            await durable.SettleDurableAsync(durable.RestoreDurableReservation(request, state)!, 3m, Ct));

        Assert.Equal((7m, 7m), budget.Spent("firma-a"));
        Assert.Equal((7m, 7m), budget.Spent("firma-a", "user:1"));
        Assert.Equal((7m, 7m), budget.Spent("firma-a", null, "PLN"));       // 2 + 2 + 3, nothing is lost
        Assert.Equal((7m, 7m), budget.Spent("firma-a", "user:1", "pln"));
        Assert.Empty(crossings);                                            // 7 of 10, not 14
        await budget.ReserveAsync(Request(3m), Ct);                         // the USD limit is still available in full
    }

    /// <summary>A counter whose reservation came back unused is free for another currency, together with what was already paid in it.</summary>
    [Fact]
    public async Task Counter_back_at_zero_takes_the_currency_of_the_next_amount()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        var usd = await budget.ReserveAsync(Request(2m), Ct);
        await budget.SettleAsync(await budget.ReserveAsync(Request(0m) with { Currency = "PLN" }, Ct), 3m, Ct);
        await budget.SettleAsync(usd, 0m, Ct);

        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(8m) with { Currency = "PLN" }, Ct).AsTask());
        Assert.Equal((LlmErrorKind.BudgetExceeded, 3m), (error.Kind, error.Budget!.Spent));
        await budget.ReserveAsync(Request(7m) with { Currency = "PLN" }, Ct);
        Assert.Equal(10m, budget.Spent("firma-a").Today);
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("user")]
    [InlineData("tenant currency")]
    [InlineData("user currency")]
    public async Task Spent_releases_a_durable_hold_at_expiry_without_another_request(string view)
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m, UserDaily: 10m), clock);
        ILlmBudget budget = memory;
        var hold = await budget.ReserveAsync(Request(6m, "shop", "alex") with { TimeToLive = TimeSpan.FromMinutes(5) }, Ct);
        Assert.NotNull(budget.ExportDurableState(hold));
        var running = await budget.ReserveAsync(Request(3m, "shop", "alex") with { TimeToLive = TimeSpan.FromMinutes(1) }, Ct);
        await budget.SettleAsync(await budget.ReserveAsync(Request(1m, "shop", "alex"), Ct), 1m, Ct);

        (decimal Today, decimal Month) Read() => view switch
        {
            "tenant" => memory.Spent("shop"),
            "user" => memory.Spent("shop", "alex"),
            "tenant currency" => memory.Spent("shop", null, "USD"),
            "user currency" => memory.Spent("shop", "alex", "USD"),
            _ => throw new ArgumentOutOfRangeException(nameof(view)),
        };

        clock.Now = clock.Now.AddMinutes(5).AddTicks(-1);
        Assert.Equal((10m, 10m), Read());
        clock.Now = clock.Now.AddTicks(1);
        Assert.Equal((4m, 4m), Read());   // the in-progress call still holds three
        Assert.Equal((4m, 4m), Read());
        await budget.SettleAsync(running, 2m, Ct);
        Assert.Equal((3m, 3m), Read());
        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await budget.SettleDurableAsync(hold, 4m, Ct));
        Assert.Equal((7m, 7m), Read());
        Assert.Equal(BudgetSettlement.AlreadySettled, await budget.SettleDurableAsync(hold, 4m, Ct));
        Assert.Equal((7m, 7m), Read());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expiry_at_settlement_is_independent_of_reading_the_counter(bool readFirst)
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m), clock);
        ILlmBudget budget = memory;
        var request = Request(9m, "shop", user: null) with { TimeToLive = TimeSpan.FromMinutes(1) };
        var original = await budget.ReserveAsync(request, Ct);
        string state = Assert.IsType<string>(budget.ExportDurableState(original));
        clock.Now = clock.Now.AddMinutes(1);
        if (readFirst)
        {
            Assert.Equal(0m, memory.Spent("shop").Today);
        }

        var restored = Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(request, state));
        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await budget.SettleDurableAsync(restored, 2m, Ct));
        Assert.Equal(BudgetSettlement.AlreadySettled, await budget.SettleDurableAsync(original, 2m, Ct));
        Assert.Equal((2m, 2m), memory.Spent("shop"));
    }

    [Fact]
    public async Task Export_after_the_deadline_releases_a_hold_on_the_next_read()
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 4, 23, 58, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m), clock);
        ILlmBudget budget = memory;
        var running = await budget.ReserveAsync(Request(6m, "shop") with { TimeToLive = TimeSpan.FromMinutes(1) }, Ct);
        clock.Now = clock.Now.AddMinutes(3);
        Assert.Equal((0m, 6m), memory.Spent("shop"));
        Assert.NotNull(budget.ExportDurableState(running));
        Assert.Equal((0m, 0m), memory.Spent("shop"));
        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await budget.SettleDurableAsync(running, 3m, Ct));
        Assert.Equal((0m, 3m), memory.Spent("shop"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(9)]
    public async Task A_restored_receipt_replaces_the_original_estimate_while_it_is_held(int estimateAtCollection)
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m, UserDaily: 10m), clock);
        ILlmBudget budget = memory;
        var request = Request(6m, "shop", "alex");
        await budget.SettleAsync(await budget.ReserveAsync(request with { EstimatedCost = 2m }, Ct), 2m, Ct);
        var original = await budget.ReserveAsync(request, Ct);
        var durable = Assert.IsType<string>(budget.ExportDurableState(original));
        var restored = Assert.IsType<BudgetReservation>(
            budget.RestoreDurableReservation(request with { EstimatedCost = estimateAtCollection }, durable));
        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(restored, 3m, Ct));
        Assert.Equal((5m, 5m), memory.Spent("shop"));
        Assert.Equal((5m, 5m), memory.Spent("shop", "alex"));
        Assert.Equal(BudgetSettlement.AlreadySettled, await budget.SettleDurableAsync(original, 3m, Ct));
    }

    [Fact]
    public async Task Export_cannot_reopen_an_already_settled_ordinary_call()
    {
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        ILlmBudget budget = memory;
        var ordinary = await budget.ReserveAsync(Request(4m, "shop"), Ct);
        await budget.SettleAsync(ordinary, 3m, Ct);

        var unexpected = budget.ExportDurableState(ordinary);
        await budget.SettleAsync(ordinary, 3m, Ct);
        Assert.Equal(3m, memory.Spent("shop").Today);
        Assert.Null(unexpected);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task After_local_midnight_only_open_periods_can_cross_thresholds(bool lastDay, bool anotherReservation)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");
        var clock = new Clock(new DateTimeOffset(2026, 5, lastDay ? 31 : 4, 21, 59, 0, TimeSpan.Zero), zone);
        var events = new List<BudgetThresholdCrossing>();
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m, TenantMonthly: 10m), clock)
        {
            ThresholdAlerts = new() { OnThresholdCrossed = (crossing, _) => { events.Add(crossing); return ValueTask.CompletedTask; } },
        };
        ILlmBudget budget = memory;
        var pending = await budget.ReserveAsync(Request(9m, "shop"), Ct);
        Assert.NotNull(budget.ExportDurableState(pending));
        clock.Now = clock.Now.AddMinutes(2);
        if (anotherReservation)
        {
            await budget.SettleAsync(await budget.ReserveAsync(Request(1m, "other"), Ct), 1m, Ct);
        }

        var receipt = await budget.SettleDurableAsync(pending, 9m, Ct);
        Assert.Equal(lastDay ? BudgetSettlement.SettledWithoutReservation : BudgetSettlement.Settled, receipt);
        Assert.Equal((0m, lastDay ? 0m : 9m), memory.Spent("shop"));
        if (lastDay)
        {
            Assert.Empty(events);
        }
        else
        {
            var crossing = Assert.Single(events);
            Assert.Equal(BudgetCounter.TenantMonthly, crossing.Counter);
            Assert.Equal("2026-05", crossing.Period);
        }
    }

    [Fact]
    public async Task Restoring_a_pending_request_preserves_its_original_unlimited_daily_counter()
    {
        var limits = new BudgetLimits(TenantMonthly: 100m);
        var events = new List<BudgetThresholdCrossing>();
        var memory = new InMemoryLlmBudget(limits)
        {
            TenantLimits = _ => limits,
            ThresholdAlerts = new() { OnThresholdCrossed = (crossing, _) => { events.Add(crossing); return ValueTask.CompletedTask; } },
        };
        ILlmBudget budget = memory;
        var request = Request(9m, "shop", user: null);
        var original = await budget.ReserveAsync(request, Ct);
        var state = Assert.IsType<string>(budget.ExportDurableState(original));
        limits = new BudgetLimits(TenantDaily: 10m, TenantMonthly: 10m);
        var restored = Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(request, state));

        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(restored, 9m, Ct));
        Assert.Empty(events);
        Assert.Equal((9m, 9m), memory.Spent("shop"));
    }

    [Fact]
    public async Task Export_is_consistent_when_the_reservation_month_has_closed()
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 31, 23, 59, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 100m), clock);
        ILlmBudget budget = memory;
        var original = await budget.ReserveAsync(Request(2m, "shop"), Ct);
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Null(budget.ExportDurableState(original));
        Assert.Equal((0m, 0m), memory.Spent("shop"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_retired_day_cannot_release_an_estimate_from_a_recreated_daily_counter(bool export)
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 4, 23, 55, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 20m), clock);
        ILlmBudget budget = memory;
        var original = await budget.ReserveAsync(Request(6m, "shop") with { TimeToLive = TimeSpan.FromMinutes(1) }, Ct);

        clock.Now = clock.Now.AddMinutes(6);
        await budget.SettleAsync(await budget.ReserveAsync(Request(1m, "shop"), Ct), 1m, Ct);
        clock.Now = clock.Now.AddMinutes(-3);
        await budget.SettleAsync(await budget.ReserveAsync(Request(4m, "shop"), Ct), 4m, Ct);
        Assert.Equal((4m, 11m), memory.Spent("shop"));

        if (export)
        {
            Assert.NotNull(budget.ExportDurableState(original));
        }
        else
        {
            await budget.SettleAsync(original, 0m, Ct);
        }

        Assert.Equal((4m, 5m), memory.Spent("shop"));
        Assert.Equal((4m, 5m), memory.Spent("shop", "user:1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_charge_on_a_reopened_day_agrees_for_both_receipts(bool restore)
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 4, 23, 55, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 20m), clock);
        ILlmBudget budget = memory;
        var request = Request(6m, "shop") with { TimeToLive = TimeSpan.FromMinutes(1) };
        var original = await budget.ReserveAsync(request, Ct);
        var state = Assert.IsType<string>(budget.ExportDurableState(original));

        clock.Now = clock.Now.AddMinutes(6);
        Assert.Equal((0m, 0m), memory.Spent("shop"));
        clock.Now = clock.Now.AddMinutes(-3);
        await budget.SettleAsync(await budget.ReserveAsync(Request(4m, "shop"), Ct), 4m, Ct);
        var receipt = restore ? Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(request, state)) : original;

        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await budget.SettleDurableAsync(receipt, 3m, Ct));
        Assert.Equal((7m, 7m), memory.Spent("shop"));
        Assert.Equal((7m, 7m), memory.Spent("shop", "user:1"));
        Assert.Equal(BudgetSettlement.AlreadySettled, await budget.SettleDurableAsync(original, 3m, Ct));
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("exported")]
    [InlineData("restored")]
    public async Task A_reopened_day_gets_the_actual_charge_without_releasing_an_old_estimate(string receipt)
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 4, 23, 55, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 20m), clock);
        ILlmBudget budget = memory;
        var request = Request(6m, "shop");
        var hold = await budget.ReserveAsync(request, Ct);
        if (receipt != "ordinary")
        {
            var state = Assert.IsType<string>(budget.ExportDurableState(hold));
            if (receipt == "restored")
            {
                hold = Assert.IsType<BudgetReservation>(budget.RestoreDurableReservation(request, state));
            }
        }

        clock.Now = clock.Now.AddMinutes(6);
        Assert.Equal((0m, 6m), memory.Spent("shop"));
        clock.Now = clock.Now.AddMinutes(-3);
        await budget.SettleAsync(await budget.ReserveAsync(Request(4m, "shop"), Ct), 4m, Ct);
        await budget.SettleAsync(hold, 3m, Ct);
        Assert.Equal((7m, 7m), memory.Spent("shop"));
        Assert.Equal((7m, 7m), memory.Spent("shop", "user:1"));
    }

    /// <summary>A video handle nobody collects gives its estimate back after its time to live; collected later, it is charged in full.</summary>
    [Fact]
    public async Task Durable_reservation_past_its_time_to_live_frees_the_limit()
    {
        var time = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m, UserDaily: 10m), time);
        ILlmBudget budget = memory;
        var request = new BudgetRequest(new("a", "jan"), "t", "m", 10m, "USD") { TimeToLive = TimeSpan.FromHours(1) };
        var abandoned = await budget.ReserveAsync(request, Ct);
        Assert.NotNull(budget.ExportDurableState(abandoned));
        var small = new BudgetRequest(new("a", "jan"), "t", "m", 1m, "USD");
        await Assert.ThrowsAsync<LlmException>(async () => await budget.ReserveAsync(small, Ct));

        time.Now += TimeSpan.FromMinutes(61);
        await budget.SettleAsync(await budget.ReserveAsync(small, Ct), 1m, Ct);
        Assert.Equal((1m, 1m), (memory.Spent("a").Today, memory.Spent("a", "jan").Today));

        Assert.Equal(BudgetSettlement.SettledWithoutReservation, await budget.SettleDurableAsync(abandoned, 4m, Ct));
        Assert.Equal((5m, 5m), (memory.Spent("a").Today, memory.Spent("a", "jan").Today));
    }

    /// <summary>The time to live also counts for a state that is saved only after it has passed.</summary>
    [Fact]
    public async Task Durable_state_saved_after_the_time_to_live_still_frees_the_limit()
    {
        var time = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        ILlmBudget budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m), time);
        var small = new BudgetRequest(new("a"), "t", "m", 1m, "USD");
        var slow = await budget.ReserveAsync(small with { EstimatedCost = 10m, TimeToLive = TimeSpan.FromSeconds(1) }, Ct);
        time.Now += TimeSpan.FromSeconds(5);
        await Assert.ThrowsAsync<LlmException>(async () => await budget.ReserveAsync(small, Ct));   // still a call in progress

        Assert.NotNull(budget.ExportDurableState(slow));

        await budget.ReserveAsync(small, Ct);
    }

    /// <summary>A deleted user stays deleted when the reservation expires before it is settled: the late cost goes only to the tenant.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_settlement_does_not_charge_a_new_user_with_the_identifier_of_a_deleted_one(bool expiredFirst)
    {
        var time = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 100m, UserDaily: 50m), time);
        ILlmBudget budget = memory;
        var request = new BudgetRequest(new("a", "jan"), "t", "m", 10m, "USD") { TimeToLive = TimeSpan.FromHours(1) };
        var state = budget.ExportDurableState(await budget.ReserveAsync(request, Ct))!;
        if (!expiredFirst)
        {
            memory.AnonymizeUser("a", "jan");
        }

        time.Now += TimeSpan.FromMinutes(61);
        if (expiredFirst)
        {
            await budget.ReserveAsync(request with { Subject = new("a"), EstimatedCost = 0m, TimeToLive = null }, Ct);   // any call releases what has expired
            memory.AnonymizeUser("a", "jan");
        }

        await budget.SettleAsync(await budget.ReserveAsync(request with { EstimatedCost = 1m, TimeToLive = null }, Ct), 1m, Ct);

        await budget.SettleDurableAsync(budget.RestoreDurableReservation(request, state)!, 4m, Ct);

        Assert.Equal((5m, 1m), (memory.Spent("a").Today, memory.Spent("a", "jan").Today));
    }

    /// <summary>A reservation without durable state belongs to a call in progress: its time to live does not take it away before the settlement.</summary>
    [Fact]
    public async Task Time_to_live_does_not_release_a_reservation_of_a_call_in_progress()
    {
        var time = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m), time);
        var running = await budget.ReserveAsync(new(new("a"), "t", "m", 8m, "USD") { TimeToLive = TimeSpan.FromHours(1) }, Ct);

        time.Now += TimeSpan.FromHours(2);

        await Assert.ThrowsAsync<LlmException>(async () => await budget.ReserveAsync(new(new("a"), "t", "m", 5m, "USD"), Ct));
        await budget.SettleAsync(running, 3m, Ct);
        Assert.Equal(3m, budget.Spent("a").Today);
    }

    /// <summary>A clock set back over midnight must not erase what the new day (and month) has already spent.</summary>
    [Fact]
    public async Task Clock_set_back_over_midnight_keeps_the_counters_of_the_new_day()
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 1, 0, 0, 0, 200, TimeSpan.Zero));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m), clock);
        var request = new BudgetRequest(new("a"), "t", "m", 4m, "USD");
        await budget.SettleAsync(await budget.ReserveAsync(request, Ct), 4m, Ct);

        clock.Now = clock.Now.AddMilliseconds(-500);
        await budget.SettleAsync(await budget.ReserveAsync(request, Ct), 0m, Ct);
        clock.Now = clock.Now.AddSeconds(1);
        await budget.SettleAsync(await budget.ReserveAsync(request, Ct), 0m, Ct);

        Assert.Equal((4m, 4m), budget.Spent("a"));
    }

    [Fact]
    public async Task Estimate_near_the_largest_number_is_a_refusal_and_not_an_overflow()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 100m));
        await budget.SettleAsync(await budget.ReserveAsync(new(new("a"), "t", "m", 1m, "USD"), Ct), 1m, Ct);

        var error = await Assert.ThrowsAsync<LlmException>(async () => await budget.ReserveAsync(new(new("a"), "t", "m", decimal.MaxValue, "USD"), Ct));

        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
    }

    /// <summary>The counters of a cost scope belong to the tenant: deleting a user there deletes them too, and leaves the same user of another tenant.</summary>
    [Fact]
    public async Task Anonymizing_a_user_of_a_tenant_covers_its_cost_scopes()
    {
        var alerts = new BudgetThresholdOptions();
        var memory = new InMemoryLlmBudget(new BudgetLimits(UserDaily: 10m)) { ThresholdAlerts = alerts };
        var budget = new CompositeLlmBudget([BudgetTier.PassThrough("tenant", memory), BudgetTier.ForScope("matter", memory, scopeTenantPrefix: "m", includeUser: true)]);
        foreach (var tenant in new[] { "a", "b" })
        {
            var subject = new BudgetSubject(tenant, "jan") { Scope = "1:a" };
            await budget.SettleAsync(await budget.ReserveAsync(new(subject, "t", "m", 1m, "USD"), Ct), 1m, Ct);
        }

        Assert.Equal(4, memory.AnonymizeUser("a", "jan"));

        Assert.Equal(0m, memory.Spent(BudgetTier.EncodeScopeTenant("a", "1:a", "m"), "jan").Today);
        Assert.Equal(1m, memory.Spent(BudgetTier.EncodeScopeTenant("a", "1:a", "m")).Today);
        Assert.Equal(1m, memory.Spent(BudgetTier.EncodeScopeTenant("b", "1:a", "m"), "jan").Today);
        Assert.Equal(1m, memory.Spent("b", "jan").Today);
    }

    [Theory]
    [InlineData("a", "a", true)]
    [InlineData("scope:0::1:a:case", "a", true)]
    [InlineData("scope:1:m:1:a:case", "a", true)]
    [InlineData("scope:0::3:a:b:case", "a", false)]
    [InlineData("scope:0::3:a:b:case", "a:b", true)]
    [InlineData("scope:0::1:b:a", "a", false)]
    [InlineData("scope:9:m", "a", false)]
    [InlineData("scope:0::14:scope:0::1:a:x:c", "a", false)]             // the tenant itself is called scope:0::1:a:x
    [InlineData("scope:0::14:scope:0::1:a:x:c", "scope:0::1:a:x", true)]
    [InlineData("scope:", "a", false)]
    public void Cost_scope_key_belongs_to_its_tenant(string key, string tenant, bool expected) => Assert.Equal(expected, BudgetTier.BelongsTo(key, tenant));

    /// <summary>
    /// A voice session has no estimate, but its cost will come: until it is settled, the counter with a limit keeps the currency of that session.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_reservation_binds_the_currency_also_without_an_estimate(bool knownEstimate)
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        var voice = new BudgetRequest(new BudgetSubject("a"), "voice", "m", knownEstimate ? 1m : 0m, "USD") { CostUnknown = !knownEstimate };
        var other = new BudgetRequest(voice.Subject, "chat", "m", 1m, "PLN");
        var first = await budget.ReserveAsync(voice, Ct);
        var second = await budget.ReserveAsync(voice, Ct);

        await Refused(other);
        await budget.SettleAsync(first, 0m, Ct);
        await Refused(other);   // the second session is still open
        await budget.SettleAsync(second, 10m, Ct);

        Assert.Equal(10m, budget.Spent("a").Today);
        Assert.Equal(LlmErrorKind.BudgetExceeded, (await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(voice, Ct).AsTask())).Kind);

        async Task Refused(BudgetRequest request) =>
            Assert.Equal(LlmErrorKind.InvalidRequest, (await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(request, Ct).AsTask())).Kind);
    }

    /// <summary>Once no such reservation is open and nothing was spent, or the call was free from the start, any currency may come next.</summary>
    [Theory]
    [InlineData("free")]
    [InlineData("settled at zero")]
    [InlineData("expired")]
    public async Task Counter_without_money_or_open_unknown_costs_takes_any_currency(string first)
    {
        var time = new Clock(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero));
        ILlmBudget budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m), time);
        var request = new BudgetRequest(new BudgetSubject("a"), "voice", "m", 0m, "USD") { CostUnknown = first != "free", TimeToLive = TimeSpan.FromMinutes(5) };
        var reservation = await budget.ReserveAsync(request, Ct);
        if (first == "settled at zero")
        {
            await budget.SettleAsync(reservation, 0m, Ct);
        }
        else if (first == "expired")
        {
            Assert.NotNull(budget.ExportDurableState(reservation));
            time.Now += TimeSpan.FromMinutes(6);
        }

        await budget.SettleAsync(await budget.ReserveAsync(new BudgetRequest(request.Subject, "chat", "m", 1m, "PLN"), Ct), 1m, Ct);

        Assert.Equal(1m, ((InMemoryLlmBudget)budget).Spent("a").Today);
    }

    /// <summary>Settling through a handle removes what was reserved, whatever estimate the restored request carries.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(0.9)]
    public async Task Restored_reservation_replaces_its_own_estimate(double estimate)
    {
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        ILlmBudget budget = memory;
        var request = Request(0.40m);
        var state = budget.ExportDurableState(await budget.ReserveAsync(request, Ct))!;

        var restored = budget.RestoreDurableReservation(request with { EstimatedCost = (decimal)estimate }, state)!;
        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(restored, 0.30m, Ct));

        Assert.Equal((0.30m, 0.30m), memory.Spent("firma-a"));
    }

    /// <summary>A handle used with another payer does not touch the reservation it belongs to.</summary>
    [Theory]
    [InlineData("firma-b", "user:1")]
    [InlineData("firma-a", "user:2")]
    [InlineData("firma-a", null)]
    public async Task Handle_of_another_payer_is_refused(string tenant, string? user)
    {
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        ILlmBudget budget = memory;
        var state = budget.ExportDurableState(await budget.ReserveAsync(Request(0.40m), Ct))!;

        Assert.Null(budget.RestoreDurableReservation(Request(0.40m, tenant, user), state));

        memory.AnonymizeUser("firma-a", "user:1");
        Assert.Equal(BudgetSettlement.Settled, await budget.SettleDurableAsync(budget.RestoreDurableReservation(Request(0.40m), state)!, 0.10m, Ct));
        Assert.Equal((0.10m, 0m), (memory.Spent("firma-a").Today, memory.Spent("firma-b").Today));
    }

    /// <summary>An abandoned operation stops counting when its time is up, also when nobody calls a model afterwards.</summary>
    [Fact]
    public async Task Spending_shown_after_the_reservation_expired_is_without_it()
    {
        var time = new Clock(new DateTimeOffset(2026, 5, 4, 8, 0, 0, TimeSpan.Zero));
        var memory = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m), time);
        ILlmBudget budget = memory;
        budget.ExportDurableState(await budget.ReserveAsync(Request(1.50m) with { TimeToLive = TimeSpan.FromMinutes(15) }, Ct));
        Assert.Equal(1.50m, memory.Spent("firma-a").Today);

        time.Now += TimeSpan.FromHours(3);

        Assert.Equal((0m, 0m), memory.Spent("firma-a"));
        Assert.Equal((0m, 0m), memory.Spent("firma-a", "user:1"));
        Assert.Equal((0m, 0m), memory.Spent("firma-a", null, "USD"));
    }

    /// <summary>A blank scope means no scope, like a blank user: a handle written with "" is read with null.</summary>
    [Fact]
    public async Task Blank_scope_is_no_scope()
    {
        Assert.Null((new BudgetSubject("a") { Scope = " " }).Scope);
        Assert.Equal("sprawa-1", (new BudgetSubject("a") { Scope = "sprawa-1" }).Scope);
        ILlmBudget budget = new CompositeLlmBudget([new BudgetTier("firma", new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m)))]);
        var request = new BudgetRequest(new BudgetSubject("a", "jan") { Scope = "" }, "klip", "omni", 0.30m, "USD");
        var state = budget.ExportDurableState(await budget.ReserveAsync(request, Ct))!;

        Assert.NotNull(budget.RestoreDurableReservation(request with { Subject = new BudgetSubject("a", "jan") }, state));
    }

    /// <summary>A blank user means a call without a user everywhere, also in a copy of the payer.</summary>
    [Fact]
    public void Blank_user_is_no_user()
    {
        Assert.Null(new BudgetSubject("a", " ").User);
        Assert.Null((new BudgetSubject("a", "jan") with { User = "" }).User);
        Assert.Equal(new BudgetSubject("a"), new BudgetSubject("a", ""));
        Assert.Equal("jan", new BudgetSubject("a", "jan").User);
    }
}
