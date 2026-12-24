using Ziarno.Batch;

#pragma warning disable ZIARNO028 // Sprawdzamy dopasowanie manifestu bez połączenia z dostawcą.

namespace Ziarno.Tests;

public sealed class BatchManifestTests
{
    [Theory]
    [InlineData("")]
    [InlineData("id\n")]
    [InlineData("id/sprawa")]
    [InlineData("dokument-ą")]
    public void Invalid_id_does_not_get_into_the_manifest(string id)
    {
        Assert.Throws<ArgumentException>(() => new BatchManifest([id]));
    }

    [Fact]
    public void Requires_an_id_and_rejects_a_duplicate()
    {
        Assert.Throws<ArgumentException>(() => new BatchManifest([]));
        Assert.Throws<ArgumentException>(() => new BatchManifest(["dokument-1", "dokument-1"]));
    }

    [Fact]
    public void Complete_batch_may_contain_an_item_error()
    {
        string[] savedIds = ["A", "a"];
        var manifest = new BatchManifest(savedIds);
        savedIds[0] = "podmiana";
        var results = Results(2, "a", "A");

        var check = manifest.Check(results);

        Assert.True(check.IsComplete);
        Assert.Equal(results.Cost, check.Cost);
        Assert.Same(results, check.Results);
        Assert.Equal(["A", "a"], manifest.CustomIds);
    }

    [Fact]
    public void Matching_count_is_not_enough_with_a_replaced_duplicate_or_empty_id()
    {
        var check = new BatchManifest(["A", "B", "C", "D"]).Check(Results(4, "A", "A", "X", ""));

        Assert.False(check.IsComplete);
        Assert.True(check.MatchesProviderCount);
        Assert.Equal(["B", "C", "D"], check.MissingCustomIds);
        Assert.Equal(["X"], check.UnexpectedCustomIds);
        Assert.Equal(["A"], check.DuplicateCustomIds);
        Assert.Equal(1, check.InvalidIdCount);
        Assert.Null(check.Cost);
    }

    [Fact]
    public void Correct_id_list_is_not_enough_when_the_batch_state_has_a_different_count()
    {
        var check = new BatchManifest(["A"]).Check(Results(2, "A"));

        Assert.Empty(check.MissingCustomIds);
        Assert.False(check.MatchesProviderCount);
        Assert.False(check.IsComplete);
        Assert.Null(check.Cost);
    }

    private static BatchResults Results(int reportedCount, params string[] ids) => new(
        new BatchJob
        {
            Id = "zb1:zadanie:alias:batch_example",
            ProviderBatchId = "batch_example",
            Task = "zadanie",
            Model = "alias",
            Provider = "test",
            Status = BatchStatus.Completed,
            Counts = new BatchCounts(reportedCount, 0, reportedCount, 0),
        },
        ids.Select(id => new BatchItemResult(id, BatchItemOutcome.Failed, null, null)).ToArray(),
        0m,
        "USD");
}
