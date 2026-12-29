using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Ziarno.Usage.Sqlite;

internal static class SqliteUsageFile
{
    // Windows paths are not case sensitive, so two spellings of one path are one file and one queue.
    private static readonly ConcurrentDictionary<string, Lock> WriteGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// The queue of writes from this process to the file, shared by usage and budgets. SQLite does not queue its waiters: each one retries
    /// from time to time, so with a slow disk and many writes at once some of them exceeded BusyTimeoutSeconds, and a usage record or
    /// a settlement was lost. Hold it from the start of the transaction to COMMIT, also while enabling WAL and truncating the log,
    /// with no <c>await</c> inside.
    /// </summary>
    public static Lock WriteGate(string filePath) => WriteGates.GetOrAdd(Path.GetFullPath(filePath), static _ => new Lock());

    public static string ConnectionString(string filePath, int busyTimeoutSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentOutOfRangeException.ThrowIfLessThan(busyTimeoutSeconds, 1);
        return new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(filePath),
            DefaultTimeout = busyTimeoutSeconds,
            Pooling = false,
        }.ToString();
    }

    public static SqliteConnection Open(string connectionString, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var options = Command(connection, "PRAGMA synchronous=FULL; PRAGMA secure_delete=ON;");
            options.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public static SqliteCommand Command(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }
}
