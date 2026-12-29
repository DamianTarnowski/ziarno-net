using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Ziarno.Budgets;

namespace Ziarno.Usage.Sqlite;

/// <summary>Settings of a budget kept in a SQLite file. Everything that uses the file must have the same currency and time zone.</summary>
[Experimental(ZiarnoDiagnostics.UsageSqlite)]
public sealed class SqliteBudgetOptions
{
    public required string FilePath { get; init; }
    public int BusyTimeoutSeconds { get; init; } = 5;

    /// <summary>The one currency of the budget. A call priced in another currency is refused before it is sent.</summary>
    public string Currency { get; init; } = "USD";

    /// <summary>The time zone in which a day and a month begin.</summary>
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>After this time a reservation that nobody settled, for example after a crash, stops counting against the limit.</summary>
    public TimeSpan ReservationLifetime { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Limits of every payer, unless <see cref="SubjectLimits"/> returns other ones.</summary>
    public BudgetLimits Limits { get; init; } = new();

    /// <summary>Limits of one payer, for example from the plan of the tenant; null means <see cref="Limits"/>.</summary>
    public Func<BudgetSubject, CancellationToken, ValueTask<BudgetLimits?>>? SubjectLimits { get; init; }

    /// <summary>
    /// Optional notifications when settled spending passes a threshold, for example 80% and 100% of a limit. They run outside the SQLite
    /// transaction, so a failing receiver never reverts a settlement.
    /// </summary>
    public BudgetThresholdOptions? ThresholdAlerts { get; init; }
}

/// <summary>
/// A budget in a SQLite file that survives a restart and can be shared by processes on one machine. One transaction checks the limits and
/// stores the reservation. Amounts are stored as decimal text and summed in decimal. A reservation is settled once, also after it has expired.
/// Call <see cref="EnsureCreatedAsync"/> when the application starts.
/// </summary>
[Experimental(ZiarnoDiagnostics.UsageSqlite)]
public sealed class SqliteLlmBudget : ILlmBudget
{
    private const string HandlePrefix = "sq1:";
    private readonly string _connectionString;
    private readonly SqliteBudgetOptions _settings;
    private readonly TimeProvider _time;
    private readonly Lock _writeGate;
    private readonly BudgetThresholdMonitor? _thresholdMonitor;
    private readonly IBudgetThresholdObserver? _thresholdObserver;
    private readonly Func<BudgetThresholdCrossing, CancellationToken, ValueTask>? _thresholdCallback;

    private bool HasThresholdSubscriber => _thresholdMonitor is not null && (_thresholdObserver is not null || _thresholdCallback is not null);

    public SqliteLlmBudget(SqliteBudgetOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Currency);
        ArgumentNullException.ThrowIfNull(options.TimeZone);
        ArgumentNullException.ThrowIfNull(options.Limits);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ReservationLifetime, TimeSpan.Zero);
        _settings = options;
        _time = time ?? TimeProvider.System;
        if (options.ThresholdAlerts is { } alerts)
        {
            _thresholdMonitor = alerts.CreateMonitor(_time);
            _thresholdObserver = alerts.Observer;
            _thresholdCallback = alerts.OnThresholdCrossed;
        }
        _connectionString = SqliteUsageFile.ConnectionString(options.FilePath, options.BusyTimeoutSeconds);
        _writeGate = SqliteUsageFile.WriteGate(options.FilePath);
    }

    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        using var connection = Open(cancellationToken);
        using var gate = _writeGate.EnterScope();
        using (var wal = SqliteUsageFile.Command(connection, "PRAGMA journal_mode=WAL;"))
        {
            wal.ExecuteScalar();
        }

        using var transaction = connection.BeginTransaction(deferred: false);
        using (var schema = SqliteUsageFile.Command(connection, Schema, transaction))
        {
            schema.ExecuteNonQuery();
        }

        using (var configure = SqliteUsageFile.Command(connection, """
            INSERT INTO ziarno_budget_config(id, currency, time_zone)
            VALUES(1, $currency, $zone) ON CONFLICT(id) DO NOTHING;
            """, transaction))
        {
            configure.Parameters.AddWithValue("$currency", _settings.Currency);
            configure.Parameters.AddWithValue("$zone", _settings.TimeZone.Id);
            configure.ExecuteNonQuery();
        }

        using (var config = SqliteUsageFile.Command(connection, "SELECT currency, time_zone FROM ziarno_budget_config WHERE id = 1;", transaction))
        using (var row = config.ExecuteReader())
        {
            if (!row.Read() || row.GetString(0) != _settings.Currency || row.GetString(1) != _settings.TimeZone.Id)
            {
                throw new InvalidOperationException("The existing SQLite budget has another currency or time zone.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return Task.CompletedTask;
    }

    public async ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
    {
        ValidateRequest(request, request is { EstimatedCost: > 0 } or { CostUnknown: true });
        cancellationToken.ThrowIfCancellationRequested();
        var limits = _settings.SubjectLimits is { } lookup
            ? await lookup(request.Subject, cancellationToken).ConfigureAwait(false) ?? _settings.Limits
            : _settings.Limits;
        var lifetime = request.TimeToLive ?? _settings.ReservationLifetime;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        using var connection = Open(cancellationToken);
        using var gate = _writeGate.EnterScope();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _time.GetUtcNow();
        var (day, month) = Periods(now);
        var amount = Math.Max(0m, request.EstimatedCost);
        var counted = request with { Currency = _settings.Currency };   // the refusal shows the spending and the limit in the currency of the counter
        var reservations = new BudgetWindow(connection, transaction, request.Subject.Tenant, now, cancellationToken);
        Check(reservations, counted, null, day, monthly: false, limits.TenantDaily, BudgetCounter.TenantDaily, amount);
        Check(reservations, counted, null, month, monthly: true, limits.TenantMonthly, BudgetCounter.TenantMonthly, amount);
        if (request.Subject.User is { } user)
        {
            Check(reservations, counted, user, day, monthly: false, limits.UserDaily, BudgetCounter.UserDaily, amount);
            Check(reservations, counted, user, month, monthly: true, limits.UserMonthly, BudgetCounter.UserMonthly, amount);
        }

        var reservation = new Reservation(Guid.NewGuid(), request.Subject, limits);
        using var write = SqliteUsageFile.Command(connection, """
            INSERT INTO ziarno_budget_reservation (id, tenant, user_id, day, month, estimate, expires_ticks)
            VALUES ($id, $tenant, $user, $day, $month, $estimate, $expires);
            """, transaction);
        write.Parameters.AddWithValue("$id", reservation.Id.ToString("N"));
        write.Parameters.AddWithValue("$tenant", request.Subject.Tenant);
        write.Parameters.AddWithValue("$user", (object?)request.Subject.User ?? DBNull.Value);
        write.Parameters.AddWithValue("$day", day);
        write.Parameters.AddWithValue("$month", month);
        write.Parameters.AddWithValue("$estimate", amount.ToString(CultureInfo.InvariantCulture));
        write.Parameters.AddWithValue("$expires", (now + lifetime).UtcTicks);
        write.ExecuteNonQuery();
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return new BudgetReservation(request, reservation);
    }

    public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
    {
        var (settlement, snapshots) = Settle(reservation, actualCost);
        return NotifyIfCrossedAsync(settlement, reservation, snapshots);
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    string? ILlmBudget.ExportDurableState(BudgetReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        return reservation.State is Reservation state && state.Payer == reservation.Request.Subject
            ? HandlePrefix + state.Id.ToString("N") + ":" + SubjectFingerprint(state.Payer)
            : null;
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    BudgetReservation? ILlmBudget.RestoreDurableReservation(BudgetRequest request, string durableState)
    {
        ValidateRequest(request, request is { EstimatedCost: > 0 } or { CostUnknown: true });
        if (durableState is null || !durableState.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = durableState[HandlePrefix.Length..].Split(':');
        return parts.Length == 2 && Guid.TryParseExact(parts[0], "N", out var id) && id != Guid.Empty
            && parts[1] == SubjectFingerprint(request.Subject)
            ? new BudgetReservation(request, new Reservation(id, request.Subject, Limits: null))
            : null;
    }

    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    ValueTask<BudgetSettlement> ILlmBudget.SettleDurableAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
    {
        var (settlement, snapshots) = Settle(reservation, actualCost);
        return NotifyDurableIfCrossedAsync(settlement, reservation, snapshots);
    }

    /// <summary>Spending of a tenant, or of one of its users, today and this month, active reservations included.</summary>
    public Task<(decimal Today, decimal ThisMonth)> SpentAsync(string tenant, string? user = null, CancellationToken cancellationToken = default)
    {
        ValidateSubject(new BudgetSubject(tenant, user));
        using var connection = Open(cancellationToken);
        using var snapshot = connection.BeginTransaction(deferred: true);
        var now = _time.GetUtcNow();
        var (day, month) = Periods(now);
        var budget = new BudgetWindow(connection, snapshot, tenant, now, cancellationToken);
        var today = budget.Total(user, day, monthly: false);
        var thisMonth = budget.Total(user, month, monthly: true);
        return Task.FromResult((today, thisMonth));
    }

    /// <summary>
    /// Spending of many tenants today and this month in one consistent read, active reservations included. Every tenant you ask for is in the
    /// result, with zeros when it has not spent anything.
    /// </summary>
    public Task<IReadOnlyDictionary<string, (decimal Today, decimal ThisMonth)>> SpentByTenantsAsync(
        IEnumerable<string> tenants, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        cancellationToken.ThrowIfCancellationRequested();
        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tenant in tenants)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
            if (seen.Add(tenant))
            {
                distinct.Add(tenant);
            }
        }

        if (distinct.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<string, (decimal Today, decimal ThisMonth)>>(
                FrozenDictionary<string, (decimal Today, decimal ThisMonth)>.Empty);
        }

        var result = new Dictionary<string, (decimal Today, decimal ThisMonth)>(distinct.Count, StringComparer.Ordinal);
        foreach (var tenant in distinct)
        {
            result[tenant] = (0m, 0m);
        }

        using var connection = Open(cancellationToken);
        using var snapshot = connection.BeginTransaction(deferred: true);
        var now = _time.GetUtcNow();
        var (day, month) = Periods(now);
        var nowTicks = now.UtcTicks;

        // 400 tenants at a time stay below SQLITE_MAX_VARIABLE_NUMBER (999).
        const int batchSize = 400;
        for (var offset = 0; offset < distinct.Count; offset += batchSize)
        {
            var count = Math.Min(batchSize, distinct.Count - offset);
            var placeholders = BuildPlaceholders(count);

            using (var spentCmd = SqliteUsageFile.Command(connection, $"""
                SELECT tenant, period, amount FROM ziarno_budget_spent
                WHERE user_key = '' AND period IN ($day, $month) AND tenant IN ({placeholders});
                """, snapshot))
            {
                spentCmd.Parameters.AddWithValue("$day", day);
                spentCmd.Parameters.AddWithValue("$month", month);
                BindTenantBatch(spentCmd, distinct, offset, count);
                using var rows = spentCmd.ExecuteReader();
                while (rows.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tenant = rows.GetString(0);
                    var period = rows.GetString(1);
                    var amount = DecimalAmount(rows.GetString(2));
                    var current = result[tenant];
                    checked
                    {
                        if (string.Equals(period, day, StringComparison.Ordinal))
                        {
                            result[tenant] = (current.Today + amount, current.ThisMonth);
                        }
                        else if (string.Equals(period, month, StringComparison.Ordinal))
                        {
                            result[tenant] = (current.Today, current.ThisMonth + amount);
                        }
                    }
                }
            }

            // The day and the month of a reservation come from the same moment, so the month alone selects today's rows too,
            // and SQLite can use all three columns of ziarno_budget_reservation_active_month.
            using (var resCmd = SqliteUsageFile.Command(connection, $"""
                SELECT tenant, day, month, estimate FROM ziarno_budget_reservation
                WHERE settled = 0 AND month = $month AND expires_ticks > $now AND tenant IN ({placeholders});
                """, snapshot))
            {
                resCmd.Parameters.AddWithValue("$now", nowTicks);
                resCmd.Parameters.AddWithValue("$month", month);
                BindTenantBatch(resCmd, distinct, offset, count);
                using var rows = resCmd.ExecuteReader();
                while (rows.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tenant = rows.GetString(0);
                    var resDay = rows.GetString(1);
                    var resMonth = rows.GetString(2);
                    var estimate = DecimalAmount(rows.GetString(3));
                    var current = result[tenant];
                    checked
                    {
                        var today = string.Equals(resDay, day, StringComparison.Ordinal) ? current.Today + estimate : current.Today;
                        var thisMonth = string.Equals(resMonth, month, StringComparison.Ordinal) ? current.ThisMonth + estimate : current.ThisMonth;
                        result[tenant] = (today, thisMonth);
                    }
                }
            }
        }

        return Task.FromResult<IReadOnlyDictionary<string, (decimal Today, decimal ThisMonth)>>(
            result.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private static string BuildPlaceholders(int count)
    {
        var sb = new StringBuilder(count * 5);
        for (var i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("$t").Append(i.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static void BindTenantBatch(SqliteCommand command, List<string> tenants, int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            command.Parameters.AddWithValue($"$t{i.ToString(CultureInfo.InvariantCulture)}", tenants[offset + i]);
        }
    }

    private static decimal DecimalAmount(string amount) =>
        decimal.Parse(amount, NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>
    /// Removes the counters of a user and detaches the user from reservations of the tenant and of its cost scopes
    /// (<see cref="BudgetTier.ForScope"/>). Settling these reservations later still charges the tenant. Afterwards SQLite tries to empty its
    /// write-ahead log; if another reader blocks that, repeat the call when it is done.
    /// </summary>
    public Task AnonymizeUserAsync(string tenant, string user, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        using var connection = Open(cancellationToken);
        using var gate = _writeGate.EnterScope();
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            var tenants = new List<string>();
            using (var keys = SqliteUsageFile.Command(connection, """
                SELECT tenant FROM ziarno_budget_spent WHERE user_key = $user AND (tenant = $tenant OR tenant GLOB 'scope:*')
                UNION
                SELECT tenant FROM ziarno_budget_reservation WHERE user_id = $user AND (tenant = $tenant OR tenant GLOB 'scope:*');
                """, transaction))
            {
                keys.Parameters.AddWithValue("$tenant", tenant);
                keys.Parameters.AddWithValue("$user", user);
                using var rows = keys.ExecuteReader();
                while (rows.Read())
                {
                    if (rows.GetString(0) is var key && BudgetTier.BelongsTo(key, tenant))
                    {
                        tenants.Add(key);
                    }
                }
            }

            foreach (var key in tenants)
            {
                using var command = SqliteUsageFile.Command(connection, """
                    DELETE FROM ziarno_budget_spent WHERE tenant = $tenant AND user_key = $user;
                    UPDATE ziarno_budget_reservation SET user_id = NULL, user_detached = 1 WHERE tenant = $tenant AND user_id = $user;
                    """, transaction);
                command.Parameters.AddWithValue("$tenant", key);
                command.Parameters.AddWithValue("$user", user);
                command.ExecuteNonQuery();
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        _thresholdMonitor?.AnonymizeUser(tenant, user);

        // Emptying the write-ahead log also removes older pages with the user's identifier from the disk.
        using var checkpoint = SqliteUsageFile.Command(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        try
        {
            using var reader = checkpoint.ExecuteReader();
            _ = reader.Read();
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
        {
            // The change is committed. Calling again after the other readers are done repeats the checkpoint.
        }

        return Task.CompletedTask;
    }

    private (BudgetSettlement Settlement, SettledTotals? Totals) Settle(BudgetReservation reservation, decimal actualCost)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        ValidateRequest(reservation.Request, actualCost > 0);
        if (reservation.State is not Reservation state || state.Payer != reservation.Request.Subject)
        {
            throw new InvalidOperationException("The reservation does not belong to this payer of the SQLite budget.");
        }
        // The cost has already been incurred. Cancelling the model call does not remove it.
        using var connection = Open(CancellationToken.None);
        using var gate = _writeGate.EnterScope();
        using var transaction = connection.BeginTransaction(deferred: false);
        var id = state.Id.ToString("N");
        var row = ReadReservation(connection, transaction, id);
        if (row is null || row.Tenant != state.Payer.Tenant || (!row.UserDetached && row.User != state.Payer.User))
        {
            throw new InvalidOperationException("The SQLite budget has no such reservation for this payer.");
        }

        if (row.Settled)
        {
            return (BudgetSettlement.AlreadySettled, null);
        }

        var now = _time.GetUtcNow();
        var budget = new BudgetWindow(connection, transaction, row.Tenant, now, CancellationToken.None);
        var cost = Math.Max(actualCost, 0m);
        SettledTotals? totals = null;
        if (cost > 0)
        {
            var tenantDay = budget.Add(null, row.Day, cost);
            var tenantMonth = budget.Add(null, row.Month, cost);
            decimal? userDay = null;
            decimal? userMonth = null;
            if (row.User is { } user)
            {
                userDay = budget.Add(user, row.Day, cost);
                userMonth = budget.Add(user, row.Month, cost);
            }

            if (HasThresholdSubscriber)
            {
                totals = new SettledTotals(row.Day, row.Month, tenantDay, tenantMonth, userDay, userMonth, state.Limits);
            }
        }

        using var complete = SqliteUsageFile.Command(connection, "UPDATE ziarno_budget_reservation SET settled = 1 WHERE id = $id;", transaction);
        complete.Parameters.AddWithValue("$id", id);
        complete.ExecuteNonQuery();
        transaction.Commit();
        return (row.ExpiresTicks > now.UtcTicks ? BudgetSettlement.Settled : BudgetSettlement.SettledWithoutReservation, totals);
    }

    private ValueTask NotifyIfCrossedAsync(BudgetSettlement settlement, BudgetReservation reservation, SettledTotals? totals)
    {
        if (settlement == BudgetSettlement.AlreadySettled || totals is null || !HasThresholdSubscriber)
        {
            return ValueTask.CompletedTask;
        }

        return NotifyAsync(reservation, totals);
    }

    private async ValueTask<BudgetSettlement> NotifyDurableIfCrossedAsync(
        BudgetSettlement settlement, BudgetReservation reservation, SettledTotals? totals)
    {
        if (settlement != BudgetSettlement.AlreadySettled && totals is not null && HasThresholdSubscriber)
        {
            await NotifyAsync(reservation, totals).ConfigureAwait(false);
        }

        return settlement;
    }

    private async ValueTask NotifyAsync(BudgetReservation reservation, SettledTotals totals)
    {
        var limits = totals.Limits;
        if (limits is null)
        {
            // After the user was removed (totals.UserDay is null), SubjectLimits must not see the identifier again.
            var lookupSubject = totals.UserDay is not null
                ? reservation.Request.Subject
                : new BudgetSubject(reservation.Request.Subject.Tenant);
            try
            {
                limits = _settings.SubjectLimits is { } lookup
                    ? await lookup(lookupSubject, CancellationToken.None).ConfigureAwait(false) ?? _settings.Limits
                    : _settings.Limits;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                limits = _settings.Limits;
            }
        }

        var currency = reservation.Request.Currency;
        var snapshots = new List<BudgetCounterSnapshot>(4)
        {
            new(BudgetCounter.TenantDaily, totals.Day, totals.TenantDay, limits.TenantDaily, currency),
            new(BudgetCounter.TenantMonthly, totals.Month, totals.TenantMonth, limits.TenantMonthly, currency),
        };
        if (totals.UserDay is { } uDay && totals.UserMonth is { } uMonth)
        {
            snapshots.Add(new(BudgetCounter.UserDaily, totals.Day, uDay, limits.UserDaily, currency));
            snapshots.Add(new(BudgetCounter.UserMonthly, totals.Month, uMonth, limits.UserMonthly, currency));
        }

        _ = await _thresholdMonitor!.EvaluateAndNotifyAsync(
            reservation.Request.Subject, snapshots, _thresholdObserver, _thresholdCallback, logger: null, CancellationToken.None).ConfigureAwait(false);
    }

    private static ReservationRow? ReadReservation(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        using var command = SqliteUsageFile.Command(connection, """
            SELECT tenant, user_id, day, month, expires_ticks, settled, user_detached FROM ziarno_budget_reservation WHERE id = $id;
            """, transaction);
        command.Parameters.AddWithValue("$id", id);
        using var row = command.ExecuteReader();
        return row.Read() ? new ReservationRow(row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1), row.GetString(2),
            row.GetString(3), row.GetInt64(4), row.GetBoolean(5), row.GetBoolean(6)) : null;
    }

    private static void Check(BudgetWindow budget, BudgetRequest request, string? user, string period, bool monthly,
        decimal? limit, BudgetCounter counter, decimal estimate)
    {
        // A refusal cannot undo a cost that has already been incurred.
        if (limit is not { } maximum || request.AlreadyIncurred)
        {
            return;
        }

        var total = budget.Total(user, period, monthly);
        if (total >= maximum || estimate > maximum - total)
        {
            throw LlmBudget.Exceeded(request, counter, total, maximum);
        }
    }

    private SqliteConnection Open(CancellationToken cancellationToken) => SqliteUsageFile.Open(_connectionString, cancellationToken);

    private (string Day, string Month) Periods(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, _settings.TimeZone);
        return (local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), local.ToString("yyyy-MM", CultureInfo.InvariantCulture));
    }

    /// <summary>The file has one currency for all amounts, so an amount in another one cannot be stored. Zero is the same in each.</summary>
    private void ValidateRequest([NotNull] BudgetRequest? request, bool charged)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateSubject(request.Subject);
        if (charged && !string.Equals(request.Currency, _settings.Currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new LlmException(LlmErrorKind.InvalidRequest,
                $"The budget counts in {_settings.Currency}, and {request.Model} is priced in {request.Currency}. A budget has one currency.",
                providerCode: LlmException.BudgetCurrencyMismatchCode)
            {
                ModelAlias = request.Model,
                ChatRecovery = ChatRecoveryMode.Stop,
            };
        }
    }

    private static void ValidateSubject(BudgetSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject.Tenant);
        if (subject.User is { } user)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(user);
        }
    }

    private sealed class BudgetWindow(
        SqliteConnection connection, SqliteTransaction transaction, string tenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        public decimal Total(string? user, string period, bool monthly)
        {
            var spent = ReadSpent(user, period);
            var periodColumn = monthly ? "month" : "day";
            using var command = SqliteUsageFile.Command(connection, $"""
                SELECT estimate FROM ziarno_budget_reservation
                WHERE tenant = $tenant AND {periodColumn} = $period AND settled = 0 AND expires_ticks > $now
                    AND ($user IS NULL OR user_id = $user);
                """, transaction);
            command.Parameters.AddWithValue("$tenant", tenant);
            command.Parameters.AddWithValue("$period", period);
            command.Parameters.AddWithValue("$now", now.UtcTicks);
            command.Parameters.AddWithValue("$user", (object?)user ?? DBNull.Value);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                spent += DecimalAmount(rows.GetString(0));
            }

            return spent;
        }

        public decimal Add(string? user, string period, decimal amount)
        {
            var sum = ReadSpent(user, period) + amount;
            using var command = SqliteUsageFile.Command(connection, """
                INSERT INTO ziarno_budget_spent(tenant, user_key, period, amount)
                VALUES($tenant, $user, $period, $amount)
                ON CONFLICT(tenant, user_key, period) DO UPDATE SET amount = excluded.amount;
                """, transaction);
            BindSpent(command, user, period);
            command.Parameters.AddWithValue("$amount", sum.ToString(CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
            return sum;
        }

        private decimal ReadSpent(string? user, string period)
        {
            using var command = SqliteUsageFile.Command(connection, """
                SELECT amount FROM ziarno_budget_spent
                WHERE tenant = $tenant AND user_key = $user AND period = $period;
                """, transaction);
            BindSpent(command, user, period);
            return command.ExecuteScalar() is string amount ? DecimalAmount(amount) : 0m;
        }

        private void BindSpent(SqliteCommand command, string? user, string period)
        {
            command.Parameters.AddWithValue("$tenant", tenant);
            command.Parameters.AddWithValue("$user", user ?? "");
            command.Parameters.AddWithValue("$period", period);
        }
    }

    private static string SubjectFingerprint(BudgetSubject subject)
    {
        var framed = string.Create(CultureInfo.InvariantCulture, $"{subject.Tenant.Length}:{subject.Tenant}{subject.User?.Length ?? -1}:{subject.User}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(framed)));
    }

    private sealed record Reservation(Guid Id, BudgetSubject Payer, BudgetLimits? Limits);

    private sealed record SettledTotals(
        string Day,
        string Month,
        decimal TenantDay,
        decimal TenantMonth,
        decimal? UserDay,
        decimal? UserMonth,
        BudgetLimits? Limits);

    private sealed record ReservationRow(string Tenant, string? User, string Day, string Month, long ExpiresTicks, bool Settled, bool UserDetached);

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS ziarno_budget_config (
            id INTEGER PRIMARY KEY CHECK (id = 1), currency TEXT NOT NULL, time_zone TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS ziarno_budget_spent (
            tenant TEXT NOT NULL, user_key TEXT NOT NULL, period TEXT NOT NULL, amount TEXT NOT NULL,
            PRIMARY KEY(tenant, user_key, period));
        CREATE TABLE IF NOT EXISTS ziarno_budget_reservation (
            id TEXT PRIMARY KEY, tenant TEXT NOT NULL, user_id TEXT, day TEXT NOT NULL, month TEXT NOT NULL,
            estimate TEXT NOT NULL, expires_ticks INTEGER NOT NULL, settled INTEGER NOT NULL DEFAULT 0 CHECK (settled IN (0, 1)),
            user_detached INTEGER NOT NULL DEFAULT 0 CHECK (user_detached IN (0, 1) AND (user_detached = 0 OR user_id IS NULL)));
        CREATE INDEX IF NOT EXISTS ziarno_budget_reservation_active_day
            ON ziarno_budget_reservation(tenant, day, expires_ticks) WHERE settled = 0;
        CREATE INDEX IF NOT EXISTS ziarno_budget_reservation_active_month
            ON ziarno_budget_reservation(tenant, month, expires_ticks) WHERE settled = 0;
        """;
}
