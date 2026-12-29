using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Ziarno.Budgets;
using Ziarno.Usage.PostgreSql;

namespace Ziarno.DatabaseTests;

/// <summary>An application role that may read and write rows, but owns nothing and creates nothing.</summary>
public sealed partial class RoleTests
{
    private const decimal Cost = 0.0125m;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LlmUsageRecord Record(string task) => new()
    {
        Timestamp = new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero), Tenant = "tenant-a", User = "user-1", Task = task, Model = "model",
        Provider = "provider", Operation = "chat", InputTokens = 100, OutputTokens = 10, Cost = Cost, Currency = "USD", Success = true,
        InputAudioTokens = 3, ThinkingDroppedBlocks = 2, StrictGrammarRetries = 1, AiOperation = new AiOperationContext("operation-" + task, "chat"), Round = 1,
    };

    private static async Task WorkAsync(PostgresUsageSink sink, PostgresLlmBudget budget, string task, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var reservation = await budget.ReserveAsync(new BudgetRequest(new BudgetSubject("tenant-a", "user-1"), task, "model", Cost, "USD"), Ct);
            await budget.SettleAsync(reservation, Cost, Ct);
            await sink.RecordAsync(Record(task), Ct);
        }

        await sink.FlushAsync(Ct);
        Assert.Equal(0, sink.Dropped);
    }

    [Fact]
    public async Task The_script_from_the_error_is_all_that_the_owner_has_to_run()
    {
        await using var schema = new TestSchema();
        var (role, connection) = await schema.ApplicationRoleAsync();
        using var statements = new StatementLog();
        await using var sink = new PostgresUsageSink(new() { ConnectionString = connection, Schema = schema.Name, FlushInterval = TimeSpan.FromMilliseconds(50) });
        await using var budget = new PostgresLlmBudget(new() { ConnectionString = connection, Schema = schema.Name, Limits = new BudgetLimits(TenantDaily: 1m) });

        async Task RunScriptsAsync(string usageMissing, string budgetMissing)
        {
            var scripts = "";
            foreach (var (ensure, missing) in new (Func<Task>, string)[]
            {
                (() => sink.EnsureCreatedAsync(Ct), usageMissing), (() => budget.EnsureCreatedAsync(Ct), budgetMissing),
            })
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(ensure);
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.IsType<PostgresException>(error.InnerException).SqlState);
                Assert.Contains(missing, error.Message, StringComparison.Ordinal);
                Assert.Contains($"TO \"{role}\";", error.Message, StringComparison.Ordinal);
                scripts += error.Message[(error.Message.IndexOf('\n') + 1)..];
            }

            await schema.ExecuteAsync(scripts);
            var (count, ddl) = await statements.DuringAsync(async () =>
            {
                await sink.EnsureCreatedAsync(Ct);
                await budget.EnsureCreatedAsync(Ct);
            });
            Assert.True(count >= 2, "The log sees no statements of Npgsql, so the check of DDL would mean nothing.");
            Assert.Empty(ddl);
        }

        await RunScriptsAsync(schema.Name, schema.Name);
        await WorkAsync(sink, budget, "first", 12);
        Assert.Equal((12 * Cost, 12 * Cost), await budget.SpentAsync("tenant-a", Ct));

        await schema.ExecuteAsync($"DROP TABLE {schema.Name}.llm_usage; DROP TABLE {schema.Name}.llm_budget_settlements;");
        await RunScriptsAsync("llm_usage", "llm_budget_settlements");
        await WorkAsync(sink, budget, "second", 3);
        Assert.Equal(["second:3"], await schema.RowsAsync($"SELECT task, count(*) FROM {schema.Name}.llm_usage GROUP BY task"));
    }

    [Fact]
    public async Task A_role_that_may_not_add_columns_writes_to_those_that_exist_until_the_owner_adds_them()
    {
        await using var schema = new TestSchema();
        var (role, connection) = await schema.ApplicationRoleAsync();
        await using (var owner = new PostgresUsageSink(new() { ConnectionString = schema.ConnectionString, Schema = schema.Name }))
        await using (var ownerBudget = new PostgresLlmBudget(new() { ConnectionString = schema.ConnectionString, Schema = schema.Name }))
        {
            await owner.EnsureCreatedAsync(Ct);
            await ownerBudget.EnsureCreatedAsync(Ct);
        }

        await schema.ExecuteAsync($"""
            ALTER TABLE {schema.Name}.llm_usage DROP COLUMN input_audio_tokens, DROP COLUMN ai_operation_id, DROP COLUMN thinking_dropped_blocks,
                DROP COLUMN strict_grammar_retries;
            GRANT USAGE ON SCHEMA {schema.Name} TO {role};
            GRANT SELECT, INSERT ON {schema.Name}.llm_usage TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON {schema.Name}.llm_budget_spent, {schema.Name}.llm_budget_reservations, {schema.Name}.llm_budget_settlements TO {role};
            """);
        var log = new TestLog();
        await using var sink = new PostgresUsageSink(new()
        {
            ConnectionString = connection, Schema = schema.Name, FlushInterval = TimeSpan.FromMilliseconds(50), MissingColumnsRecheckInterval = TimeSpan.FromSeconds(1),
        }, log);
        await using var budget = new PostgresLlmBudget(new() { ConnectionString = connection, Schema = schema.Name, Limits = new BudgetLimits(TenantDaily: 1m) });
        await budget.EnsureCreatedAsync(Ct);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => sink.EnsureCreatedAsync(Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);

        await WorkAsync(sink, budget, "before", 5);
        var day = new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero);
        var before = Assert.Single(await sink.ByModelAsync("tenant-a", day, day.AddDays(1), Ct));
        Assert.Equal((5L, 0L, (long?)null, (long?)null), (before.Calls, before.InputAudioTokens, before.ThinkingDroppedBlocks, before.StrictGrammarRetries));
        Assert.Empty(await sink.GetOperationAsync("tenant-a", "operation-before", Ct));

        // The owner runs the command from the warning, and the application needs no restart.
        const string Marker = "the owner of the table runs: ";
        var warning = Assert.Single(log.At(LogLevel.Warning));
        await schema.ExecuteAsync(warning[(warning.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length)..]);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        await WorkAsync(sink, budget, "after", 2);

        Assert.Equal(["after:2:6:4:2", "before:5:0:null:null"], await schema.RowsAsync($"""
            SELECT task, count(*), sum(input_audio_tokens), sum(thinking_dropped_blocks), sum(strict_grammar_retries) FROM {schema.Name}.llm_usage GROUP BY task ORDER BY task
            """));
        Assert.Equal(2, (await sink.GetOperationAsync("tenant-a", "operation-after", Ct)).Count);
        Assert.Equal((7 * Cost, 7 * Cost), await budget.SpentAsync("tenant-a", Ct));
        Assert.Single(log.At(LogLevel.Warning));
        Assert.Contains(log.At(LogLevel.Information), static line => line.Contains("records are complete again", StringComparison.Ordinal));
    }

    /// <summary>Statements that Npgsql sent within one operation of the test, read from its traces.</summary>
    private sealed partial class StatementLog : IDisposable
    {
        private const string RootName = "Ziarno.DatabaseTests.Statements";
        private static readonly ActivitySource Root = new(RootName);
        private readonly ActivityListener _listener;
        private readonly ConcurrentQueue<string> _statements = new();
        private ActivityTraceId _trace;

        public StatementLog()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name is "Npgsql" or RootName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.Source.Name == "Npgsql" && activity.TraceId == _trace)
                    {
                        _statements.Enqueue(activity.TagObjects.FirstOrDefault(static tag => tag.Key is "db.query.text" or "db.statement").Value as string ?? activity.DisplayName);
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public async Task<(int Count, string[] Ddl)> DuringAsync(Func<Task> action)
        {
            _statements.Clear();
            using (var root = Root.StartActivity("statements")!)
            {
                _trace = root.TraceId;
                await action();
            }

            var all = _statements.ToArray();
            return (all.Length, [.. all.Where(static statement => Ddl().IsMatch(statement))]);
        }

        public void Dispose() => _listener.Dispose();

        [GeneratedRegex(@"\b(CREATE|ALTER|DROP|GRANT|REVOKE|COMMENT\s+ON)\b|\bDO\s+\$", RegexOptions.IgnoreCase)]
        private static partial Regex Ddl();
    }
}
