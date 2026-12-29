using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace Ziarno.Usage.PostgreSql;

/// <summary>What to group the usage of one tenant by.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public enum UsageDimension
{
    User,
    Function,
    Role,
    Team,
    DataClass,
}

public sealed partial class PostgresUsageSink
{
    /// <summary>
    /// Totals of one tenant from <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive). An empty key means that the record has no
    /// value for this dimension. Role and team are those at the time of the call. The application decides who may read the report.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public Task<IReadOnlyList<UsageTotals>> ByDimensionAsync(string tenant, UsageDimension dimension,
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        if (from >= to) throw new ArgumentOutOfRangeException(nameof(to), "The end of the period must be later than its start.");
        var column = dimension switch
        {
            UsageDimension.User => "user_id",
            UsageDimension.Function => "ai_operation_name",
            UsageDimension.Role => "usage_role",
            UsageDimension.Team => "usage_team",
            UsageDimension.DataClass => "data_class",
            _ => throw new ArgumentOutOfRangeException(nameof(dimension)),
        };
        return TotalsAsync(shape => shape.Has(column) ? $"coalesce({column}, '')" : "''::text",
            tenant, from, to, cancellationToken, exactTenant: true);
    }

    private static Task WriteLiteLlmCallsAsync(NpgsqlBinaryImporter importer, IReadOnlyList<LiteLlmCall>? calls, CancellationToken ct)
    {
        if (calls is not { Count: > 0 }) return importer.WriteNullAsync(ct);
        var persisted = calls.Select(call => new LiteLlmCall
        {
            ClientAttemptId = StorableText.Clean(call.ClientAttemptId),
            CallId = StorableText.Clean(call.CallId),
            DeploymentId = StorableText.Clean(call.DeploymentId),
            ModelGroup = StorableText.Clean(call.ModelGroup),
            GatewayVersion = StorableText.Clean(call.GatewayVersion),
            StatusCode = call.StatusCode,
            OutcomeUnknown = call.OutcomeUnknown,
            DataClass = StorableText.Clean(call.DataClass),
            PinnedModelRevision = StorableText.Clean(call.PinnedModelRevision),
            PinnedConfigurationRevision = StorableText.Clean(call.PinnedConfigurationRevision),
            HeaderCostUsd = call.HeaderCostUsd,
            TerminalCostUsd = call.TerminalCostUsd,
            UsedCostUsd = call.UsedCostUsd,
        }).ToArray();
        return importer.WriteAsync(JsonSerializer.Serialize(persisted, UsageCallJson.Default.LiteLlmCallArray), NpgsqlDbType.Jsonb, ct);
    }

    private static IReadOnlyList<LiteLlmCall>? ReadLiteLlmCalls(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var calls = JsonSerializer.Deserialize(reader.GetString(ordinal), UsageCallJson.Default.LiteLlmCallArray);
        return calls is null ? null : Array.AsReadOnly(calls);
    }
}

[JsonSerializable(typeof(LiteLlmCall[]))]
internal sealed partial class UsageCallJson : JsonSerializerContext;
