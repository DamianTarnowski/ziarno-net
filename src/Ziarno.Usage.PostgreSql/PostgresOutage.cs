using System.IO;
using System.Net.Sockets;
using Npgsql;

namespace Ziarno.Usage.PostgreSql;

/// <summary>
/// A short break in the work of the database, such as a nightly restart. Repeat only operations that change nothing when run again after a COMMIT
/// with an unknown result.
/// </summary>
internal static class PostgresOutage
{
    /// <summary>How long settlements left over from an outage may take when the application is closing.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Whether the error means a broken connection, or one that is not ready yet. <see cref="NpgsqlException.IsTransient"/> is too wide: it also
    /// covers a full disk and a lack of memory.
    /// </summary>
    internal static bool Is(Exception error) => error switch
    {
        PostgresException postgres => postgres.SqlState is "57P01" or "57P02" or "57P03" or "57P05" or "53300" or ['0', '8', ..],
        NpgsqlException { InnerException: { } inner } => inner is IOException or SocketException or TimeoutException || Is(inner),
        // Several hosts in the connection string: one error for each host that did not answer.
        AggregateException hosts => hosts.InnerExceptions.Any(static host => host is IOException or SocketException || Is(host)),
        TimeoutException => true,
        _ => false,
    };
}
