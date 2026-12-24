using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Ziarno;

/// <summary>Reason why <see cref="UsageExport"/> rejected an export of the AI cost ledger.</summary>
public enum UsageExportRejectionReason
{
    /// <summary>The export succeeded within both limits.</summary>
    None = 0,

    /// <summary>The number of records exceeded <see cref="UsageExportOptions.MaxRecords"/>; the export was rejected as a whole.</summary>
    RecordLimitExceeded = 1,

    /// <summary>The size of the resulting UTF-8 file exceeded <see cref="UsageExportOptions.MaxBytes"/>; the export was rejected as a whole.</summary>
    ByteLimitExceeded = 2,
}

/// <summary>
/// Settings for exporting the detailed AI cost ledger (<see cref="UsageExport"/>): hard limits on the number of rows
/// (10,000 by default) and UTF-8 bytes (4 MiB by default), no user data in the default export, an explicit start of recording
/// (null stays null) and a note stating that the amounts are estimates.
/// </summary>
public sealed record UsageExportOptions
{
    public const int DefaultMaxRecords = 10_000;
    public const int MaxAllowedRecords = 250_000;
    public const int DefaultMaxBytes = 4 * 1024 * 1024;
    public const int MaxAllowedBytes = 64 * 1024 * 1024;
    public static string DefaultDisclaimer =>
        (ZiarnoTexts.Polish
            ? "Szacunki aplikacji na podstawie zapisanej taryfy — nie zastępują faktury dostawcy ani nie uwzględniają rabatów, kredytów ani podatków."
            : "Application estimates based on the recorded price list; they do not replace the provider's invoice and do not include discounts, credits or taxes.");

    /// <summary>Maximum number of records in one export (10,000 by default, range 1–250,000).</summary>
    public int MaxRecords { get; init; } = DefaultMaxRecords;

    /// <summary>
    /// Maximum size of the output in UTF-8 bytes (4 MiB by default, range 256 B–64 MiB).
    /// The CSV header and metadata row alone take about 490 B, so a CSV with an empty result needs a limit
    /// of at least ~512 B (JSON without the note fits in 256 B).
    /// </summary>
    public int MaxBytes { get; init; } = DefaultMaxBytes;

    /// <summary>Optional start of the exported date range (normalized to UTC).</summary>
    public DateTimeOffset? FromUtc { get; init; }

    /// <summary>Optional end of the exported date range (normalized to UTC; must be &gt;= <see cref="FromUtc"/>).</summary>
    public DateTimeOffset? ToUtc { get; init; }

    /// <summary>
    /// Known start of cost recording in the system (normalized to UTC); <see langword="null"/> means that there is no confirmed
    /// start date (an empty result does not prove that there were no earlier costs).
    /// </summary>
    public DateTimeOffset? RecordingStartedAtUtc { get; init; }

    /// <summary>Whether to include the <c>user</c> column/field with the user identifier (<see langword="false"/> by default, to minimize PII).</summary>
    public bool IncludeUser { get; init; }

    /// <summary>Optional note explaining that the amounts are application estimates (up to 512 characters).</summary>
    public string? Disclaimer { get; init; } = DefaultDisclaimer;

    internal void Validate()
    {
        if (MaxRecords < 1 || MaxRecords > MaxAllowedRecords)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRecords), MaxRecords, $"MaxRecords must be in [1, {MaxAllowedRecords}].");
        }

        if (MaxBytes < 256 || MaxBytes > MaxAllowedBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBytes), MaxBytes, $"MaxBytes must be in [256, {MaxAllowedBytes}].");
        }

        if (FromUtc is { } from && ToUtc is { } to && from.ToUniversalTime() > to.ToUniversalTime())
        {
            throw new ArgumentException("FromUtc must not be later than ToUtc.", nameof(FromUtc));
        }

        if (Disclaimer is { Length: > 512 })
        {
            throw new ArgumentException("Disclaimer may have at most 512 characters.", nameof(Disclaimer));
        }
    }
}

/// <summary>
/// Result of a deterministic export of the cost ledger (<see cref="UsageExport.ExportCsv"/> / <see cref="UsageExport.ExportJson"/>).
/// On rejection (<see cref="Succeeded"/> == <see langword="false"/>) <see cref="Content"/> is always <see langword="null"/>,
/// <see cref="RecordCount"/> is the number of records read when the limit was exceeded (<c>MaxRecords + 1</c> for
/// <see cref="UsageExportRejectionReason.RecordLimitExceeded"/>), and <see cref="ByteCount"/> is a lower bound of the UTF-8 size
/// at which the export stopped (in JSON including the 2 closing bytes <c>]}</c>).
/// </summary>
public sealed record UsageExportResult(
    bool Succeeded,
    UsageExportRejectionReason RejectionReason,
    string? Content,
    int RecordCount,
    int ByteCount,
    string ContentType,
    string SuggestedFileName);

/// <summary>
/// Reflection-free (Native AOT) exporter of the detailed AI usage ledger (<see cref="LlmUsageRecord"/>) to
/// RFC 4180 CSV and to JSON (schema <c>ziarno.usage-export.v1</c>). Exceeding the row or byte limit rejects the whole export
/// instead of truncating the file. The exporter distinguishes a missing price (<see langword="null"/>)
/// from zero (<c>0</c>) with full <see cref="decimal"/> precision, protects CSV against spreadsheet formula injection (OWASP:
/// <c>= + - @ | \t \r</c>, full-width and hidden characters) and covers only billing and operational columns
/// (deliberately without the diagnostic round/reasoning fields and without prompts or model responses).
/// </summary>
public static class UsageExport
{
    public const string CsvContentType = "text/csv; charset=utf-8";
    public const string JsonContentType = "application/json; charset=utf-8";


    /// <summary>
    /// Exports usage records to strict CSV (RFC 4180, CRLF, UTF-8, OWASP formula protection).
    /// The first data row has <c>row_type=meta</c> and describes the UTC range, <c>recording_started_at_utc</c> and the note
    /// (present even for an empty result); the following rows have <c>row_type=record</c>. A missing price gives an empty cell
    /// (never <c>0</c>).
    /// </summary>
    public static UsageExportResult ExportCsv(IEnumerable<LlmUsageRecord> records, UsageExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        var opts = options ?? new UsageExportOptions();
        opts.Validate();

        var fileName = BuildFileName(opts, "csv");
        var sb = new StringBuilder(1024);
        var bytes = 0;

        var header = opts.IncludeUser
            ? "row_type,timestamp_utc,tenant,user,task,operation,operation_id,operation_name,operation_version,model,provider,provider_model_id,streaming,success,error,token_source,transport_attempts,input_tokens,cached_input_tokens,cache_write_input_tokens,output_tokens,reasoning_tokens,input_audio_tokens,output_audio_tokens,characters,audio_duration_ms,images,video_duration_ms,videos,duration_ms,currency,cost,from_utc,to_utc,recording_started_at_utc,disclaimer\r\n"
            : "row_type,timestamp_utc,tenant,task,operation,operation_id,operation_name,operation_version,model,provider,provider_model_id,streaming,success,error,token_source,transport_attempts,input_tokens,cached_input_tokens,cache_write_input_tokens,output_tokens,reasoning_tokens,input_audio_tokens,output_audio_tokens,characters,audio_duration_ms,images,video_duration_ms,videos,duration_ms,currency,cost,from_utc,to_utc,recording_started_at_utc,disclaimer\r\n";

        if (!TryAppendChunk(sb, header, opts.MaxBytes, ref bytes))
        {
            return new UsageExportResult(false, UsageExportRejectionReason.ByteLimitExceeded, null, 0, bytes, CsvContentType, fileName);
        }

        // Metadata row (always present, also for 0 records).
        var rowBuf = new StringBuilder(256);
        AppendCsvMetaRow(rowBuf, opts);
        if (!TryAppendChunk(sb, rowBuf.ToString(), opts.MaxBytes, ref bytes))
        {
            return new UsageExportResult(false, UsageExportRejectionReason.ByteLimitExceeded, null, 0, bytes, CsvContentType, fileName);
        }

        var count = 0;
        foreach (var record in records)
        {
            if (record is null)
            {
                throw new ArgumentException("The collection of usage records must not contain a null element.", nameof(records));
            }

            count++;
            if (count > opts.MaxRecords)
            {
                return new UsageExportResult(false, UsageExportRejectionReason.RecordLimitExceeded, null, count, bytes, CsvContentType, fileName);
            }

            rowBuf.Clear();
            AppendCsvRecordRow(rowBuf, record, opts.IncludeUser);
            if (!TryAppendChunk(sb, rowBuf.ToString(), opts.MaxBytes, ref bytes))
            {
                return new UsageExportResult(false, UsageExportRejectionReason.ByteLimitExceeded, null, count, bytes, CsvContentType, fileName);
            }
        }

        return new UsageExportResult(true, UsageExportRejectionReason.None, sb.ToString(), count, bytes, CsvContentType, fileName);
    }

    /// <summary>
    /// Exports usage records to compact, typed UTF-8 JSON without reflection (Native AOT, <see cref="Utf8JsonWriter"/>).
    /// It keeps the original strings (without the CSV spreadsheet prefixes) and exact types (<c>cost: null</c> vs <c>cost: 0</c>,
    /// <c>recordingStartedAtUtc: null</c>). Exceeding the record or byte limit rejects the whole export.
    /// </summary>
    public static UsageExportResult ExportJson(IEnumerable<LlmUsageRecord> records, UsageExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        var opts = options ?? new UsageExportOptions();
        opts.Validate();

        var fileName = BuildFileName(opts, "json");
        var buffer = new ArrayBufferWriter<byte>(1024);
        var count = 0;

        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "ziarno.usage-export.v1");
            WriteOptionalUtc(writer, "fromUtc", opts.FromUtc);
            WriteOptionalUtc(writer, "toUtc", opts.ToUtc);
            WriteOptionalUtc(writer, "recordingStartedAtUtc", opts.RecordingStartedAtUtc);
            if (opts.Disclaimer is not null)
            {
                writer.WriteString("disclaimer", opts.Disclaimer);
            }
            else
            {
                writer.WriteNull("disclaimer");
            }

            writer.WriteStartArray("records");
            writer.Flush();
            if (buffer.WrittenCount + 2 > opts.MaxBytes)
            {
                return new UsageExportResult(false, UsageExportRejectionReason.ByteLimitExceeded, null, 0, buffer.WrittenCount + 2, JsonContentType, fileName);
            }

            foreach (var record in records)
            {
                if (record is null)
                {
                    throw new ArgumentException("The collection of usage records must not contain a null element.", nameof(records));
                }

                count++;
                if (count > opts.MaxRecords)
                {
                    return new UsageExportResult(false, UsageExportRejectionReason.RecordLimitExceeded, null, count, buffer.WrittenCount + 2, JsonContentType, fileName);
                }

                WriteJsonRecord(writer, record, opts.IncludeUser);
                writer.Flush();
                // Reserve 2 bytes for the closing "]}"
                if (buffer.WrittenCount + 2 > opts.MaxBytes)
                {
                    return new UsageExportResult(false, UsageExportRejectionReason.ByteLimitExceeded, null, count, buffer.WrittenCount + 2, JsonContentType, fileName);
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
        }

        if (buffer.WrittenCount > opts.MaxBytes)
        {
            return new UsageExportResult(false, UsageExportRejectionReason.ByteLimitExceeded, null, count, buffer.WrittenCount, JsonContentType, fileName);
        }

        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        return new UsageExportResult(true, UsageExportRejectionReason.None, json, count, buffer.WrittenCount, JsonContentType, fileName);
    }

    private static void AppendCsvMetaRow(StringBuilder sb, UsageExportOptions opts)
    {
        sb.Append("meta");
        // Empty record columns (31 with user, 30 without) before the 4 metadata columns.
        var emptyCols = opts.IncludeUser ? 31 : 30;
        for (var i = 0; i < emptyCols; i++)
        {
            sb.Append(',');
        }

        sb.Append(',');
        AppendCsvText(sb, FormatUtc(opts.FromUtc));
        sb.Append(',');
        AppendCsvText(sb, FormatUtc(opts.ToUtc));
        sb.Append(',');
        AppendCsvText(sb, FormatUtc(opts.RecordingStartedAtUtc));
        sb.Append(',');
        AppendCsvText(sb, opts.Disclaimer);
        sb.Append("\r\n");
    }

    private static void AppendCsvRecordRow(StringBuilder sb, LlmUsageRecord r, bool includeUser)
    {
        sb.Append("record,");
        AppendCsvText(sb, FormatUtc(r.Timestamp));
        sb.Append(',');
        AppendCsvText(sb, r.Tenant);
        if (includeUser)
        {
            sb.Append(',');
            AppendCsvText(sb, r.User);
        }

        sb.Append(',');
        AppendCsvText(sb, r.Task);
        sb.Append(',');
        AppendCsvText(sb, r.Operation);
        sb.Append(',');
        AppendCsvText(sb, r.AiOperation?.Id);
        sb.Append(',');
        AppendCsvText(sb, r.AiOperation?.Name);
        sb.Append(',');
        AppendCsvText(sb, r.AiOperation?.Version);
        sb.Append(',');
        AppendCsvText(sb, r.Model);
        sb.Append(',');
        AppendCsvText(sb, r.Provider);
        sb.Append(',');
        AppendCsvText(sb, r.ProviderModelId);
        sb.Append(',').Append(r.Streaming ? "true" : "false");
        sb.Append(',').Append(r.Success ? "true" : "false");
        sb.Append(',');
        if (r.Error is { } err)
        {
            sb.Append(err.ToString());
        }

        sb.Append(',').Append(r.TokenSource.ToString());
        sb.Append(',');
        if (r.ModelTransportAttempts is { } attempts)
        {
            sb.Append(attempts.ToString(CultureInfo.InvariantCulture));
        }

        sb.Append(',').Append(r.InputTokens.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.CachedInputTokens.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.CacheWriteInputTokens.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.OutputTokens.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.ReasoningTokens.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.InputAudioTokens.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.OutputAudioTokens.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.Characters.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.AudioDurationMs.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.Images.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.VideoDurationMs.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(r.Videos.ToString(CultureInfo.InvariantCulture));
        sb.Append(',').Append(((long)Math.Round(r.Duration.TotalMilliseconds, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture));
        sb.Append(',');
        AppendCsvText(sb, r.Currency);
        sb.Append(',');
        if (r.Cost is { } cost)
        {
            // Full decimal precision without scientific notation and without zeroing micro-costs < 5e-11 (consistent with JSON).
            sb.Append(cost.ToString("0.############################", CultureInfo.InvariantCulture));
        }

        // 4 empty range metadata columns on a record row.
        sb.Append(",,,,\r\n");
    }

#pragma warning disable ZIARNO008
    private static void AppendCsvText(StringBuilder sb, string? value) => SpreadsheetText.AppendCsvCell(sb, value);
#pragma warning restore ZIARNO008

    private static void WriteJsonRecord(Utf8JsonWriter writer, LlmUsageRecord r, bool includeUser)
    {
        writer.WriteStartObject();
        writer.WriteString("timestampUtc", FormatUtc(r.Timestamp));
        WriteNullableString(writer, "tenant", r.Tenant);
        if (includeUser)
        {
            WriteNullableString(writer, "user", r.User);
        }

        writer.WriteString("task", r.Task);
        writer.WriteString("operation", r.Operation);
        WriteNullableString(writer, "operationId", r.AiOperation?.Id);
        WriteNullableString(writer, "operationName", r.AiOperation?.Name);
        WriteNullableString(writer, "operationVersion", r.AiOperation?.Version);
        writer.WriteString("model", r.Model);
        writer.WriteString("provider", r.Provider);
        WriteNullableString(writer, "providerModelId", r.ProviderModelId);
        writer.WriteBoolean("streaming", r.Streaming);
        writer.WriteBoolean("success", r.Success);
        WriteNullableString(writer, "error", r.Error?.ToString());
        writer.WriteString("tokenSource", r.TokenSource.ToString());
        if (r.ModelTransportAttempts is { } attempts)
        {
            writer.WriteNumber("transportAttempts", attempts);
        }
        else
        {
            writer.WriteNull("transportAttempts");
        }
        if (r.LiteLlmCalls is { Count: > 0 } calls)
        {
            WriteLiteLlmCalls(writer, calls);
        }

        writer.WriteNumber("inputTokens", r.InputTokens);
        writer.WriteNumber("cachedInputTokens", r.CachedInputTokens);
        writer.WriteNumber("cacheWriteInputTokens", r.CacheWriteInputTokens);
        writer.WriteNumber("outputTokens", r.OutputTokens);
        writer.WriteNumber("reasoningTokens", r.ReasoningTokens);
        writer.WriteNumber("inputAudioTokens", r.InputAudioTokens);
        writer.WriteNumber("outputAudioTokens", r.OutputAudioTokens);
        writer.WriteNumber("characters", r.Characters);
        writer.WriteNumber("audioDurationMs", r.AudioDurationMs);
        writer.WriteNumber("images", r.Images);
        writer.WriteNumber("videoDurationMs", r.VideoDurationMs);
        writer.WriteNumber("videos", r.Videos);
        writer.WriteNumber("durationMs", (long)Math.Round(r.Duration.TotalMilliseconds, MidpointRounding.AwayFromZero));
        WriteNullableString(writer, "currency", r.Currency);
        if (r.Cost is { } cost)
        {
            writer.WriteNumber("cost", cost);
        }
        else
        {
            writer.WriteNull("cost");
        }

        writer.WriteEndObject();
    }

    private static void WriteLiteLlmCalls(Utf8JsonWriter writer, IReadOnlyList<LiteLlmCall> calls)
    {
        writer.WriteStartArray("liteLlmCalls");
        foreach (var call in calls)
        {
            writer.WriteStartObject();
            writer.WriteString("clientAttemptId", call.ClientAttemptId);
            WriteNullableString(writer, "callId", call.CallId);
            WriteNullableString(writer, "deploymentId", call.DeploymentId);
            WriteNullableString(writer, "modelGroup", call.ModelGroup);
            WriteNullableString(writer, "gatewayVersion", call.GatewayVersion);
            WriteNullableString(writer, "appliedGuardrails", call.AppliedGuardrails);
            WriteNullableString(writer, "pinnedModelRevision", call.PinnedModelRevision);
            WriteNullableString(writer, "pinnedConfigurationRevision", call.PinnedConfigurationRevision);
            WriteNullableString(writer, "promptSha256", call.PromptSha256);
            if (call.OutcomeUnknown) writer.WriteBoolean("outcomeUnknown", true);
            if (call.StatusCode is { } status) writer.WriteNumber("statusCode", status);
            if (call.Retries is { } retries) writer.WriteNumber("retries", retries);
            if (call.Fallbacks is { } fallbacks) writer.WriteNumber("fallbacks", fallbacks);
            if (call.HeaderCostUsd is { } headerCost) writer.WriteNumber("headerCostUsd", headerCost);
            if (call.TerminalCostUsd is { } terminalCost) writer.WriteNumber("terminalCostUsd", terminalCost);
            if (call.UsedCostUsd is { } usedCost) writer.WriteNumber("usedCostUsd", usedCost);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static bool TryAppendChunk(StringBuilder sb, string chunk, int maxBytes, ref int totalBytes)
    {
        var chunkBytes = Encoding.UTF8.GetByteCount(chunk);
        if ((long)totalBytes + chunkBytes > maxBytes)
        {
            totalBytes = (int)Math.Min(int.MaxValue, (long)totalBytes + chunkBytes);
            return false;
        }

        sb.Append(chunk);
        totalBytes += chunkBytes;
        return true;
    }

    private static string BuildFileName(UsageExportOptions opts, string ext)
    {
        if (opts.FromUtc is { } from && opts.ToUtc is { } to)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"ziarno-usage-{from.ToUniversalTime():yyyyMMdd}-{to.ToUniversalTime():yyyyMMdd}.{ext}");
        }

        return $"ziarno-usage-export.{ext}";
    }

    private static string? FormatUtc(DateTimeOffset? value) =>
        value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static void WriteOptionalUtc(Utf8JsonWriter writer, string propertyName, DateTimeOffset? value)
    {
        if (value is { } dto)
        {
            writer.WriteString(propertyName, dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }
        else
        {
            writer.WriteNull(propertyName);
        }
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(propertyName, value);
        }
        else
        {
            writer.WriteNull(propertyName);
        }
    }
}
