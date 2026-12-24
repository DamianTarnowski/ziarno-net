using System.Text.Json;
using System.Text.Json.Serialization;
using Ziarno.Evidence;

namespace Ziarno.Tests;

/// <summary>Contract of evidence metadata, without a model or a database: immutability, set identity and source-generated JSON.</summary>
public sealed class AiEvidenceTests
{
    [Fact]
    public void Missing_check_outcome_in_JSON_never_means_passed()
    {
        Assert.Equal(0, (int)AiValidationOutcome.NotRun);
        Assert.Equal(1, (int)AiValidationOutcome.Passed);
        Assert.Equal(2, (int)AiValidationOutcome.Warning);
        Assert.Equal(3, (int)AiValidationOutcome.Failed);
        Assert.Equal(AiValidationOutcome.NotRun, default);

        var check = JsonSerializer.Deserialize("""{"Name":"sumy","Version":"v1"}""", EvidenceJson.Default.AiValidationCheck)!;
        Assert.Equal(AiValidationOutcome.NotRun, check.Outcome);
        Assert.Null(check.Field);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("id\n2")]
    [InlineData("id\0x")]
    public void Invalid_ids_versions_names_and_fields_are_rejected(string? value)
    {
        Assert.ThrowsAny<ArgumentException>(() => new AiSourceVersion(value!, "v1"));
        Assert.ThrowsAny<ArgumentException>(() => new AiSourceVersion("s", value!));
        Assert.ThrowsAny<ArgumentException>(() => new AiResultVersion(value!, "v1"));
        Assert.ThrowsAny<ArgumentException>(() => new AiResultVersion("r", value!));
        Assert.ThrowsAny<ArgumentException>(() => new AiValidationCheck(value!, "v1", AiValidationOutcome.NotRun));
        Assert.ThrowsAny<ArgumentException>(() => new AiValidationCheck("sumy", value!, AiValidationOutcome.NotRun));
        Assert.ThrowsAny<ArgumentException>(() => Evidence(id: value!));
        Assert.ThrowsAny<ArgumentException>(() => Evidence(configuration: value!));
        if (value is not null)
        {
            Assert.ThrowsAny<ArgumentException>(() => new AiValidationCheck("sumy", "v1", AiValidationOutcome.NotRun) { Field = value });
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MaxValue)]
    public void Unknown_enum_value_does_not_pass_as_a_check_outcome(int value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiValidationCheck("sumy", "v1", (AiValidationOutcome)value));

    [Fact]
    public void Length_limits_and_with_do_not_allow_bypassing_validation()
    {
        var maxId = new string('i', 128);
        var maxName = new string('n', 200);
        var maxVersion = new string('v', 100);
        var source = new AiSourceVersion(maxId, maxVersion);
        var result = new AiResultVersion(maxId, maxVersion);
        var check = new AiValidationCheck(maxName, maxVersion, AiValidationOutcome.Warning) { Field = maxName };
        var evidence = Evidence(id: maxId, configuration: maxVersion, sources: [source], checks: [check], result: result);

        Assert.Equal(maxId, evidence.Id);
        Assert.Equal(maxVersion, evidence.ConfigurationVersion);
        Assert.Throws<ArgumentException>(() => new AiSourceVersion(maxId + "i", "v1"));
        Assert.Throws<ArgumentException>(() => new AiSourceVersion("s", maxVersion + "v"));
        Assert.Throws<ArgumentException>(() => new AiResultVersion(maxId + "i", "v1"));
        Assert.Throws<ArgumentException>(() => new AiResultVersion("r", maxVersion + "v"));
        Assert.Throws<ArgumentException>(() => new AiValidationCheck(maxName + "n", "v1", AiValidationOutcome.NotRun));
        Assert.Throws<ArgumentException>(() => new AiValidationCheck("sumy", maxVersion + "v", AiValidationOutcome.NotRun));
        Assert.Throws<ArgumentException>(() => Evidence(id: maxId + "i"));
        Assert.Throws<ArgumentException>(() => Evidence(configuration: maxVersion + "v"));
        Assert.Throws<ArgumentException>(() => check with { Field = maxName + "n" });
        Assert.Throws<ArgumentException>(() => check with { Field = "pole\t2" });
        Assert.Throws<ArgumentException>(() => check with { Field = " " });
        Assert.Equal(maxName, check.Field);
        Assert.Null((check with { Field = null }).Field);
    }

    [Fact]
    public void Evidence_freezes_sources_and_checks_instead_of_keeping_a_mutable_list()
    {
        var source = new AiSourceVersion("oryginal", "v1");
        var check = new AiValidationCheck("sumy", "v1", AiValidationOutcome.Failed);
        var sources = new List<AiSourceVersion> { source };
        var checks = new List<AiValidationCheck> { check };
        var evidence = Evidence(sources: sources, checks: checks);

        sources[0] = new("podmienione", "v2");
        checks.Clear();
        Assert.Same(source, Assert.Single(evidence.Sources));
        Assert.Same(check, Assert.Single(evidence.Checks));
        var exposedSources = Assert.IsAssignableFrom<IList<AiSourceVersion>>(evidence.Sources);
        var exposedChecks = Assert.IsAssignableFrom<IList<AiValidationCheck>>(evidence.Checks);
        Assert.True(exposedSources.IsReadOnly);
        Assert.True(exposedChecks.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => exposedSources[0] = new("zmiana", "v3"));
        Assert.Throws<NotSupportedException>(() => exposedChecks.Clear());
    }

    [Fact]
    public void Set_order_is_ordinal_and_changes_neither_the_evidence_nor_the_source_generated_JSON()
    {
        AiSourceVersion[] sources = [new("b", "v1"), new("a", "v2"), new("A", "v1"), new("a", "v1")];
        AiValidationCheck[] checks =
        [
            new("sumy", "v1", AiValidationOutcome.Failed) { Field = "vat" },
            new("Sumy", "v1", AiValidationOutcome.NotRun),
            new("sumy", "v2", AiValidationOutcome.Passed),
            new("sumy", "v1", AiValidationOutcome.Warning) { Field = "VAT" },
            new("sumy", "v1", AiValidationOutcome.NotRun),
        ];
        var original = Evidence(sources: sources, checks: checks);
        var reordered = Evidence(sources: sources.Reverse().ToArray(), checks: checks.Reverse().ToArray());

        Assert.Equal(["A:v1", "a:v1", "a:v2", "b:v1"], original.Sources.Select(s => s.Id + ":" + s.Version));
        Assert.Equal(["Sumy:v1:-", "sumy:v1:-", "sumy:v1:VAT", "sumy:v1:vat", "sumy:v2:-"],
            original.Checks.Select(c => c.Name + ":" + c.Version + ":" + (c.Field ?? "-")));
        Assert.Equal(original, reordered);
        Assert.True(original == reordered);
        Assert.Equal(original.GetHashCode(), reordered.GetHashCode());
        Assert.Equal(JsonSerializer.Serialize(original, EvidenceJson.Default.AiOperationEvidence),
            JsonSerializer.Serialize(reordered, EvidenceJson.Default.AiOperationEvidence));
    }

    [Fact]
    public void Repeating_a_source_or_a_check_identity_is_an_error_even_with_a_different_outcome()
    {
        Assert.Throws<ArgumentException>(() => Evidence(sources: [new("s", "v1"), new("s", "v1")]));
        Assert.Throws<ArgumentException>(() => Evidence(checks:
            [new("sumy", "v1", AiValidationOutcome.Passed), new("sumy", "v1", AiValidationOutcome.Failed)]));
        Assert.Throws<ArgumentException>(() => Evidence(checks:
        [
            new("sumy", "v1", AiValidationOutcome.Passed) { Field = "brutto" },
            new("sumy", "v1", AiValidationOutcome.Failed) { Field = "brutto" },
        ]));

        var evidence = Evidence(sources: [new("s", "v1"), new("s", "v2"), new("S", "v1")], checks:
        [
            new("sumy", "v1", AiValidationOutcome.Passed),
            new("sumy", "v1", AiValidationOutcome.Failed) { Field = "brutto" },
            new("sumy", "v2", AiValidationOutcome.NotRun),
        ]);
        Assert.Equal(3, evidence.Sources.Count);
        Assert.Equal(3, evidence.Checks.Count);
    }

    [Fact]
    public void Missing_result_or_empty_checks_do_not_get_a_default_pass()
    {
        var empty = new AiOperationEvidence("dowod", new("operacja", "odczyt"), "v1", null, [], []);
        var json = JsonSerializer.Serialize(empty, EvidenceJson.Default.AiOperationEvidence);
        var restored = JsonSerializer.Deserialize(json, EvidenceJson.Default.AiOperationEvidence)!;

        Assert.Null(restored.Result);
        Assert.Empty(restored.Sources);
        Assert.Empty(restored.Checks);
        Assert.DoesNotContain("Verified", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Passed", json, StringComparison.Ordinal);
        Assert.Equal(empty, restored);
    }

    [Fact]
    public void Collection_limits_and_null_elements_are_rejected_before_saving()
    {
        var sources = Enumerable.Range(0, 256).Select(i => new AiSourceVersion("s-" + i, "v1")).ToArray();
        var checks = Enumerable.Range(0, 256).Select(i => new AiValidationCheck("c-" + i, "v1", AiValidationOutcome.NotRun)).ToArray();
        var evidence = Evidence(sources: sources, checks: checks);
        Assert.Equal(256, evidence.Sources.Count);
        Assert.Equal(256, evidence.Checks.Count);

        Assert.Throws<ArgumentOutOfRangeException>(() => Evidence(sources: [.. sources, new("nadmiar", "v1")]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Evidence(checks: [.. checks, new("nadmiar", "v1", AiValidationOutcome.NotRun)]));
        Assert.Throws<ArgumentException>(() => Evidence(sources: [null!]));
        Assert.Throws<ArgumentException>(() => Evidence(checks: [null!]));
        Assert.Throws<ArgumentNullException>(() => new AiOperationEvidence("id", null!, "v1", null, [], []));
        Assert.Throws<ArgumentNullException>(() => new AiOperationEvidence("id", new("op", "odczyt"), "v1", null, null!, []));
        Assert.Throws<ArgumentNullException>(() => new AiOperationEvidence("id", new("op", "odczyt"), "v1", null, [], null!));
    }

    [Fact]
    public void Source_generated_JSON_carries_evidence_with_versions_and_explicit_check_outcomes()
    {
        var operation = new AiOperationContext("op", "odczyt") { ParentId = "sprawa", Version = "pipeline-v2" };
        var evidence = new AiOperationEvidence("evidence", operation, "invoice-v3", new("wynik", "sha256:wynik"),
            [new("dokument", "sha256:zrodlo")],
            [new("sumy", "rules-v4", AiValidationOutcome.Passed) { Field = "brutto" }, new("rachunek", "rules-v2", AiValidationOutcome.NotRun)]);
        var json = JsonSerializer.Serialize(evidence, EvidenceJson.Default.AiOperationEvidence);
        var restored = JsonSerializer.Deserialize(json, EvidenceJson.Default.AiOperationEvidence)!;

        Assert.Equal(evidence, restored);
        Assert.NotSame(evidence, restored);
        Assert.NotSame(evidence.Sources, restored.Sources);
        Assert.Equal("pipeline-v2", restored.Operation.Version);
        Assert.Equal("sprawa", restored.Operation.ParentId);
        Assert.Contains(restored.Checks, c => c.Name == "sumy" && c.Field == "brutto" && c.Outcome == AiValidationOutcome.Passed);
        Assert.Contains(restored.Checks, c => c.Name == "rachunek" && c.Outcome == AiValidationOutcome.NotRun);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("operation")]
    [InlineData("configuration")]
    [InlineData("result")]
    [InlineData("source")]
    [InlineData("check")]
    public void A_change_of_logical_content_is_not_the_same_evidence(string changed)
    {
        var original = Evidence();
        var other = Evidence(
            id: changed == "id" ? "other" : "dowod",
            operation: changed == "operation" ? new("other-op", "odczyt") : null,
            configuration: changed == "configuration" ? "v2" : "v1",
            result: changed == "result" ? new("wynik", "v2") : new("wynik", "v1"),
            sources: changed == "source" ? [new("zrodlo", "v2")] : null,
            checks: changed == "check" ? [new("sumy", "v1", AiValidationOutcome.Failed)] : null);

        Assert.NotEqual(original, other);
        Assert.False(original == other);
    }

    [Fact]
    public void Opaque_keys_are_not_silently_trimmed_or_lowercased()
    {
        var source = new AiSourceVersion(" A ", " V1 ");
        var result = new AiResultVersion(" Wynik ", " Rev ");
        var evidence = Evidence(sources: [source], result: result);
        Assert.Equal(" A ", Assert.Single(evidence.Sources).Id);
        Assert.Equal(" V1 ", evidence.Sources[0].Version);
        Assert.Equal(" Wynik ", evidence.Result!.Id);
        Assert.NotEqual(new AiSourceVersion("A", "V1"), source);
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDBFF)]
    [InlineData(0xDC00)]
    [InlineData(0xDFFF)]
    public void A_lone_UTF16_surrogate_cannot_become_a_UTF8_replacement_key(int codeUnit)
    {
        // An int in the theory data: a lone surrogate must not be replaced already when the attribute is written to assembly metadata.
        var invalid = "przed" + new string((char)codeUnit, 1) + "po";
        Assert.Throws<ArgumentException>(() => new AiSourceVersion(invalid, "v1"));
        Assert.Throws<ArgumentException>(() => new AiSourceVersion("s", invalid));
        Assert.Throws<ArgumentException>(() => new AiResultVersion(invalid, "v1"));
        Assert.Throws<ArgumentException>(() => new AiResultVersion("r", invalid));
        Assert.Throws<ArgumentException>(() => new AiValidationCheck(invalid, "v1", AiValidationOutcome.NotRun));
        Assert.Throws<ArgumentException>(() => new AiValidationCheck("sumy", invalid, AiValidationOutcome.NotRun));
        Assert.Throws<ArgumentException>(() => new AiValidationCheck("sumy", "v1", AiValidationOutcome.NotRun) { Field = invalid });
        Assert.Throws<ArgumentException>(() => Evidence(id: invalid));
        Assert.Throws<ArgumentException>(() => Evidence(configuration: invalid));
        Assert.Throws<ArgumentException>(() => new AiEvidenceConflictException(invalid, "dowod"));
        Assert.Throws<ArgumentException>(() => new AiEvidenceConflictException("firma", invalid));
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDBFF)]
    [InlineData(0xDC00)]
    [InlineData(0xDFFF)]
    public void Evidence_checks_the_Unicode_of_a_received_operation_without_changing_the_old_operation_contract(int codeUnit)
    {
        var invalid = "przed" + new string((char)codeUnit, 1) + "po";
        AiOperationContext[] operations =
        [
            new(invalid, "odczyt"),
            new("op", invalid),
            new("op", "odczyt") { ParentId = invalid },
            new("op", "odczyt") { Version = invalid },
        ];
        foreach (var operation in operations)
        {
            Assert.Throws<ArgumentException>(() => Evidence(operation: operation));
        }
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void Source_generated_JSON_does_not_accept_a_lone_UTF16_surrogate(int codeUnit)
    {
        var escaped = "\\u" + codeUnit.ToString("X4");
        var json = "{\"Id\":\"" + escaped + "\",\"Version\":\"v1\"}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, EvidenceJson.Default.AiSourceVersion));
    }

    [Fact]
    public void Polish_characters_and_valid_emoji_pass_through_evidence_and_source_generated_JSON()
    {
        const string Grain = "\uD83C\uDF3E";
        var operation = new AiOperationContext("operacja-" + Grain, "Odczyt źródła " + Grain)
        {
            ParentId = "sprawa-" + Grain,
            Version = "wersja-" + Grain,
        };
        var evidence = new AiOperationEvidence("dowód-" + Grain, operation, "konfiguracja-" + Grain,
            new("wynik-" + Grain, "wersja-" + Grain), [new("źródło-" + Grain, "wersja-" + Grain)],
            [new("Zgodność sum " + Grain, "reguła-" + Grain, AiValidationOutcome.Passed) { Field = "wartość-" + Grain }]);
        var json = JsonSerializer.Serialize(evidence, EvidenceJson.Default.AiOperationEvidence);
        var restored = JsonSerializer.Deserialize(json, EvidenceJson.Default.AiOperationEvidence)!;

        Assert.Equal(evidence, restored);
        Assert.Equal("źródło-" + Grain, Assert.Single(restored.Sources).Id);
        Assert.Equal("wartość-" + Grain, Assert.Single(restored.Checks).Field);
        var conflict = new AiEvidenceConflictException("firma-" + Grain, evidence.Id);
        Assert.Equal("firma-" + Grain, conflict.Tenant);
    }

    [Fact]
    public void Conflict_keeps_the_keys_for_the_application_but_does_not_put_them_in_the_message()
    {
        var error = new AiEvidenceConflictException("tenant-private-marker", "evidence-private-marker");
        Assert.Equal("tenant-private-marker", error.Tenant);
        Assert.Equal("evidence-private-marker", error.EvidenceId);
        Assert.DoesNotContain(error.Tenant, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(error.EvidenceId, error.Message, StringComparison.Ordinal);
        Assert.ThrowsAny<ArgumentException>(() => new AiEvidenceConflictException(" ", "id"));
        Assert.ThrowsAny<ArgumentException>(() => new AiEvidenceConflictException("firma", "id\n2"));
    }

    private static AiOperationEvidence Evidence(
        string id = "dowod",
        AiOperationContext? operation = null,
        string configuration = "v1",
        AiResultVersion? result = null,
        IReadOnlyList<AiSourceVersion>? sources = null,
        IReadOnlyList<AiValidationCheck>? checks = null) =>
        new(id, operation ?? new("operacja", "odczyt"), configuration, result ?? new("wynik", "v1"),
            sources ?? [new("zrodlo", "v1")], checks ?? [new("sumy", "v1", AiValidationOutcome.Passed)]);
}

[JsonSerializable(typeof(AiOperationEvidence))]
[JsonSerializable(typeof(AiValidationCheck))]
[JsonSerializable(typeof(AiSourceVersion))]
internal sealed partial class EvidenceJson : JsonSerializerContext;
