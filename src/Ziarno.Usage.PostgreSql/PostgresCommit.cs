using Npgsql;

namespace Ziarno.Usage.PostgreSql;

/// <summary>
/// A transaction remembered before COMMIT, so that the database can be asked what became of it when the connection breaks. After a server crash
/// the number of a transaction whose log never reached the disk is given to another one, and "committed" would then describe someone else's
/// write. That is why the number is kept together with the moment since which the server has been running without a break.
/// </summary>
internal readonly record struct PostgresCommit(long TransactionId, DateTimeOffset ServerSince)
{
    // When a single server process crashes, the main process keeps running and its start time does not change. PostgreSQL then resets the
    // statistics, and stats_reset gives it away. Statistics reset by an administrator look like a break too: the rows decide in that case.
    private const string ServerSinceSql = "greatest(pg_postmaster_start_time(), (SELECT stats_reset FROM pg_stat_bgwriter))";

    /// <summary>The last command before COMMIT. The bigint form of the number also works in PostgreSQL 11 and 12.</summary>
    internal static async Task<PostgresCommit> IdentifyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT txid_current(), {ServerSinceSql};", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new PostgresCommit(reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1))
            : throw new InvalidOperationException("The database returned no transaction number.");
    }

    /// <summary>
    /// The state of the transaction: "in progress", "committed", "aborted", or null when the number is older than the log. <c>Certain</c> means the
    /// server has been running without a break since the write, so the state describes this transaction. Otherwise the rows decide.
    /// </summary>
    internal async Task<(string? Status, bool Certain)> ReadAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            // A replica may not have the latest transactions of the primary yet, so its answer settles nothing.
            await using var command = new NpgsqlCommand(
                $"SELECT CASE WHEN pg_is_in_recovery() THEN 'in progress' ELSE txid_status(@id) END, {ServerSinceSql};", connection);
            command.Parameters.AddWithValue("id", TransactionId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1) == ServerSince)
                : (null, false);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InvalidParameterValue)
        {
            return ("aborted", false);   // a number from the future: after replaying its log the server does not know that transaction
        }
    }
}
