using static Ziarno.DatabaseTests.UsageInterruption;

namespace Ziarno.DatabaseTests;

/// <summary>After an interrupted COMMIT the table can hold rows that look like the lost ones, or rows changed in the meantime.</summary>
public sealed class UsageSimilarRowsTests
{
    /// <summary>The same server knows what became of the transaction, so a similar row from an earlier batch means nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_identical_record_of_an_earlier_batch_does_not_replace_the_interrupted_one(bool committed)
    {
        var record = Record("repeated", DateTimeOffset.UtcNow);
        await InterruptAsync(Server.Same, After(committed), [record], [record], ["next:1", "repeated:2"]);
    }

    /// <summary>
    /// Another instance wrote an identical record in the same microsecond. A batch is written as a whole or not at all, so one similar row does not
    /// mean that it got in.
    /// </summary>
    [Theory]
    [InlineData(Server.NumberOfAnotherCommitted, true)]
    [InlineData(Server.NumberOfAnotherCommitted, false)]
    [InlineData(Server.NumberForgotten, true)]
    [InlineData(Server.NumberForgotten, false)]
    public async Task One_similar_row_does_not_replace_a_batch(Server server, bool committed)
    {
        var at = DateTimeOffset.UtcNow;
        await InterruptAsync(server, After(committed), [Record("similar", at)], [Record("similar", at), Record("interrupted", at, 2)],
            ["interrupted:1", "next:1", "similar:2"]);
    }

    [Theory]
    [InlineData(Server.NumberOfAnotherCommitted, true)]
    [InlineData(Server.NumberOfAnotherCommitted, false)]
    [InlineData(Server.Restarted, false)]
    public async Task A_record_of_another_operation_does_not_replace_the_interrupted_one(Server server, bool committed)
    {
        var record = Record("similar", DateTimeOffset.UtcNow);
        await InterruptAsync(server, After(committed), [record with { AiOperation = new AiOperationContext("operation-1", "chat") }],
            [record with { AiOperation = new AiOperationContext("operation-2", "chat") }], ["next:1", "similar:2"]);
    }

    /// <summary>The database is still committing when the connection is already gone. Writing again at that moment would add a second row.</summary>
    [Fact]
    public async Task A_commit_in_progress_is_waited_for()
    {
        var at = DateTimeOffset.UtcNow;
        await InterruptAsync(Server.Same, CommitCut.Moment.WhileCommitting, [Record("earlier", at)], [Record("interrupted", at, 2)],
            ["earlier:1", "interrupted:1", "next:1"], prepare: static schema => CommitCut.SlowCommitSql(schema, "llm_usage"));
    }

    /// <summary>The user was removed between the write and the check: a row without the identifier is still the same batch.</summary>
    [Theory]
    [InlineData(Server.Same)]
    [InlineData(Server.Restarted)]
    [InlineData(Server.NumberOfAnotherRolledBack)]
    public async Task A_removed_user_does_not_come_back(Server server)
    {
        var at = DateTimeOffset.UtcNow;
        await InterruptAsync(server, CommitCut.Moment.AfterCommit, [Record("earlier", at)], [Record("interrupted", at, 2)],
            ["earlier:1", "interrupted:1", "next:1"], beforeDrop: static schema => $"UPDATE {schema}.llm_usage SET user_id = NULL",
            after: static async schema => Assert.Equal(0, await schema.ScalarAsync<long>(
                $"SELECT count(*) FROM {schema.Name}.llm_usage WHERE task = 'interrupted' AND user_id IS NOT NULL")));
    }

    /// <summary>The application deleted the rows before the check, and the server ran without a break: its answer is enough, so deleted data stays deleted.</summary>
    [Fact]
    public async Task A_deleted_row_does_not_come_back()
    {
        var at = DateTimeOffset.UtcNow;
        await InterruptAsync(Server.Same, CommitCut.Moment.AfterCommit, [Record("earlier", at)], [Record("interrupted", at, 2)],
            ["earlier:1", "next:1"], beforeDrop: static schema => $"DELETE FROM {schema}.llm_usage WHERE task = 'interrupted'");
    }
}
