using Npgsql;
using Ziarno.Budgets;
using Ziarno.Usage.PostgreSql;

namespace Ziarno.DatabaseTests;

/// <summary>A database that works and refuses: wrong settings, text it cannot store, a deadlock, a row locked by someone else, a column added a moment ago.</summary>
public sealed class DatabaseErrorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BudgetRequest Request(string tenant = "tenant-a", string? user = null, decimal cost = 0.01m) =>
        new(new BudgetSubject(tenant, user), "chat", "model", cost, "USD");

    private static async Task<PostgresLlmBudget> BudgetAsync(TestSchema schema, TimeProvider? time = null, bool failOpen = false)
    {
        var budget = new PostgresLlmBudget(new()
        {
            ConnectionString = schema.ConnectionString, Schema = schema.Name, FailOpen = failOpen, Limits = new BudgetLimits(TenantDaily: 100m),
        }, time);
        await budget.EnsureCreatedAsync(Ct);
        return budget;
    }

    /// <summary>With FailOpen a call may go through while the database is away. A wrong setting never passes by itself, so it would switch the budget off for good.</summary>
    [Theory]
    [InlineData("Database", "ziarno_no_such_database", PostgresErrorCodes.InvalidCatalogName)]
    [InlineData("Username", "ziarno_no_such_role", null)]   // 28000 or 28P01, depending on the authentication method
    public async Task Fail_open_does_not_cover_a_wrong_setting(string key, string value, string? state)
    {
        await using var schema = new TestSchema();
        await using var budget = new PostgresLlmBudget(new()
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(schema.ConnectionString) { [key] = value }.ConnectionString, Schema = schema.Name, FailOpen = true,
        });
        var error = await Assert.ThrowsAsync<PostgresException>(() => budget.ReserveAsync(Request(), Ct).AsTask());
        Assert.StartsWith(state ?? "28", error.SqlState, StringComparison.Ordinal);
    }

    /// <summary>PostgreSQL refuses U+0000. A payer with this character must not get calls without a limit.</summary>
    [Fact]
    public async Task Fail_open_does_not_cover_a_payer_that_cannot_be_stored()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema, failOpen: true);
        foreach (var request in new[] { Request("tenant\0a"), Request(user: "user\0a") })
        {
            await Assert.ThrowsAsync<PostgresException>(() => budget.ReserveAsync(request, Ct).AsTask());
        }
    }

    [Fact]
    public async Task A_reservation_that_lost_a_deadlock_is_repeated()
    {
        await using var schema = new TestSchema();
        await using var budget = await BudgetAsync(schema);
        // The sequence keeps its value after a rollback, so only the first attempt fails.
        await schema.ExecuteAsync($"""
            CREATE SEQUENCE {schema.Name}.attempts;
            CREATE FUNCTION {schema.Name}.deadlock_once() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('{schema.Name}.attempts') = 1 THEN RAISE EXCEPTION 'deadlock detected' USING ERRCODE = '40P01'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER deadlock_once BEFORE INSERT ON {schema.Name}.llm_budget_reservations FOR EACH ROW EXECUTE FUNCTION {schema.Name}.deadlock_once();
            """);
        await budget.ReserveAsync(Request(), Ct);
        Assert.Equal((0.01m, 0.01m), await budget.SpentAsync("tenant-a", Ct));
    }

    /// <summary>Waiting for a locked row while holding others is half of a deadlock with a reservation. The cleanup leaves that row for the next time.</summary>
    [Fact]
    public async Task Cleaning_up_does_not_wait_for_a_locked_reservation()
    {
        await using var schema = new TestSchema();
        var clock = new TestClock();
        await using var budget = await BudgetAsync(schema, clock);
        await budget.ReserveAsync(Request("tenant-old"), Ct);
        await budget.ReserveAsync(Request("tenant-locked"), Ct);
        clock.Shift = TimeSpan.FromHours(3);

        await using var other = await schema.OpenAsync();
        await using var transaction = await other.BeginTransactionAsync(Ct);
        await using var hold = new NpgsqlCommand($"SELECT 1 FROM {schema.Name}.llm_budget_reservations WHERE tenant = 'tenant-locked' FOR UPDATE", other, transaction);
        await hold.ExecuteNonQueryAsync(Ct);

        // Every 500th reservation cleans up.
        await Parallel.ForEachAsync(Enumerable.Range(0, 498), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
            async (i, ct) => await budget.ReserveAsync(Request($"tenant-{i % 8}"), ct)).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await transaction.RollbackAsync(Ct);
        Assert.Equal(["tenant-locked"], await schema.RowsAsync(
            $"SELECT DISTINCT tenant FROM {schema.Name}.llm_budget_reservations WHERE tenant IN ('tenant-old', 'tenant-locked')"));
    }

    /// <summary>
    /// The owner has just added the columns and another instance already writes them. This instance still remembers the old list; if it removed only the
    /// identifier, nobody could find the role and the team of that user again.
    /// </summary>
    [Fact]
    public async Task Removing_a_user_covers_columns_added_a_moment_ago()
    {
        await using var schema = new TestSchema();
        var (role, connection) = await schema.ApplicationRoleAsync();
        await using var owner = new PostgresUsageSink(new() { ConnectionString = schema.ConnectionString, Schema = schema.Name });
        await owner.EnsureCreatedAsync(Ct);
        await schema.ExecuteAsync($"""
            ALTER TABLE {schema.Name}.llm_usage DROP COLUMN usage_role, DROP COLUMN usage_team;
            GRANT USAGE ON SCHEMA {schema.Name} TO {role};
            GRANT SELECT, INSERT, UPDATE ON {schema.Name}.llm_usage TO {role};
            """);
        await using var sink = new PostgresUsageSink(new() { ConnectionString = connection, Schema = schema.Name });
        await sink.RecordAsync(Record(), Ct);
        await sink.FlushAsync(Ct);

        await owner.EnsureCreatedAsync(Ct);
        await owner.RecordAsync(Record(), Ct);
        await owner.FlushAsync(Ct);
        const string Rows = "SELECT user_id, usage_role, usage_team, count(*) FROM {0}.llm_usage GROUP BY 1, 2, 3 ORDER BY 2";
        Assert.Equal(["user-1:manager:sales:1", "user-1:null:null:1"], await schema.RowsAsync(string.Format(null, Rows, schema.Name)));

        Assert.Equal(2, await sink.AnonymizeUserAsync("tenant-a", "user-1", Ct));
        Assert.Equal(["null:null:null:2"], await schema.RowsAsync(string.Format(null, Rows, schema.Name)));
    }

    /// <summary>A record is stored without U+0000. A field of the gateway must not lose the whole record, and removing the user has to find what was stored.</summary>
    [Fact]
    public async Task A_character_that_cannot_be_stored_loses_neither_the_record_nor_the_removal()
    {
        await using var schema = new TestSchema();
        await using var sink = new PostgresUsageSink(new() { ConnectionString = schema.ConnectionString, Schema = schema.Name });
        await sink.EnsureCreatedAsync(Ct);
        await sink.RecordAsync(Record() with
        {
            Tenant = "tenant\0a", User = "user\0\uD83D", LiteLlmCalls = [new LiteLlmCall { ClientAttemptId = "attempt", CallId = "call\0a", ModelGroup = "group\0a" }],
        }, Ct);
        await sink.FlushAsync(Ct);
        Assert.Equal(0, sink.Dropped);
        Assert.Equal(["tenanta:calla:groupa"], await schema.RowsAsync(
            $"SELECT tenant, litellm_calls->0->>'CallId', litellm_calls->0->>'ModelGroup' FROM {schema.Name}.llm_usage"));
        Assert.Equal(1, await sink.AnonymizeUserAsync("tenant\0a", "user\0\uD83D", Ct));
    }

    private static LlmUsageRecord Record() => new()
    {
        Timestamp = DateTimeOffset.UtcNow, Tenant = "tenant-a", User = "user-1", Role = "manager", Team = "sales", Task = "chat", Model = "model", Provider = "provider",
        Operation = "chat", InputTokens = 1, Cost = 0.01m, Currency = "USD",
    };
}
