using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Ziarno.Budgets;

/// <summary>
/// Who pays for the call: the tenant, optionally a user, and an optional cost scope
/// (<see cref="Scope"/>, for example a case or an organization for <see cref="CompositeLlmBudget"/>).
/// </summary>
public sealed record BudgetSubject(string Tenant, string? User = null)
{
    /// <summary>The user in the tenant; null, also for blank text, means a call without a user.</summary>
    public string? User { get; init => field = NullIfBlank(value); } = NullIfBlank(User);

    /// <summary>
    /// Optional additional cost scope within the tenant (for example the identifier of a case, group or organization). It flows
    /// automatically through <see cref="LlmBudget.For"/>, <see cref="LlmBudget.WithBudget"/> and <see cref="ZiarnoContext.Capture"/>
    /// and can feed a <see cref="BudgetTier.ForScope"/> tier.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; init => field = NullIfBlank(value); }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>Request to reserve a cost before calling the model (an estimate from the input length and the output limit).</summary>
public sealed record BudgetRequest(BudgetSubject Subject, string Task, string Model, decimal EstimatedCost, string Currency)
{
    /// <summary>Time to live of the reservation for a long background operation (for example video generation); null means the budget's default.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>
    /// The cost has already been incurred (a collected batch). It can no longer be prevented, so a budget must not refuse the reservation because
    /// a limit is used up; it charges every counter. A budget that does not know this property refuses as usual, and Ziarno logs the cost.
    /// </summary>
    public bool AlreadyIncurred { get; init; }

    /// <summary>
    /// The cost cannot be estimated before the call (a voice conversation, a gateway without pricing), so <see cref="EstimatedCost"/> equal to 0
    /// does not mean free. A budget in another currency must refuse right away: it could not record the settlement after the call, and the limit
    /// would not work.
    /// </summary>
    public bool CostUnknown { get; init; }
}

/// <summary>A cost reservation. Ziarno settles it exactly once, also when the call failed.</summary>
public sealed class BudgetReservation(BudgetRequest request, object? state = null)
{
    private int _settled;

    public BudgetRequest Request { get; } = request;

    /// <summary>Data of the budget implementation (for example the identifier of the reservation row in a database).</summary>
    public object? State { get; } = state;

    internal bool TryClaimSettlement() => Interlocked.CompareExchange(ref _settled, 1, 0) == 0;

    /// <summary>Gives back the right to settle after a failed write (the settlement of a durable reservation can then be repeated).</summary>
    internal void ReleaseSettlementClaim() => Interlocked.Exchange(ref _settled, 0);
}

/// <summary>
/// Outcome of settling a durable reservation (for example for a video collected by its <c>zv1:…</c> handle): an "exactly once" gate
/// between processes. Only an outcome other than <see cref="AlreadySettled"/> entitles the caller to write a usage record.
/// </summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public enum BudgetSettlement
{
    /// <summary>The reservation was pending: it was released and the actual cost was charged.</summary>
    Settled,

    /// <summary>There was no trace of the reservation (it expired or was cleaned up); the actual cost was charged anyway.</summary>
    SettledWithoutReservation,

    /// <summary>This reservation was settled earlier (in this or another process); nothing was charged, do not write a second record.</summary>
    AlreadySettled,
}

/// <summary>
/// Cost budget supplied by the application (daily/monthly limits of the tenant and user, kept in its database). Ziarno calls
/// <see cref="ReserveAsync"/> before every model call (including every tool round and fallback model) and <see cref="SettleAsync"/>
/// after it.
/// </summary>
public interface ILlmBudget
{
    /// <summary>
    /// Reserves the estimated cost. If the limit does not allow it, throws <see cref="LlmException"/> with
    /// <see cref="LlmErrorKind.BudgetExceeded"/> (<see cref="LlmBudget.Exceeded(BudgetRequest, BudgetCounter, decimal, decimal)"/>, with the
    /// counter, spending and limit in <see cref="LlmException.Budget"/>). Ziarno then tries a cheaper fallback model if the task has one.
    /// </summary>
    ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Settles the actual cost (called once per reservation). After an error it is the cost reported by the provider, or 0; after a cancellation or a
    /// timeout, the estimated cost of what was sent and received.
    /// </summary>
    ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken);

    /// <summary>
    /// Exports the durable state of a reservation for a long operation (for example a video collected after a process restart).
    /// Null when the budget implementation does not support durable reservations.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    string? ExportDurableState(BudgetReservation reservation) => null;

    /// <summary>
    /// Restores a reservation from the durable state returned by <see cref="ExportDurableState"/>.
    /// Null when the state is invalid or the implementation does not support durable reservations.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    BudgetReservation? RestoreDurableReservation(BudgetRequest request, string durableState) => null;

    /// <summary>
    /// Settles a durable reservation and reports whether this settlement "won" (<see cref="BudgetSettlement"/>). The actual cost is always
    /// charged to the budget, also when the reservation row has already expired. The same reservation settled a second time (for example the
    /// same video handle collected in two processes) gives <see cref="BudgetSettlement.AlreadySettled"/> without a charge. The default is a
    /// plain <see cref="SettleAsync"/> and <see cref="BudgetSettlement.Settled"/>: the gate then works only within the process (a budget
    /// without a durable settlement marker). A write error is thrown as an exception (the settlement can be repeated).
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    async ValueTask<BudgetSettlement> SettleDurableAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
    {
        await SettleAsync(reservation, actualCost, cancellationToken).ConfigureAwait(false);
        return BudgetSettlement.Settled;
    }
}

/// <summary>Who pays in the current flow; set once (for example in HTTP request middleware) or per call in the options.</summary>
public static class LlmBudget
{
    internal const string OptionKey = "ziarno.budget_subject";

    private static readonly AsyncLocal<BudgetSubject?> Current = new();

    /// <summary>Payer of the current flow (null = no budget).</summary>
    public static BudgetSubject? Subject => Current.Value;

    /// <summary>Sets the payer until the end of the <c>using</c> block.</summary>
    public static IDisposable For(BudgetSubject subject) => ForOrClear(subject);

    /// <summary>Full worker context: null removes the payer of the earlier flow until the end of the scope.</summary>
    internal static IDisposable ForOrClear(BudgetSubject? subject)
    {
        var previous = Current.Value;
        Current.Value = subject;
        return new Restore(previous);
    }

    /// <summary>
    /// Restores the payer inside an async iterator, which returns to the caller's context after every yield; the caller's own value does not change.
    /// </summary>
    internal static void Enter(BudgetSubject? subject) => Current.Value = subject;

    /// <summary>
    /// Payer for a single call (takes precedence over <see cref="For"/>). With a distributed cache in an application without reflection-based JSON
    /// (Native AOT) use <see cref="For"/>, because the cache writes the options as JSON to build its key.
    /// </summary>
    public static ChatOptions WithBudget(this ChatOptions options, BudgetSubject subject)
    {
        options.AdditionalProperties ??= [];
        options.AdditionalProperties[OptionKey] = subject;
        return options;
    }

    /// <summary>
    /// Budget exceeded exception for <see cref="ILlmBudget"/> implementations, with the counter described by text (for example
    /// "tenant daily"). Details are in <see cref="LlmException.Budget"/>. The counter is recognized from the names used by Ziarno
    /// ("tenant daily", "tenant monthly", "user daily", "user monthly") or from the name of a <see cref="BudgetCounter"/> value; for any
    /// other name <see cref="BudgetExceededDetails.Counter"/> is null. New code should call the overload with <see cref="BudgetCounter"/>.
    /// </summary>
    public static LlmException Exceeded(BudgetRequest request, string limit, decimal spent, decimal max) =>
        Create(request, limit, ParseCounter(limit), spent, max);

    /// <summary>
    /// Budget exceeded exception with a typed counter. The text is the same as in the overload with a counter name (application logs may
    /// search for it), and <see cref="LlmException.Budget"/> carries the counter, spending, limit, currency, estimate and payer, from which
    /// the application builds its own message in the user's language. The exception text is not meant for users (it contains identifiers).
    /// </summary>
    public static LlmException Exceeded(BudgetRequest request, BudgetCounter counter, decimal spent, decimal max) =>
        Create(request, CounterName(counter), counter, spent, max);

    private static LlmException Create(BudgetRequest request, string limit, BudgetCounter? counter, decimal spent, decimal max)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(LlmErrorKind.BudgetExceeded,
            string.Create(CultureInfo.InvariantCulture,
                $"Budget limit '{limit}' exhausted for {request.Subject.Tenant}{(request.Subject.User is { } user ? "/" + user : "")}: spent {spent:0.######} of {max:0.######} {request.Currency}, call to {request.Model} estimated at {request.EstimatedCost:0.######}."),
            model: null)
        {
            ModelAlias = request.Model,   // the Ziarno model alias, not the provider's name
            Budget = new BudgetExceededDetails(request.Subject, counter, spent, max, request.Currency, request.EstimatedCost, request.Task, request.Model)
            {
                CounterName = limit,
            },
        };
    }

    /// <summary>Counter name used in the exception text by every budget implementation (for example <see cref="InMemoryLlmBudget"/>).</summary>
    internal static string CounterName(BudgetCounter counter) => counter switch
    {
        BudgetCounter.TenantDaily => "tenant daily",
        BudgetCounter.TenantMonthly => "tenant monthly",
        BudgetCounter.UserDaily => "user daily",
        BudgetCounter.UserMonthly => "user monthly",
        _ => counter.ToString(),
    };

    private static BudgetCounter? ParseCounter(string? limit) => limit switch
    {
        "tenant daily" => BudgetCounter.TenantDaily,
        "tenant monthly" => BudgetCounter.TenantMonthly,
        "user daily" => BudgetCounter.UserDaily,
        "user monthly" => BudgetCounter.UserMonthly,
        nameof(BudgetCounter.TenantDaily) => BudgetCounter.TenantDaily,
        nameof(BudgetCounter.TenantMonthly) => BudgetCounter.TenantMonthly,
        nameof(BudgetCounter.UserDaily) => BudgetCounter.UserDaily,
        nameof(BudgetCounter.UserMonthly) => BudgetCounter.UserMonthly,
        _ => null,
    };

    internal static BudgetSubject? Resolve(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(OptionKey, out var value) == true && value is BudgetSubject subject ? subject : Current.Value;

    private sealed class Restore(BudgetSubject? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Current.Value = previous;
            }
        }
    }
}

/// <summary>Budget settings in the pipeline (registered in DI next to <see cref="ILlmBudget"/>).</summary>
public sealed class BudgetOptions
{
    /// <summary>
    /// Payer used when the call does not specify one (for example a limit for a whole test run or a batch process). Null = calls
    /// without a payer run without a budget.
    /// </summary>
    public BudgetSubject? DefaultSubject { get; set; }

    /// <summary>
    /// A model call without a payer (neither in the call, nor in the flow, nor in <see cref="DefaultSubject"/>) fails immediately with
    /// <see cref="InvalidOperationException"/> before the request goes to the provider, instead of silently running without a budget and
    /// without a tenant in the usage records. This catches a forgotten <see cref="ZiarnoContext"/> in background jobs, for chat models and
    /// for decision models from the configuration. With <see cref="DefaultSubject"/> there is always a payer, so this option then has no
    /// effect.
    /// </summary>
    public bool RequireSubject { get; set; }

    /// <summary>When a budget is configured, chat and embeddings require pricing before sending.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public bool RequirePricing { get; set; }
}

/// <summary>The budget counter that did not allow the call; corresponds to the fields of <see cref="BudgetLimits"/>.</summary>
public enum BudgetCounter
{
    /// <summary>Daily limit of the tenant (<see cref="BudgetLimits.TenantDaily"/>).</summary>
    TenantDaily,

    /// <summary>Monthly limit of the tenant (<see cref="BudgetLimits.TenantMonthly"/>).</summary>
    TenantMonthly,

    /// <summary>Daily limit of a user in the tenant (<see cref="BudgetLimits.UserDaily"/>).</summary>
    UserDaily,

    /// <summary>Monthly limit of a user in the tenant (<see cref="BudgetLimits.UserMonthly"/>).</summary>
    UserMonthly,
}

/// <summary>
/// Details of the exceeded budget in <see cref="LlmException.Budget"/>, for the application's own message in the user's language without
/// parsing the exception text. The payer identifiers are in <paramref name="Subject"/>; do not show them to other people.
/// </summary>
/// <param name="Subject">Payer from the reservation (tenant and user). A cost cap for a test run gives the payer of that run here.</param>
/// <param name="Counter">The counter that did not allow the call; null when a custom <see cref="ILlmBudget"/> implementation gave a name unknown to Ziarno.</param>
/// <param name="Spent">Spent in the counter's period (with pending reservations) before this call.</param>
/// <param name="Limit">The counter's limit.</param>
/// <param name="Currency">Currency of the counter and its limit (for example USD); a call with an estimate has the same one.</param>
/// <param name="EstimatedCost">Estimate of the rejected call.</param>
/// <param name="Task">Ziarno task (or kind of operation) from the reservation.</param>
/// <param name="Model">Ziarno model alias from the reservation.</param>
public sealed record BudgetExceededDetails(
    BudgetSubject Subject, BudgetCounter? Counter, decimal Spent, decimal Limit, string Currency, decimal EstimatedCost, string Task, string Model)
{
    /// <summary>Counter name from the exception text (for example "tenant daily"), including a name unknown to Ziarno given by the application's own budget.</summary>
    public string? CounterName { get; init; }

    /// <summary>Whether this is a user counter (daily or monthly); false means a tenant counter or an unknown one.</summary>
    public bool IsUserCounter => Counter is BudgetCounter.UserDaily or BudgetCounter.UserMonthly;

    /// <summary>Whether this is a monthly counter; false means a daily or an unknown one.</summary>
    public bool IsMonthly => Counter is BudgetCounter.TenantMonthly or BudgetCounter.UserMonthly;
}

/// <summary>Cost limits (in the currency of the model pricing); null = no limit.</summary>
public sealed record BudgetLimits(decimal? TenantDaily = null, decimal? TenantMonthly = null, decimal? UserDaily = null, decimal? UserMonthly = null);

/// <summary>
/// In-process memory budget, for tests, tools and single-instance applications. An application with several instances keeps the
/// counters in a database (its own <see cref="ILlmBudget"/> implementation). The limits are plain numbers, so a counter has one currency,
/// that of its first amount (a counter back at zero takes the currency of the next one). A counter with a limit refuses a call priced in
/// another currency with <see cref="LlmErrorKind.InvalidRequest"/>. A cost that is already incurred cannot be refused (a collected batch, a
/// restored reservation, a call without an estimate): it is kept in a separate sum of its own currency
/// (<see cref="Spent(string, string?, string)"/>), which the limit does not cover.
/// </summary>
public sealed class InMemoryLlmBudget(BudgetLimits limits, TimeProvider? time = null) : ILlmBudget
{
    private readonly Dictionary<(string Scope, string Tenant, string User, string Period), Counter> _spent = [];

    /// <summary>Pending reservations; anonymization clears the user, and the settlement then goes only to the tenant.</summary>
    private readonly Dictionary<Guid, (string Month, string Tenant, string? User, BudgetReservation Reservation, long ExpiresTicks)> _activeReservations = [];
    // After a month change only the open session keeps the state for a single settlement alive.
    private readonly ConditionalWeakTable<InMemoryState, BudgetSubject> _carried = new();
    private long _nextExpiry = long.MaxValue;
    private readonly Lock _lock = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private string _currentDay = "";

    private SubjectLimitsCache? _subjectLimitsCache;
    private BudgetThresholdOptions? _thresholdAlerts;
    private BudgetThresholdMonitor? _thresholdMonitor;
    private IBudgetThresholdObserver? _thresholdObserver;
    private Func<BudgetThresholdCrossing, CancellationToken, ValueTask>? _thresholdCallback;

    private bool HasThresholdSubscriber => _thresholdMonitor is not null && (_thresholdObserver is not null || _thresholdCallback is not null);

    /// <summary>Limits of a specific tenant (for example from its subscription plan); null = the default limits from the constructor.</summary>
    public Func<string, BudgetLimits?>? TenantLimits { get; init; }

    /// <summary>
    /// Optional notifications about crossed budget thresholds (for example 80% and 100% after settling the actual cost).
    /// They are raised outside the lock, based on confirmed settled spending.
    /// </summary>
    public BudgetThresholdOptions? ThresholdAlerts
    {
        get => _thresholdAlerts;
        init
        {
            if (value is not null)
            {
                _thresholdMonitor = value.CreateMonitor(_time);
                _thresholdObserver = value.Observer;
                _thresholdCallback = value.OnThresholdCrossed;
            }
            else
            {
                _thresholdMonitor = null;
                _thresholdObserver = null;
                _thresholdCallback = null;
            }

            _thresholdAlerts = value;
        }
    }

    /// <summary>
    /// Payer limits (tenant and user) read asynchronously from application data, for example an exception for a given person within a
    /// tenant: <c>(tenant-a, john) → UserDaily 5</c>, while the same John in <c>tenant-b</c> gets the limits of tenant B. Called before every
    /// reservation with the same payer as in the call (without a user, <see cref="BudgetSubject.User"/> is null). A null result falls through
    /// to <see cref="TenantLimits"/> and then to the constructor limits. The returned limits apply as a whole, including the tenant limits
    /// (<see cref="BudgetLimits.TenantDaily"/>, <see cref="BudgetLimits.TenantMonthly"/>), so return the same tenant limits for all users of
    /// one tenant. The result is cached per (tenant, user) for <see cref="SubjectLimitsCacheDuration"/>.
    /// </summary>
    public Func<BudgetSubject, CancellationToken, ValueTask<BudgetLimits?>>? SubjectLimits { get; init; }

    /// <summary>
    /// How long to remember the <see cref="SubjectLimits"/> result for a (tenant, user) pair; 30 s by default, <see cref="TimeSpan.Zero"/>
    /// disables the cache (the delegate runs on every reservation). A limit change in the application takes effect after this time at the
    /// latest, or immediately after <see cref="InvalidateLimits"/>.
    /// </summary>
    public TimeSpan SubjectLimitsCacheDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Forgets cached limits from <see cref="SubjectLimits"/> (for example after a limit change in an admin panel). Null: all of them; a payer
    /// without a user: the whole tenant with its users (their entries carry the tenant limits too); a payer with a user: that (tenant, user) pair.
    /// </summary>
    public void InvalidateLimits(BudgetSubject? subject = null) => _subjectLimitsCache?.Invalidate(subject);

    public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SubjectLimits is null
            ? ValueTask.FromResult(Reserve(request, TenantLimits?.Invoke(request.Subject.Tenant) ?? limits))
            : ReserveWithSubjectLimitsAsync(request, cancellationToken);
    }

    private async ValueTask<BudgetReservation> ReserveWithSubjectLimitsAsync(BudgetRequest request, CancellationToken cancellationToken)
    {
        var cache = LazyInitializer.EnsureInitialized(ref _subjectLimitsCache, () => new SubjectLimitsCache(SubjectLimits!, SubjectLimitsCacheDuration, _time));
        var effective = await cache.GetAsync(request.Subject, cancellationToken).ConfigureAwait(false)
            ?? TenantLimits?.Invoke(request.Subject.Tenant) ?? limits;
        return Reserve(request, effective);
    }

    private BudgetReservation Reserve(BudgetRequest request, BudgetLimits effective)
    {
        // The application's callback may wait for its data; it does not hold the counter lock and does not choose the period yet.
        lock (_lock)
        {
            // The period is chosen at the point where reservations are serialized, after waiting for the callback and for other reservations.
            var counters = Counters(request.Subject, effective);
            var estimate = Math.Max(0, request.EstimatedCost);

            // Currencies first: numbers of different currencies must not be compared, and the refusal names the real reason.
            foreach (var (key, max, name) in counters)
            {
                if (max is not null && (estimate > 0 || request.CostUnknown) && _spent.TryGetValue(key, out var counter) && !counter.Accepts(request.Currency))
                {
                    var currency = counter.Currency;
                    throw new LlmException(LlmErrorKind.InvalidRequest,
                        $"The '{LlmBudget.CounterName(name)}' budget counter already holds spending in {currency}, and model {request.Model} is priced in " +
                        $"{request.Currency}. A limit has one currency: give the priced models the same Pricing:Currency.",
                        providerCode: LlmException.BudgetCurrencyMismatchCode)
                    {
                        ModelAlias = request.Model,
                        ChatRecovery = ChatRecoveryMode.Stop,
                    };
                }
            }

            foreach (var (key, max, name) in counters)
            {
                // A counter in another currency gets here only with a zero estimate: it is checked in its own currency.
                var counter = _spent.GetValueOrDefault(key);
                var currency = counter is null || counter.Accepts(request.Currency) ? request.Currency : counter.Currency!;
                var spent = counter?.Spent(currency) ?? 0m;
                if (max is { } limit && !request.AlreadyIncurred && (spent >= limit || estimate > limit - spent))
                {
                    throw LlmBudget.Exceeded(request with { Currency = currency }, name, spent, limit);
                }
            }

            foreach (var (key, _, _) in counters)
            {
                if (!_spent.TryGetValue(key, out var counter))
                {
                    _spent[key] = counter = new Counter();
                }

                counter.Add(estimate, request.Currency, request.CostUnknown ? 1 : 0);
            }

            var id = Guid.NewGuid();
            var reservation = new BudgetReservation(request, new InMemoryState(id, counters.Select(c => (c.Key, c.Max, c.Name)).ToArray()));
            var expires = request.TimeToLive is { } ttl ? ExpiresAt(ttl) : long.MaxValue;
            _activeReservations[id] = (counters[1].Key.Period, request.Subject.Tenant, request.Subject.User, reservation, expires);
            return reservation;
        }
    }

    /// <summary>Spending of one counter in one period. Amounts of different currencies are never added up; the limit is in <see cref="Currency"/>.</summary>
    private sealed class Counter
    {
        private readonly Dictionary<string, (decimal Spent, decimal Settled)> _amounts = new(StringComparer.OrdinalIgnoreCase);
        private int _unknown;   // pending reservations without an estimate: their cost is still to come, so they already hold the currency

        /// <summary>
        /// Currency of the first amount or of the first reservation with an unknown cost; a counter that is back at zero and has no such reservation
        /// pending takes the currency of the next one.
        /// </summary>
        public string? Currency { get; private set; }

        /// <summary>Spending in the currency of the counter, with pending reservations.</summary>
        public decimal Total => Currency is null ? 0m : Spent(Currency);

        public decimal Spent(string currency) => _amounts.GetValueOrDefault(currency).Spent;

        /// <summary>Whether an amount in this currency can count against the limit.</summary>
        public bool Accepts(string currency) => IsFree || string.Equals(Currency, currency, StringComparison.OrdinalIgnoreCase);

        private bool IsFree => Total == 0m && _unknown == 0;

        /// <param name="delta">Change of the spending.</param>
        /// <param name="currency">Currency of the change.</param>
        /// <param name="unknown">1: a reservation with an unknown cost starts, -1: it ends, 0: an ordinary change.</param>
        public void Add(decimal delta, string currency, int unknown = 0)
        {
            if (IsFree && (delta > 0m || unknown > 0))
            {
                Currency = currency;
            }

            _unknown = Math.Max(0, _unknown + unknown);   // the counter may have been created anew after a person was deleted
            var amount = _amounts.GetValueOrDefault(currency);
            _amounts[currency] = amount with { Spent = Math.Max(0m, amount.Spent + delta) };
        }

        /// <summary>Adds a confirmed cost (for the alerts) and returns the sum in its currency.</summary>
        public decimal Settle(decimal cost, string currency)
        {
            var amount = _amounts.GetValueOrDefault(currency);
            _amounts[currency] = amount with { Settled = amount.Settled + cost };
            return amount.Settled + cost;
        }
    }

    public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
    {
        if (reservation.State is InMemoryState { Restored: true } restoredState && HasThresholdSubscriber && actualCost > 0m)
        {
            return SettleRestoredAsync(reservation, restoredState, actualCost);
        }

        var (_, crossings) = Settle(reservation, actualCost);
        return crossings is { Count: > 0 }
            ? BudgetThresholdMonitor.NotifyCrossingsAsync(crossings, _thresholdObserver, _thresholdCallback, logger: null, CancellationToken.None)
            : ValueTask.CompletedTask;
    }

    /// <summary>
    /// "Exactly once" gate within the process: remembers the most recently settled reservations (up to <see cref="SettledMemory"/> entries),
    /// so the same video handle collected a second time in this process does not charge the budget again. A gate between processes requires
    /// a budget implementation backed by a database.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    ValueTask<BudgetSettlement> ILlmBudget.SettleDurableAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
    {
        if (reservation.State is InMemoryState { Restored: true } restoredState && HasThresholdSubscriber && actualCost > 0m)
        {
            return SettleRestoredDurableAsync(reservation, restoredState, actualCost);
        }

        var (settlement, crossings) = Settle(reservation, actualCost);
        return crossings is { Count: > 0 }
            ? NotifyDurableCrossingsAsync(settlement, crossings)
            : ValueTask.FromResult(settlement);
    }

    private const int SettledMemory = 16_384;
    private readonly HashSet<Guid> _settledIds = [];
    private readonly Queue<Guid> _settledOrder = new();
    private readonly Dictionary<Guid, (string Tenant, string? User, bool Anonymized)> _expired = [];   // reservations given back; the user is null once deleted

    private (BudgetSettlement Settlement, IReadOnlyList<BudgetThresholdCrossing>? Crossings) Settle(
        BudgetReservation reservation, decimal actualCost, BudgetLimits? restoredLimits = null)
    {
        if (reservation.State is not InMemoryState state)
        {
            return (BudgetSettlement.Settled, null);
        }

        var normalizedActual = Math.Max(0, actualCost);
        var trackAlerts = HasThresholdSubscriber && normalizedActual > 0m;
        lock (_lock)
        {
            if (!state.Durable)
            {
                var request = reservation.Request;
                var chargeOnResponse = request is { CostUnknown: true, EstimatedCost: 0m };
                if (trackAlerts || chargeOnResponse) RefreshPeriods();

                // An ordinary reservation (chat, embeddings…): settled once, a second settlement does nothing. It takes no space in the memory of
                // settled identifiers (otherwise thousands of chat calls would push video handles out of it).
                var pendingNow = _activeReservations.Remove(state.Id, out var active);
                var withUser = active.User is not null;
                if (!pendingNow)
                {
                    if (!_carried.TryGetValue(state, out var carried)) return (BudgetSettlement.AlreadySettled, null);
                    _carried.Remove(state);
                    withUser = carried.User is not null;
                }

                // Keep the latest observed day for voice charges if the clock moves back over midnight.
                var closesUnknown = pendingNow && request.CostUnknown;
                if (chargeOnResponse && string.CompareOrdinal(_currentDay, state.Entries[0].Key.Period) > 0)
                {
                    if (closesUnknown)
                    {
                        Apply(state, 0m, 0m, request.Subject, request.Currency, false, null, withUser, closesUnknown: true);
                        closesUnknown = false;
                    }
                    if (normalizedActual == 0m) return (BudgetSettlement.Settled, null);

                    // The reservation only held the currency. The charge belongs to the day of the response.
                    var responseMonth = _currentDay[..7];
                    var entries = state.Entries.ToArray();
                    for (var i = 0; i < entries.Length; i++)
                    {
                        ref var entry = ref entries[i];
                        entry.Key.Period = entry.Name is BudgetCounter.UserDaily or BudgetCounter.TenantDaily ? _currentDay : responseMonth;
                        if ((withUser || entry.Key.Scope != "user") && !_spent.ContainsKey(entry.Key))
                            _spent.Add(entry.Key, new Counter());
                    }
                    state = state with { Entries = entries, DayClosed = false };
                }

                var crossings = Apply(
                    state,
                    normalizedActual - Math.Max(0, reservation.Request.EstimatedCost),
                    normalizedActual,
                    reservation.Request.Subject,
                    reservation.Request.Currency,
                    trackAlerts,
                    restoredLimits,
                    withUser,
                    closesUnknown);
                return (BudgetSettlement.Settled, crossings);
            }

            if (_settledIds.Contains(state.Id))
            {
                return (BudgetSettlement.AlreadySettled, null);
            }

            // The status of a late receipt must not depend on a counter read
            // or another reservation having happened since the deadline.
            var (day, month) = RefreshPeriods();
            _settledIds.Add(state.Id);
            _settledOrder.Enqueue(state.Id);
            while (_settledOrder.Count > SettledMemory)
            {
                _settledIds.Remove(_settledOrder.Dequeue());
            }

            // The reservation was pending: the estimate is already in the counters, so add the difference. Without it (the period was removed after
            // a change of month, or the process restarted) add the whole actual cost to the counters that still exist and to the tenant's counters
            // of the current periods. A missing user counter is not created: it may have been removed by anonymization.
            var pending = _activeReservations.Remove(state.Id, out var reserved);
            var userDeleted = pending ? reserved.User is null : _expired.TryGetValue(state.Id, out var expired) && expired.User is null;
            _expired.Remove(state.Id);
            if (!pending)
            {
                foreach (var (key, _, _) in state.Entries.Where(e => e.Key.Scope == "tenant" && (e.Key.Period == day || e.Key.Period == month)))
                {
                    _spent.TryAdd(key, new Counter());
                }
            }

            // A restored handle can have a different estimate at collection.
            // Replace exactly the amount and counters that were reserved here.
            var original = pending ? reserved.Reservation : reservation;
            var durableCrossings = Apply(
                (InMemoryState)original.State!,
                normalizedActual - (pending ? Math.Max(0, original.Request.EstimatedCost) : 0m),
                normalizedActual,
                original.Request.Subject,
                original.Request.Currency,
                trackAlerts,
                pending ? null : restoredLimits,
                withUser: !userDeleted,
                closesUnknown: pending && original.Request.CostUnknown);
            return (pending ? BudgetSettlement.Settled : BudgetSettlement.SettledWithoutReservation, durableCrossings);
        }
    }

    private IReadOnlyList<BudgetThresholdCrossing>? Apply(
        InMemoryState state,
        decimal delta,
        decimal actualCost,
        BudgetSubject subject,
        string currency,
        bool trackAlerts,
        BudgetLimits? restoredLimits,
        bool withUser,
        bool closesUnknown)
    {
        List<BudgetCounterSnapshot>? snapshots = null;
        foreach (var (key, max, counter) in state.Entries)
        {
            // Existing counters only (the reservation creates them). A missing one means that the user was anonymized during the call or that the
            // period was already removed after a change of day; settlement recreates neither the identifier nor the old period. A user anonymized
            // during the call may have new counters by now: the old reservation is not in them.
            if (_spent.TryGetValue(key, out var spending) && (withUser || key.Scope != "user"))
            {
                // A daily key can reappear when the clock moves back. The
                // new counter never held this estimate. A release costs zero,
                // while a receipt adds its full amount to the new counter.
                var reopened = state.DayClosed && counter is BudgetCounter.TenantDaily or BudgetCounter.UserDaily;
                // The retired reservation never bound a currency on the new day either.
                spending.Add(reopened ? actualCost : delta, currency, closesUnknown && !reopened ? -1 : 0);
                if (trackAlerts)
                {
                    var settled = spending.Settle(actualCost, currency);
                    var effectiveMax = max ?? ResolveRestoredLimit(counter, restoredLimits);
                    if (effectiveMax is > 0m && spending.Accepts(currency))
                    {
                        (snapshots ??= []).Add(new BudgetCounterSnapshot(counter, key.Period, settled, effectiveMax, currency));
                    }
                }
            }
        }

        // Evaluating thresholds inside _lock is serialized with AnonymizeUser, so an anonymized user does not come back to the monitor.
        return snapshots is { Count: > 0 } && _thresholdMonitor is not null
            ? _thresholdMonitor.Evaluate(subject, snapshots)
            : null;
    }

    private async ValueTask SettleRestoredAsync(BudgetReservation reservation, InMemoryState state, decimal actualCost) =>
        _ = await SettleRestoredDurableAsync(reservation, state, actualCost).ConfigureAwait(false);

    private async ValueTask<BudgetSettlement> SettleRestoredDurableAsync(BudgetReservation reservation, InMemoryState state, decimal actualCost)
    {
        var restoredLimits = await ResolveRestoredLimitsAsync(reservation.Request.Subject, state).ConfigureAwait(false);
        var (settlement, crossings) = Settle(reservation, actualCost, restoredLimits);
        if (crossings is { Count: > 0 })
        {
            await BudgetThresholdMonitor.NotifyCrossingsAsync(
                crossings, _thresholdObserver, _thresholdCallback, logger: null, CancellationToken.None).ConfigureAwait(false);
        }

        return settlement;
    }

    private async ValueTask<BudgetLimits> ResolveRestoredLimitsAsync(BudgetSubject subject, InMemoryState state)
    {
        var hasUserCounter = false;
        if (subject.User is not null)
        {
            lock (_lock)
            {
                foreach (var entry in state.Entries)
                {
                    if (entry.Key.Scope == "user" && _spent.ContainsKey(entry.Key))
                    {
                        hasUserCounter = true;
                        break;
                    }
                }
            }
        }

        // If the user's counters were removed (GDPR), do not call SubjectLimits with that user's identifier.
        var lookupSubject = hasUserCounter ? subject : new BudgetSubject(subject.Tenant);
        if (SubjectLimits is not null)
        {
            try
            {
                var cache = LazyInitializer.EnsureInitialized(
                    ref _subjectLimitsCache,
                    () => new SubjectLimitsCache(SubjectLimits, SubjectLimitsCacheDuration, _time));
                if (await cache.GetAsync(lookupSubject, CancellationToken.None).ConfigureAwait(false) is { } resolved)
                {
                    return resolved;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An error reading the limits must not interrupt the settlement or block alerts based on tenant/default limits.
            }
        }

        try
        {
            return TenantLimits?.Invoke(subject.Tenant) ?? limits;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return limits;
        }
    }

    private static decimal? ResolveRestoredLimit(BudgetCounter counter, BudgetLimits? restored) => restored is null
        ? null
        : counter switch
        {
            BudgetCounter.TenantDaily => restored.TenantDaily,
            BudgetCounter.TenantMonthly => restored.TenantMonthly,
            BudgetCounter.UserDaily => restored.UserDaily,
            BudgetCounter.UserMonthly => restored.UserMonthly,
            _ => null,
        };

    private async ValueTask<BudgetSettlement> NotifyDurableCrossingsAsync(
        BudgetSettlement settlement, IReadOnlyList<BudgetThresholdCrossing> crossings)
    {
        await BudgetThresholdMonitor.NotifyCrossingsAsync(
            crossings, _thresholdObserver, _thresholdCallback, logger: null, CancellationToken.None).ConfigureAwait(false);
        return settlement;
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    string? ILlmBudget.ExportDurableState(BudgetReservation reservation)
    {
        if (reservation.State is not InMemoryState { Entries.Length: >= 2 } state)
        {
            return null;
        }

        lock (_lock)
        {
            RefreshPeriods();
            if (_activeReservations.TryGetValue(state.Id, out var active))
            {
                // In-flight, unexported calls cannot expire. Schedule the first
                // expiry check only once the owner exports the reservation.
                state.Durable = true;
                _nextExpiry = Math.Min(_nextExpiry, active.ExpiresTicks);
            }
            else if (!state.Durable)
            {
                // An ordinary call already settled or left the current period.
                // Turning it into a durable handle now would allow a second charge.
                return null;
            }
        }

        return $"{state.Id:N}|{state.Entries[0].Key.Period}|{state.Entries[1].Key.Period}";
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    BudgetReservation? ILlmBudget.RestoreDurableReservation(BudgetRequest request, string durableState)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(durableState))
        {
            return null;
        }

        var parts = durableState.Split('|');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out var id) || parts[1].Length != 10 || parts[2].Length != 7)
        {
            return null;
        }

        lock (_lock)
        {
            // A mismatched payer would release one tenant's reservation and charge another.
            if (_activeReservations.TryGetValue(id, out var active)
                && active.Reservation.Request.Subject is var owner
                && (owner.Tenant != request.Subject.Tenant || owner.User != request.Subject.User))
            {
                return null;
            }

            // Expiry releases the estimate, not the payer association. Erasure removes the user but leaves the tenant.
            if (_expired.TryGetValue(id, out var expired) && (expired.Tenant != request.Subject.Tenant
                || (!expired.Anonymized && expired.User != request.Subject.User)))
            {
                return null;
            }
        }

        var day = parts[1];
        var month = parts[2];
        var entries = request.Subject.User is { } user
            ? new ((string, string, string, string) Key, decimal? Max, BudgetCounter Name)[]
            {
                (("tenant", request.Subject.Tenant, "", day), null, BudgetCounter.TenantDaily),
                (("tenant", request.Subject.Tenant, "", month), null, BudgetCounter.TenantMonthly),
                (("user", request.Subject.Tenant, user, day), null, BudgetCounter.UserDaily),
                (("user", request.Subject.Tenant, user, month), null, BudgetCounter.UserMonthly),
            }
            : [
                (("tenant", request.Subject.Tenant, "", day), null, BudgetCounter.TenantDaily),
                (("tenant", request.Subject.Tenant, "", month), null, BudgetCounter.TenantMonthly),
            ];
        return new BudgetReservation(request, new InMemoryState(id, entries, Restored: true) { Durable = true });
    }

    /// <summary>
    /// GDPR account deletion: removes the user's counters. The tenant's spending stays: the tenant counter is separate and has always
    /// included the costs of its users, also of calls in progress (their settlement will then go only to the tenant). Like the counters, this
    /// lasts as long as the instance: after a restart the budget starts from zero and does not remember the deletion, so settling a restored
    /// reservation of that user also charges the user's counter, if the same identifier has one again.
    /// </summary>
    /// <param name="tenant">Tenant, with its cost scopes (<see cref="BudgetTier.ForScope"/>); null means the user in all tenants.</param>
    /// <param name="user">User identifier from <see cref="BudgetSubject.User"/>.</param>
    /// <returns>Number of counters removed.</returns>
    public int AnonymizeUser(string? tenant, string user)
    {
        ArgumentException.ThrowIfNullOrEmpty(user);
        _subjectLimitsCache?.InvalidateUser(tenant, user);   // the user identifier does not stay in the limits cache
        lock (_lock)
        {
            var keys = _spent.Keys.Where(k => k.Scope == "user" && k.User == user && (tenant is null || BudgetTier.BelongsTo(k.Tenant, tenant))).ToList();
            foreach (var key in keys)
            {
                _spent.Remove(key);
            }

            foreach (var (id, active) in _activeReservations.Where(r => r.Value.User == user && (tenant is null || BudgetTier.BelongsTo(r.Value.Tenant, tenant))).ToList())
            {
                _activeReservations[id] = active with { User = null };
            }

            foreach (var (state, subject) in _carried.Where(r => r.Value.User == user && (tenant is null || BudgetTier.BelongsTo(r.Value.Tenant, tenant))).ToList())
            {
                _carried.AddOrUpdate(state, subject with { User = null });
            }

            foreach (var (id, expired) in _expired.Where(r => r.Value.User == user && (tenant is null || BudgetTier.BelongsTo(r.Value.Tenant, tenant))).ToList())
            {
                _expired[id] = (expired.Tenant, null, true);
            }

            // Inside _lock (after removing from _spent): a later Settle sees that the user key is missing and does not add it to the monitor again.
            _thresholdMonitor?.AnonymizeUser(tenant, user);
            return keys.Count;
        }
    }

    /// <summary>
    /// The tenant's spending in the current day and month (with pending reservations), each in the currency of its counter; a cost in
    /// another currency is not included (<see cref="Spent(string, string?, string)"/>).
    /// </summary>
    public (decimal Today, decimal ThisMonth) Spent(string tenant)
    {
        lock (_lock)
        {
            var (day, month) = RefreshPeriods();
            return (_spent.GetValueOrDefault(("tenant", tenant, "", day))?.Total ?? 0m, _spent.GetValueOrDefault(("tenant", tenant, "", month))?.Total ?? 0m);
        }
    }

    /// <summary>
    /// Spending of a user in a tenant in the current day and month (with pending reservations). The counter belongs to the (tenant, user)
    /// pair, so the same person in another tenant has separate spending and the result does not reveal spending in other tenants.
    /// </summary>
    public (decimal Today, decimal ThisMonth) Spent(string tenant, string user)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentException.ThrowIfNullOrEmpty(user);
        lock (_lock)
        {
            var (day, month) = RefreshPeriods();
            return (_spent.GetValueOrDefault(("user", tenant, user, day))?.Total ?? 0m, _spent.GetValueOrDefault(("user", tenant, user, month))?.Total ?? 0m);
        }
    }

    /// <summary>
    /// Spending in one currency in the current day and month (with pending reservations), also when the counter and its limit are in another
    /// currency. <paramref name="user"/> null means the whole tenant.
    /// </summary>
    public (decimal Today, decimal ThisMonth) Spent(string tenant, string? user, string currency)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentException.ThrowIfNullOrEmpty(currency);
        lock (_lock)
        {
            var (day, month) = RefreshPeriods();
            var scope = user is null ? "tenant" : "user";
            return (_spent.GetValueOrDefault((scope, tenant, user ?? "", day))?.Spent(currency) ?? 0m,
                _spent.GetValueOrDefault((scope, tenant, user ?? "", month))?.Spent(currency) ?? 0m);
        }
    }

    // Tenant and user are separate in the key: concatenated text "tenant/branch" + "john" would collide with "tenant" + "branch/john".
    private List<((string Scope, string Tenant, string User, string Period) Key, decimal? Max, BudgetCounter Name)> Counters(BudgetSubject subject, BudgetLimits effective)
    {
        var (day, month) = RefreshPeriods();
        var counters = new List<((string, string, string, string), decimal?, BudgetCounter)>
        {
            (("tenant", subject.Tenant, "", day), effective.TenantDaily, BudgetCounter.TenantDaily),
            (("tenant", subject.Tenant, "", month), effective.TenantMonthly, BudgetCounter.TenantMonthly),
        };
        if (subject.User is { } user)
        {
            counters.Add((("user", subject.Tenant, user, day), effective.UserDaily, BudgetCounter.UserDaily));
            counters.Add((("user", subject.Tenant, user, month), effective.UserMonthly, BudgetCounter.UserMonthly));
        }

        return counters;
    }

    /// <summary>After a change of day, removes the counters of finished periods (the dictionary does not grow endlessly in a long-running process).</summary>
    private void PurgeOldPeriods(string day)
    {
        if (string.CompareOrdinal(day, _currentDay) <= 0)
        {
            return;   // the same day, or a clock set back over midnight: the counters of the newer day must stay
        }

        var month = day[..7];
        if (!_currentDay.StartsWith(month, StringComparison.Ordinal))
        {
            _expired.Clear();   // the counters of their month go away below, so a late settlement no longer finds the user
        }

        _currentDay = day;
        foreach (var key in _spent.Keys.Where(k => k.Period != day && k.Period != month).ToList())
        {
            _spent.Remove(key);
        }

        foreach (var (id, active) in _activeReservations.Where(kv => kv.Value.Month != month).ToList())
        {
            if (active.Reservation is { Request: { CostUnknown: true, EstimatedCost: 0m }, State: InMemoryState { Durable: false } state })
                _carried.Add(state, new BudgetSubject(active.Tenant, active.User));
            _activeReservations.Remove(id);
        }

        // A clock correction can recreate yesterday's key. Its new balance
        // does not contain any estimates from the counter just retired.
        foreach (var active in _activeReservations.Values)
        {
            if (active.Reservation.State is InMemoryState state && state.Entries[0].Key.Period != day)
            {
                state.DayClosed = true;
            }
        }
    }

    private long ExpiresAt(TimeSpan timeToLive)
    {
        var now = _time.GetUtcNow().UtcTicks;
        return timeToLive.Ticks >= DateTimeOffset.MaxValue.UtcTicks - now ? long.MaxValue : now + timeToLive.Ticks;
    }

    /// <summary>
    /// Gives back the estimate of durable reservations nobody collected in time; a handle collected later is charged in full. A reservation
    /// without durable state is settled by the call that made it.
    /// </summary>
    private void ReleaseExpired(long now)
    {
        if (now < _nextExpiry)
        {
            return;
        }

        foreach (var (id, active) in _activeReservations.Where(r => r.Value.ExpiresTicks <= now).ToList())
        {
            if (active.Reservation is { State: InMemoryState { Durable: true } state, Request: var request })
            {
                _activeReservations.Remove(id);
                _expired[id] = (active.Tenant, active.User, active.User is null && request.Subject.User is not null);

                Apply(state, -Math.Max(0, request.EstimatedCost), 0m, request.Subject, request.Currency, trackAlerts: false, null,
                    withUser: active.User is not null, closesUnknown: request.CostUnknown);
            }
        }

        _nextExpiry = _activeReservations.Values
            .Where(active => active.Reservation.State is InMemoryState { Durable: true })
            .Select(active => active.ExpiresTicks)
            .DefaultIfEmpty(long.MaxValue).Min();
    }

    // Called with _lock held. Use one instant for the deadline and both
    // period keys so a read spanning midnight cannot mix two snapshots.
    private (string Day, string Month) RefreshPeriods()
    {
        var now = _time.GetLocalNow();
        var day = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        PurgeOldPeriods(day);
        ReleaseExpired(now.UtcTicks);
        return (day, day[..7]);
    }

    private sealed record InMemoryState(
        Guid Id,
        ((string Scope, string Tenant, string User, string Period) Key, decimal? Max, BudgetCounter Name)[] Entries,
        bool Restored = false)
    {
        /// <summary>A reservation with durable state (exported or restored), settled through the memory of settled identifiers.</summary>
        public bool Durable { get; set; }
        public bool DayClosed { get; set; }
    }
}
