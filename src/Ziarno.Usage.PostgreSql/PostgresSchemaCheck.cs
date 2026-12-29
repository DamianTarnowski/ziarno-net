using Npgsql;

namespace Ziarno.Usage.PostgreSql;

/// <summary>
/// Checks the tables without running DDL. A role that may only read and write rows cannot run <c>CREATE SCHEMA IF NOT EXISTS</c> (PostgreSQL
/// checks the right before it checks that the schema exists) or <c>CREATE INDEX IF NOT EXISTS</c> on a table it does not own, even when everything
/// is already there. So <c>EnsureCreatedAsync</c> reads the catalog first, which every role may do, and stops there when nothing is missing.
/// </summary>
internal static class PostgresSchemaCheck
{
    /// <param name="Missing">Objects that are missing, described for the error message; empty when the schema is complete.</param>
    /// <param name="Role">The role of the session (<c>current_user</c>), for <c>GRANT</c> in the script for the owner.</param>
    internal sealed record State(List<string> Missing, string Role);

    /// <summary>Which of the given schema, tables (<c>relkind</c> r/p) and indexes (i/I) exist.</summary>
    public static async Task<State> InspectAsync(
        NpgsqlDataSource source, string schema, IReadOnlyList<string> tables, IReadOnlyList<string> indexes, CancellationToken cancellationToken)
    {
        var names = string.Join(", ", tables.Concat(indexes).Select(n => "'" + n + "'"));
        await using var command = source.CreateCommand($"""
            SELECT 'u', current_user::text, ''
            UNION ALL SELECT 's', nspname::text, '' FROM pg_catalog.pg_namespace WHERE nspname = @schema
            UNION ALL SELECT 'r', c.relname::text, c.relkind::text FROM pg_catalog.pg_class c
              JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname IN ({names})
            """);
        command.Parameters.AddWithValue("schema", schema);
        var role = "";
        var found = false;
        var relations = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                switch (reader.GetString(0))
                {
                    case "u":
                        role = reader.GetString(1);
                        break;
                    case "s":
                        found = true;
                        break;
                    default:
                        relations[reader.GetString(1)] = reader.GetString(2);
                        break;
                }
            }
        }

        if (!found)
        {
            return new State([$"schema {schema} (all of it)"], role);
        }

        List<string> missing =
        [
            .. tables.Where(t => relations.GetValueOrDefault(t) is not ("r" or "p")).Select(t => $"table {schema}.{t}"),
            .. indexes.Where(i => relations.GetValueOrDefault(i) is not ("i" or "I")).Select(i => $"index {schema}.{i}"),
        ];
        return new State(missing, role);
    }

    /// <summary>
    /// Waits until whoever is creating the schema under the advisory lock <paramref name="lockKey"/> has finished: the owner's script or another
    /// instance. A check of the catalog after a refusal (42501) then sees the committed tables. An advisory lock needs no rights.
    /// </summary>
    public static async Task WaitForLockAsync(NpgsqlDataSource source, string lockKey, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock(hashtext('{lockKey}'))", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The error for a role that may not create what is missing: the list, the error of the database and the script for the owner.</summary>
    public static string OwnerRequired(string store, string schema, State state, PostgresException error, string script, string scriptMethod) =>
        $"{store} in schema {schema} is missing: {string.Join("; ", state.Missing)}. The role {state.Role} may not create it "
        + $"({error.SqlState}: {error.MessageText}). The owner of the schema runs the script below once ({scriptMethod}, safe to run again), "
        + $"and the application then starts as it is:\n{script}";

    /// <summary>
    /// <c>CREATE SCHEMA</c> only when the schema does not exist: <c>CREATE SCHEMA IF NOT EXISTS</c> checks the <c>CREATE</c> right in the database
    /// first, so the owner of the schema alone could not add a missing table. Two stores that create the same schema at the same moment under their
    /// own locks end with 23505 or 42P06; the schema exists by then, so the block ignores it.
    /// </summary>
    public static string CreateSchemaSql(string schema) =>
        $"DO $schema$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = '{schema}') THEN CREATE SCHEMA IF NOT EXISTS {schema}; END IF; "
        + "EXCEPTION WHEN unique_violation OR duplicate_schema THEN NULL; END $schema$;";

    /// <summary>The role name in quotation marks, with case and characters unchanged.</summary>
    public static string QuoteRole(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        return "\"" + role.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
