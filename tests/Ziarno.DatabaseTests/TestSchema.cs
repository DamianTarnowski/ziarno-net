using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ziarno.DatabaseTests;

/// <summary>A schema of one test on the server from ZIARNO_TEST_POSTGRES, dropped at the end together with what the test put into it.</summary>
internal sealed class TestSchema : IAsyncDisposable
{
    private const string Variable = "ZIARNO_TEST_POSTGRES";
    private readonly NpgsqlDataSource _admin;
    private string? _role;

    public TestSchema()
    {
        var configured = Environment.GetEnvironmentVariable(Variable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(configured), $"No database: set {Variable} to a PostgreSQL connection string.");
        ConnectionString = configured!;
        _admin = NpgsqlDataSource.Create(ConnectionString);
    }

    public string Name { get; } = "ziarno_test_" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>The role that owns the tables of the test.</summary>
    public string ConnectionString { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A role without rights of its own, created for the test. The connection logs in as the owner and switches with SET ROLE, so it has only the
    /// rights of that role. Skips the test when the configured role has no CREATEROLE.
    /// </summary>
    public async Task<(string Role, string ConnectionString)> ApplicationRoleAsync()
    {
        var role = Name + "_app";
        try
        {
            await ExecuteAsync($"CREATE ROLE {role} NOLOGIN");
            _role = role;
            await ExecuteAsync($"GRANT {role} TO CURRENT_USER");
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            Assert.Skip($"The role in {Variable} has no CREATEROLE.");
        }

        return (role, new NpgsqlConnectionStringBuilder(ConnectionString) { Options = $"-c role={role}", ApplicationName = role }.ConnectionString);
    }

    public Task ExecuteAsync(string sql) => RunAsync(sql, Ct);

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = _admin.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Rows as text, with the values separated by a colon.</summary>
    public async Task<string[]> RowsAsync(string sql)
    {
        await using var command = _admin.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(string.Join(':', Enumerable.Range(0, reader.FieldCount).Select(i =>
                reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return [.. rows];
    }

    public ValueTask<NpgsqlConnection> OpenAsync() => _admin.OpenConnectionAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await RunAsync($"DROP SCHEMA IF EXISTS {Name} CASCADE", CancellationToken.None);
            if (_role is not null)
            {
                await RunAsync($"DROP OWNED BY {_role}; DROP ROLE {_role}", CancellationToken.None);
            }
        }
        finally
        {
            await _admin.DisposeAsync();
        }
    }

    private async Task RunAsync(string sql, CancellationToken cancellationToken)
    {
        await using var command = _admin.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>A clock that the test moves.</summary>
internal sealed class TestClock(DateTimeOffset? start = null) : TimeProvider
{
    private readonly TimeSpan _offset = start is { } at ? at - DateTimeOffset.UtcNow : TimeSpan.Zero;

    public TimeSpan Shift { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset + Shift;
}

/// <summary>Log lines from the information level up, with the exception: what an operator would read.</summary>
internal sealed class TestLog : ILogger
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyCollection<string> Lines => _lines;

    public IEnumerable<string> At(LogLevel level) => _lines.Where(line => line.StartsWith(level + ": ", StringComparison.Ordinal));

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            _lines.Enqueue($"{logLevel}: {formatter(state, exception)}{(exception is null ? "" : " | " + exception)}");
        }
    }
}
