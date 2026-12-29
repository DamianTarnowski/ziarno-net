using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ziarno.Usage.PostgreSql;

/// <summary>
/// Columns of the usage table and what the application role sees of it. A role that may not alter the table cannot add the columns of a newer
/// version. Records are then written without them, and reports read them as 0 or null. The list of columns is remembered: a complete one until the
/// first "undefined column" error, an incomplete one for <see cref="PostgresUsageOptions.MissingColumnsRecheckInterval"/>, so columns added by the owner
/// start filling without a restart. A warning with the command for the owner is logged once for each set of missing columns.
/// </summary>
public sealed partial class PostgresUsageSink
{
    private delegate Task ColumnWriter(NpgsqlBinaryImporter importer, LlmUsageRecord record, CancellationToken cancellationToken);

    /// <param name="Name">The column.</param>
    /// <param name="Type">The SQL type, for <c>NULL::type</c> when the column is missing.</param>
    /// <param name="Added">The definition in <c>ADD COLUMN</c> for columns newer than the first version of the table; null for those in <c>CREATE TABLE</c>.</param>
    /// <param name="Write">Writes the value of a record in <c>COPY</c>.</param>
    private sealed record UsageColumn(string Name, string Type, string? Added, ColumnWriter Write);

    private const string TableName = "llm_usage";

    /// <summary>Indexes created by <see cref="EnsureCreatedAsync"/>: the name and the definition without <c>ON</c>.</summary>
    private static readonly (string Name, string Definition)[] Indexes =
    [
        ("llm_usage_tenant_at", "(tenant, at)"),
        ("llm_usage_at", "(at)"),
        ("llm_usage_tenant_ai_operation", "(tenant, ai_operation_id, id) WHERE ai_operation_id IS NOT NULL"),
    ];

    /// <summary>
    /// All columns in the order they are written and read (<see cref="GetOperationAsync"/> reads them by position). The only source for <c>COPY</c>, for
    /// reading an operation, for <see cref="EnsureCreatedAsync"/> and for the command for the owner of the table.
    /// </summary>
    private static readonly UsageColumn[] AllColumns =
    [
        new("at", "timestamptz", null, static (i, r, ct) =>
            i.WriteAsync(r.Timestamp == default ? DateTimeOffset.UtcNow : r.Timestamp.ToUniversalTime(), NpgsqlDbType.TimestampTz, ct)),
        new("tenant", "text", null, static (i, r, ct) => WriteTextAsync(i, r.Tenant, ct)),
        new("user_id", "text", null, static (i, r, ct) => WriteTextAsync(i, r.User, ct)),
        new("task", "text", null, static (i, r, ct) => WriteTextAsync(i, r.Task ?? "?", ct)),
        new("model", "text", null, static (i, r, ct) => WriteTextAsync(i, r.Model ?? "?", ct)),
        new("provider", "text", null, static (i, r, ct) => WriteTextAsync(i, r.Provider ?? "?", ct)),
        new("provider_model", "text", null, static (i, r, ct) => WriteTextAsync(i, r.ProviderModelId, ct)),
        new("operation", "text", null, static (i, r, ct) => WriteTextAsync(i, r.Operation ?? "?", ct)),
        new("streaming", "boolean", null, static (i, r, ct) => i.WriteAsync(r.Streaming, NpgsqlDbType.Boolean, ct)),
        new("input_tokens", "bigint", null, static (i, r, ct) => WriteLongAsync(i, r.InputTokens, ct)),
        new("cached_input_tokens", "bigint", null, static (i, r, ct) => WriteLongAsync(i, r.CachedInputTokens, ct)),
        new("cache_write_input_tokens", "bigint", null, static (i, r, ct) => WriteLongAsync(i, r.CacheWriteInputTokens, ct)),
        new("output_tokens", "bigint", null, static (i, r, ct) => WriteLongAsync(i, r.OutputTokens, ct)),
        new("reasoning_tokens", "bigint", null, static (i, r, ct) => WriteLongAsync(i, r.ReasoningTokens, ct)),
        new("cost", "numeric", null, static (i, r, ct) =>
            // A price for a minute divided by 60 has 28 decimal places, and a sum(cost) in the application's own query would not fit in decimal.
            r.Cost is { } cost ? i.WriteAsync(decimal.Round(cost, 12), NpgsqlDbType.Numeric, ct) : i.WriteNullAsync(ct)),
        new("currency", "text", null, static (i, r, ct) => WriteTextAsync(i, r.Currency, ct)),
        new("duration_ms", "integer", null, static (i, r, ct) =>
            i.WriteAsync((int)Math.Clamp(r.Duration.TotalMilliseconds, 0, int.MaxValue), NpgsqlDbType.Integer, ct)),
        new("success", "boolean", null, static (i, r, ct) => i.WriteAsync(r.Success, NpgsqlDbType.Boolean, ct)),
        new("error", "text", null, static (i, r, ct) => WriteTextAsync(i, r.Error?.ToString(), ct)),
        new("input_audio_tokens", "bigint", "bigint NOT NULL DEFAULT 0", static (i, r, ct) => WriteLongAsync(i, r.InputAudioTokens, ct)),
        new("output_audio_tokens", "bigint", "bigint NOT NULL DEFAULT 0", static (i, r, ct) => WriteLongAsync(i, r.OutputAudioTokens, ct)),
        new("ai_operation_id", "text", "text", static (i, r, ct) => WriteTextAsync(i, r.AiOperation?.Id, ct)),
        new("ai_operation_parent_id", "text", "text", static (i, r, ct) => WriteTextAsync(i, r.AiOperation?.ParentId, ct)),
        new("ai_operation_name", "text", "text", static (i, r, ct) => WriteTextAsync(i, r.AiOperation?.Name, ct)),
        new("ai_operation_version", "text", "text", static (i, r, ct) => WriteTextAsync(i, r.AiOperation?.Version, ct)),
        new("round", "integer", "integer", static (i, r, ct) =>
            r.Round is { } round ? i.WriteAsync(round, NpgsqlDbType.Integer, ct) : i.WriteNullAsync(ct)),
        new("characters", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.Characters, ct)),
        new("audio_duration_ms", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.AudioDurationMs, ct)),
        new("images", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.Images, ct)),
        new("token_source", "text", "text", static (i, r, ct) => WriteTextAsync(i, r.TokenSource.ToString(), ct)),
        new("video_duration_ms", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.VideoDurationMs, ct)),
        new("videos", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.Videos, ct)),
        new("thinking_dropped_blocks", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.ThinkingDroppedBlocks, ct)),
        new("thinking_recover_retries", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.ThinkingRecoverRetries, ct)),
        new("strict_grammar_retries", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.StrictGrammarRetries, ct)),
        new("strict_grammar_demoted_tools", "bigint", "bigint", static (i, r, ct) => WriteLongAsync(i, r.StrictGrammarDemotedTools, ct)),
        new("usage_role", "text", "text", static (i, r, ct) => WriteTextAsync(i, r.Role, ct)),
        new("usage_team", "text", "text", static (i, r, ct) => WriteTextAsync(i, r.Team, ct)),
        new("data_class", "text", "text", static (i, r, ct) => WriteTextAsync(i, r.DataClass, ct)),
        new("litellm_calls", "jsonb", "jsonb", static (i, r, ct) => WriteLiteLlmCallsAsync(i, r.LiteLlmCalls, ct)),
    ];

    private readonly SemaphoreSlim _shapeLock = new(1, 1);
    private TableShape? _shape;
    private int _schemaVersion;
    private bool _migrationTried;
    private string? _migrationFailure;
    private string? _warnedMissing;

    /// <summary>
    /// Columns that the application role saw at the time of the check. <see cref="Found"/> is false when the table is not visible (no table or no
    /// rights): reads and writes then use all columns and end with the error of the database.
    /// </summary>
    private sealed class TableShape
    {
        private readonly HashSet<string> _columns;

        public TableShape(HashSet<string> columns, HashSet<string> indexes, long checkedAt)
        {
            _columns = columns;
            Indexes = indexes;
            CheckedAt = checkedAt;
            Found = columns.Count > 0;
            Writable = Found ? [.. AllColumns.Where(c => columns.Contains(c.Name))] : AllColumns;
            Missing = Found ? [.. AllColumns.Where(c => !columns.Contains(c.Name)).Select(static c => c.Name)] : [];
            CopyColumns = string.Join(", ", Writable.Select(static c => c.Name));
        }

        public bool Found { get; }

        public HashSet<string> Indexes { get; }

        public long CheckedAt { get; }

        /// <summary>Columns written in <c>COPY</c>, in the order of <see cref="AllColumns"/>.</summary>
        public UsageColumn[] Writable { get; }

        public string CopyColumns { get; }

        public string[] Missing { get; }

        /// <summary>Whether the column is in the table. When the table is not visible the answer is yes, and the database reports the error.</summary>
        public bool Has(string column) => !Found || _columns.Contains(column);

        public bool Complete => Found && Missing.Length == 0 && Indexes.Count == PostgresUsageSink.Indexes.Length;
    }

    /// <summary>
    /// Columns for reading and writing: remembered, and checked again when incomplete. The first incomplete table in a process gets one attempt to add
    /// the columns, which the role of the owner does by itself. A permanent refusal (such as 42501) holds until the process ends.
    /// </summary>
    private async ValueTask<TableShape> ShapeAsync(CancellationToken cancellationToken)
    {
        var shape = Volatile.Read(ref _shape);
        if (shape is not null && !NeedsRecheck(shape))
        {
            return shape;
        }

        await _shapeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            shape = Volatile.Read(ref _shape);
            if (shape is not null && !NeedsRecheck(shape))
            {
                return shape;
            }

            var version = Volatile.Read(ref _schemaVersion);
            var loaded = await LoadShapeAsync(cancellationToken).ConfigureAwait(false);
            if (loaded.Found && loaded.Missing.Length > 0 && !_migrationTried)
            {
                // Marked as tried only after the result: a cancellation or a passing error (a connection, a lock while several instances start) does not turn
                // the attempt off for good. The caller gets a passing error and writes the whole batch again after a pause.
                try
                {
                    await CreateOrMigrateAsync(loaded, cancellationToken).ConfigureAwait(false);
                    _migrationTried = true;
                    var before = loaded.Missing;
                    loaded = await LoadShapeAsync(cancellationToken).ConfigureAwait(false);
                    if (loaded.Missing.Length < before.Length)
                    {
                        _logger?.LogInformation("Usage table {Table}: added the columns of a newer version ({Columns})",
                            _table, string.Join(", ", before.Except(loaded.Missing)));
                    }
                }
                catch (PostgresException ex) when (IsPermanent(ex))
                {
                    // Permanent (42501 when the role does not own the table, 3F000 and so on): no more attempts in this process.
                    _migrationTried = true;
                    _migrationFailure = ex.SqlState;
                }
            }

            ReportMissing(loaded, _migrationFailure);

            // The list was invalidated while it was being read (EnsureCreatedAsync, an "undefined column" error in a write), so it is not remembered.
            Volatile.Write(ref _shape, version == Volatile.Read(ref _schemaVersion) ? loaded : null);
            return loaded;
        }
        finally
        {
            _shapeLock.Release();
        }
    }

    private bool NeedsRecheck(TableShape shape) =>
        (!shape.Found || shape.Missing.Length > 0)
        && Environment.TickCount64 - shape.CheckedAt >= (long)_options.MissingColumnsRecheckInterval.TotalMilliseconds;

    /// <summary>Forgets the list of columns, so the next use reads it again.</summary>
    private void InvalidateShape()
    {
        Interlocked.Increment(ref _schemaVersion);
        Volatile.Write(ref _shape, null);
    }

    private async Task<TableShape> LoadShapeAsync(CancellationToken cancellationToken)
    {
        // information_schema shows only columns to which the role has some right; it could not write the others anyway.
        await using var command = _dataSource.CreateCommand($"""
            SELECT 'c', column_name::text FROM information_schema.columns WHERE table_schema = @schema AND table_name = '{TableName}'
            UNION ALL
            SELECT 'i', indexname::text FROM pg_indexes WHERE schemaname = @schema AND tablename = '{TableName}'
            """);
        command.Parameters.AddWithValue("schema", _options.Schema);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        var indexes = new HashSet<string>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var name = reader.GetString(1);
                if (reader.GetString(0) == "c")
                {
                    columns.Add(name);
                }
                else if (Indexes.Any(i => i.Name == name))
                {
                    indexes.Add(name);
                }
            }
        }

        return new TableShape(columns, indexes, Environment.TickCount64);
    }

    /// <summary>Creates what is missing: the schema, the table, columns and indexes. A complete schema means no DDL at all.</summary>
    private async Task CreateOrMigrateAsync(TableShape? known, CancellationToken cancellationToken)
    {
        var shape = known ?? await LoadShapeAsync(cancellationToken).ConfigureAwait(false);
        if (shape.Complete)
        {
            return;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock(hashtext('ziarno.usage.{_options.Schema}'));\n" + SchemaDdl(), connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The script for the owner of the schema: the same commands as in <see cref="EnsureCreatedAsync"/>, safe to run again, in one transaction. It runs
    /// nothing by itself.
    /// </summary>
    /// <param name="grantTo">The application role that gets rights to the rows and the sequence, without ownership; null leaves out <c>GRANT</c>.</param>
    public string GetSchemaScript(string? grantTo = null)
    {
        var grants = grantTo is null ? "" : $"""
            GRANT USAGE ON SCHEMA {_options.Schema} TO {PostgresSchemaCheck.QuoteRole(grantTo)};
            GRANT SELECT, INSERT, UPDATE, DELETE ON {_table} TO {PostgresSchemaCheck.QuoteRole(grantTo)};
            GRANT USAGE, SELECT ON SEQUENCE {_options.Schema}.{TableName}_id_seq TO {PostgresSchemaCheck.QuoteRole(grantTo)};

            """;
        return $"-- Ziarno, the usage table in schema {_options.Schema}: a script for the owner of the schema, safe to run again.\nBEGIN;\n"
            + $"SELECT pg_advisory_xact_lock(hashtext('ziarno.usage.{_options.Schema}'));\n{SchemaDdl()}\n{grants}COMMIT;\n";
    }

    /// <summary>The commands shared by <see cref="EnsureCreatedAsync"/> and <see cref="GetSchemaScript"/>, without the advisory lock.</summary>
    private string SchemaDdl()
    {
        var added = string.Join("\n", AllColumns.Where(static c => c.Added is not null)
            .Select(c => $"ALTER TABLE {_table} ADD COLUMN IF NOT EXISTS {c.Name} {c.Added};"));
        var indexes = string.Join("\n", Indexes.Select(i => $"CREATE INDEX IF NOT EXISTS {i.Name} ON {_table} {i.Definition};"));
        return $"""
            {PostgresSchemaCheck.CreateSchemaSql(_options.Schema)}
            CREATE TABLE IF NOT EXISTS {_table} (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                at timestamptz NOT NULL,
                tenant text,
                user_id text,
                task text NOT NULL,
                model text NOT NULL,
                provider text NOT NULL,
                provider_model text,
                operation text NOT NULL,
                streaming boolean NOT NULL,
                input_tokens bigint NOT NULL,
                cached_input_tokens bigint NOT NULL,
                cache_write_input_tokens bigint NOT NULL,
                output_tokens bigint NOT NULL,
                reasoning_tokens bigint NOT NULL,
                cost numeric,
                currency text,
                duration_ms integer NOT NULL,
                success boolean NOT NULL,
                error text);
            {added}
            {indexes}
            """;
    }

    /// <summary>The command for the owner of the table: the missing columns, and the index of operations when its column is missing.</summary>
    private string OwnerSql(IReadOnlyCollection<string> missing)
    {
        var columns = AllColumns.Where(c => missing.Contains(c.Name))
            .Select(c => $"ADD COLUMN IF NOT EXISTS {c.Name} {c.Added ?? c.Type}")
            .ToList();
        var sql = $"ALTER TABLE {_table} {string.Join(", ", columns)};";
        if (missing.Contains("ai_operation_id"))
        {
            var index = Indexes.Single(static i => i.Name == "llm_usage_tenant_ai_operation");
            sql += $" CREATE INDEX IF NOT EXISTS {index.Name} ON {_table} {index.Definition};";
        }

        return sql;
    }

    /// <summary>A warning once for each set of missing columns, and a note once they have been added.</summary>
    private void ReportMissing(TableShape shape, string? failure)
    {
        if (!shape.Found)
        {
            return;
        }

        var key = shape.Missing.Length == 0 ? null : string.Join(", ", shape.Missing);
        var previous = Interlocked.Exchange(ref _warnedMissing, key);
        if (key is not null && key != previous)
        {
            _logger?.LogWarning(
                "Usage table {Table}: missing columns {Missing}. Records are written without them, and reports show those fields as 0 or null. " +
                "The application role did not add them ({Reason}); the owner of the table runs: {Sql}",
                _table, key, failure ?? "not tried", OwnerSql(shape.Missing));
        }
        else if (key is null && previous is not null)
        {
            _logger?.LogInformation("Usage table {Table}: the missing columns have been added; records are complete again", _table);
        }
    }

    private static Task WriteLongAsync(NpgsqlBinaryImporter importer, long value, CancellationToken cancellationToken) =>
        importer.WriteAsync(value, NpgsqlDbType.Bigint, cancellationToken);
}
