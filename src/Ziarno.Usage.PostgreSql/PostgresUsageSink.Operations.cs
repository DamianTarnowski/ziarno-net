using Npgsql;

namespace Ziarno.Usage.PostgreSql;

public sealed partial class PostgresUsageSink
{
    /// <summary>
    /// Usage records of one operation of the application, in the order they were written. The tenant is matched exactly: <see cref="NoTenant"/> is an
    /// ordinary name here, not records without a tenant. Child operations have their own identifiers and are not included. Records still waiting in this
    /// process can be written first with <see cref="FlushAsync"/>. The identifier links calls and is not an idempotency key: a repeated write is
    /// a separate record.
    /// </summary>
    public async Task<IReadOnlyList<LlmUsageRecord>> GetOperationAsync(
        string tenant, string operationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        if (tenant.Any(char.IsControl))
        {
            throw new ArgumentException("The tenant must not contain control characters.", nameof(tenant));
        }

        if (operationId.Length > 128 || operationId.Any(char.IsControl))
        {
            throw new ArgumentException("The operation identifier must have at most 128 characters and no control characters.", nameof(operationId));
        }

        var records = new List<LlmUsageRecord>();
        await ReadWithShapeAsync(async shape =>
        {
            records.Clear();

            // A table without the operation columns has no records of any operation; other missing columns read as null.
            if (!shape.Has("ai_operation_id") || !shape.Has("ai_operation_name"))
            {
                return;
            }

            var select = string.Join(", ", AllColumns.Select(c => shape.Has(c.Name) ? c.Name : $"NULL::{c.Type} AS {c.Name}"));
            await using var command = _dataSource.CreateCommand($"""
                SELECT {select} FROM {_table}
                WHERE tenant = @tenant AND ai_operation_id = @operation
                ORDER BY id
                """);
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("operation", operationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                records.Add(Read(reader));
            }
        }, cancellationToken).ConfigureAwait(false);

        return records;
    }

    private static LlmUsageRecord Read(NpgsqlDataReader reader)
    {
        var operation = new AiOperationContext(reader.GetString(21), reader.GetString(23))
        {
            ParentId = NullableText(reader, 22),
            Version = NullableText(reader, 24),
        };
        return new LlmUsageRecord
        {
            Timestamp = reader.GetFieldValue<DateTimeOffset>(0),
            Tenant = NullableText(reader, 1),
            User = NullableText(reader, 2),
            Task = reader.GetString(3),
            Model = reader.GetString(4),
            Provider = reader.GetString(5),
            ProviderModelId = NullableText(reader, 6),
            Operation = reader.GetString(7),
            Streaming = reader.GetBoolean(8),
            InputTokens = reader.GetInt64(9),
            CachedInputTokens = reader.GetInt64(10),
            CacheWriteInputTokens = reader.GetInt64(11),
            OutputTokens = reader.GetInt64(12),
            ReasoningTokens = reader.GetInt64(13),
            Cost = reader.IsDBNull(14) ? null : reader.GetDecimal(14),
            Currency = NullableText(reader, 15),
            Duration = TimeSpan.FromMilliseconds(reader.GetInt32(16)),
            Success = reader.GetBoolean(17),
            Error = Enum.TryParse<LlmErrorKind>(NullableText(reader, 18), out var error) ? error : null,
            InputAudioTokens = NullableCount(reader, 19),
            OutputAudioTokens = NullableCount(reader, 20),
            AiOperation = operation,
            Round = reader.IsDBNull(25) ? null : reader.GetInt32(25),
            Characters = NullableCount(reader, 26),
            AudioDurationMs = NullableCount(reader, 27),
            Images = NullableCount(reader, 28),
            TokenSource = NullableText(reader, 29) switch
            {
                nameof(UsageTokenSource.Provider) => UsageTokenSource.Provider,
                nameof(UsageTokenSource.Estimate) => UsageTokenSource.Estimate,
                nameof(UsageTokenSource.Mixed) => UsageTokenSource.Mixed,
                nameof(UsageTokenSource.UnitBilled) => UsageTokenSource.UnitBilled,
                _ => UsageTokenSource.Unknown,
            },
            VideoDurationMs = NullableCount(reader, 30),
            Videos = NullableCount(reader, 31),
            ThinkingDroppedBlocks = NullableCount(reader, 32),
            ThinkingRecoverRetries = NullableCount(reader, 33),
            StrictGrammarRetries = NullableCount(reader, 34),
            StrictGrammarDemotedTools = NullableCount(reader, 35),
            Role = NullableText(reader, 36),
            Team = NullableText(reader, 37),
            DataClass = NullableText(reader, 38),
            LiteLlmCalls = ReadLiteLlmCalls(reader, 39),
        };
    }

    private static string? NullableText(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static long NullableCount(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? 0 : reader.GetInt64(ordinal);
}
