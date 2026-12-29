using Ziarno.Usage.PostgreSql;
using static Ziarno.DatabaseTests.UsageInterruption;

namespace Ziarno.DatabaseTests;

/// <summary>
/// The connection breaks during COMMIT, on the same server, after a restart, and with a server that does not know the transaction number or gave it
/// to someone else. Writing has to go on, and every record has to be in the table exactly once.
/// </summary>
public sealed class UsageOutageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<Server, bool> Servers()
    {
        var cases = new TheoryData<Server, bool>();
        foreach (var server in Enum.GetValues<Server>())
        {
            cases.Add(server, true);
            cases.Add(server, false);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public async Task Writing_goes_on_and_a_record_is_in_the_table_once(Server server, bool committed)
    {
        var at = DateTimeOffset.UtcNow;   // an earlier record of the same moment must not pass for the lost one
        await InterruptAsync(server, After(committed), [Record("earlier", at)], [Record("interrupted", at, 2)], ["earlier:1", "interrupted:1", "next:1"]);
    }

    /// <summary>The database came back during a 16 second pause between attempts. Closing writes the queue instead of waiting 10 s and dropping it.</summary>
    [Fact]
    public async Task Closing_during_a_pause_writes_the_queue_when_the_database_is_back()
    {
        await using var schema = new TestSchema();
        await using (var owner = new PostgresUsageSink(new() { ConnectionString = schema.ConnectionString, Schema = schema.Name }))
        {
            await owner.EnsureCreatedAsync(Ct);
        }

        await using var wire = new FaultProxy(schema.ConnectionString) { Down = true };
        var log = new TestLog();
        var sink = new PostgresUsageSink(new() { ConnectionString = wire.ConnectionString, Schema = schema.Name, BatchSize = 1 }, log);
        await sink.RecordAsync(Record("chat", DateTimeOffset.UtcNow), Ct);
        for (var i = 0; i < 600 && !log.Lines.Any(static line => line.Contains("(attempt 4)", StringComparison.Ordinal)); i++)
        {
            await Task.Delay(100, Ct);
        }

        wire.Down = false;
        await sink.DisposeAsync();

        Assert.Equal(0, sink.Dropped);
        Assert.Equal(1, await schema.ScalarAsync<long>($"SELECT count(*) FROM {schema.Name}.llm_usage"));
    }
}
