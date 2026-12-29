using Ziarno.Usage.PostgreSql;

namespace Ziarno.DatabaseTests;

/// <summary>One run of the usage sink with a connection that breaks at COMMIT of the second batch.</summary>
internal static class UsageInterruption
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static LlmUsageRecord Record(string task, DateTimeOffset at, long tokens = 1) => new()
    {
        Task = task, Model = "model", Provider = "provider", Tenant = "tenant-a", User = "user-1", Operation = "chat", Timestamp = at, InputTokens = tokens,
        Cost = 0.01m, Currency = "USD",
    };

    public static CommitCut.Moment After(bool committed) => committed ? CommitCut.Moment.AfterCommit : CommitCut.Moment.BeforeCommit;

    public static async Task InterruptAsync(Server server, CommitCut.Moment moment, LlmUsageRecord[] earlier, LlmUsageRecord[] interrupted, string[] expected,
        Func<string, string>? prepare = null, Func<string, string>? beforeDrop = null, Func<TestSchema, Task>? after = null)
    {
        await using var schema = new TestSchema();
        await using var proxy = new CommitCut(schema.ConnectionString, moment)
        {
            BeforeDrop = beforeDrop is null ? null : () => schema.ExecuteAsync(beforeDrop(schema.Name)),
        };
        var limit = TimeSpan.FromSeconds(30);
        var sink = new PostgresUsageSink(new() { Schema = schema.Name, ConnectionString = proxy.ConnectionString, BatchSize = interrupted.Length });
        try
        {
            await sink.EnsureCreatedAsync(Ct);
            foreach (var record in earlier)
            {
                await sink.RecordAsync(record, Ct);
            }

            await sink.FlushAsync(Ct).WaitAsync(limit, Ct);
            if (prepare is not null)
            {
                await schema.ExecuteAsync(prepare(schema.Name));
            }

            await proxy.ArmAsync(schema, server);
            foreach (var record in interrupted)
            {
                await sink.RecordAsync(record, Ct);
            }

            await sink.RecordAsync(Record("next", interrupted[^1].Timestamp.AddMilliseconds(1), 3), Ct);
            await proxy.Cut.Task.WaitAsync(limit, Ct);
            await sink.FlushAsync(Ct).WaitAsync(limit, Ct);

            Assert.Equal(expected, await schema.RowsAsync($"SELECT task, count(*) FROM {schema.Name}.llm_usage GROUP BY task ORDER BY task COLLATE \"C\""));
            Assert.Equal((0L, 0), (sink.Dropped, sink.Unconfirmed));
            if (after is not null)
            {
                await after(schema);
            }
        }
        finally
        {
            try
            {
                await sink.DisposeAsync();
            }
            catch (PostgresUsageUnconfirmedCommitException)
            {
                // The assertions have already reported a write that is stuck.
            }
        }
    }
}
