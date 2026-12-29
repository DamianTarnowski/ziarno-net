using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Ziarno.Budgets;

namespace Ziarno.Usage.PostgreSql;

/// <summary>Settings of the budget kept in PostgreSQL.</summary>
public sealed class PostgresBudgetOptions
{
    public string ConnectionString { get; set; } = "";

    /// <summary>The schema with the budget tables; it can be the same as for the usage table.</summary>
    public string Schema { get; set; } = "ziarno_usage";

    /// <summary>
    /// The currency of limits and costs. The tables do not store it, so a call priced in another currency is refused, and every instance on one schema
    /// must use the same value.
    /// </summary>
    public string Currency { get; set; } = "USD";

    /// <summary>The default limits; a null field means no limit.</summary>
    public BudgetLimits Limits { get; set; } = new();

    /// <summary>Limits of one tenant, for example from its plan; null falls back to <see cref="Limits"/>.</summary>
    public Func<string, BudgetLimits?>? TenantLimits { get; set; }

    /// <summary>
    /// Limits of a payer (a tenant, or a user in a tenant) read from the application's own data. Called before each reservation and outside the
    /// transaction. Null falls back to <see cref="TenantLimits"/> and then <see cref="Limits"/>. The returned limits apply as a whole, including the
    /// tenant's, so return the same <see cref="BudgetLimits.TenantDaily"/> and <see cref="BudgetLimits.TenantMonthly"/> for every user of a tenant.
    /// The result is cached for <see cref="SubjectLimitsCacheDuration"/> in each instance. An exception is not cached and ends the reservation, also
    /// with <see cref="FailOpen"/>. The delegate is read once, when the budget is created.
    /// </summary>
    public Func<BudgetSubject, CancellationToken, ValueTask<BudgetLimits?>>? SubjectLimits { get; set; }

    /// <summary>
    /// How long to remember the result of <see cref="SubjectLimits"/>: 30 seconds by default, <see cref="TimeSpan.Zero"/> to ask every time. A changed
    /// limit applies after this time at the latest, or at once after <see cref="PostgresLlmBudget.InvalidateLimits"/>.
    /// </summary>
    public TimeSpan SubjectLimitsCacheDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The time zone in which a day and a month begin, the same in every instance; UTC by default.</summary>
    public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Utc;

    /// <summary>
    /// How long an unsettled reservation counts towards the limit. When a process dies during a call, its tenant does not stay blocked until the end
    /// of the day.
    /// </summary>
    public TimeSpan ReservationTtl { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long the database remembers that a durable reservation (a video collected later by its <c>zv1:…</c> handle) was settled. A handle collected
    /// after that would be charged a second time, so keep this longer than the application keeps handles.
    /// </summary>
    public TimeSpan SettlementRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// What to do when the database is unavailable during a reservation: false (the default) fails the model call, because money matters more; true lets
    /// the call through without a budget and logs a warning.
    /// </summary>
    public bool FailOpen { get; set; }

    /// <summary>
    /// Optional notifications about crossed thresholds, for example 80% and 100%, sent after the settlement is committed. An error in the callback
    /// never undoes a settlement. Each instance remembers separately which thresholds it has reported, so with several instances the callback may
    /// get the same crossing more than once. Read once, when the budget is created.
    /// </summary>
    public BudgetThresholdOptions? ThresholdAlerts { get; set; }
}

/// <summary>What <see cref="PostgresLlmBudget.AnonymizeUserAsync"/> removed.</summary>
/// <param name="Counters">Counters of the user, for every day and month in the database.</param>
/// <param name="Reservations">Open reservations of the user; those of the tenant for the same calls stay.</param>
public sealed record BudgetAnonymization(int Counters, int Reservations);

/// <summary>
/// A budget shared by many instances of an application: spending of tenants and users for each day and month, and open reservations with an expiry
/// time. A reservation locks the counter rows, always in the same order, so calls made at once by several instances cannot exceed a limit.
/// Settling replaces the reservation with the actual cost. The reservation of a process that died stops counting after
/// <see cref="PostgresBudgetOptions.ReservationTtl"/>, and settling it later still charges the actual cost. A settlement that hits a break in the
/// work of the database waits in a queue and is written when the database returns. Create the tables with <see cref="EnsureCreatedAsync"/>.
/// </summary>
public sealed partial class PostgresLlmBudget : ILlmBudget, IAsyncDisposable
{
    private readonly PostgresBudgetOptions _options;
    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly string _s;
    private long _reservations;

    /// <summary>The longest that a repeated attempt may take inside a call; a longer break goes to the queue.</summary>
    private static readonly TimeSpan QuickRetryLimit = TimeSpan.FromSeconds(2);

    public PostgresLlmBudget(PostgresBudgetOptions options, TimeProvider? time = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Currency);
        if (!Identifier().IsMatch(options.Schema))
        {
            throw new ArgumentException($"Invalid schema name '{options.Schema}' (allowed: lower-case letters, digits, _).", nameof(options));
        }

        if (options.ReservationTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ReservationTtl must be positive.");
        }

        if (options.SettlementRetention <= TimeSpan.Zero || options.SettlementRetention > TimeSpan.FromDays(3650))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "SettlementRetention must be positive and at most 3650 days.");
        }

        if (options.SubjectLimitsCacheDuration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "SubjectLimitsCacheDuration must not be negative.");
        }

        _options = options;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _s = options.Schema;
        _subjectLimits = options.SubjectLimits is { } subjectLimits ? new SubjectLimitsCache(subjectLimits, options.SubjectLimitsCacheDuration, _time) : null;
        if (options.ThresholdAlerts is { } alerts)
        {
            _thresholdMonitor = alerts.CreateMonitor(_time);
            _thresholdObserver = alerts.Observer;
            _thresholdCallback = alerts.OnThresholdCrossed;
        }
        _dataSource = new NpgsqlSlimDataSourceBuilder(options.ConnectionString).EnableTransportSecurity().EnableArrays().Build();
    }

    private readonly SubjectLimitsCache? _subjectLimits;
    private readonly BudgetThresholdMonitor? _thresholdMonitor;
    private readonly IBudgetThresholdObserver? _thresholdObserver;
    private readonly Func<BudgetThresholdCrossing, CancellationToken, ValueTask>? _thresholdCallback;

    private bool HasThresholdSubscriber => _thresholdMonitor is not null && (_thresholdObserver is not null || _thresholdCallback is not null);

    /// <summary>
    /// Forgets the cached limits from <see cref="PostgresBudgetOptions.SubjectLimits"/> in this instance, for example after a limit was changed: null
    /// for all payers, a payer without a user for the whole tenant with its users, a payer with a user for that user only. Other instances read the new
    /// limit after <see cref="PostgresBudgetOptions.SubjectLimitsCacheDuration"/>.
    /// </summary>
    public void InvalidateLimits(BudgetSubject? subject = null) => _subjectLimits?.Invalidate(subject);

    /// <summary>
    /// Creates the schema and the tables; several instances may start at once. When everything exists it runs no DDL, so a role that may only read and
    /// write rows passes. When something is missing and the role may not create it, throws <see cref="InvalidOperationException"/> with the list and
    /// the script for the owner (<see cref="GetSchemaScript"/>); the database error is the inner exception.
    /// </summary>
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        var state = await PostgresSchemaCheck.InspectAsync(_dataSource, _s, BudgetTables, BudgetIndexes, cancellationToken).ConfigureAwait(false);
        if (state.Missing.Count == 0)
        {
            return;
        }

        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock(hashtext('ziarno.budget.{_s}'));\n" + SchemaDdl(), connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            // The owner may have been creating the schema under the same lock, so check again once it is released.
            await PostgresSchemaCheck.WaitForLockAsync(_dataSource, $"ziarno.budget.{_s}", cancellationToken).ConfigureAwait(false);
            state = await PostgresSchemaCheck.InspectAsync(_dataSource, _s, BudgetTables, BudgetIndexes, cancellationToken).ConfigureAwait(false);
            if (state.Missing.Count == 0)
            {
                return;
            }

            throw new InvalidOperationException(PostgresSchemaCheck.OwnerRequired(
                "The budget", _s, state, ex, GetSchemaScript(state.Role), "PostgresLlmBudget.GetSchemaScript"), ex);
        }
    }

    /// <summary>
    /// The script for the owner of the schema: the same commands as in <see cref="EnsureCreatedAsync"/>, safe to run again, in one transaction. It runs
    /// nothing by itself.
    /// </summary>
    /// <param name="grantTo">The application role that gets rights to the rows, without ownership; null leaves out <c>GRANT</c>.</param>
    public string GetSchemaScript(string? grantTo = null)
    {
        var grants = grantTo is null ? "" : $"""
            GRANT USAGE ON SCHEMA {_s} TO {PostgresSchemaCheck.QuoteRole(grantTo)};
            GRANT SELECT, INSERT, UPDATE, DELETE ON {_s}.llm_budget_spent, {_s}.llm_budget_reservations, {_s}.llm_budget_settlements TO {PostgresSchemaCheck.QuoteRole(grantTo)};

            """;
        return $"-- Ziarno, the budget in schema {_s}: a script for the owner of the schema, safe to run again.\nBEGIN;\n"
            + $"SELECT pg_advisory_xact_lock(hashtext('ziarno.budget.{_s}'));\n{SchemaDdl()}\n{grants}COMMIT;\n";
    }

    private static readonly string[] BudgetTables = ["llm_budget_spent", "llm_budget_reservations", "llm_budget_settlements"];

    private static readonly string[] BudgetIndexes = ["llm_budget_reservations_key", "llm_budget_reservations_expires", "llm_budget_settlements_settled_at"];

    /// <summary>The commands shared by <see cref="EnsureCreatedAsync"/> and <see cref="GetSchemaScript"/>, without the advisory lock.</summary>
    private string SchemaDdl() => $"""
            {PostgresSchemaCheck.CreateSchemaSql(_s)}
            CREATE TABLE IF NOT EXISTS {_s}.llm_budget_spent (
                scope text NOT NULL, tenant text NOT NULL, user_id text NOT NULL, period text NOT NULL,
                spent numeric NOT NULL DEFAULT 0,
                PRIMARY KEY (scope, tenant, user_id, period));
            CREATE TABLE IF NOT EXISTS {_s}.llm_budget_reservations (
                id uuid NOT NULL, scope text NOT NULL, tenant text NOT NULL, user_id text NOT NULL, period text NOT NULL,
                amount numeric NOT NULL, expires_at timestamptz NOT NULL,
                PRIMARY KEY (id, scope, tenant, user_id, period));
            CREATE INDEX IF NOT EXISTS llm_budget_reservations_key ON {_s}.llm_budget_reservations (scope, tenant, user_id, period, expires_at);
            CREATE INDEX IF NOT EXISTS llm_budget_reservations_expires ON {_s}.llm_budget_reservations (expires_at);
            CREATE TABLE IF NOT EXISTS {_s}.llm_budget_settlements (
                id uuid PRIMARY KEY, amount numeric NOT NULL, settled_at timestamptz NOT NULL);
            CREATE INDEX IF NOT EXISTS llm_budget_settlements_settled_at ON {_s}.llm_budget_settlements (settled_at);
            """;

    public async ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckCurrency(request, request.EstimatedCost > 0 || request.CostUnknown);

        // Limits before the connection and the transaction: the application's delegate may wait for its own database and must not hold the counters.
        var counters = Counters(request.Subject, await LimitsAsync(request.Subject, cancellationToken).ConfigureAwait(false));
        var id = Guid.NewGuid();
        var estimate = Math.Max(0, request.EstimatedCost);   // a negative estimate would lower the sum of reservations
        try
        {
            DateTimeOffset expires;
            try
            {
                expires = await ReserveOnceAsync(request, counters, id, estimate, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when ((PostgresOutage.Is(ex) || IsConflict(ex)) && !cancellationToken.IsCancellationRequested)
            {
                // After a restart of the database the first query meets a dead pooled connection and the second a new one. The repeated attempt has the same
                // identifier and removes its own reservation first, so after a COMMIT without an answer the estimate does not count twice.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(QuickRetryLimit);
                try
                {
                    expires = await ReserveOnceAsync(request, counters, id, estimate, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    ExceptionDispatchInfo.Throw(ex);
                    throw;
                }
                catch (LlmException)
                {
                    // Refused on the second attempt: the first may have been committed without an answer, and the caller gets no reservation to release.
                    await SettleAsync(new BudgetReservation(request, new Reservation(id, counters, _time.GetUtcNow() + _options.ReservationTtl)), 0m, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
            }

            if (Interlocked.Increment(ref _reservations) % 500 == 0)
            {
                await CleanupAsync().ConfigureAwait(false);
            }

            return new BudgetReservation(request, new Reservation(id, counters, expires));
        }
        catch (Exception ex) when (_options.FailOpen && IsUnavailable(ex))
        {
            _logger?.LogWarning(ex, "Budget: the database is unavailable; the call to {Model} for {Tenant} runs without a budget (FailOpen)", request.Model, request.Subject.Tenant);
            return new BudgetReservation(request);
        }
    }

    /// <summary>The tables have no currency column, so an amount in another currency cannot be stored. Zero is the same in each of them.</summary>
    private void CheckCurrency(BudgetRequest request, bool charged)
    {
        if (charged && !string.Equals(request.Currency, _options.Currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new LlmException(LlmErrorKind.InvalidRequest,
                $"The budget counts costs in {_options.Currency}, but {request.Model} is priced in {request.Currency}. A budget has one currency.",
                providerCode: LlmException.BudgetCurrencyMismatchCode)
            {
                ModelAlias = request.Model,
                ChatRecovery = ChatRecoveryMode.Stop,
            };
        }
    }

    private async Task<DateTimeOffset> ReserveOnceAsync(BudgetRequest request, List<Counter> counters, Guid id, decimal estimate, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // READ COMMITTED explicitly: the new snapshot after the lock depends on this level, not on the settings of the server.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        if (request.Subject.User is { } user)
        {
            await LockUserAsync(connection, transaction, user, shared: true, cancellationToken).ConfigureAwait(false);
        }

        var now = _time.GetUtcNow();
        foreach (var counter in counters)
        {
            // Locks the counter, so reservations of this tenant go one at a time, also from other instances. It must be a separate query: in one query with
            // FOR UPDATE the sum of reservations would use the snapshot from before the wait and miss the transaction it waited for (12 reservations passed
            // a limit of 10 in a test).
            await using (var lockRow = new NpgsqlCommand($"""
                INSERT INTO {_s}.llm_budget_spent (scope, tenant, user_id, period) VALUES (@scope, @tenant, @user, @period) ON CONFLICT DO NOTHING;
                SELECT 1 FROM {_s}.llm_budget_spent
                WHERE scope = @scope AND tenant = @tenant AND user_id = @user AND period = @period
                FOR UPDATE;
                """, connection, transaction))
            {
                Bind(lockRow, counter);
                await lockRow.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // A new query after the lock has a new snapshot and sees the settlements and reservations of the previous transactions.
            await using var usage = new NpgsqlCommand($"""
                DELETE FROM {_s}.llm_budget_reservations
                    WHERE scope = @scope AND tenant = @tenant AND user_id = @user AND period = @period AND (expires_at <= @now OR id = @id);
                SELECT round(s.spent + coalesce((SELECT sum(r.amount) FROM {_s}.llm_budget_reservations r
                    WHERE r.scope = s.scope AND r.tenant = s.tenant AND r.user_id = s.user_id AND r.period = s.period AND r.expires_at > @now), 0), 18)
                FROM {_s}.llm_budget_spent s
                WHERE s.scope = @scope AND s.tenant = @tenant AND s.user_id = @user AND s.period = @period;
                """, connection, transaction);
            Bind(usage, counter);
            usage.Parameters.AddWithValue("now", now);
            usage.Parameters.AddWithValue("id", id);
            var used = (decimal)(await usage.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;

            // An exhausted limit, or a limit of 0, also stops a call estimated at zero. Refusing a cost already incurred would not undo it.
            if (!request.AlreadyIncurred && counter.Max is { } limit && ExceedsLimit(used, estimate, limit))
            {
                // Without the token: the time limit of the repeated attempt would turn a refusal into a database failure, and FailOpen lets those through.
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw LlmBudget.Exceeded(request with { Currency = _options.Currency }, counter.Name, used, limit);
            }
        }

        var ttl = request.TimeToLive is { } customTtl && customTtl > TimeSpan.Zero ? customTtl : _options.ReservationTtl;
        foreach (var counter in counters)
        {
            await using var reserve = new NpgsqlCommand($"""
                INSERT INTO {_s}.llm_budget_reservations (id, scope, tenant, user_id, period, amount, expires_at)
                VALUES (@id, @scope, @tenant, @user, @period, @amount, @expires)
                """, connection, transaction);
            Bind(reserve, counter);
            reserve.Parameters.AddWithValue("id", id);
            reserve.Parameters.AddWithValue("amount", estimate);
            reserve.Parameters.AddWithValue("expires", now + ttl);
            await reserve.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Without cancellation: a reservation committed in the database but not returned to the caller would hang until it expires.
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return now + ttl;
    }

    internal static bool ExceedsLimit(decimal used, decimal estimate, decimal limit)
    {
        if (used >= limit)
        {
            return true;
        }

        if (used >= 0m)
        {
            return estimate > limit - used;
        }

        try
        {
            return checked(used + estimate) > limit;
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    /// <summary>
    /// Settles a reservation, also after a cancelled call. A broken connection is tried once more at once; when the database is still away, the
    /// settlement goes to a background queue and this method returns without an exception, so the answer is not held up. The cost reaches the counters
    /// when the database returns, at most once, also after a COMMIT without an answer. <see cref="Unsettled"/> counts the amounts given up.
    /// </summary>
    public async ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) =>
        _ = await SettleCoreAsync(reservation, actualCost).ConfigureAwait(false);

    /// <summary>
    /// Settles a durable reservation exactly once between processes: the same transaction charges the cost and inserts a mark with the identifier of
    /// the reservation. A process that loses gets <see cref="BudgetSettlement.AlreadySettled"/> and charges nothing. The actual cost is charged also when
    /// the reservation has already expired. A broken connection is tried once more; when the database is still away, the caller gets the error.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    ValueTask<BudgetSettlement> ILlmBudget.SettleDurableAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) =>
        SettleCoreAsync(reservation, actualCost, throwOnOutage: true);

    // A durable reservation uses neither FailOpen nor the queue: a settlement without the mark would let the handle be charged again, while collecting
    // the result can be repeated later. The caller gets the database error.
    private async ValueTask<BudgetSettlement> SettleCoreAsync(BudgetReservation reservation, decimal actualCost, bool throwOnOutage = false)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        if (reservation.State is not Reservation state)
        {
            return BudgetSettlement.Settled;   // a reservation without a budget (FailOpen)
        }

        if (reservation.Request is not { Subject: { } subject } || !MatchesSubject(state, subject))
        {
            throw new InvalidOperationException("The reservation does not match the payer of this budget.");
        }

        var cost = Math.Max(0, actualCost);
        CheckCurrency(reservation.Request, cost > 0);
        state.Begin(_time.GetUtcNow());
        if (!throwOnOutage && TryDefer(reservation, state, cost, error: null))
        {
            return BudgetSettlement.Settled;
        }

        // The caller's token is ignored: a cancelled call must be settled too.
        Exception error;
        try
        {
            return await SettleAndNotifyAsync(reservation, state, cost, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (PostgresOutage.Is(ex))
        {
            error = ex;
        }
        catch (Exception ex) when (!throwOnOutage && _options.FailOpen && IsUnavailable(ex))
        {
            LogAbandoned(reservation.Request, cost, "the database is unavailable (FailOpen)", ex);
            return BudgetSettlement.Settled;
        }

        // After a restart of the database the first query meets a dead pooled connection and the second a new one, hence one quick repeat.
        using (var limit = new CancellationTokenSource(QuickRetryLimit))
        {
            try
            {
                return await SettleAndNotifyAsync(reservation, state, cost, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (PostgresOutage.Is(ex) || ex is OperationCanceledException)
            {
                _logger?.LogDebug(ex, "Budget: the quick repeat of a settlement failed");
            }
            catch (Exception ex) when (!throwOnOutage && _options.FailOpen && IsUnavailable(ex))
            {
                LogAbandoned(reservation.Request, cost, "the database is unavailable (FailOpen)", ex);
                return BudgetSettlement.Settled;
            }
        }

        if (!throwOnOutage)
        {
            if (TryDefer(reservation, state, cost, error))
            {
                return BudgetSettlement.Settled;
            }

            if (_options.FailOpen)
            {
                LogAbandoned(reservation.Request, cost, "the settlement queue is full or closed", error);
                return BudgetSettlement.Settled;
            }
        }

        ExceptionDispatchInfo.Throw(error);
        return default;
    }

    private async Task<BudgetSettlement> SettleAndNotifyAsync(BudgetReservation reservation, Reservation state, decimal cost, CancellationToken cancellationToken)
    {
        var (settlement, updated) = await SettleInDatabaseAsync(reservation, state, cost, cancellationToken).ConfigureAwait(false);
        await NotifyThresholdsAsync(reservation, state, updated, CancellationToken.None).ConfigureAwait(false);
        return settlement;
    }

    private async Task<(BudgetSettlement Settlement, List<(Counter Counter, decimal Spent)>? Updated)> SettleInDatabaseAsync(
        BudgetReservation reservation, Reservation state, decimal cost, CancellationToken cancellationToken)
    {
        var captureSnapshots = HasThresholdSubscriber && cost > 0m;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var (settlement, updated) = await SettleOnceAsync(reservation.Request, state, cost, captureSnapshots, cancellationToken).ConfigureAwait(false);
                return (settlement, settlement == BudgetSettlement.AlreadySettled ? null : updated);
            }
            catch (PostgresException ex) when (IsConflict(ex) && attempt < 3)
            {
                _logger?.LogDebug(ex, "Budget: settlement repeated ({SqlState})", ex.SqlState);
            }
        }
    }

    // The cost is already written: an error while reading the limits of the tenant must not look like a failed settlement.
    private BudgetLimits FallbackLimits(string tenant)
    {
        try
        {
            return _options.TenantLimits?.Invoke(tenant) ?? _options.Limits;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger?.LogWarning(ex, "Budget: could not read TenantLimits to check the thresholds of {Tenant}", tenant);
            return _options.Limits;
        }
    }

    // Threshold notifications stay outside the transaction, the repeated attempts and FailOpen.
    private async Task NotifyThresholdsAsync(BudgetReservation reservation, Reservation state, List<(Counter Counter, decimal Spent)>? updated, CancellationToken cancellationToken)
    {
        var subject = reservation.Request.Subject;
        if (updated is { Count: > 0 } && _thresholdMonitor is not null)
        {
            BudgetLimits? restoredLimits = null;
            if (state.Restored)
            {
                // No user row at UPDATE means the user was removed, and SubjectLimits must not be called with that identifier.
                var hasUserRow = updated.Any(u => u.Counter.Scope == UserScope);
                var lookupSubject = hasUserRow ? subject : new BudgetSubject(subject.Tenant);
                try
                {
                    restoredLimits = await LimitsAsync(lookupSubject, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger?.LogWarning(ex, "Budget: could not read SubjectLimits to check the thresholds of {Tenant}", subject.Tenant);
                    restoredLimits = FallbackLimits(subject.Tenant);
                }
            }

            var currency = reservation.Request.Currency;
            List<BudgetCounterSnapshot>? snapshots = null;
            foreach (var (counter, spent) in updated)
            {
                var limit = ResolveCounterLimit(counter, restoredLimits);
                if (limit is > 0m)
                {
                    (snapshots ??= []).Add(new BudgetCounterSnapshot(counter.Name, counter.Period, spent, limit, currency));
                }
            }

            if (snapshots is { Count: > 0 })
            {
                _ = await _thresholdMonitor.EvaluateAndNotifyAsync(
                    subject, snapshots, _thresholdObserver, _thresholdCallback, _logger, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    string? ILlmBudget.ExportDurableState(BudgetReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        if (reservation.State is not Reservation { Counters.Count: >= 2 } state
            || reservation.Request?.Subject is not { } subject
            || !MatchesSubject(state, subject))
        {
            return null;
        }

        // From now on another process may settle the reservation too, so every settlement of it goes through the mark. The fingerprint detects a payer or
        // a period mixed up by mistake; it is not a signature. Ownership and settling once are checked by the database.
        var day = state.Counters[0].Period;
        var month = state.Counters[1].Period;
        state.MarkExported();
        return $"{state.Id:N}|{day}|{month}|{HandleFingerprint(state.Id, day, month, subject)}";
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    BudgetReservation? ILlmBudget.RestoreDurableReservation(BudgetRequest request, string durableState)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckCurrency(request, request.EstimatedCost > 0 || request.CostUnknown);
        if (request.Subject is null || string.IsNullOrEmpty(request.Subject.Tenant) || string.IsNullOrWhiteSpace(durableState))
        {
            return null;
        }

        var parts = durableState.Split('|');
        if (parts.Length != 4
            || !Guid.TryParseExact(parts[0], "N", out var id)
            || id == Guid.Empty
            || !DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDay)
            || parts[2].Length != 7
            || !DateOnly.TryParseExact(parts[2] + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedMonth)
            || parsedDay.Year != parsedMonth.Year
            || parsedDay.Month != parsedMonth.Month)
        {
            return null;
        }

        var (day, month) = (parts[1], parts[2]);
        if (!string.Equals(parts[3], HandleFingerprint(id, day, month, request.Subject), StringComparison.Ordinal))
        {
            return null;
        }

        var counters = new List<Counter>
        {
            new("tenant", request.Subject.Tenant, "", day, null, BudgetCounter.TenantDaily),
            new("tenant", request.Subject.Tenant, "", month, null, BudgetCounter.TenantMonthly),
        };
        if (request.Subject.User is { } user)
        {
            counters.Add(new(UserScope, request.Subject.Tenant, user, day, null, BudgetCounter.UserDaily));
            counters.Add(new(UserScope, request.Subject.Tenant, user, month, null, BudgetCounter.UserMonthly));
        }

        return new BudgetReservation(request, new Reservation(id, counters, default, Restored: true));
    }

    // Locks in the same order as for a reservation: counter rows first, then reservations. The reverse order deadlocked with a reservation that was
    // removing expired rows.
    //
    // A connection broken before COMMIT was sent means a certain rollback, so the next attempt runs like the first. After COMMIT was sent the result is
    // unknown (Reservation.CommitSent): the next attempt waits on the counters until the previous transaction ends and then looks for its trace, the
    // rows of the reservation or the mark of a durable one.
    private async Task<(BudgetSettlement Settlement, List<(Counter Counter, decimal Spent)>? Updated)> SettleOnceAsync(
        BudgetRequest request, Reservation state, decimal actual, bool captureSnapshots, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        if (state.Counters.FirstOrDefault(c => c.Scope == UserScope) is { } userCounter)
        {
            await LockUserAsync(connection, transaction, userCounter.User, shared: true, cancellationToken).ConfigureAwait(false);
        }

        List<(Counter Counter, decimal Spent)>? updatedRows = null;
        List<(Counter Counter, decimal Spent)>? lockedRows = null;
        if (state.SettleByMark || state.CommitSent)
        {
            foreach (var counter in state.Counters)
            {
                await using var lockRow = new NpgsqlCommand(counter.Scope == UserScope
                    ? $"""
                      SELECT round(spent, 18) FROM {_s}.llm_budget_spent
                      WHERE scope = @scope AND tenant = @tenant AND user_id = @user AND period = @period
                      FOR UPDATE;
                      """
                    : $"""
                      INSERT INTO {_s}.llm_budget_spent (scope, tenant, user_id, period) VALUES (@scope, @tenant, @user, @period) ON CONFLICT DO NOTHING;
                      SELECT round(spent, 18) FROM {_s}.llm_budget_spent
                      WHERE scope = @scope AND tenant = @tenant AND user_id = @user AND period = @period
                      FOR UPDATE;
                      """, connection, transaction);
                Bind(lockRow, counter);
                if (await lockRow.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is decimal locked && WantsSnapshot(counter))
                {
                    (lockedRows ??= []).Add((counter, locked));
                }
            }
        }

        if (state.SettleByMark)
        {
            var tenant = state.Counters[0].Tenant;
            var day = state.Counters[0].Period;
            var month = state.Counters[1].Period;
            var user = state.Counters.FirstOrDefault(c => c.Scope == UserScope)?.User;
            var userMismatch = user is null
                ? $"scope = '{UserScope}'"
                : $"(scope = '{UserScope}' AND user_id <> @user)";

            // Checks the owner and the period of an open reservation before the mark is inserted, so nobody settles a reservation of another tenant, user or
            // period. A user removed in the meantime has no rows here, and such a reservation can still be settled.
            await using (var ownership = new NpgsqlCommand($"""
                SELECT 1 FROM {_s}.llm_budget_reservations
                WHERE id = @id AND (tenant <> @tenant OR {userMismatch} OR period NOT IN (@day, @month))
                LIMIT 1
                """, connection, transaction))
            {
                ownership.Parameters.AddWithValue("id", state.Id);
                ownership.Parameters.AddWithValue("tenant", tenant);
                ownership.Parameters.AddWithValue("day", day);
                ownership.Parameters.AddWithValue("month", month);
                if (user is not null)
                {
                    ownership.Parameters.AddWithValue("user", user);
                }

                if (await ownership.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                {
                    await transaction.RollbackAsync().ConfigureAwait(false);
                    throw new InvalidOperationException("The budget reservation belongs to another payer or period.");
                }
            }

            // Exactly once between processes: a second process waits for the locked counters, or for the uncommitted mark, and then meets a conflict and
            // charges nothing.
            await using (var mark = new NpgsqlCommand($"""
                INSERT INTO {_s}.llm_budget_settlements (id, amount, settled_at) VALUES (@id, @actual, @now)
                ON CONFLICT (id) DO NOTHING
                """, connection, transaction))
            {
                mark.Parameters.AddWithValue("id", state.Id);
                mark.Parameters.AddWithValue("actual", actual);
                mark.Parameters.AddWithValue("now", state.StartedAt);
                if (await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                {
                    // A mark with our amount and start time is our own COMMIT whose answer was lost. "Settled elsewhere" would make the caller skip the usage record.
                    var ours = state is { CommitSent: true, Confirmed: false } && await IsOurMarkAsync().ConfigureAwait(false);
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    state.Confirmed |= ours;
                    return ours ? (BudgetSettlement.Settled, lockedRows) : (BudgetSettlement.AlreadySettled, null);
                }
            }

            int deleted;
            var userMatch = user is null
                ? $"scope <> '{UserScope}'"
                : $"(scope <> '{UserScope}' OR user_id = @user)";
            await using (var release = new NpgsqlCommand(
                $"DELETE FROM {_s}.llm_budget_reservations WHERE id = @id AND tenant = @tenant AND period IN (@day, @month) AND {userMatch}",
                connection, transaction))
            {
                release.Parameters.AddWithValue("id", state.Id);
                release.Parameters.AddWithValue("tenant", tenant);
                release.Parameters.AddWithValue("day", day);
                release.Parameters.AddWithValue("month", month);
                if (user is not null)
                {
                    release.Parameters.AddWithValue("user", user);
                }

                deleted = await release.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // The actual cost always reaches the counters: no reservation row (expired or cleaned up) only means that there is nothing to release. The user's
            // counter is only updated: no row means that the user was removed.
            foreach (var counter in state.Counters)
            {
                var wantReturn = WantsSnapshot(counter);
                await using var spend = new NpgsqlCommand($"""
                    UPDATE {_s}.llm_budget_spent SET spent = spent + @actual
                    WHERE scope = @scope AND tenant = @tenant AND user_id = @user AND period = @period{(wantReturn ? "\nRETURNING round(spent, 18)" : "")}
                    """, connection, transaction);
                Bind(spend, counter);
                spend.Parameters.AddWithValue("actual", actual);
                if (wantReturn)
                {
                    if (await spend.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is decimal updated)
                    {
                        (updatedRows ??= []).Add((counter, updated));
                    }
                }
                else
                {
                    await spend.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            state.CommitSent = true;
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            state.Confirmed = true;
            return (deleted > 0 ? BudgetSettlement.Settled : BudgetSettlement.SettledWithoutReservation, updatedRows);
        }

        if (state.CommitSent)
        {
            // Rows of the tenant, because those of the user may have been removed. Before they expire only a settlement deletes them, in the transaction that
            // charges the cost, so they exist exactly when the cost was not charged.
            await using var gate = new NpgsqlCommand(
                $"DELETE FROM {_s}.llm_budget_reservations WHERE id = @id AND tenant = @tenant AND scope = 'tenant'", connection, transaction);
            gate.Parameters.AddWithValue("id", state.Id);
            gate.Parameters.AddWithValue("tenant", state.Counters[0].Tenant);
            if (await gate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                var proven = state.Confirmed || _time.GetUtcNow() < state.ExpiresAt;
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                if (!proven)
                {
                    // Another call may also have cleaned up an expired reservation, so it is unknown whether the cost is in the counters.
                    LogAbandoned(request, actual, "the result of COMMIT is unknown and the reservation has expired, so the cost may or may not have been charged", null);
                }

                state.Confirmed |= proven;
                return (BudgetSettlement.Settled, proven ? lockedRows : null);
            }
        }

        foreach (var counter in state.Counters)
        {
            var wantReturn = WantsSnapshot(counter);
            // The user's counter is only updated: the reservation creates the row, so no row means that the user was removed during the call, and settling
            // must not bring the identifier back. The tenant's counter is inserted when needed.
            await using var spend = new NpgsqlCommand(counter.Scope == UserScope
                ? $"""
                  UPDATE {_s}.llm_budget_spent SET spent = spent + @actual
                  WHERE scope = @scope AND tenant = @tenant AND user_id = @user AND period = @period{(wantReturn ? "\nRETURNING round(spent, 18)" : "")}
                  """
                : $"""
                  INSERT INTO {_s}.llm_budget_spent (scope, tenant, user_id, period, spent) VALUES (@scope, @tenant, @user, @period, @actual)
                  ON CONFLICT (scope, tenant, user_id, period) DO UPDATE SET spent = {_s}.llm_budget_spent.spent + @actual{(wantReturn ? "\nRETURNING round(spent, 18)" : "")}
                  """, connection, transaction);
            Bind(spend, counter);
            spend.Parameters.AddWithValue("actual", actual);
            if (wantReturn)
            {
                if (await spend.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is decimal updated)
                {
                    (updatedRows ??= []).Add((counter, updated));
                }
            }
            else
            {
                await spend.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await using (var release = new NpgsqlCommand($"DELETE FROM {_s}.llm_budget_reservations WHERE id = @id AND tenant = @tenant", connection, transaction))
        {
            release.Parameters.AddWithValue("id", state.Id);
            release.Parameters.AddWithValue("tenant", state.Counters[0].Tenant);
            await release.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        state.CommitSent = true;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        state.Confirmed = true;
        return (BudgetSettlement.Settled, updatedRows);

        bool WantsSnapshot(Counter counter) => captureSnapshots && (state.Restored || counter.Max is > 0m);

        async Task<bool> IsOurMarkAsync()
        {
            await using var read = new NpgsqlCommand(
                $"SELECT count(*) FROM {_s}.llm_budget_settlements WHERE id = @id AND amount = @actual AND settled_at = @now", connection, transaction);
            read.Parameters.AddWithValue("id", state.Id);
            read.Parameters.AddWithValue("actual", actual);
            read.Parameters.AddWithValue("now", state.StartedAt);
            return await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is 1L;
        }
    }

    private static decimal? ResolveCounterLimit(Counter counter, BudgetLimits? restoredLimits) =>
        counter.Max ?? restoredLimits switch
        {
            null => null,
            _ => counter.Name switch
            {
                BudgetCounter.TenantDaily => restoredLimits.TenantDaily,
                BudgetCounter.TenantMonthly => restoredLimits.TenantMonthly,
                BudgetCounter.UserDaily => restoredLimits.UserDaily,
                BudgetCounter.UserMonthly => restoredLimits.UserMonthly,
                _ => null,
            },
        };

    // Reservations of dead processes from past periods, which no later reservation of the same key would remove. Rows locked by a reservation in progress
    // are skipped: waiting for them while holding others could end in a deadlock.
    private async Task CleanupAsync()
    {
        try
        {
            await using var command = _dataSource.CreateCommand($"""
                WITH old AS (SELECT ctid FROM {_s}.llm_budget_reservations WHERE expires_at < @before FOR UPDATE SKIP LOCKED)
                DELETE FROM {_s}.llm_budget_reservations r USING old WHERE r.ctid = old.ctid;
                DELETE FROM {_s}.llm_budget_settlements WHERE settled_at < @settledBefore;
                """);
            command.Parameters.AddWithValue("before", _time.GetUtcNow() - TimeSpan.FromHours(1));
            command.Parameters.AddWithValue("settledBefore", _time.GetUtcNow() - _options.SettlementRetention);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            _logger?.LogDebug(ex, "Budget: could not clean up expired reservations; it will be tried again");
        }
    }

    /// <summary>What a tenant has spent today and this month, settled and reserved.</summary>
    public Task<(decimal Today, decimal ThisMonth)> SpentAsync(string tenant, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return SpentCoreAsync("tenant", tenant, "", cancellationToken);
    }

    /// <summary>
    /// What many tenants have spent today and this month, settled and reserved, in one query. Every given tenant is in the result, with 0 when it spent
    /// nothing.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, (decimal Today, decimal ThisMonth)>> SpentByTenantsAsync(
        IEnumerable<string> tenants, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tenant in tenants)
        {
            ArgumentNullException.ThrowIfNull(tenant);
            if (seen.Add(tenant))
            {
                distinct.Add(tenant);
            }
        }

        var result = new Dictionary<string, (decimal Today, decimal ThisMonth)>(distinct.Count, StringComparer.Ordinal);
        if (distinct.Count == 0)
        {
            return result;
        }

        foreach (var tenant in distinct)
        {
            result[tenant] = (0m, 0m);
        }

        var utcNow = _time.GetUtcNow();
        var (day, month) = Periods(utcNow);
        var tenantArray = distinct.ToArray();
        await using var command = _dataSource.CreateCommand($"""
            SELECT t.tenant, p.period,
                   round(coalesce(s.spent, 0) + coalesce(r.reserved, 0), 18)
            FROM unnest(@tenants::text[]) AS t(tenant)
            CROSS JOIN (VALUES (@day), (@month)) AS p(period)
            LEFT JOIN {_s}.llm_budget_spent s
                ON s.scope = 'tenant' AND s.tenant = t.tenant AND s.user_id = '' AND s.period = p.period
            LEFT JOIN (
                SELECT tenant, period, sum(amount) AS reserved
                FROM {_s}.llm_budget_reservations
                WHERE scope = 'tenant' AND user_id = '' AND tenant = ANY(@tenants::text[]) AND period IN (@day, @month) AND expires_at > @now
                GROUP BY tenant, period
            ) r ON r.tenant = t.tenant AND r.period = p.period
            """);
        command.Parameters.Add(new NpgsqlParameter<string[]>("tenants", tenantArray) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        command.Parameters.AddWithValue("day", day);
        command.Parameters.AddWithValue("month", month);
        command.Parameters.AddWithValue("now", utcNow);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var tenant = reader.GetString(0);
            var period = reader.GetString(1);
            var amount = reader.GetDecimal(2);
            var current = result[tenant];
            result[tenant] = period == day ? (amount, current.ThisMonth) : (current.Today, amount);
        }

        return result;
    }

    /// <summary>
    /// What a user of a tenant has spent today and this month, settled and reserved. The same user in another tenant has a separate counter. After
    /// <see cref="AnonymizeUserAsync"/> it is zero.
    /// </summary>
    /// <param name="tenant">The tenant, as in <see cref="BudgetSubject.Tenant"/>.</param>
    /// <param name="user">The user, as in <see cref="BudgetSubject.User"/>.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public Task<(decimal Today, decimal ThisMonth)> SpentAsync(string tenant, string user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentException.ThrowIfNullOrEmpty(user);
        return SpentCoreAsync(UserScope, tenant, user, cancellationToken);
    }

    private async Task<(decimal Today, decimal ThisMonth)> SpentCoreAsync(string scope, string tenant, string user, CancellationToken cancellationToken)
    {
        var (day, month) = Periods();
        await using var command = _dataSource.CreateCommand($"""
            SELECT p.period, round(coalesce(s.spent, 0) + coalesce((SELECT sum(r.amount) FROM {_s}.llm_budget_reservations r
                   WHERE r.scope = @scope AND r.tenant = @tenant AND r.user_id = @user AND r.period = p.period AND r.expires_at > @now), 0), 18)
            FROM (VALUES (@day), (@month)) AS p(period)
            LEFT JOIN {_s}.llm_budget_spent s ON s.scope = @scope AND s.tenant = @tenant AND s.user_id = @user AND s.period = p.period
            """);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("day", day);
        command.Parameters.AddWithValue("month", month);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        decimal today = 0, thisMonth = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.GetString(0) == day)
            {
                today = reader.GetDecimal(1);
            }
            else
            {
                thisMonth = reader.GetDecimal(1);
            }
        }

        return (today, thisMonth);
    }

    /// <summary>
    /// Removes a user when an account is deleted: the counters for every period and the open reservations. Spending of the tenant stays, because each
    /// cost is written separately for the tenant, and a call still running is charged to the tenant when it ends, without bringing the user back. Waits
    /// for reservations and settlements in progress in every instance. Safe to repeat. A new call by the user creates new counters, so stop the user's
    /// calls first.
    /// </summary>
    /// <param name="tenant">The user's tenant with its cost scopes (<see cref="BudgetTier.ForScope"/>); null for the user in every tenant.</param>
    /// <param name="userId">The user, as in <see cref="BudgetSubject.User"/>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public async Task<BudgetAnonymization> AnonymizeUserAsync(string? tenant, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        var filter = tenant is null ? "" : " AND tenant = ANY(@tenants)";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
                await LockUserAsync(connection, transaction, userId, shared: false, cancellationToken).ConfigureAwait(false);
                var tenants = tenant is null ? [] : await UserTenantsAsync(connection, transaction, tenant, userId, cancellationToken).ConfigureAwait(false);
                var counters = await DeleteAsync($"DELETE FROM {_s}.llm_budget_spent WHERE scope = '{UserScope}' AND user_id = @user{filter}").ConfigureAwait(false);
                var reservations = await DeleteAsync($"DELETE FROM {_s}.llm_budget_reservations WHERE scope = '{UserScope}' AND user_id = @user{filter}").ConfigureAwait(false);
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                _subjectLimits?.InvalidateUser(tenant, userId);   // the identifier does not stay in the cache of limits
                _thresholdMonitor?.AnonymizeUser(tenant, userId);   // nor in the memory of threshold notifications
                return new BudgetAnonymization(counters, reservations);

                async Task<int> DeleteAsync(string sql)
                {
                    await using var command = new NpgsqlCommand(sql, connection, transaction);
                    command.Parameters.AddWithValue("user", userId);
                    if (tenant is not null)
                    {
                        command.Parameters.Add(new NpgsqlParameter<string[]>("tenants", tenants) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
                    }

                    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (PostgresException ex) when (IsConflict(ex) && attempt < 3)
            {
                _logger?.LogDebug(ex, "Budget: removal of a user repeated ({SqlState})", ex.SqlState);
            }
        }
    }

    /// <summary>
    /// The tenant itself and those of its cost scopes in which the user has counters or reservations. Call it under the exclusive lock of the user, so
    /// that no new one appears meanwhile.
    /// </summary>
    private async Task<string[]> UserTenantsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string tenant, string user, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT tenant FROM {_s}.llm_budget_spent
                WHERE scope = '{UserScope}' AND user_id = @user AND (tenant = @tenant OR tenant LIKE 'scope:%')
            UNION
            SELECT tenant FROM {_s}.llm_budget_reservations
                WHERE scope = '{UserScope}' AND user_id = @user AND (tenant = @tenant OR tenant LIKE 'scope:%')
            """, connection, transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("user", user);
        var tenants = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.GetString(0) is var key && BudgetTier.BelongsTo(key, tenant))
            {
                tenants.Add(key);
            }
        }

        return [.. tenants];
    }

    /// <summary>
    /// Whether the database is unavailable (connection, timeout, server error), which <see cref="PostgresBudgetOptions.FailOpen"/> covers. An error that
    /// will not pass by itself is not: class 22 (text that cannot be stored, such as U+0000 in a payer), 28 (login), 3D (no database), 3F (no schema),
    /// 42 (no rights, no table), and a refusal of the driver, such as a missing password. Otherwise the budget would silently stop counting.
    /// </summary>
    private static bool IsUnavailable(Exception error) =>
        error is PostgresException postgres
            ? postgres.SqlState is not (['2', '2' or '8', ..] or ['3', 'D' or 'F', ..] or ['4', '2', ..])
            : PostgresOutage.Is(error);

    /// <summary>A deadlock or a serialization failure: the server rolled everything back, so the operation can run again.</summary>
    private static bool IsConflict(Exception error) => error is PostgresException { SqlState: "40P01" or "40001" };

    private const string UserScope = "user";

    /// <summary>
    /// An advisory lock on the user until the end of the transaction: shared for reservations and settlements, which do not block each other, and
    /// exclusive for removing the user. The key leaves out the tenant, because a user can be removed from every tenant at once.
    /// </summary>
    private async Task LockUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string user, bool shared, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {(shared ? "pg_advisory_xact_lock_shared" : "pg_advisory_xact_lock")}(hashtext(@scope), hashtext(@user))", connection, transaction);
        command.Parameters.AddWithValue("scope", "ziarno.budget.user." + _s);
        command.Parameters.AddWithValue("user", user);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Limits of a payer: <see cref="PostgresBudgetOptions.SubjectLimits"/>, then <see cref="PostgresBudgetOptions.TenantLimits"/>, then <see cref="PostgresBudgetOptions.Limits"/>.</summary>
    private async ValueTask<BudgetLimits> LimitsAsync(BudgetSubject subject, CancellationToken cancellationToken) =>
        (_subjectLimits is null ? null : await _subjectLimits.GetAsync(subject, cancellationToken).ConfigureAwait(false))
        ?? _options.TenantLimits?.Invoke(subject.Tenant) ?? _options.Limits;

    // The order is fixed, so locks are always taken in the same order.
    private List<Counter> Counters(BudgetSubject subject, BudgetLimits effective)
    {
        var (day, month) = Periods();
        var counters = new List<Counter>
        {
            new("tenant", subject.Tenant, "", day, effective.TenantDaily, BudgetCounter.TenantDaily),
            new("tenant", subject.Tenant, "", month, effective.TenantMonthly, BudgetCounter.TenantMonthly),
        };
        if (subject.User is { } user)
        {
            counters.Add(new(UserScope, subject.Tenant, user, day, effective.UserDaily, BudgetCounter.UserDaily));
            counters.Add(new(UserScope, subject.Tenant, user, month, effective.UserMonthly, BudgetCounter.UserMonthly));
        }

        return counters;
    }

    private (string Day, string Month) Periods() => Periods(_time.GetUtcNow());

    private (string Day, string Month) Periods(DateTimeOffset utcNow)
    {
        var now = TimeZoneInfo.ConvertTime(utcNow, _options.TimeZone);
        return (now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), now.ToString("yyyy-MM", CultureInfo.InvariantCulture));
    }

    private static void Bind(NpgsqlCommand command, Counter counter)
    {
        command.Parameters.AddWithValue("scope", counter.Scope);
        command.Parameters.AddWithValue("tenant", counter.Tenant);
        command.Parameters.AddWithValue("user", counter.User);
        command.Parameters.AddWithValue("period", counter.Period);
    }

    private static bool MatchesSubject(Reservation state, BudgetSubject? subject)
    {
        if (subject is null || state.Counters.Count < 2)
        {
            return false;
        }

        var stateUser = state.Counters.FirstOrDefault(c => c.Scope == UserScope)?.User;
        return string.Equals(state.Counters[0].Tenant, subject.Tenant, StringComparison.Ordinal)
            && string.Equals(stateUser, subject.User, StringComparison.Ordinal);
    }

    internal static string HandleFingerprint(Guid id, string day, string month, BudgetSubject subject)
    {
        var framed = string.Create(CultureInfo.InvariantCulture,
            $"{id:N}|{day}|{month}|{subject.Tenant.Length}:{subject.Tenant}{subject.User?.Length ?? -1}:{subject.User}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(framed)));
    }

    private sealed record Counter(string Scope, string Tenant, string User, string Period, decimal? Max, BudgetCounter Name);

    private sealed record Reservation(Guid Id, IReadOnlyList<Counter> Counters, DateTimeOffset ExpiresAt, bool Restored = false)
    {
        private int _exported;

        /// <summary>
        /// COMMIT of the settlement was sent, so the cost may have been charged despite an error. It is kept on the reservation and not in one call, because
        /// the caller may settle again too (<see cref="CompositeLlmBudget"/> after an error in one tier).
        /// </summary>
        public bool CommitSent { get; set; }

        /// <summary>Whether the settlement uses the mark; decided before the first COMMIT, so that a repeated attempt looks for the same trace.</summary>
        public bool SettleByMark { get; private set; }

        /// <summary>
        /// The settlement waits in the queue of postponed ones or is being written from it. Changed under the lock of the queue. Another call with the same
        /// reservation then has nothing to add: a second entry would report the cost twice, and a write beside the queue could charge it twice.
        /// </summary>
        public bool Queued { get; set; }

        /// <summary>When the settlement began, to the microsecond as in the database; written in the mark.</summary>
        public DateTimeOffset StartedAt { get; private set; }

        /// <summary>This settlement is confirmed; another call with the same reservation charges nothing.</summary>
        public bool Confirmed { get; set; }

        public void Begin(DateTimeOffset now)
        {
            if (!CommitSent && !Queued)
            {
                (SettleByMark, StartedAt) = (Durable, now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)));
            }
        }

        /// <summary>The reservation was exported to a durable handle (<see cref="ILlmBudget.ExportDurableState"/>).</summary>
        public void MarkExported() => Volatile.Write(ref _exported, 1);

        /// <summary>A reservation that more than one process can settle, so it is settled with the mark.</summary>
        public bool Durable => Restored || Volatile.Read(ref _exported) == 1;
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}\\z")]
    private static partial Regex Identifier();
}
