using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Ziarno.Usage.Sqlite;

/// <summary>Settings of the usage records kept in a SQLite file.</summary>
[Experimental(ZiarnoDiagnostics.UsageSqlite)]
public sealed class SqliteUsageOptions
{
    public required string FilePath { get; init; }

    /// <summary>How long a write waits for another process that is writing to the same file.</summary>
    public int BusyTimeoutSeconds { get; init; } = 5;
}

/// <summary>Usage of one tenant in a period.</summary>
[Experimental(ZiarnoDiagnostics.UsageSqlite)]
public sealed record SqliteUsageTotals
{
    public required long Records { get; init; }
    public required long Failures { get; init; }
    public required long InputTokens { get; init; }
    public required long OutputTokens { get; init; }
    public required long RecordsWithoutPrice { get; init; }
    public required IReadOnlyDictionary<string, decimal> CostsByCurrency { get; init; }
}

/// <summary>
/// One group of usage records (the key is a tenant, "model / task" or a UTC day): calls, failures, interrupted calls (<c>abandoned</c>),
/// tokens with cache, reasoning and audio, and exact <see cref="decimal"/> costs, separately for each currency.
/// </summary>
[Experimental(ZiarnoDiagnostics.UsageSqlite)]
public sealed record SqliteUsageBreakdown
{
    public required string Key { get; init; }

    /// <summary>
    /// The tenant of this group, <see langword="null"/> for records without a tenant. Pass it to <see cref="SqliteUsageSink.ByModelAsync"/> or
    /// <see cref="SqliteUsageSink.ByDayAsync(string?, DateTimeOffset, DateTimeOffset, CancellationToken)"/>: unlike <see cref="Key"/>, it tells
    /// records without a tenant apart from a tenant whose name happens to be <see cref="SqliteUsageSink.NoTenant"/>.
    /// </summary>
    public string? Tenant { get; init; }

    public required long Calls { get; init; }
    public required long Failures { get; init; }
    public required long Abandoned { get; init; }
    public required long InputTokens { get; init; }
    public required long CachedInputTokens { get; init; }
    public required long CacheWriteInputTokens { get; init; }
    public required long OutputTokens { get; init; }
    public required long ReasoningTokens { get; init; }
    public required long InputAudioTokens { get; init; }
    public required long OutputAudioTokens { get; init; }
    public required long RecordsWithoutPrice { get; init; }
    public required IReadOnlyDictionary<string, decimal> CostsByCurrency { get; init; }

    /// <summary>The cost in one currency; 0 when nothing was recorded in it.</summary>
    public decimal CostIn(string currency = "USD")
    {
        ArgumentNullException.ThrowIfNull(currency);
        return CostsByCurrency.TryGetValue(currency, out var cost) ? cost : 0m;
    }
}

/// <summary>
/// Writes usage records to a local SQLite file. Costs are summed in decimal, separately for each currency. The methods do their file work on
/// the calling thread. Call <see cref="EnsureCreatedAsync"/> when the application starts.
/// </summary>
[Experimental(ZiarnoDiagnostics.UsageSqlite)]
public sealed class SqliteUsageSink : ILlmUsageSink
{
    /// <summary>
    /// The label that <see cref="ByTenantAsync"/> shows for records without a tenant. It is not a value to query with: the other methods
    /// select those records with <see langword="null"/>.
    /// </summary>
    public const string NoTenant = "(none)";

    private readonly string _connectionString;
    private readonly Lock _writeGate;

    public SqliteUsageSink(SqliteUsageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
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
        using var schema = SqliteUsageFile.Command(connection, """
            CREATE TABLE IF NOT EXISTS ziarno_usage_record (
                id INTEGER PRIMARY KEY,
                tenant TEXT, user_id TEXT, operation_id TEXT,
                time_utc_ticks INTEGER NOT NULL,
                payload TEXT NOT NULL CHECK (json_valid(payload)));
            CREATE INDEX IF NOT EXISTS ziarno_sqlite_usage_tenant_time ON ziarno_usage_record(tenant, time_utc_ticks);
            CREATE INDEX IF NOT EXISTS ziarno_sqlite_usage_time ON ziarno_usage_record(time_utc_ticks);
            CREATE INDEX IF NOT EXISTS ziarno_sqlite_usage_operation ON ziarno_usage_record(tenant, operation_id, id);
            """);
        schema.Transaction = transaction;
        schema.ExecuteNonQuery();
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return Task.CompletedTask;
    }

    public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Timestamp == default)
        {
            record = record with { Timestamp = DateTimeOffset.UtcNow };   // a record written by the application without a time means now
        }

        var payload = JsonSerializer.Serialize(record, SqliteUsageJson.Default.LlmUsageRecord);
        using var connection = Open(cancellationToken);
        using var command = SqliteUsageFile.Command(connection, """
            INSERT INTO ziarno_usage_record (tenant, user_id, operation_id, time_utc_ticks, payload)
            VALUES ($tenant, $user, $operation, $time, $payload);
            """);
        command.Parameters.AddWithValue("$tenant", (object?)record.Tenant ?? DBNull.Value);
        command.Parameters.AddWithValue("$user", (object?)record.User ?? DBNull.Value);
        command.Parameters.AddWithValue("$operation", (object?)record.AiOperation?.Id ?? DBNull.Value);
        command.Parameters.AddWithValue("$time", record.Timestamp.UtcTicks);
        command.Parameters.AddWithValue("$payload", payload);
        lock (_writeGate)
        {
            command.ExecuteNonQuery();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Records of one operation in the order they were written. A null tenant selects only records without a tenant.</summary>
    public Task<IReadOnlyList<LlmUsageRecord>> GetOperationAsync(
        string? tenant, string operationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        using var connection = Open(cancellationToken);
        using var command = TenantCommand(connection, tenant, """
            SELECT payload FROM ziarno_usage_record WHERE tenant IS $tenant AND operation_id = $operation ORDER BY id;
            """);
        command.Parameters.AddWithValue("$operation", operationId);
        using var reader = command.ExecuteReader();
        var records = new List<LlmUsageRecord>();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            records.Add(ReadRecord(reader));
        }

        return Task.FromResult<IReadOnlyList<LlmUsageRecord>>(records.AsReadOnly());
    }

    /// <summary>Usage from <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive). A null tenant selects only records without a tenant.</summary>
    public Task<SqliteUsageTotals> GetTotalsAsync(
        string? tenant, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(to, from);
        using var connection = Open(cancellationToken);
        using var command = TenantCommand(connection, tenant, """
            SELECT payload FROM ziarno_usage_record
            WHERE tenant IS $tenant AND time_utc_ticks >= $from AND time_utc_ticks < $to;
            """);
        command.Parameters.AddWithValue("$from", from.UtcTicks);
        command.Parameters.AddWithValue("$to", to.UtcTicks);
        using var reader = command.ExecuteReader();
        var costs = new Dictionary<string, decimal>(StringComparer.Ordinal);
        long records = 0, failures = 0, input = 0, output = 0, unpriced = 0;
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = ReadRecord(reader);
            checked
            {
                records++;
                input += record.InputTokens;
                output += record.OutputTokens;
                if (!record.Success) failures++;
                if (record.Cost is { } cost && !string.IsNullOrWhiteSpace(record.Currency))
                    costs[record.Currency] = costs.GetValueOrDefault(record.Currency) + cost;
                else
                    unpriced++;
            }
        }

        return Task.FromResult(new SqliteUsageTotals
        {
            Records = records, Failures = failures, InputTokens = input, OutputTokens = output,
            RecordsWithoutPrice = unpriced, CostsByCurrency = costs.ToFrozenDictionary(StringComparer.Ordinal),
        });
    }

    /// <summary>
    /// Usage by tenant in <c>[from, to)</c>. Records without a tenant form their own group with <see cref="SqliteUsageBreakdown.Tenant"/>
    /// equal to <see langword="null"/> and the label <see cref="NoTenant"/>. The most expensive tenants come first; the order adds up amounts
    /// in different currencies, so with more than one currency treat it as approximate.
    /// </summary>
    public Task<IReadOnlyList<SqliteUsageBreakdown>> ByTenantAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        GroupAsync(
            filterTenant: false,
            tenant: null,
            from,
            to,
            static (sqlTenant, _) => new GroupKey(sqlTenant is null, sqlTenant ?? NoTenant, sqlTenant),
            sortByKeyAscending: false,
            cancellationToken);

    /// <summary>
    /// Usage of one tenant by "model / task" in <c>[from, to)</c>, in the same order as <see cref="ByTenantAsync"/>. A null tenant selects only
    /// records without a tenant.
    /// </summary>
    public Task<IReadOnlyList<SqliteUsageBreakdown>> ByModelAsync(
        string? tenant, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        GroupAsync(
            filterTenant: true,
            tenant,
            from,
            to,
            (sqlTenant, record) => new GroupKey(false, $"{record.Model} / {record.Task}", sqlTenant),
            sortByKeyAscending: false,
            cancellationToken);

    /// <summary>
    /// Usage of one tenant by UTC day (<c>yyyy-MM-dd</c>) in <c>[from, to)</c>, oldest first. A null tenant selects only records without a tenant.
    /// </summary>
    public Task<IReadOnlyList<SqliteUsageBreakdown>> ByDayAsync(
        string? tenant, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        GroupAsync(
            filterTenant: true,
            tenant,
            from,
            to,
            (sqlTenant, record) => new GroupKey(false, record.Timestamp.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), sqlTenant),
            sortByKeyAscending: true,
            cancellationToken);

    /// <summary>
    /// Usage by UTC day (<c>yyyy-MM-dd</c>) of all tenants together, records without a tenant included, in <c>[from, to)</c>, oldest first.
    /// </summary>
    public Task<IReadOnlyList<SqliteUsageBreakdown>> ByDayAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        GroupAsync(
            filterTenant: false,
            tenant: null,
            from,
            to,
            static (_, record) => new GroupKey(false, record.Timestamp.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null),
            sortByKeyAscending: true,
            cancellationToken);

    private Task<IReadOnlyList<SqliteUsageBreakdown>> GroupAsync(
        bool filterTenant,
        string? tenant,
        DateTimeOffset from,
        DateTimeOffset to,
        Func<string?, LlmUsageRecord, GroupKey> keySelector,
        bool sortByKeyAscending,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(to, from);
        cancellationToken.ThrowIfCancellationRequested();
        if (from == to)
        {
            return Task.FromResult<IReadOnlyList<SqliteUsageBreakdown>>([]);
        }

        using var connection = Open(cancellationToken);
        using var command = filterTenant
            ? TenantCommand(connection, tenant, """
                SELECT tenant, payload FROM ziarno_usage_record
                WHERE tenant IS $tenant AND time_utc_ticks >= $from AND time_utc_ticks < $to;
                """)
            : SqliteUsageFile.Command(connection, """
                SELECT tenant, payload FROM ziarno_usage_record
                WHERE time_utc_ticks >= $from AND time_utc_ticks < $to;
                """);
        command.Parameters.AddWithValue("$from", from.UtcTicks);
        command.Parameters.AddWithValue("$to", to.UtcTicks);

        var groups = new Dictionary<GroupKey, BreakdownAccumulator>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sqlTenant = reader.IsDBNull(0) ? null : reader.GetString(0);
            var record = ReadRecord(reader, ordinal: 1);
            var key = keySelector(sqlTenant, record);
            if (!groups.TryGetValue(key, out var acc))
            {
                acc = new BreakdownAccumulator();
                groups[key] = acc;
            }

            acc.Add(record);
        }

        var list = groups.Select(pair => (pair.Key, Breakdown: pair.Value.ToBreakdown(pair.Key.Label, pair.Key.Tenant)));
        IReadOnlyList<SqliteUsageBreakdown> ordered = sortByKeyAscending
            ? [.. list.OrderBy(item => item.Breakdown.Key, StringComparer.Ordinal).Select(item => item.Breakdown)]
            : [.. list
                .OrderByDescending(item => SortRank(item.Breakdown.CostsByCurrency))
                .ThenBy(item => item.Key.IsNullTenant)
                .ThenBy(item => item.Breakdown.Key, StringComparer.Ordinal)
                .Select(item => item.Breakdown)];
        return Task.FromResult(ordered);
    }

    private static double SortRank(IReadOnlyDictionary<string, decimal> costs)
    {
        // A double is enough for the order and cannot overflow on amounts close to decimal.MaxValue. The exact amounts stay in CostsByCurrency.
        var total = 0.0;
        foreach (var value in costs.Values)
        {
            total += (double)value;
        }

        return double.IsNaN(total) ? double.NegativeInfinity : total;
    }

    private readonly record struct GroupKey(bool IsNullTenant, string Label, string? Tenant)
    {
        public bool Equals(GroupKey other) =>
            IsNullTenant == other.IsNullTenant && string.Equals(Label, other.Label, StringComparison.Ordinal);

        public override int GetHashCode() => HashCode.Combine(IsNullTenant, StringComparer.Ordinal.GetHashCode(Label));
    }

    private sealed class BreakdownAccumulator
    {
        private readonly Dictionary<string, decimal> _costs = new(StringComparer.Ordinal);
        private long _calls;
        private long _failures;
        private long _abandoned;
        private long _input;
        private long _cached;
        private long _cacheWrite;
        private long _output;
        private long _reasoning;
        private long _audioIn;
        private long _audioOut;
        private long _unpriced;

        public void Add(LlmUsageRecord record)
        {
            checked
            {
                _calls++;
                if (!record.Success) _failures++;
                if (string.Equals(record.Operation, "abandoned", StringComparison.Ordinal)) _abandoned++;
                _input += record.InputTokens;
                _cached += record.CachedInputTokens;
                _cacheWrite += record.CacheWriteInputTokens;
                _output += record.OutputTokens;
                _reasoning += record.ReasoningTokens;
                _audioIn += record.InputAudioTokens;
                _audioOut += record.OutputAudioTokens;
                if (record.Cost is { } cost && !string.IsNullOrWhiteSpace(record.Currency))
                {
                    _costs[record.Currency] = _costs.GetValueOrDefault(record.Currency) + cost;
                }
                else
                {
                    _unpriced++;
                }
            }
        }

        public SqliteUsageBreakdown ToBreakdown(string key, string? tenant) => new()
        {
            Key = key,
            Tenant = tenant,
            Calls = _calls,
            Failures = _failures,
            Abandoned = _abandoned,
            InputTokens = _input,
            CachedInputTokens = _cached,
            CacheWriteInputTokens = _cacheWrite,
            OutputTokens = _output,
            ReasoningTokens = _reasoning,
            InputAudioTokens = _audioIn,
            OutputAudioTokens = _audioOut,
            RecordsWithoutPrice = _unpriced,
            CostsByCurrency = _costs.ToFrozenDictionary(StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// Removes the identifier, the role and the team of a user from the records of one tenant and keeps the costs. A null tenant selects records
    /// without a tenant. Afterwards SQLite tries to empty its write-ahead log; if another reader blocks that, repeat the call when it is done.
    /// </summary>
    public Task<int> AnonymizeUserAsync(string? tenant, string user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        using var connection = Open(cancellationToken);
        using var command = TenantCommand(connection, tenant, """
            UPDATE ziarno_usage_record
            SET user_id = NULL, payload = json_remove(payload, '$.User', '$.Role', '$.Team')
            WHERE tenant IS $tenant AND user_id = $user;
            """);
        command.Parameters.AddWithValue("$user", user);
        using var gate = _writeGate.EnterScope();
        var changed = command.ExecuteNonQuery();
        using var checkpoint = SqliteUsageFile.Command(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        try
        {
            checkpoint.ExecuteScalar();
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
        {
            // The update is committed. Calling again after the other handles are closed repeats the checkpoint.
        }

        return Task.FromResult(changed);
    }

    private static LlmUsageRecord ReadRecord(SqliteDataReader reader, int ordinal = 0) =>
        JsonSerializer.Deserialize(reader.GetString(ordinal), SqliteUsageJson.Default.LlmUsageRecord)
        ?? throw new InvalidDataException("A SQLite usage record has no content.");

    private SqliteConnection Open(CancellationToken cancellationToken) => SqliteUsageFile.Open(_connectionString, cancellationToken);

    private static SqliteCommand TenantCommand(SqliteConnection connection, string? tenant, string sql)
    {
        var command = SqliteUsageFile.Command(connection, sql);
        command.Parameters.AddWithValue("$tenant", (object?)tenant ?? DBNull.Value);
        return command;
    }
}

[JsonSerializable(typeof(LlmUsageRecord))]
internal sealed partial class SqliteUsageJson : JsonSerializerContext;
