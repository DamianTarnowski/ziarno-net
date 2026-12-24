using System.Text.Json;
using System.Text.Json.Nodes;
using Ziarno.Evidence;

namespace Ziarno.Tests;

/// <summary>Consistency of versioned dependency metadata; the tests do not imitate responses or behavior of models.</summary>
public sealed class EvidenceImpactTests
{
    private static readonly AiSourceVersion Root = new("source/invoice", "v1");
    private static readonly DateTimeOffset Snapshot = new(2026, 11, 7, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Options_are_explicit_and_immutable_and_the_bounds_cover_a_small_and_a_large_read()
    {
        var defaults = new AiEvidenceImpactOptions();
        Assert.Equal((16, 1000), (defaults.MaxDepth, defaults.MaxEvidence));
        Assert.Equal((1, 1), (new AiEvidenceImpactOptions(1, 1).MaxDepth, new AiEvidenceImpactOptions(1, 1).MaxEvidence));
        var largest = new AiEvidenceImpactOptions(64, 10_000);
        Assert.Equal((64, 10_000), (largest.MaxDepth, largest.MaxEvidence));
    }

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(-1, 1000)]
    [InlineData(65, 1000)]
    [InlineData(16, 0)]
    [InlineData(16, -1)]
    [InlineData(16, 10_001)]
    public void Invalid_limits_do_not_pass_as_valid_options(int depth, int count) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiEvidenceImpactOptions(depth, count));

    [Theory]
    [InlineData(AiEvidenceImpactLimitKind.Depth, 16)]
    [InlineData(AiEvidenceImpactLimitKind.EvidenceCount, 1000)]
    public void Limit_exception_exposes_only_the_kind_and_the_number(AiEvidenceImpactLimitKind kind, int limit)
    {
        var exception = new AiEvidenceImpactLimitException(kind, limit);
        Assert.Equal(kind, exception.Kind);
        Assert.Equal(limit, exception.Limit);
        Assert.Equal(new AiEvidenceImpactLimitException(AiEvidenceImpactLimitKind.Depth, 1).Message, exception.Message);
        Assert.DoesNotContain(Root.Id, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData((AiEvidenceImpactLimitKind)0, 1)]
    [InlineData(AiEvidenceImpactLimitKind.Depth, 0)]
    [InlineData(AiEvidenceImpactLimitKind.Depth, 65)]
    [InlineData(AiEvidenceImpactLimitKind.EvidenceCount, -1)]
    [InlineData(AiEvidenceImpactLimitKind.EvidenceCount, 10_001)]
    public void Exception_does_not_accept_an_unknown_bound(AiEvidenceImpactLimitKind kind, int limit) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiEvidenceImpactLimitException(kind, limit));

    [Fact]
    public void Empty_report_is_a_measurement_of_metadata_and_not_a_default_time_or_a_zero_result()
    {
        var report = new AiEvidenceImpactReport(Root, [], Snapshot);
        Assert.Empty(report.Items);
        Assert.Equal(Root, report.PreviousSource);
        Assert.Equal(Snapshot, report.SnapshotAt);
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactReport(Root, [], default));
        Assert.Throws<ArgumentNullException>(() => new AiEvidenceImpactReport(null!, [], Snapshot));
        Assert.Throws<ArgumentNullException>(() => new AiEvidenceImpactReport(Root, null!, Snapshot));
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactReport(Root, [null!], Snapshot));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65)]
    public void Item_does_not_accept_an_invalid_distance(int depth) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiEvidenceImpactItem(Evidence("a", null, Root), depth, Root));

    [Fact]
    public void Witness_of_an_item_must_be_the_exact_version_of_its_source()
    {
        var evidence = Evidence("a", null, Root);
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactItem(evidence, 1, new(Root.Id, "v2")));
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactItem(evidence, 1, new("SOURCE/invoice", Root.Version)));
        Assert.Throws<ArgumentNullException>(() => new AiEvidenceImpactItem(null!, 1, Root));
        Assert.Throws<ArgumentNullException>(() => new AiEvidenceImpactItem(evidence, 1, null!));
    }

    [Fact]
    public void Report_copies_and_sorts_regardless_of_the_order_of_the_given_items()
    {
        var read = Evidence("B", new("read", "r1"), Root);
        var other = Evidence("a", null, Root);
        var source = new AiSourceVersion("read", "r1");
        var effect = Evidence("effect", new("task", "t1"), source);
        List<AiEvidenceImpactItem> input = [new(effect, 2, source), new(other, 1, Root), new(read, 1, Root)];
        var report = new AiEvidenceImpactReport(Root, input, Snapshot);
        input.Clear();
        Assert.Equal(["B", "a", "effect"], report.Items.Select(i => i.Evidence.Id));
        Assert.Equal([1, 1, 2], report.Items.Select(i => i.Depth));
        Assert.True(Assert.IsAssignableFrom<ICollection<AiEvidenceImpactItem>>(report.Items).IsReadOnly);
        Assert.Throws<NotSupportedException>(() => ((IList<AiEvidenceImpactItem>)report.Items).Clear());
    }

    [Fact]
    public void Repeated_evidence_does_not_pass_as_two_dependencies()
    {
        var item = new AiEvidenceImpactItem(Evidence("a", null, Root), 1, Root);
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactReport(Root, [item, item], Snapshot));
    }

    [Fact]
    public void Shared_inputs_have_one_canonical_shortest_witness()
    {
        var sourceA = new AiSourceVersion("read/A", "v1");
        var sourceB = new AiSourceVersion("read/B", "v1");
        var a = new AiEvidenceImpactItem(Evidence("a", new(sourceA.Id, sourceA.Version), Root), 1, Root);
        var b = new AiEvidenceImpactItem(Evidence("b", new(sourceB.Id, sourceB.Version), Root), 1, Root);
        var join = Evidence("joined", new("summary", "v1"), sourceB, sourceA);
        var report = new AiEvidenceImpactReport(Root, [new(join, 2, sourceA), b, a], Snapshot);
        Assert.Equal(sourceA, report.Items[2].ViaSource);
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactReport(Root, [a, b, new(join, 2, sourceB)], Snapshot));
    }

    [Fact]
    public void Tie_between_versions_of_the_same_artifact_is_broken_by_ordinal_version_order()
    {
        var one = new AiSourceVersion("read", "A");
        var two = new AiSourceVersion("read", "a");
        var first = new AiEvidenceImpactItem(Evidence("first", new(one.Id, one.Version), Root), 1, Root);
        var second = new AiEvidenceImpactItem(Evidence("second", new(two.Id, two.Version), Root), 1, Root);
        var final = Evidence("final", null, two, one);
        var report = new AiEvidenceImpactReport(Root, [second, new(final, 2, one), first], Snapshot);
        Assert.Equal(one, report.Items.Last().ViaSource);
    }

    [Fact]
    public void Cycle_reachable_from_the_root_does_not_increase_the_distance_of_a_known_result_version()
    {
        var a = new AiSourceVersion("artifact/A", "v1");
        var b = new AiSourceVersion("artifact/B", "v1");
        var first = new AiEvidenceImpactItem(Evidence("one", new(a.Id, a.Version), Root), 1, Root);
        var second = new AiEvidenceImpactItem(Evidence("two", new(b.Id, b.Version), a), 2, a);
        var back = new AiEvidenceImpactItem(Evidence("three", new(a.Id, a.Version), b), 3, b);
        var downstream = new AiEvidenceImpactItem(Evidence("four", null, a), 2, a);
        var report = new AiEvidenceImpactReport(Root, [back, downstream, second, first], Snapshot);
        Assert.Equal([1, 2, 2, 3], report.Items.Select(i => i.Depth));
    }

    [Fact]
    public void Cycle_without_a_path_from_the_root_does_not_pass_as_evidence_of_impact()
    {
        var a = new AiSourceVersion("artifact/A", "v1");
        var b = new AiSourceVersion("artifact/B", "v1");
        var first = new AiEvidenceImpactItem(Evidence("one", new(a.Id, a.Version), b), 1, b);
        var second = new AiEvidenceImpactItem(Evidence("two", new(b.Id, b.Version), a), 2, a);
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactReport(Root, [first, second], Snapshot));
    }

    [Fact]
    public void Direct_dependency_wins_over_a_longer_path_and_depth_is_not_an_undo_plan()
    {
        var read = new AiSourceVersion("read", "v1");
        var first = new AiEvidenceImpactItem(Evidence("read", new(read.Id, read.Version), Root), 1, Root);
        var shortcut = Evidence("shortcut", null, read, Root);
        var report = new AiEvidenceImpactReport(Root, [first, new(shortcut, 1, Root)], Snapshot);
        Assert.All(report.Items, item => Assert.Equal(1, item.Depth));
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactReport(Root, [first, new(shortcut, 2, read)], Snapshot));
    }

    [Fact]
    public void Missing_intermediary_or_another_result_version_does_not_justify_a_path()
    {
        var source = new AiSourceVersion("read", "v1");
        var child = new AiEvidenceImpactItem(Evidence("child", null, source), 2, source);
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactReport(Root, [child], Snapshot));
        var wrong = new AiEvidenceImpactItem(Evidence("parent", new(source.Id, "v2"), Root), 1, Root);
        Assert.Throws<ArgumentException>(() => new AiEvidenceImpactReport(Root, [wrong, child], Snapshot));
    }

    [Fact]
    public void Evidence_without_a_result_can_be_affected_but_does_not_create_an_invented_artifact()
    {
        var report = new AiEvidenceImpactReport(Root, [new(Evidence("failed-read", null, Root), 1, Root)], Snapshot);
        Assert.Null(Assert.Single(report.Items).Evidence.Result);
    }

    [Fact]
    public void Sourcegen_restores_the_snapshot_and_witnesses_without_changing_the_evidence()
    {
        var read = new AiSourceVersion("odczyt/żółć", "wersja-🧾");
        var first = new AiEvidenceImpactItem(Evidence("odczyt", new(read.Id, read.Version), Root), 1, Root);
        var second = new AiEvidenceImpactItem(Evidence("skutek", new("task", "v1"), read), 2, read);
        var report = new AiEvidenceImpactReport(Root, [second, first], Snapshot);
        var json = JsonSerializer.Serialize(report, AiEvidenceImpactJson.Default.AiEvidenceImpactReport);
        var restored = JsonSerializer.Deserialize(json, AiEvidenceImpactJson.Default.AiEvidenceImpactReport);
        Assert.NotNull(restored);
        Assert.Equal(report, restored);
        Assert.Equal(report.GetHashCode(), restored.GetHashCode());
        Assert.Equal(first.Evidence, restored.Items[0].Evidence);
    }

    [Theory]
    [InlineData("depth")]
    [InlineData("previousSource")]
    [InlineData("viaSource")]
    [InlineData("snapshotAt")]
    public void Reading_JSON_checks_the_key_versions_path_and_time_again(string change)
    {
        var report = new AiEvidenceImpactReport(Root, [new(Evidence("read", null, Root), 1, Root)], Snapshot);
        var node = JsonNode.Parse(JsonSerializer.Serialize(report, AiEvidenceImpactJson.Default.AiEvidenceImpactReport))!;
        switch (change)
        {
            case "depth": node["items"]![0]!["depth"] = 2; break;
            case "previousSource": node["previousSource"]!["version"] = "v2"; break;
            case "viaSource": node["items"]![0]!["viaSource"]!["version"] = "v2"; break;
            case "snapshotAt": node.AsObject().Remove("snapshotAt"); break;
        }
        Assert.ThrowsAny<ArgumentException>(() => JsonSerializer.Deserialize(node.ToJsonString(), AiEvidenceImpactJson.Default.AiEvidenceImpactReport));
    }

    [Fact]
    public void JSON_does_not_accept_an_unknown_field_that_imitates_approval_or_an_order_of_effects()
    {
        var report = new AiEvidenceImpactReport(Root, [], Snapshot);
        var node = JsonNode.Parse(JsonSerializer.Serialize(report, AiEvidenceImpactJson.Default.AiEvidenceImpactReport))!;
        node["approvedForUndo"] = true;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(node.ToJsonString(), AiEvidenceImpactJson.Default.AiEvidenceImpactReport));
    }

    private static AiOperationEvidence Evidence(string id, AiResultVersion? result, params AiSourceVersion[] sources) =>
        new(id, new("operation/" + id, "dependency-check"), "rules-v1", result, sources, []);
}
