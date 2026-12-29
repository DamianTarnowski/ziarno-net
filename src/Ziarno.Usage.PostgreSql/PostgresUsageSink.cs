using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Ziarno.Activities;

namespace Ziarno.Usage.PostgreSql;

/// <summary>Settings of the usage table in PostgreSQL.</summary>
public sealed class PostgresUsageOptions
{
    public string ConnectionString { get; set; } = "";

    /// <summary>The schema with the table <c>llm_usage</c>, in the database of the application.</summary>
    public string Schema { get; set; } = "ziarno_usage";

    /// <summary>The most records in one write (1 to 10,000).</summary>
    public int BatchSize { get; set; } = 200;

    /// <summary>How long to collect records when the batch is not full (10 ms to 1 h).</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The most records waiting in memory, for example while the database does not answer. Further ones are dropped with a warning: model calls never
    /// wait for the usage database.
    /// </summary>
    public int Capacity { get; set; } = 10_000;

    /// <summary>
    /// How often to check the columns again when the application role could not add those of a newer version (1 s to 1 h, 1 minute by default). Until
    /// then records are written without them. A complete table is not checked again.
    /// </summary>
    public TimeSpan MissingColumnsRecheckInterval { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Usage in one group of a report (the key is a tenant, "model / task" or a day): calls, failures and tokens together, costs separately for each
/// currency. Records without a known cost count as calls and add nothing to <see cref="Cost"/>.
/// </summary>
public sealed record UsageTotals(
    string Key, long Calls, long Failures, long InputTokens, long CachedInputTokens, long OutputTokens, IReadOnlyDictionary<string, decimal> Cost)
{
    /// <summary>Part of the input written to the prompt cache.</summary>
    public long CacheWriteInputTokens { get; init; }

    /// <summary>Part of the output used for reasoning.</summary>
    public long ReasoningTokens { get; init; }

    /// <summary>Part of the input that is audio (live voice, transcription).</summary>
    public long InputAudioTokens { get; init; }

    /// <summary>Part of the output that is audio (the voice of the model).</summary>
    public long OutputAudioTokens { get; init; }

    /// <summary>Calls interrupted or not used (<c>abandoned</c>): cancelled, timed out, a broken stream, the loser of a hedged request.</summary>
    public long Abandoned { get; init; }

    /// <summary>Reasoning blocks dropped by the API. Null when no record in the group states it, or the table has no such column.</summary>
    public long? ThinkingDroppedBlocks { get; init; }

    /// <summary>Repeated requests in the <c>Recover</c> mode; null as in <see cref="ThinkingDroppedBlocks"/>.</summary>
    public long? ThinkingRecoverRetries { get; init; }

    /// <summary>Requests refused because of a strict tool grammar and repeated; null as in <see cref="ThinkingDroppedBlocks"/>.</summary>
    public long? StrictGrammarRetries { get; init; }

    /// <summary>Tools that lost the strict mode after such a refusal; null as in <see cref="ThinkingDroppedBlocks"/>.</summary>
    public long? StrictGrammarDemotedTools { get; init; }

    /// <summary>Records without a known cost or without a currency.</summary>
    public long CallsWithoutKnownCost { get; init; }

    /// <summary>The cost in one currency; 0 when nothing was recorded in it.</summary>
    public decimal CostIn(string currency = "USD") => Cost.TryGetValue(currency, out var cost) ? cost : 0;
}

/// <summary>
/// The sink was closed while the result of a write was unknown, so the batch may already be in the table. Before writing it again, check the state
/// of <see cref="TransactionId"/> in the same database; after a restart or a crash of the database look for the rows instead, because the number may
/// belong to another transaction by then. The records may contain identifiers of people.
/// </summary>
public sealed class PostgresUsageUnconfirmedCommitException : InvalidOperationException
{
    internal PostgresUsageUnconfirmedCommitException(long transactionId, IReadOnlyList<LlmUsageRecord> records)
        : base($"Usage table: the result of COMMIT for transaction {transactionId} is unknown. Records to check: {records.Count}.")
    {
        TransactionId = transactionId;
        Records = records;
    }

    public long TransactionId { get; }
    public IReadOnlyList<LlmUsageRecord> Records { get; }
}

/// <summary>
/// Writes usage records to PostgreSQL. Every record (chat, embeddings, decision models, reranking, interrupted calls) joins a queue in memory, and
/// a background task writes batches with binary <c>COPY</c>, so a model call does not wait for the database. When the database is away, writes are
/// repeated with growing pauses and records wait in memory up to <see cref="PostgresUsageOptions.Capacity"/>. A record that the database refuses is
/// skipped alone. <see cref="DisposeAsync"/> writes what is left in one attempt and does not hang on a dead database. Reports:
/// <see cref="ByTenantAsync"/>, <see cref="ByModelAsync"/>, <see cref="ByDayAsync(string, DateTimeOffset, DateTimeOffset, CancellationToken)"/>.
/// </summary>
public sealed partial class PostgresUsageSink : ILlmUsageSink, IAsyncDisposable
{
    /// <summary>
    /// The key of records without a tenant in <see cref="ByTenantAsync"/>. <see cref="ByModelAsync"/> and
    /// <see cref="ByDayAsync(string, DateTimeOffset, DateTimeOffset, CancellationToken)"/> accept it too.
    /// </summary>
    public const string NoTenant = "(none)";

    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(10);

    private readonly PostgresUsageOptions _options;
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger? _logger;
    private readonly Channel<QueuedUsage> _queue;
    private readonly Lock _enqueueLock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _writer;
    private readonly string _table;
    private volatile bool _closing;
    private long _accepted;
    private long _processed;
    private long _dropped;
    private int _flushWaiters;
    private Task? _dispose;
    private InterruptedCommit? _interruptedCommit;

    private sealed class QueuedUsage(LlmUsageRecord record, AiActivity.RetainedWork? work)
    {
        public LlmUsageRecord Record { get; } = record;
        public AiActivity.RetainedWork? Work { get; } = work;
        public PendingCommit? Commit { get; set; }
        public bool WriteUncertain => Commit is not null;
    }

    private sealed record PendingCommit(PostgresCommit Commit, Exception Failure, IReadOnlyList<LlmUsageRecord> Records, bool WithOperationId);
    private sealed record InterruptedCommit(long FirstSequence, long TransactionId, IReadOnlyList<LlmUsageRecord> Records);

    public PostgresUsageSink(PostgresUsageOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString);
        if (!Identifier().IsMatch(options.Schema))
        {
            throw new ArgumentException($"Invalid schema name '{options.Schema}' (allowed: lower-case letters, digits, _).", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1, nameof(options.BatchSize));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.BatchSize, 10_000, nameof(options.BatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Capacity, 1, nameof(options.Capacity));
        if (options.FlushInterval < TimeSpan.FromMilliseconds(10) || options.FlushInterval > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FlushInterval: 10 ms to 1 h.");
        }

        if (options.MissingColumnsRecheckInterval < TimeSpan.FromSeconds(1) || options.MissingColumnsRecheckInterval > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MissingColumnsRecheckInterval: 1 s to 1 h.");
        }

        _options = options;
        _logger = logger;
        _table = options.Schema + ".llm_usage";
        _dataSource = new NpgsqlSlimDataSourceBuilder(options.ConnectionString).EnableTransportSecurity().Build();
        _queue = Channel.CreateBounded<QueuedUsage>(new BoundedChannelOptions(options.Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait, SingleReader = true,
        });
        if (ExecutionContext.IsFlowSuppressed()) _writer = Task.Run(WriteLoopAsync);
        else
        {
            // The shared loop does not belong to the activity of whoever resolved the service first.
            using (ExecutionContext.SuppressFlow()) _writer = Task.Run(WriteLoopAsync);
        }
    }

    /// <summary>Records that were not written: a full queue, a data error, or closing while the database was away.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Records handed over for checking, because the sink was closed with an unconfirmed COMMIT.</summary>
    public int Unconfirmed => Volatile.Read(ref _interruptedCommit)?.Records.Count ?? 0;

    /// <summary>
    /// Creates the schema, the table and the indexes, and adds the columns of newer versions; several instances may start at once. When everything
    /// exists it runs no DDL, so a role that does not own the table passes. When columns are missing and the role may not add them, the database error
    /// (such as 42501) goes to the caller, the log has the command for the owner, and records are still written to the columns that exist. When the
    /// whole table is missing and the role may not create it, throws <see cref="InvalidOperationException"/> with the script for the owner
    /// (<see cref="GetSchemaScript"/>).
    /// </summary>
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var shape = await LoadShapeAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await CreateOrMigrateAsync(shape, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (IsPermanent(ex))
            {
                if (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
                {
                    // The owner or another instance may have been creating the schema under the same lock, so read the columns again once it is released.
                    await PostgresSchemaCheck.WaitForLockAsync(_dataSource, $"ziarno.usage.{_options.Schema}", cancellationToken).ConfigureAwait(false);
                    shape = await LoadShapeAsync(cancellationToken).ConfigureAwait(false);
                    if (shape.Complete)
                    {
                        return;
                    }

                    // Without a table nothing can be written, so the error carries the script. With a table that only lacks columns or indexes, writing goes on.
                    if (!shape.Found
                        && await PostgresSchemaCheck.InspectAsync(_dataSource, _options.Schema, [TableName], [], cancellationToken).ConfigureAwait(false) is { Missing.Count: > 0 } state)
                    {
                        throw new InvalidOperationException(PostgresSchemaCheck.OwnerRequired(
                            "The usage table", _options.Schema, state, ex, GetSchemaScript(state.Role), "PostgresUsageSink.GetSchemaScript"), ex);
                    }
                }

                // Writes no longer try to add columns to this table in this process. When there was no table yet, they may still try: the owner may create it.
                _migrationTried |= shape.Found;
                _migrationFailure = ex.SqlState;
                ReportMissing(shape, ex.SqlState);
                throw;
            }
        }
        finally
        {
            // The list of columns may have changed; reads and writes load it again.
            InvalidateShape();
        }
    }

    public async ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
    {
        AiActivity.RetainedWork? work = null;
        if (record is { Timestamp: var at } && at == default)
        {
            record = record with { Timestamp = DateTimeOffset.UtcNow };   // a fixed moment, by which the row can be found in the table
        }

        // Accepting a record and the starting point of FlushAsync share this short lock. Dropped records do not count as progress: later overflow must not
        // end a FlushAsync that waits for older records still not written.
        lock (_enqueueLock)
        {
            if (record is not null && !_closing && AiActivity.TryRetainCurrentWork(out work))
            {
                if (_queue.Writer.TryWrite(new QueuedUsage(record, work)))
                {
                    _accepted++;
                    return;
                }
            }
        }

        try
        {
            if (Interlocked.Increment(ref _dropped) % 100 == 1)
            {
                _logger?.LogWarning("Usage table: record dropped (full queue, closing or a closed scope); dropped so far: {Dropped}", Dropped);
            }
        }
        finally { await ReleaseWorkAsync(work).ConfigureAwait(false); }
    }

    /// <summary>
    /// Waits until the records accepted so far are written or dropped. Records added later do not extend the wait. An unknown result of COMMIT holds
    /// the batch until the database says what became of the transaction.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        long target;
        lock (_enqueueLock)
        {
            target = _accepted;
        }
        Interlocked.Increment(ref _flushWaiters);
        try
        {
            while (Interlocked.Read(ref _processed) < target && !_writer.IsCompleted)
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
            ThrowIfUnconfirmed(target);
        }
        finally
        {
            Interlocked.Decrement(ref _flushWaiters);
        }
    }

    /// <summary>Usage by tenant in a period, the most expensive first; records without a tenant are under <see cref="NoTenant"/>.</summary>
    public Task<IReadOnlyList<UsageTotals>> ByTenantAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        TotalsAsync(static _ => $"coalesce(tenant, '{NoTenant}')", null, from, to, cancellationToken);

    /// <summary>Usage of one tenant by model and task (the key is "model / task"); <see cref="NoTenant"/> selects records without a tenant.</summary>
    public Task<IReadOnlyList<UsageTotals>> ByModelAsync(string tenant, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);   // null means every tenant below
        return TotalsAsync(static _ => "model || ' / ' || task", tenant, from, to, cancellationToken);
    }

    /// <summary>Usage of one tenant by day (UTC, the key is yyyy-mm-dd); <see cref="NoTenant"/> selects records without a tenant.</summary>
    public Task<IReadOnlyList<UsageTotals>> ByDayAsync(string tenant, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return TotalsAsync(static _ => "to_char(at AT TIME ZONE 'UTC', 'YYYY-MM-DD')", tenant, from, to, cancellationToken);
    }

    /// <summary>Usage of all tenants by day (UTC, the key is yyyy-mm-dd), oldest first.</summary>
    public Task<IReadOnlyList<UsageTotals>> ByDayAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        TotalsAsync(static _ => "to_char(at AT TIME ZONE 'UTC', 'YYYY-MM-DD')", null, from, to, cancellationToken, sortByKeyAscending: true);

    /// <summary>
    /// Removes the user's identifier, role and team from usage records when an account is deleted. The tenant, cost, model and time stay. Writes the
    /// records accepted by this process first. Safe to repeat; a second call returns 0. Records still waiting in the queue of another instance arrive
    /// with the identifier, so stop the user's calls first and, with several instances, call this again after a few seconds.
    /// </summary>
    /// <param name="tenant">The user's tenant; null for the user in every tenant; <see cref="NoTenant"/> for records without a tenant.</param>
    /// <param name="userId">The user, as in <see cref="LlmUsageRecord.User"/>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The number of records from which the identifier was removed.</returns>
    public async Task<long> AnonymizeUserAsync(string? tenant, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        await FlushAsync(cancellationToken).ConfigureAwait(false);
        var filter = tenant switch
        {
            null => "",
            NoTenant => " AND tenant IS NULL",
            _ => " AND tenant = @tenant",
        };
        long affected = 0;
        // Another instance may already write columns that the owner has just added. Without the identifier nobody would find the role and team in them again.
        if (Volatile.Read(ref _shape) is not { Complete: true }) InvalidateShape();
        await ReadWithShapeAsync(async shape =>
        {
            var set = "user_id = NULL";
            if (shape.Has("usage_role")) set += ", usage_role = NULL";
            if (shape.Has("usage_team")) set += ", usage_team = NULL";
            await using var command = _dataSource.CreateCommand($"UPDATE {_table} SET {set} WHERE user_id = @user{filter}");
            command.Parameters.AddWithValue("user", StorableText.Clean(userId));   // as the records were stored
            if (tenant is not null and not NoTenant) command.Parameters.AddWithValue("tenant", StorableText.Clean(tenant));
            affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return affected;
    }

    /// <exception cref="PostgresUsageUnconfirmedCommitException">Closing ran out of time with an unconfirmed COMMIT. The exception keeps the batch and the transaction number.</exception>
    public ValueTask DisposeAsync()
    {
        lock (_enqueueLock)
        {
            return new ValueTask(_dispose ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        _closing = true;
        _queue.Writer.TryComplete();

        // One attempt to write what is left; when the database does not answer for longer, waiting and network operations are interrupted.
        if (await Task.WhenAny(_writer, Task.Delay(CloseGrace)).ConfigureAwait(false) != _writer)
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await _writer.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger?.LogWarning(ex, "Usage table: the write loop ended with an error while closing");
        }

        _shutdown.Dispose();
        await _dataSource.DisposeAsync().ConfigureAwait(false);
        ThrowIfUnconfirmed(long.MaxValue);
    }

    private void ThrowIfUnconfirmed(long target)
    {
        var interrupted = Volatile.Read(ref _interruptedCommit);
        if (interrupted is not null && interrupted.FirstSequence <= target)
            throw new PostgresUsageUnconfirmedCommitException(interrupted.TransactionId, interrupted.Records);
    }

    private async Task<IReadOnlyList<UsageTotals>> TotalsAsync(
        Func<TableShape, string> key, string? tenant, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken,
        bool sortByKeyAscending = false, bool exactTenant = false)
    {
        var filter = tenant switch
        {
            null => "",
            NoTenant when !exactTenant => "AND tenant IS NULL",
            _ => "AND tenant = @tenant",
        };

        // Rows by key and currency become one entry for each key: counts together, costs by currency.
        var rows = new List<(string Key, long Calls, long Failures, long Input, long Cached, long Output, decimal Cost, string? Currency,
            long CacheWrite, long Reasoning, long AudioIn, long AudioOut, long Abandoned, long? Dropped, long? Retries, long? StrictRetries,
            long? Demoted, long WithoutCost)>();
        await ReadWithShapeAsync(async shape =>
        {
            rows.Clear();

            // Columns of newer versions may be missing when the role may not alter the table: audio counts as 0, the reasoning counters as null.
            string Sum(string column) => shape.Has(column) ? $"coalesce(sum({column}), 0)::bigint" : "0::bigint";
            string Known(string column) => shape.Has(column) ? $"sum({column})::bigint" : "NULL::bigint";
            await using var command = _dataSource.CreateCommand($"""
                SELECT {key(shape)} AS key, count(*), count(*) FILTER (WHERE NOT success), coalesce(sum(input_tokens), 0)::bigint,
                       coalesce(sum(cached_input_tokens), 0)::bigint, coalesce(sum(output_tokens), 0)::bigint, round(coalesce(sum(cost), 0), 18), currency,
                       coalesce(sum(cache_write_input_tokens), 0)::bigint, coalesce(sum(reasoning_tokens), 0)::bigint,
                       {Sum("input_audio_tokens")}, {Sum("output_audio_tokens")},
                       count(*) FILTER (WHERE operation = 'abandoned'),
                       {Known("thinking_dropped_blocks")}, {Known("thinking_recover_retries")},
                       {Known("strict_grammar_retries")}, {Known("strict_grammar_demoted_tools")},
                       count(*) FILTER (WHERE cost IS NULL OR currency IS NULL)
                FROM {_table}
                WHERE at >= @from AND at < @to {filter}
                GROUP BY 1, currency
                ORDER BY 7 DESC, 1
                """);
            command.Parameters.AddWithValue("from", from.ToUniversalTime());
            command.Parameters.AddWithValue("to", to.ToUniversalTime());
            if (tenant is not null && (exactTenant || tenant != NoTenant))
            {
                command.Parameters.AddWithValue("tenant", tenant);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                    reader.GetInt64(5), reader.GetDecimal(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt64(8), reader.GetInt64(9),
                    reader.GetInt64(10), reader.GetInt64(11), reader.GetInt64(12),
                    reader.IsDBNull(13) ? null : reader.GetInt64(13), reader.IsDBNull(14) ? null : reader.GetInt64(14),
                    reader.IsDBNull(15) ? null : reader.GetInt64(15), reader.IsDBNull(16) ? null : reader.GetInt64(16), reader.GetInt64(17)));
            }
        }, cancellationToken).ConfigureAwait(false);

        var grouped = rows
            .GroupBy(r => r.Key, StringComparer.Ordinal)
            .Select(g => new UsageTotals(g.Key, g.Sum(r => r.Calls), g.Sum(r => r.Failures), g.Sum(r => r.Input), g.Sum(r => r.Cached),
                g.Sum(r => r.Output),
                g.Where(r => r.Currency is not null && r.WithoutCost < r.Calls)   // only unknown costs mean no cost, not zero
                    .GroupBy(r => r.Currency!, StringComparer.Ordinal).ToDictionary(c => c.Key, c => c.Sum(r => r.Cost)))
            {
                CacheWriteInputTokens = g.Sum(r => r.CacheWrite),
                ReasoningTokens = g.Sum(r => r.Reasoning),
                InputAudioTokens = g.Sum(r => r.AudioIn),
                OutputAudioTokens = g.Sum(r => r.AudioOut),
                Abandoned = g.Sum(r => r.Abandoned),
                CallsWithoutKnownCost = g.Sum(r => r.WithoutCost),
                ThinkingDroppedBlocks = SumKnown(g.Select(r => r.Dropped)),
                ThinkingRecoverRetries = SumKnown(g.Select(r => r.Retries)),
                StrictGrammarRetries = SumKnown(g.Select(r => r.StrictRetries)),
                StrictGrammarDemotedTools = SumKnown(g.Select(r => r.Demoted)),
            });

        return sortByKeyAscending
            ? [.. grouped.OrderBy(t => t.Key, StringComparer.Ordinal)]
            : [.. grouped.OrderByDescending(t => t.Cost.Values.Sum()).ThenBy(t => t.Key, StringComparer.Ordinal)];
    }

    /// <summary>The sum of known values; null when none is known, like <c>sum()</c> in SQL.</summary>
    private static long? SumKnown(IEnumerable<long?> values)
    {
        long? sum = null;
        foreach (var value in values)
        {
            if (value is { } known)
            {
                sum = (sum ?? 0) + known;
            }
        }

        return sum;
    }

    /// <summary>Reads with the list of columns. A column that disappeared since the last check (42703) gives one more attempt with a new list.</summary>
    private async Task ReadWithShapeAsync(Func<TableShape, Task> read, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var shape = await ShapeAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await read(shape).ConfigureAwait(false);
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedColumn && attempt == 1)
            {
                InvalidateShape();
            }
        }
    }

    private async Task WriteLoopAsync()
    {
        var batch = new List<QueuedUsage>(_options.BatchSize);
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_shutdown.Token).ConfigureAwait(false))
            {
                await CollectAsync(batch).ConfigureAwait(false);
                await WriteWithRetriesAsync(batch).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Closing interrupted the wait; the rest is dropped below.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger?.LogError(ex, "Usage table: the write loop stopped after an unexpected error; further records will be dropped");
            _closing = true;
        }
        finally
        {
            _closing = true;
            _queue.Writer.TryComplete();
            await SettleBatchAsync(batch, dropped: true).ConfigureAwait(false);
            while (_queue.Reader.TryRead(out var pending))
            {
                await SettleAsync(pending, dropped: true).ConfigureAwait(false);
            }
        }
    }

    // A batch: up to BatchSize or until FlushInterval passes; closing and FlushAsync shorten the collecting.
    private async Task CollectAsync(List<QueuedUsage> batch)
    {
        var deadline = DateTime.UtcNow + _options.FlushInterval;
        while (batch.Count < _options.BatchSize)
        {
            if (_queue.Reader.TryRead(out var record))
            {
                batch.Add(record);
                continue;
            }

            var wait = deadline - DateTime.UtcNow;
            if (wait <= TimeSpan.Zero || _closing || Volatile.Read(ref _flushWaiters) > 0)
            {
                return;
            }

            using var slice = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            slice.CancelAfter(wait < TimeSpan.FromMilliseconds(50) ? wait : TimeSpan.FromMilliseconds(50));
            try
            {
                if (!await _queue.Reader.WaitToReadAsync(slice.Token).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
            {
                // The end of a slice of waiting: check the deadline and requests to write.
            }
        }
    }

    private async Task WriteWithRetriesAsync(List<QueuedUsage> batch)
    {
        var failures = 0;
        var individually = false;
        var reshaped = false;
        while (batch.Count > 0)
        {
            try
            {
                if (individually)
                {
                    await WriteEachAsync(batch, reshaped).ConfigureAwait(false);
                }
                else
                {
                    await WriteAsync(batch, _shutdown.Token).ConfigureAwait(false);
                    await SettleBatchAsync(batch, dropped: false).ConfigureAwait(false);
                }
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedColumn && !reshaped)
            {
                // The list of columns is older than the table (a column removed, the table replaced): read it again and repeat the write, once for each batch.
                reshaped = true;
                _logger?.LogWarning("Usage table: a column is missing in {Table}; checking the columns again", _table);
                InvalidateShape();
            }
            catch (PostgresException ex) when (IsPermanent(ex))
            {
                // The database refuses some record (data, schema), so they are written one by one and one bad record does not block the rest.
                _logger?.LogWarning(ex, "Usage table: batch refused ({SqlState}); writing the records one by one", ex.SqlState);
                individually = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !_shutdown.IsCancellationRequested)
            {
                failures++;
                var closing = _closing;
                if (closing && batch[0].Commit is null)
                {
                    _logger?.LogWarning(ex, "Usage table: closed without writing {Count} records (the database is unavailable)", batch.Count);
                    await SettleBatchAsync(batch, dropped: true).ConfigureAwait(false);
                    return;
                }

                _logger?.LogWarning(ex, "Usage table: writing {Count} records failed (attempt {Attempt}); it will be repeated", batch.Count, failures);
                // Closing during a pause ends the wait and the last attempt runs at once. When closing had begun earlier (an unconfirmed COMMIT), pauses stay,
                // so that the database is not asked without a break.
                var until = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, failures)));
                while (DateTime.UtcNow < until && (closing || !_closing))
                {
                    await Task.Delay(100, _shutdown.Token).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task WriteEachAsync(List<QueuedUsage> batch, bool reshaped)
    {
        var processed = 0;
        try
        {
            foreach (var pending in batch)
            {
                var record = pending.Record;
                var dropped = false;
                try { await WriteAsync([pending], _shutdown.Token).ConfigureAwait(false); }
                catch (PostgresException ex) when (IsPermanent(ex) && (reshaped || ex.SqlState != PostgresErrorCodes.UndefinedColumn))
                {
                    _logger?.LogWarning(ex, "Usage table: the database refused the record {Task}/{Model} ({SqlState}); skipped", record.Task, record.Model, ex.SqlState);
                    dropped = true;
                }

                processed++;
                await SettleAsync(pending, dropped).ConfigureAwait(false);
            }
        }
        finally
        {
            // A passing error returns to the common loop, and a cancellation to closing the queue. In both cases the batch holds only the rest: what was
            // written does not go to the database again or to the counter of dropped records.
            batch.RemoveRange(0, processed);
        }
    }

    // SQLSTATE classes: 22 is data, 23 constraints, 42 objects (no table), 3F no schema. Repeating would change nothing.
    private static bool IsPermanent(PostgresException error) => error.SqlState.Length >= 2 && error.SqlState[..2] is "22" or "23" or "42" or "3F";

    private async Task SettleBatchAsync(List<QueuedUsage> batch, bool dropped)
    {
        foreach (var pending in batch) await SettleAsync(pending, dropped).ConfigureAwait(false);
        batch.Clear();
    }

    private async ValueTask SettleAsync(QueuedUsage pending, bool dropped)
    {
        if (pending.Commit is { } unknown && _interruptedCommit is null)
        {
            // The loop is the only reader of the queue and settles at most one batch at a time.
            var interrupted = new InterruptedCommit(Interlocked.Read(ref _processed) + 1, unknown.Commit.TransactionId, unknown.Records);
            Volatile.Write(ref _interruptedCommit, interrupted);
            try { _logger?.LogError("Usage table: closed with an unconfirmed COMMIT {TransactionId} for {Count} records.",
                interrupted.TransactionId, interrupted.Records.Count); }
            catch (Exception) { /* The batch is kept and can still be collected when closing. */ }
        }
        await ReleaseWorkAsync(pending.Work, pending.WriteUncertain).ConfigureAwait(false);
        if (dropped && !pending.WriteUncertain) Interlocked.Increment(ref _dropped);
        Interlocked.Increment(ref _processed);
    }

    private async ValueTask ReleaseWorkAsync(AiActivity.RetainedWork? work, bool unconfirmed = false)
    {
        if (work is null) return;
        try
        {
            if (unconfirmed) await work.ReleaseUnconfirmedAsync().ConfigureAwait(false);
            else await work.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The activity stays open after a failed confirmation. A row that is already settled does not go to COPY again.
            try { _logger?.LogError("Usage table: the end of an activity's share of work was not confirmed."); }
            catch (Exception) { /* A failing log does not bring a written batch back. */ }
        }
    }

    // Only columns that exist: a table without the columns of a newer version gets the record without those fields.
    private async Task WriteAsync(List<QueuedUsage> batch, CancellationToken cancellationToken)
    {
        if (batch[0].Commit is { } previous)
        {
            var written = await WasWrittenAsync(previous, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Usage table: the database has not confirmed the result of the previous COMMIT yet.", previous.Failure);

            foreach (var pending in batch) pending.Commit = null;
            if (written) return;
        }

        var shape = await ShapeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // An explicit COMMIT separates a refused COPY from an unknown result. Without it an answer lost after the write looks like an ordinary failure,
        // and repeating it writes the whole batch a second time.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var importer = await connection.BeginBinaryImportAsync(
            $"COPY {_table} ({shape.CopyColumns}) FROM STDIN (FORMAT BINARY)", cancellationToken).ConfigureAwait(false))
        {
            foreach (var pending in batch)
            {
                await importer.StartRowAsync(cancellationToken).ConfigureAwait(false);
                foreach (var column in shape.Writable)
                {
                    await column.Write(importer, pending.Record, cancellationToken).ConfigureAwait(false);
                }
            }

            await importer.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }

        var commit = await PostgresCommit.IdentifyAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not PostgresException postgres || !IsDefiniteCommitRejection(postgres))
        {
            var attempt = new PendingCommit(commit, error, Array.AsReadOnly(batch.Select(pending => pending.Record).ToArray()), shape.Has("ai_operation_id"));
            foreach (var pending in batch) pending.Commit = attempt;
            throw new InvalidOperationException("Usage table: the result of COMMIT is unknown. The database will be asked about the transaction.", error);
        }
    }

    /// <summary>
    /// Whether a batch with an unknown result of COMMIT is in the table; null when it is not known yet. A server running without a break since the write
    /// knows what became of its transaction, and its answer decides, also when the rows have been deleted since. After a restart, a crash or a failover
    /// the number may never have been assigned, may be forgotten or may belong to another transaction, so the rows decide, and the state of the
    /// transaction only when they cannot be read.
    /// </summary>
    private async Task<bool?> WasWrittenAsync(PendingCommit previous, CancellationToken cancellationToken)
    {
        try
        {
            // The state and the rows over one connection, so from the same server.
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var (status, certain) = await previous.Commit.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
            // Waits also when the number is uncertain: after a reset of statistics it may still be our transaction, with rows that are not visible yet.
            if (status == "in progress") return null;
            bool? known = status switch { "committed" => true, "aborted" => false, _ => null };
            return certain && known is not null
                ? known
                : await FindRowsAsync(connection, previous, cancellationToken).ConfigureAwait(false) ?? known;
        }
        catch (PostgresException error)
        {
            // An error while reading the state says nothing about the result of the previous COMMIT.
            throw new InvalidOperationException("Usage table: could not read the state of the previous COMMIT.", error);
        }
    }

    /// <summary>
    /// Whether all rows of the batch are in the table; null when they cannot be read. A batch is written whole or not at all, so only some of the rows
    /// are similar records of another instance. Compares the columns that removing a user does not change, and counts duplicates.
    /// </summary>
    private async Task<bool?> FindRowsAsync(NpgsqlConnection connection, PendingCommit previous, CancellationToken cancellationToken)
    {
        var records = previous.Records;
        var withOperationId = previous.WithOperationId;
        static string? Text(string? value) => StorableText.Clean(value);   // nullable, as in the rows

        // The database keeps microseconds; Npgsql cuts off the rest.
        var expected = records.CountBy(r => (
            At: r.Timestamp.UtcTicks - r.Timestamp.UtcTicks % TimeSpan.TicksPerMicrosecond, Tenant: Text(r.Tenant), Task: Text(r.Task ?? "?"),
            Model: Text(r.Model ?? "?"), Provider: Text(r.Provider ?? "?"), Operation: Text(r.Operation ?? "?"),
            r.InputTokens, r.OutputTokens, Duration: (int)Math.Clamp(r.Duration.TotalMilliseconds, 0, int.MaxValue), r.Success,
            AiOperation: withOperationId ? Text(r.AiOperation?.Id) : null)).ToDictionary();
        var found = 0;
        try
        {
            await using (var security = new NpgsqlCommand($"SELECT row_security_active('{_table}');", connection))
            {
                // Row-level security may hide written records, so not seeing them would mean nothing.
                if (await security.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true) return null;
            }

            await using var command = new NpgsqlCommand($"""
                SELECT at, tenant, task, model, provider, operation, input_tokens, output_tokens, duration_ms, success, {(withOperationId ? "ai_operation_id" : "NULL::text")}
                FROM {_table} WHERE at >= @from AND at <= @to
                """, connection);
            // DateTimeOffset and not DateTime: in the legacy mode of Npgsql the latter loses its time zone and the rows would not be found.
            command.Parameters.AddWithValue("from", new DateTimeOffset(expected.Keys.Min(static k => k.At), TimeSpan.Zero));
            command.Parameters.AddWithValue("to", new DateTimeOffset(expected.Keys.Max(static k => k.At), TimeSpan.Zero));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = (reader.GetFieldValue<DateTimeOffset>(0).UtcTicks, reader.IsDBNull(1) ? null : reader.GetString(1), (string?)reader.GetString(2),
                    (string?)reader.GetString(3), (string?)reader.GetString(4), (string?)reader.GetString(5),
                    reader.GetInt64(6), reader.GetInt64(7), reader.GetInt32(8), reader.GetBoolean(9), reader.IsDBNull(10) ? null : reader.GetString(10));
                if (expected.TryGetValue(row, out var left) && left > 0)
                {
                    expected[row] = left - 1;
                    found++;
                }
            }
        }
        catch (PostgresException error) when (IsPermanent(error))
        {
            return null;
        }

        _logger?.LogInformation("Usage table: the server changed during COMMIT {TransactionId}; the table has {Found} of the {Count} rows of the batch",
            previous.Commit.TransactionId, found, records.Count);
        return found == records.Count;
    }

    // These answers mean that the server rolled the write back, so COPY can be repeated.
    private static bool IsDefiniteCommitRejection(PostgresException error) =>
        IsPermanent(error) || error.SqlState is "40000" or "40001" or "40002" or "40P01";

    // Text must be cleaned: an encoding error arises on the client, so the batch would be repeated forever and stop all further records.
    private static Task WriteTextAsync(NpgsqlBinaryImporter importer, string? value, CancellationToken cancellationToken) =>
        value is null
            ? importer.WriteNullAsync(cancellationToken)
            : importer.WriteAsync(StorableText.Clean(value), NpgsqlDbType.Text, cancellationToken);

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}\\z")]
    private static partial Regex Identifier();
}
