using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Budgets;

namespace Ziarno.Tests;

/// <summary>
/// Multi-tier scoped budgets (<see cref="CompositeLlmBudget"/>, <see cref="BudgetTier"/>, <see cref="BudgetSubject.Scope"/>,
/// <see cref="ZiarnoContext.Scope"/>, <see cref="ZiarnoContextVerifier"/>) and safe export of the cost ledger
/// (<see cref="UsageExport"/>: RFC 4180 CSV and AOT-compatible JSON).
/// </summary>
public sealed class CompositeBudgetAndUsageExportTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_currency_conflict_in_a_monitor_only_notifies_after_all_blocking_tiers_accept(bool accepts)
    {
        var monitor = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        var main = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: accepts ? 10m : 0m));
        var request = new BudgetRequest(new BudgetSubject("company"), "voice", "model", 1m, "USD");
        await monitor.SettleAsync(await monitor.ReserveAsync(request, Ct), 1m, Ct);
        var events = new List<BudgetTierMonitorEvent>();
        var composite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("monitor", monitor, BudgetTierMode.Monitor,
                (notice, _) => { events.Add(notice); return ValueTask.CompletedTask; }),
            BudgetTier.PassThrough("main", main),
        ]);

        var reservation = composite.ReserveAsync(request with { Currency = "PLN" }, Ct).AsTask();
        if (accepts)
        {
            await composite.SettleAsync(await reservation, 1m, Ct);
            var notice = Assert.Single(events);
            Assert.Equal(("monitor", LlmErrorKind.InvalidRequest), (notice.TierName, notice.Exception.Kind));
        }
        else
        {
            var refused = await Assert.ThrowsAsync<LlmException>(() => reservation);
            Assert.Equal(LlmErrorKind.BudgetExceeded, refused.Kind);
            Assert.Empty(events);
        }

        Assert.Equal(1m, monitor.Spent("company").Today);
        Assert.Equal(0m, monitor.Spent("company", null, "PLN").Today);
        Assert.Equal(accepts ? 1m : 0m, main.Spent("company").Today);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CompositeLlmBudget_enforces_tiers_rolls_back_reservations_on_refusal_and_isolates_tenant_scopes()
    {
        var firmBudget = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 10m, UserDaily: 5m));
        var caseBudget = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 100m))
        {
            TenantLimits = tenantKey =>
                tenantKey == BudgetTier.EncodeScopeTenant("firma-A", "sprawa-1", "case")
                    ? new BudgetLimits(TenantMonthly: 1.00m)
                    : tenantKey == BudgetTier.EncodeScopeTenant("firma-A", "sprawa-blocked", "case")
                        ? new BudgetLimits(TenantMonthly: 0m)
                        : null,
        };

        var composite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("kancelaria", firmBudget),
            BudgetTier.ForScope("sprawa", caseBudget, requireScope: true, scopeTenantPrefix: "case"),
        ]);

        // 1. A missing Scope (null or whitespace) with requireScope = true is rejected before HTTP and rolls back the firm tier reservation.
        foreach (var missingScope in new string?[] { null, "", "   " })
        {
            var noScopeReq = new BudgetRequest(new BudgetSubject("firma-A", "jan") { Scope = missingScope }, "czat", "sol", 4.00m, "USD");
            var missingEx = await Assert.ThrowsAsync<LlmException>(async () => await composite.ReserveAsync(noScopeReq, Ct));
            Assert.Equal(LlmErrorKind.BudgetExceeded, missingEx.Kind);
        }

        // Proof of the rollback: 4.00 of the 5.00 user limit was returned each time.
        var okReq = new BudgetRequest(new BudgetSubject("firma-A", "jan") { Scope = "sprawa-1" }, "czat", "sol", 0.60m, "USD");
        var res1 = await composite.ReserveAsync(okReq, Ct);
        await composite.SettleAsync(res1, 0.60m, Ct);

        // 2. The case exceeds 1.00 (0.60 + 0.50 > 1.00) although the firm still has 9.40: refusal and full rollback of the firm reservation.
        var overCaseReq = new BudgetRequest(new BudgetSubject("firma-A", "jan") { Scope = "sprawa-1" }, "czat", "sol", 0.50m, "USD");
        var caseEx = await Assert.ThrowsAsync<LlmException>(async () => await composite.ReserveAsync(overCaseReq, Ct));
        Assert.Equal(LlmErrorKind.BudgetExceeded, caseEx.Kind);

        // 3. An explicit zero (0m) for a case blocks the call, and another tenant with the same case name ("sprawa-1") is fully isolated.
        var zeroReq = new BudgetRequest(new BudgetSubject("firma-A", "jan") { Scope = "sprawa-blocked" }, "czat", "sol", 0.01m, "USD");
        await Assert.ThrowsAsync<LlmException>(async () => await composite.ReserveAsync(zeroReq, Ct));

        var otherFirmSameCase = new BudgetRequest(new BudgetSubject("firma-B", "anna") { Scope = "sprawa-1" }, "czat", "sol", 2.00m, "USD");
        var resOther = await composite.ReserveAsync(otherFirmSameCase, Ct);
        await composite.SettleAsync(resOther, 1.50m, Ct);

        // Collision-free encoding: ("a:b", "c") != ("a", "b:c").
        Assert.NotEqual(
            BudgetTier.EncodeScopeTenant("a:b", "c"),
            BudgetTier.EncodeScopeTenant("a", "b:c"));

        // Check that earlier rollbacks left no pending amount for the user (limit 5.00, spent 0.60, so 4.30 fits).
        var bigCleanReq = new BudgetRequest(new BudgetSubject("firma-A", "jan") { Scope = "sprawa-bez-limitu" }, "czat", "sol", 4.30m, "USD");
        var resBig = await composite.ReserveAsync(bigCleanReq, Ct);
        await composite.SettleAsync(resBig, 0.10m, Ct);
        // Repeating SettleAsync for the same reservation is idempotent (no double settlement) and normalizes a negative actualCost.
        await composite.SettleAsync(resBig, -99m, Ct);
        Assert.Equal(0.70m, firmBudget.Spent("firma-A", "jan").Today);
    }

    [Fact]
    public async Task CompositeLlmBudget_supports_Monitor_defers_events_restores_durable_reservations_by_name_and_blocks_spoofing()
    {
        var firmBudget = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 10m));
        var orgBudget = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 0.50m));
        var hardBlocker = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 0.10m));
        var monitorEvents = new List<BudgetTierMonitorEvent>();

        // 1. Deferred Monitor: when tier 0 (Monitor) exceeds its limit but tier 1 (Block) refuses, the Monitor observer gets no false alarm.
        var deferredComposite = new CompositeLlmBudget(
        [
            BudgetTier.ForScope(
                "org",
                orgBudget,
                requireScope: false,
                mode: BudgetTierMode.Monitor,
                onMonitorExceededAsync: (ev, _) => { monitorEvents.Add(ev); return ValueTask.CompletedTask; }),
            BudgetTier.PassThrough("hard", hardBlocker, mode: BudgetTierMode.Block),
        ]);
        var blockedReq = new BudgetRequest(new BudgetSubject("przesiadka", "u1") { Scope = "org-1" }, "czat", "sol", 1.00m, "USD");
        await Assert.ThrowsAsync<LlmException>(async () => await deferredComposite.ReserveAsync(blockedReq, Ct));
        Assert.Empty(monitorEvents);

        // 2. Monitor mode with a whitespace Scope and requireScope = true: does not throw ArgumentException, only emits a Monitor event;
        // an exception in the observer is also isolated and does not leak a reservation.
        var callbackCalls = 0;
        var composite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("app", firmBudget),
            BudgetTier.ForScope(
                "org",
                orgBudget,
                requireScope: true,
                mode: BudgetTierMode.Monitor,
                onMonitorExceededAsync: (ev, _) =>
                {
                    callbackCalls++;
                    monitorEvents.Add(ev);
                    if (callbackCalls == 2)
                    {
                        throw new InvalidOperationException("observer webhook failure");
                    }

                    return ValueTask.CompletedTask;
                }),
        ]);

        var reqOverOrg = new BudgetRequest(new BudgetSubject("przesiadka", "u1") { Scope = "org-1" }, "czat", "sol", 1.00m, "USD");
        var resMon = await composite.ReserveAsync(reqOverOrg, Ct);
        Assert.Single(monitorEvents);
        Assert.Equal("org", monitorEvents[0].TierName);
        await composite.SettleAsync(resMon, 0.40m, Ct);

        var reqWhitespaceScope = new BudgetRequest(new BudgetSubject("przesiadka", "u1") { Scope = "   " }, "czat", "sol", 0.20m, "USD");
        var resMon2 = await composite.ReserveAsync(reqWhitespaceScope, Ct);
        Assert.Equal(2, callbackCalls);
        await composite.SettleAsync(resMon2, 0.20m, Ct);

        // 3. A durable reservation (ExportDurableState / RestoreDurableReservation / SettleDurableAsync) through AOT JSON:
        // it survives a change of tier order after a restart (matching by TierName) and resists payer spoofing.
        var durableReq = new BudgetRequest(new BudgetSubject("przesiadka", "u1") { Scope = "org-2" }, "video", "veo", 0.25m, "USD");
        var durableRes = await composite.ReserveAsync(durableReq, Ct);
        var exported = composite.ExportDurableState(durableRes);
        Assert.NotNull(exported);

        // Spoofing another tenant, another user or another scope gives null (fail-closed).
        Assert.Null(composite.RestoreDurableReservation(
            durableReq with { Subject = new BudgetSubject("inna-firma", "u1") { Scope = "org-2" } }, exported!));
        Assert.Null(composite.RestoreDurableReservation(
            durableReq with { Subject = new BudgetSubject("przesiadka", "inny-user") { Scope = "org-2" } }, exported!));
        Assert.Null(composite.RestoreDurableReservation(
            durableReq with { Subject = new BudgetSubject("przesiadka", "u1") { Scope = "inna-org" } }, exported!));

        // Reordering tiers and adding a new one after a restart still reaches the same budgets by TierName.
        var extraBudget = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 50m));
        var reorderedComposite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("nowa-warstwa", extraBudget),
            BudgetTier.ForScope("org", orgBudget, requireScope: true, mode: BudgetTierMode.Monitor),
            BudgetTier.PassThrough("app", firmBudget),
        ]);
        var restored = reorderedComposite.RestoreDurableReservation(durableReq, exported!);
        Assert.NotNull(restored);
        Assert.Equal(BudgetSettlement.Settled, await reorderedComposite.SettleDurableAsync(restored!, 0.20m, Ct));
        // The second settlement of the same durable reservation returns AlreadySettled (exactly-once gate).
        Assert.Equal(BudgetSettlement.AlreadySettled, await reorderedComposite.SettleDurableAsync(restored!, 0.20m, Ct));
        Assert.Equal(0m, extraBudget.Spent("przesiadka").ThisMonth);
        Assert.Equal(0.20m, orgBudget.Spent(BudgetTier.EncodeScopeTenant("przesiadka", "org-2")).ThisMonth);

        // 4. An empty reservation (0 reserved tiers) does not export durable state (fail-closed: null).
        var optionalOnly = new CompositeLlmBudget([BudgetTier.ForScope("opt", orgBudget, requireScope: false)]);
        var emptyRes = await optionalOnly.ReserveAsync(new BudgetRequest(new BudgetSubject("t1"), "czat", "sol", 0.1m, "USD"), Ct);
        Assert.Null(optionalOnly.ExportDurableState(emptyRes));

        // A foreign reservation (from another composite or another budget) gives InvalidOperationException.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await composite.SettleAsync(emptyRes, 0.1m, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await composite.SettleDurableAsync(emptyRes, 0.1m, Ct));
        Assert.Null(composite.ExportDurableState(emptyRes));

        // 5. Damaged, unknown, duplicated or too long durable state gives null (fail-closed).
        Assert.Null(composite.RestoreDurableReservation(durableReq, "{}"));
        Assert.Null(composite.RestoreDurableReservation(durableReq, "{\"version\":2,\"subjectFingerprint\":\"a\",\"entries\":[]}"));
        Assert.Null(composite.RestoreDurableReservation(durableReq, "{\"version\":1,\"subjectFingerprint\":\"a\",\"entries\":[]}"));
        Assert.Null(composite.RestoreDurableReservation(durableReq, "{\"version\":1,\"subjectFingerprint\":\"a\",\"entries\":[{\"tierName\":\"nieznana\",\"innerState\":\"x\",\"tenant\":\"t\"}]}"));
        Assert.Null(composite.RestoreDurableReservation(durableReq, "{\"version\":1,\"subjectFingerprint\":\"a\",\"entries\":[],\"extra\":true}"));
        Assert.Null(composite.RestoreDurableReservation(durableReq, new string(' ', CompositeLlmBudget.MaxDurableStateChars + 1)));

        // Validation of the constructor, Enum.IsDefined and nesting depth.
        Assert.Throws<ArgumentOutOfRangeException>(() => new CompositeLlmBudget([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BudgetTier("x", firmBudget, (BudgetTierMode)99));
        Assert.Throws<ArgumentException>(() => new CompositeLlmBudget([BudgetTier.PassThrough("a", firmBudget), BudgetTier.PassThrough("a", orgBudget)]));
        Assert.Throws<ArgumentException>(() => BudgetTier.EncodeScopeTenant("firma\u202EA", "s1"));
    }

    [Fact]
    public async Task CompositeLlmBudget_prevents_double_settlement_cycles_and_rollback_errors_and_integrates_with_ZiarnoContext()
    {
        // 1. Partial error in SettleAsync: a retry does not charge tier 0 again, because it has already settled.
        var tier0 = new CountingFakeBudget();
        var tier1 = new CountingFakeBudget { FailNextSettle = true };
        var tier2 = new CountingFakeBudget { FailNextSettle = true };

        var partial = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("t0", tier0),
            BudgetTier.PassThrough("t1", tier1),
            BudgetTier.PassThrough("t2", tier2),
        ]);

        var req = new BudgetRequest(new BudgetSubject("f1", "u1") { Scope = "s1" }, "czat", "sol", 1.00m, "USD");
        var res = await partial.ReserveAsync(req, Ct);

        // Both errors, t1 and t2, come back as an AggregateException, and t0 has already been settled once.
        var agg = await Assert.ThrowsAsync<AggregateException>(async () => await partial.SettleAsync(res, 0.50m, Ct));
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.Equal(1, tier0.SettleCalls);

        // A retry after the failure clears settles only t1 and t2; t0 still has exactly 1 settlement.
        tier1.FailNextSettle = false;
        tier2.FailNextSettle = false;
        await partial.SettleAsync(res, 0.50m, Ct);
        Assert.Equal(1, tier0.SettleCalls);
        Assert.Equal(1, tier1.SettleCalls);
        Assert.Equal(1, tier2.SettleCalls);

        // 2. A rollback with a canceled CancellationToken and a rollback failure of the middle tier still rolls back tier 0.
        var rb0 = new CountingFakeBudget();
        var rb1 = new CountingFakeBudget { FailNextSettle = true };
        var rb2 = new CountingFakeBudget { ThrowOnReserve = new InvalidOperationException("network failure") };
        var rbComposite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("rb0", rb0),
            BudgetTier.PassThrough("rb1", rb1),
            BudgetTier.PassThrough("rb2", rb2),
        ]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await rbComposite.ReserveAsync(req, Ct));
        Assert.Equal(1, rb0.SettleCalls);
        Assert.Equal(0m, rb0.LastSettledCost);
        Assert.Equal(CancellationToken.None, rb0.LastSettleToken);

        // 3. Protection against a cycle through a delegating ILlmBudget wrapper and against exceeding MaxNestingDepth.
        ILlmBudget? cyclicRef = null;
        var wrapper = new DelegatingBudget(() => cyclicRef!);
        cyclicRef = new CompositeLlmBudget([BudgetTier.PassThrough("loop", wrapper)]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await cyclicRef.ReserveAsync(req, Ct));

        var n0 = new CompositeLlmBudget([BudgetTier.PassThrough("l0", new InMemoryLlmBudget(new BudgetLimits()))]);
        var n1 = new CompositeLlmBudget([BudgetTier.PassThrough("l1", n0)]);
        var n2 = new CompositeLlmBudget([BudgetTier.PassThrough("l2", n1)]);
        var n3 = new CompositeLlmBudget([BudgetTier.PassThrough("l3", n2)]);
        Assert.Throws<ArgumentException>(() => new CompositeLlmBudget([BudgetTier.PassThrough("l4", n3)]));

        var chatOpts = new ChatOptions().WithBudget(new BudgetSubject("kancelaria-1", "jan") { Scope = "sprawa-77" });
        Assert.Equal("sprawa-77", Assert.IsType<BudgetSubject>(chatOpts.AdditionalProperties!["ziarno.budget_subject"]).Scope);

        // 4. BudgetSubject.Scope flows through ZiarnoContext.Capture() / Use() and is verified by ZiarnoContextVerifier.
        ZiarnoContext? captured;
        using (LlmBudget.For(new BudgetSubject("kancelaria-1", "jan") { Scope = "sprawa-77" }))
        {
            captured = ZiarnoContext.Capture();
        }

        Assert.NotNull(captured);
        Assert.Equal("sprawa-77", captured!.Scope);
        var serializedWithScope = JsonSerializer.Serialize(captured, JsonSerializerOptions.Web);
        Assert.Contains("\"scope\":\"sprawa-77\"", serializedWithScope, StringComparison.Ordinal);
        Assert.Equal(captured, JsonSerializer.Deserialize<ZiarnoContext>(serializedWithScope, JsonSerializerOptions.Web));
        var serializedWithoutScope = JsonSerializer.Serialize(captured with { Scope = null }, JsonSerializerOptions.Web);
        Assert.DoesNotContain("\"scope\"", serializedWithoutScope, StringComparison.Ordinal);

        var verifier = new ZiarnoContextVerifier((ctx, _) => ValueTask.FromResult(ZiarnoContextVerification.Verified(ctx)));
        var ok = await verifier.VerifyAsync(captured, "kancelaria-1", "jan", "sprawa-77", Ct);
        Assert.True(ok.IsVerified);
        using (ok.Context.Use())
        {
            Assert.Equal("sprawa-77", LlmBudget.Subject?.Scope);
        }

        // Replacing Scope in the queue payload gives ScopeMismatch.
        var badScope = await verifier.VerifyAsync(captured with { Scope = "cudza-sprawa" }, "kancelaria-1", "jan", "sprawa-77", Ct);
        Assert.False(badScope.IsVerified);
        Assert.Equal(ZiarnoContextRefusalCode.ScopeMismatch, badScope.Refusal.Code);

        // An application rule that tries to replace Scope is a programming error: InvalidOperationException.
        var tamperingVerifier = new ZiarnoContextVerifier((ctx, _) =>
            ValueTask.FromResult(ZiarnoContextVerification.Verified(ctx with { Scope = "podmieniona" })));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await tamperingVerifier.VerifyAsync(captured, "kancelaria-1", "jan", "sprawa-77", Ct));
    }

    /// <summary>Two processes collect the same operation at once: each tier is settled once, and only one of them may write the usage record.</summary>
    [Fact]
    public async Task Two_collectors_of_one_durable_reservation_have_one_winner()
    {
        var first = new HeldSettlementBudget(new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 10m)));
        var last = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 10m));
        CompositeLlmBudget Composite() => new([BudgetTier.PassThrough("first", first), BudgetTier.PassThrough("last", last)]);
        var request = new BudgetRequest(new BudgetSubject("company"), "video", "veo", 0.50m, "USD");
        var origin = Composite();
        var state = origin.ExportDurableState(await origin.ReserveAsync(request, Ct))!;
        CompositeLlmBudget one = Composite(), two = Composite();

        // The first collector settles tier 1 and is held before tier 2; the second one overtakes it there.
        var slow = one.SettleDurableAsync(one.RestoreDurableReservation(request, state)!, 0.30m, Ct).AsTask();
        await first.Settled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var fast = await two.SettleDurableAsync(two.RestoreDurableReservation(request, state)!, 0.30m, Ct);
        first.Release.SetResult();

        Assert.Equal([BudgetSettlement.Settled, BudgetSettlement.AlreadySettled], new[] { fast, await slow }.Order());
        Assert.Equal(0.30m, last.Spent("company").ThisMonth);
    }

    /// <summary>A tier that reserved its own amount gets that amount back at the settlement, also after a restart.</summary>
    [Fact]
    public async Task Amount_mapped_by_a_tier_survives_the_durable_state()
    {
        var plain = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 10m));
        var doubled = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 10m));
        CompositeLlmBudget Composite() => new(
        [
            BudgetTier.PassThrough("plain", plain),
            new BudgetTier("doubled", doubled, mapRequestAsync: (r, _) => ValueTask.FromResult<BudgetRequest?>(r with { EstimatedCost = 2 * r.EstimatedCost })),
        ]);
        var request = new BudgetRequest(new BudgetSubject("company"), "video", "veo", 1m, "USD");
        var origin = Composite();
        var state = origin.ExportDurableState(await origin.ReserveAsync(request, Ct))!;
        Assert.Equal((1m, 2m), (plain.Spent("company").ThisMonth, doubled.Spent("company").ThisMonth));

        var restarted = Composite();
        await restarted.SettleDurableAsync(restarted.RestoreDurableReservation(request, state)!, 0.50m, Ct);

        Assert.Equal((0.50m, 0.50m), (plain.Spent("company").ThisMonth, doubled.Spent("company").ThisMonth));

        // A state without the amount of the tier (saved by an earlier version) is still read.
        var older = System.Text.Json.Nodes.JsonNode.Parse(origin.ExportDurableState(await origin.ReserveAsync(request, Ct))!)!;
        foreach (var entry in older["entries"]!.AsArray())
        {
            entry!.AsObject().Remove("estimatedCost");
        }

        Assert.NotNull(restarted.RestoreDurableReservation(request, older.ToJsonString()));
    }

    /// <summary>
    /// The actual cost comes in the currency of the call, so a tier that reserved in another currency would settle one currency as the other.
    /// </summary>
    [Fact]
    public async Task Mapper_that_changes_the_currency_is_refused_and_the_earlier_tiers_are_released()
    {
        var plain = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 10m));
        var converted = new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 40m));
        var composite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("plain", plain),
            new BudgetTier("converted", converted, mapRequestAsync: (r, _) =>
                ValueTask.FromResult<BudgetRequest?>(r with { EstimatedCost = 4 * r.EstimatedCost, Currency = "PLN" })),
        ]);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            var reservation = await composite.ReserveAsync(new BudgetRequest(new BudgetSubject("company"), "chat", "m", 1m, "USD"), Ct);
            await composite.SettleAsync(reservation, 1m, Ct);
            Assert.Equal(4m, converted.Spent("company").ThisMonth);   // 1 USD is 4 PLN
        });

        Assert.Equal((0m, 0m), (plain.Spent("company").ThisMonth, converted.Spent("company").ThisMonth));
    }

    /// <summary>A cost that has already been incurred is charged to every tier, also when a mapper builds a new request and a limit is used up.</summary>
    [Fact]
    public async Task Incurred_cost_reaches_a_tier_whose_mapper_builds_a_new_request()
    {
        var tenant = new InMemoryLlmBudget(new BudgetLimits());
        var organization = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));
        var composite = new CompositeLlmBudget(
        [
            BudgetTier.PassThrough("tenant", tenant),
            new BudgetTier("organization", organization, mapRequestAsync: (r, _) =>
                ValueTask.FromResult<BudgetRequest?>(new(new BudgetSubject("org"), r.Task, r.Model, r.EstimatedCost, r.Currency))),
        ]);
        var request = new BudgetRequest(new BudgetSubject("company"), "batch", "m", 0m, "USD") { AlreadyIncurred = true };
        await composite.SettleAsync(await composite.ReserveAsync(request, Ct), 1m, Ct);

        await composite.SettleAsync(await composite.ReserveAsync(request, Ct), 2m, Ct);

        Assert.Equal((3m, 3m), (tenant.Spent("company").Today, organization.Spent("org").Today));
    }

    /// <summary>A tier's budget gets the same request after a restart as at the reservation, also when the caller restores with other defaults.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    public async Task Every_request_field_mapped_by_a_tier_survives_the_durable_state(int? mappedMinutes)
    {
        var strict = new RequestBoundBudget();
        CompositeLlmBudget Composite() => new(
        [
            BudgetTier.PassThrough("plain", new InMemoryLlmBudget(new BudgetLimits())),
            new BudgetTier("cost centre", strict, mapRequestAsync: (r, _) => ValueTask.FromResult<BudgetRequest?>(r with
            {
                Task = "media", Model = "cost-centre", TimeToLive = mappedMinutes is { } m ? TimeSpan.FromMinutes(m) : null,
            })),
        ]);
        var request = new BudgetRequest(new BudgetSubject("company", "john"), "video", "veo", 1m, "USD") { TimeToLive = TimeSpan.FromHours(1) };
        var origin = Composite();
        var state = origin.ExportDurableState(await origin.ReserveAsync(request, Ct))!;

        var restarted = Composite();
        var restored = restarted.RestoreDurableReservation(request, state);

        Assert.NotNull(restored);
        Assert.Equal(strict.Reserved, strict.Restored);
        await restarted.SettleDurableAsync(restored, 0.50m, Ct);

        // A state saved without these fields gives the tier the fields of the restored request, as before.
        var older = System.Text.Json.Nodes.JsonNode.Parse(state)!;
        foreach (var entry in older["entries"]!.AsArray())
        {
            foreach (var name in (string[])["task", "model", "timeToLive"])
            {
                entry!.AsObject().Remove(name);
            }
        }

        strict.Reserved = request;
        Assert.NotNull(Composite().RestoreDurableReservation(request, older.ToJsonString()));
    }

    /// <summary>A budget that restores only the request it reserved.</summary>
    private sealed class RequestBoundBudget : ILlmBudget
    {
        public BudgetRequest? Reserved { get; set; }
        public BudgetRequest? Restored { get; private set; }

        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
        {
            Reserved = request;
            return ValueTask.FromResult(new BudgetReservation(request));
        }

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public string? ExportDurableState(BudgetReservation reservation) => "row-1";

        public BudgetReservation? RestoreDurableReservation(BudgetRequest request, string durableState)
        {
            Restored = request;
            return request == Reserved ? new BudgetReservation(request) : null;
        }
    }

    /// <summary>Holds the first durable settlement after it was made.</summary>
    private sealed class HeldSettlementBudget(ILlmBudget inner) : ILlmBudget
    {
        private int _settlements;

        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken) => inner.ReserveAsync(request, cancellationToken);

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) =>
            inner.SettleAsync(reservation, actualCost, cancellationToken);

        public string? ExportDurableState(BudgetReservation reservation) => inner.ExportDurableState(reservation);

        public BudgetReservation? RestoreDurableReservation(BudgetRequest request, string durableState) => inner.RestoreDurableReservation(request, durableState);

        public async ValueTask<BudgetSettlement> SettleDurableAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
        {
            var result = await inner.SettleDurableAsync(reservation, actualCost, cancellationToken);
            if (Interlocked.Increment(ref _settlements) == 1)
            {
                Settled.SetResult();
                await Release.Task;
            }

            return result;
        }
    }

    [Fact]
    public void UsageExport_generates_safe_RFC4180_CSV_and_AOT_JSON_with_limits_null_vs_zero_and_formula_protection()
    {
        var from = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(1));
        var to = new DateTimeOffset(2026, 11, 29, 23, 59, 59, TimeSpan.Zero);
        var records = new[]
        {
            new LlmUsageRecord
            {
                Tenant = " \t=CMD|' /C calc'!A0",
                User = "=HYPERLINK(\"https://evil.example\",\"klik\")",
                Task = "analiza; \"pilna\"\r\nlinia 2",
                Model = "\uFEFF\uFF1D1+1",
                Provider = "\0+SUM(A1:A2)",
                Operation = "chat",
                AiOperation = new AiOperationContext("op-1", "analiza, \"pilna\"") { Version = "v1" },
                TokenSource = UsageTokenSource.Provider,
                ModelTransportAttempts = 2,
                InputTokens = 1000,
                CachedInputTokens = 400,
                OutputTokens = 200,
                Duration = TimeSpan.FromMilliseconds(850),
                Currency = "USD",
                Cost = 0.000000000001m, // micro-cost < 5e-11: kept without rounding to 0
                Timestamp = new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.FromHours(2)),
            },
            new LlmUsageRecord
            {
                Tenant = "firma-B-zażółć-🚀",
                User = "anna@example.com",
                Task = "czat",
                Model = "local",
                Provider = "ollama",
                Operation = "chat",
                TokenSource = UsageTokenSource.Estimate,
                InputTokens = 50,
                OutputTokens = 10,
                Duration = TimeSpan.FromMilliseconds(120),
                Currency = null,
                Cost = null, // no price is not 0
                Success = false,
                Error = LlmErrorKind.Timeout,
                Timestamp = new DateTimeOffset(2026, 11, 16, 8, 0, 0, TimeSpan.Zero),
            },
            new LlmUsageRecord
            {
                Tenant = "firma-C",
                Task = "free",
                Model = "local",
                Provider = "ollama",
                Currency = "USD",
                Cost = 0m, // explicit zero
                Timestamp = new DateTimeOffset(2026, 11, 16, 9, 0, 0, TimeSpan.Zero),
            },
        };

        var opts = new UsageExportOptions
        {
            FromUtc = from,
            ToUtc = to,
            RecordingStartedAtUtc = null, // a missing date stays null
            Disclaimer = "Nota\nz wieloma wierszami",
        };

        // 1. CSV export (no user by default: 35 columns; full round trip through an RFC 4180 parser).
        var csv = UsageExport.ExportCsv(records, opts);
        Assert.True(csv.Succeeded);
        Assert.Equal(UsageExportRejectionReason.None, csv.RejectionReason);
        Assert.Equal(3, csv.RecordCount);
        Assert.Equal(Encoding.UTF8.GetByteCount(csv.Content!), csv.ByteCount);
        Assert.Equal("ziarno-usage-20261031-20261129.csv", csv.SuggestedFileName);
        Assert.DoesNotContain("HYPERLINK", csv.Content!, StringComparison.Ordinal);
        Assert.DoesNotContain("anna@example.com", csv.Content!, StringComparison.Ordinal);

        var parsedWithoutUser = ParseRfc4180Csv(csv.Content!);
        Assert.Equal(5, parsedWithoutUser.Count); // header + meta + 3 records
        Assert.All(parsedWithoutUser, row => Assert.Equal(35, row.Count));
        Assert.Equal("meta", parsedWithoutUser[1][0]);
        Assert.Equal("Nota z wieloma wierszami", parsedWithoutUser[1][34]);
        // Row 1 (index 2): OWASP formula protection (leading space + tab + =, BOM + full-width ＝, NUL + +) and full micro-cost precision.
        Assert.StartsWith("'", parsedWithoutUser[2][2], StringComparison.Ordinal);
        Assert.Equal("analiza; \"pilna\" linia 2", parsedWithoutUser[2][3]);
        Assert.Equal("analiza, \"pilna\"", parsedWithoutUser[2][6]);
        Assert.StartsWith("'", parsedWithoutUser[2][8], StringComparison.Ordinal);
        Assert.StartsWith("'", parsedWithoutUser[2][9], StringComparison.Ordinal);
        Assert.Equal("0.000000000001", parsedWithoutUser[2][30]);
        // Row 2 (firma-B, Cost == null): empty currency and cost fields.
        Assert.Equal("", parsedWithoutUser[3][29]);
        Assert.Equal("", parsedWithoutUser[3][30]);
        // Row 3 (firma-C, Cost == 0m): explicit USD and "0".
        Assert.Equal("USD", parsedWithoutUser[4][29]);
        Assert.Equal("0", parsedWithoutUser[4][30]);

        // 2. IncludeUser = true (36 columns in every row) with formula neutralization in User.
        var csvWithUser = UsageExport.ExportCsv(records, opts with { IncludeUser = true });
        Assert.True(csvWithUser.Succeeded);
        var parsedWithUser = ParseRfc4180Csv(csvWithUser.Content!);
        Assert.Equal(5, parsedWithUser.Count);
        Assert.All(parsedWithUser, row => Assert.Equal(36, row.Count));
        Assert.StartsWith("'=HYPERLINK(", parsedWithUser[2][3], StringComparison.Ordinal);

        // 3. The file name does not depend on the culture of a non-Gregorian calendar (th-TH).
        var prevCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");
            var thExport = UsageExport.ExportJson([], opts);
            Assert.Equal("ziarno-usage-20261031-20261129.json", thExport.SuggestedFileName);
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
        }

        // 4. AOT JSON export (keeps raw text without the CSV prefix, full decimal precision, null vs 0, no user by default).
        var json = UsageExport.ExportJson(records, opts);
        Assert.True(json.Succeeded);
        Assert.Equal(3, json.RecordCount);
        Assert.Equal(Encoding.UTF8.GetByteCount(json.Content!), json.ByteCount);
        Assert.DoesNotContain("anna@example.com", json.Content!, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(json.Content!);
        Assert.Equal("ziarno.usage-export.v1", doc.RootElement.GetProperty("schema").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("recordingStartedAtUtc").ValueKind);
        var arr = doc.RootElement.GetProperty("records");
        Assert.Equal(3, arr.GetArrayLength());
        Assert.Equal(" \t=CMD|' /C calc'!A0", arr[0].GetProperty("tenant").GetString());
        Assert.Equal(0.000000000001m, arr[0].GetProperty("cost").GetDecimal());
        Assert.Equal(JsonValueKind.Null, arr[1].GetProperty("cost").ValueKind);
        Assert.Equal(0m, arr[2].GetProperty("cost").GetDecimal());

        // 5. The exact MaxBytes boundary and MaxBytes - 1 (with Polish UTF-8 and emoji) in the record loop of CSV and JSON.
        var exactCsv = UsageExport.ExportCsv(records, opts with { MaxBytes = csv.ByteCount });
        Assert.True(exactCsv.Succeeded);
        var minusOneCsv = UsageExport.ExportCsv(records, opts with { MaxBytes = csv.ByteCount - 1 });
        Assert.False(minusOneCsv.Succeeded);
        Assert.Equal(UsageExportRejectionReason.ByteLimitExceeded, minusOneCsv.RejectionReason);
        Assert.Equal(3, minusOneCsv.RecordCount); // rejected exactly in the loop at the 3rd record, not at the header
        Assert.Null(minusOneCsv.Content);

        var exactJson = UsageExport.ExportJson(records, opts with { MaxBytes = json.ByteCount });
        Assert.True(exactJson.Succeeded);
        var minusOneJson = UsageExport.ExportJson(records, opts with { MaxBytes = json.ByteCount - 1 });
        Assert.False(minusOneJson.Succeeded);
        Assert.Equal(UsageExportRejectionReason.ByteLimitExceeded, minusOneJson.RejectionReason);
        Assert.Equal(3, minusOneJson.RecordCount);
        Assert.Null(minusOneJson.Content);

        // 6. Streaming stop on an infinite IEnumerable at exactly MaxRecords + 1 (O(1) memory).
        var yielded = 0;
        IEnumerable<LlmUsageRecord> InfiniteRecords()
        {
            while (true)
            {
                yielded++;
                yield return records[1];
            }
        }

        var infCsv = UsageExport.ExportCsv(InfiniteRecords(), new UsageExportOptions { MaxRecords = 5 });
        Assert.False(infCsv.Succeeded);
        Assert.Equal(UsageExportRejectionReason.RecordLimitExceeded, infCsv.RejectionReason);
        Assert.Equal(6, infCsv.RecordCount);
        Assert.Equal(6, yielded);
        Assert.Null(infCsv.Content);

        yielded = 0;
        var infJson = UsageExport.ExportJson(InfiniteRecords(), new UsageExportOptions { MaxRecords = 5 });
        Assert.False(infJson.Succeeded);
        Assert.Equal(UsageExportRejectionReason.RecordLimitExceeded, infJson.RejectionReason);
        Assert.Equal(6, infJson.RecordCount);
        Assert.Equal(6, yielded);
        Assert.Null(infJson.Content);

        // 7. An empty result still keeps the metadata and recordingStartedAtUtc; option validation.
        var emptyCsv = UsageExport.ExportCsv([], new UsageExportOptions { RecordingStartedAtUtc = to });
        Assert.True(emptyCsv.Succeeded);
        Assert.Equal(0, emptyCsv.RecordCount);
        Assert.Contains("2026-11-29T23:59:59.0000000+00:00", emptyCsv.Content!, StringComparison.Ordinal);

        Assert.Throws<ArgumentOutOfRangeException>(() => UsageExport.ExportCsv([], new UsageExportOptions { MaxRecords = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => UsageExport.ExportCsv([], new UsageExportOptions { MaxBytes = 100 }));
        Assert.Throws<ArgumentException>(() => UsageExport.ExportCsv([], new UsageExportOptions { FromUtc = to, ToUtc = from }));
    }

    private static List<List<string>> ParseRfc4180Csv(string csv)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < csv.Length; i++)
        {
            var ch = csv[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (ch == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = [];
                i++;
            }
            else
            {
                field.Append(ch);
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }

        Assert.False(inQuotes);
        return rows;
    }

    private sealed class CountingFakeBudget : ILlmBudget
    {
        public bool FailNextSettle { get; set; }
        public Exception? ThrowOnReserve { get; set; }
        public int SettleCalls { get; private set; }
        public decimal LastSettledCost { get; private set; }
        public CancellationToken LastSettleToken { get; private set; }

        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
        {
            if (ThrowOnReserve is not null)
            {
                throw ThrowOnReserve;
            }

            return ValueTask.FromResult(new BudgetReservation(request, Guid.NewGuid()));
        }

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
        {
            if (FailNextSettle)
            {
                throw new IOException("settlement write error");
            }

            SettleCalls++;
            LastSettledCost = actualCost;
            LastSettleToken = cancellationToken;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelegatingBudget(Func<ILlmBudget> target) : ILlmBudget
    {
        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken) =>
            target().ReserveAsync(request, cancellationToken);

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) =>
            target().SettleAsync(reservation, actualCost, cancellationToken);
    }
}
