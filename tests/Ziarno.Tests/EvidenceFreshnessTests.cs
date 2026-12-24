using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using Ziarno.Evidence;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Freshness of the evidence of saved threads with dependent claims (<see cref="AiEvidenceFreshnessChecker"/>).
/// </summary>
public sealed class EvidenceFreshnessTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 29, 10, 15, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Freshness_of_evidence_and_dependent_claims_uses_one_batch_query_and_invalidates_selectively()
    {
        var akt1 = new AiSourceVersion("akt/tom-1", "v1");
        var akt2 = new AiSourceVersion("akt/tom-2", "v1");
        var notatka = new AiSourceVersion("notatka/17", "v1");

        var evidence = new AiOperationEvidence(
            "ev-watek-82",
            new AiOperationContext("op-82", "analiza-akt"),
            "cfg-1.0",
            new AiResultVersion("odp/82", "r1"),
            [akt2, akt1],
            [new AiValidationCheck("cytaty", "1", AiValidationOutcome.Passed)]);

        var claimAkta = new AiDependentClaim("twierdzenie-akta", [akt1]);
        var claimInterpretacja = new AiDependentClaim("twierdzenie-interpretacja", [notatka, akt1]);

        var time = new FixedTimeProvider(FixedNow);
        var resolver = new StubSourceStateResolver(new Dictionary<string, AiSourceResolution>(StringComparer.Ordinal)
        {
            [akt1.Id] = AiSourceResolution.Available("v1"),
            [akt2.Id] = AiSourceResolution.Available("v1"),
            [notatka.Id] = AiSourceResolution.Available("v1"),
        });

        var fresh = await AiEvidenceFreshnessChecker.CheckAsync(
            "firma-A",
            evidence,
            resolver,
            [claimInterpretacja, claimAkta],
            time,
            Ct);

        Assert.Equal(1, resolver.CallCount);
        Assert.Equal("firma-A", resolver.LastTenant);
        Assert.Equal(["akt/tom-1", "akt/tom-2", "notatka/17"], resolver.LastSourceIds);
        Assert.Equal(AiEvidenceFreshnessStatus.Fresh, fresh.Status);
        Assert.True(fresh.IsFresh);
        Assert.Equal("ev-watek-82", fresh.EvidenceId);
        Assert.Equal(FixedNow, fresh.CheckedAt);
        Assert.Equal((2, 0, 0), (fresh.CurrentSourceCount, fresh.StaleSourceCount, fresh.InvalidatedSourceCount));
        Assert.Equal((2, 0, 0, 0), (fresh.ValidClaimCount, fresh.StaleClaimCount, fresh.InvalidatedClaimCount, fresh.NoSourcesClaimCount));

        // Revoking the note invalidates the dependent interpretation, but the file sources and the claim based only on files stay valid.
        resolver.States[notatka.Id] = AiSourceResolution.Revoked();
        var afterRevoke = await AiEvidenceFreshnessChecker.CheckAsync(
            "firma-A",
            evidence,
            resolver,
            [claimInterpretacja, claimAkta],
            time,
            Ct);

        Assert.Equal(AiEvidenceFreshnessStatus.Invalidated, afterRevoke.Status);
        Assert.False(afterRevoke.IsFresh);
        Assert.Equal((2, 0, 0), (afterRevoke.CurrentSourceCount, afterRevoke.StaleSourceCount, afterRevoke.InvalidatedSourceCount));
        Assert.Equal((1, 0, 1, 0), (afterRevoke.ValidClaimCount, afterRevoke.StaleClaimCount, afterRevoke.InvalidatedClaimCount, afterRevoke.NoSourcesClaimCount));
        var aktaEval = Assert.Single(afterRevoke.Claims, c => c.ClaimId == "twierdzenie-akta");
        var interpEval = Assert.Single(afterRevoke.Claims, c => c.ClaimId == "twierdzenie-interpretacja");
        Assert.True(aktaEval.IsValid);
        Assert.Equal(AiDependentClaimStatus.Invalidated, interpEval.Status);
        Assert.False(interpEval.IsValid);
        Assert.Equal(AiSourceFreshnessStatus.Revoked, Assert.Single(interpEval.Sources, s => s.Recorded == notatka).Status);

        // A newer version of the note (not revoked) marks the interpretation as Stale (not Invalidated), and the claim based on files stays Valid.
        resolver.States[notatka.Id] = AiSourceResolution.Available("v2");
        var afterRevision = await AiEvidenceFreshnessChecker.CheckAsync(
            "firma-A",
            evidence,
            resolver,
            [claimInterpretacja, claimAkta],
            time,
            Ct);

        Assert.Equal(AiEvidenceFreshnessStatus.Stale, afterRevision.Status);
        Assert.False(afterRevision.IsFresh);
        Assert.Equal((1, 1, 0, 0), (afterRevision.ValidClaimCount, afterRevision.StaleClaimCount, afterRevision.InvalidatedClaimCount, afterRevision.NoSourcesClaimCount));
        var staleClaim = Assert.Single(afterRevision.Claims, c => c.ClaimId == "twierdzenie-interpretacja");
        Assert.Equal(AiDependentClaimStatus.Stale, staleClaim.Status);
        var staleSource = Assert.Single(staleClaim.Sources, s => s.Recorded == notatka);
        Assert.Equal(AiSourceFreshnessStatus.StaleRevision, staleSource.Status);
        Assert.Equal("v2", staleSource.CurrentVersion);
    }

    [Fact]
    public async Task Empty_primary_sources_do_not_hide_an_invalidated_dependent_claim()
    {
        var evidenceWithoutSources = new AiOperationEvidence(
            "ev-empty-sources",
            new AiOperationContext("op-empty", "podsumowanie"),
            "cfg-1.0",
            result: null,
            sources: [],
            checks: []);

        var notatka = new AiSourceVersion("notatka/99", "v1");
        var claim = new AiDependentClaim("claim-notatka", [notatka]);
        var resolver = new StubSourceStateResolver(new Dictionary<string, AiSourceResolution>(StringComparer.Ordinal)
        {
            [notatka.Id] = AiSourceResolution.Revoked(),
        });

        var revokedReport = await AiEvidenceFreshnessChecker.CheckAsync(
            "firma-A",
            evidenceWithoutSources,
            resolver,
            [claim],
            new FixedTimeProvider(FixedNow),
            Ct);

        Assert.Equal(AiEvidenceFreshnessStatus.Invalidated, revokedReport.Status);
        Assert.False(revokedReport.IsFresh);
        Assert.Equal((0, 0, 1, 0), (revokedReport.ValidClaimCount, revokedReport.StaleClaimCount, revokedReport.InvalidatedClaimCount, revokedReport.NoSourcesClaimCount));

        // With only a valid claim but empty primary sources the report stays fail-closed as NoSources (never Fresh).
        resolver.States[notatka.Id] = AiSourceResolution.Available("v1");
        var validClaimEmptyPrimary = await AiEvidenceFreshnessChecker.CheckAsync(
            "firma-A",
            evidenceWithoutSources,
            resolver,
            [claim],
            new FixedTimeProvider(FixedNow),
            Ct);

        Assert.Equal(AiEvidenceFreshnessStatus.NoSources, validClaimEmptyPrimary.Status);
        Assert.False(validClaimEmptyPrimary.IsFresh);
        Assert.Equal((1, 0, 0, 0), (validClaimEmptyPrimary.ValidClaimCount, validClaimEmptyPrimary.StaleClaimCount, validClaimEmptyPrimary.InvalidatedClaimCount, validClaimEmptyPrimary.NoSourcesClaimCount));
    }

    [Fact]
    public async Task Same_entity_in_two_versions_of_one_thread_and_CheckedAt_normalized_to_UTC()
    {
        var v1 = new AiSourceVersion("doc/1", "v1");
        var v2 = new AiSourceVersion("doc/1", "v2");
        var resolver = new StubSourceStateResolver(new Dictionary<string, AiSourceResolution>(StringComparer.Ordinal)
        {
            ["doc/1"] = AiSourceResolution.Available("v2"),
        });

        var warsawTime = new DateTimeOffset(2026, 11, 29, 11, 15, 0, TimeSpan.FromHours(1));
        var reportUtc = await AiEvidenceFreshnessChecker.CheckAsync(
            "firma-A",
            [v1, v2],
            resolver,
            timeProvider: new FixedTimeProvider(FixedNow),
            cancellationToken: Ct);
        var reportOffset = await AiEvidenceFreshnessChecker.CheckAsync(
            "firma-A",
            [v1, v2],
            resolver,
            timeProvider: new FixedTimeProvider(warsawTime),
            cancellationToken: Ct);

        Assert.Equal(2, resolver.CallCount);
        Assert.Equal(["doc/1"], resolver.LastSourceIds);
        Assert.Equal(AiEvidenceFreshnessStatus.Stale, reportUtc.Status);
        Assert.Equal(AiSourceFreshnessStatus.StaleRevision, Assert.Single(reportUtc.Sources, s => s.Recorded == v1).Status);
        Assert.Equal("v2", Assert.Single(reportUtc.Sources, s => s.Recorded == v1).CurrentVersion);
        Assert.Equal(AiSourceFreshnessStatus.Current, Assert.Single(reportUtc.Sources, s => s.Recorded == v2).Status);
        Assert.Equal(TimeSpan.Zero, reportOffset.CheckedAt.Offset);
        Assert.Equal(reportUtc, reportOffset);
        Assert.Equal(
            JsonSerializer.Serialize(reportUtc, AiEvidenceFreshnessJson.Default.AiEvidenceFreshnessReport),
            JsonSerializer.Serialize(reportOffset, AiEvidenceFreshnessJson.Default.AiEvidenceFreshnessReport));
    }

    [Fact]
    public async Task Empty_sources_and_claims_without_sources_fail_closed_and_do_not_call_the_resolver()
    {
        var resolver = new StubSourceStateResolver(new Dictionary<string, AiSourceResolution>(StringComparer.Ordinal));
        var time = new FixedTimeProvider(FixedNow);

        var emptySources = await AiEvidenceFreshnessChecker.CheckAsync("firma-A", Array.Empty<AiSourceVersion>(), resolver, timeProvider: time, cancellationToken: Ct);
        Assert.Equal(0, resolver.CallCount);
        Assert.Equal(AiEvidenceFreshnessStatus.NoSources, emptySources.Status);
        Assert.False(emptySources.IsFresh);

        var emptyClaims = await AiEvidenceFreshnessChecker.CheckClaimsAsync("firma-A", [], resolver, time, Ct);
        Assert.Equal(0, resolver.CallCount);
        Assert.Equal(AiEvidenceFreshnessStatus.NoSources, emptyClaims.Status);
        Assert.False(emptyClaims.IsFresh);

        var claimWithoutSources = new AiDependentClaim("claim-pusty", []);
        var singleEmptyClaim = await AiEvidenceFreshnessChecker.CheckClaimsAsync("firma-A", [claimWithoutSources], resolver, time, Ct);
        Assert.Equal(0, resolver.CallCount);
        Assert.Equal(AiEvidenceFreshnessStatus.NoSources, singleEmptyClaim.Status);
        Assert.Equal(AiDependentClaimStatus.NoSources, Assert.Single(singleEmptyClaim.Claims).Status);
        Assert.False(Assert.Single(singleEmptyClaim.Claims).IsValid);
        Assert.Equal((0, 0, 0, 1), (singleEmptyClaim.ValidClaimCount, singleEmptyClaim.StaleClaimCount, singleEmptyClaim.InvalidatedClaimCount, singleEmptyClaim.NoSourcesClaimCount));

        // When one claim has a current source and another has no sources, the whole report is invalidated (never Fresh).
        var akt = new AiSourceVersion("akt/1", "v1");
        resolver.States[akt.Id] = AiSourceResolution.Available("v1");
        var mixed = await AiEvidenceFreshnessChecker.CheckClaimsAsync(
            "firma-A",
            [new AiDependentClaim("claim-ok", [akt]), claimWithoutSources],
            resolver,
            time,
            Ct);
        Assert.Equal(1, resolver.CallCount);
        Assert.Equal(AiEvidenceFreshnessStatus.Invalidated, mixed.Status);
        Assert.False(mixed.IsFresh);
        Assert.Equal((1, 0, 0, 1), (mixed.ValidClaimCount, mixed.StaleClaimCount, mixed.InvalidatedClaimCount, mixed.NoSourcesClaimCount));
    }

    [Fact]
    public async Task Missing_source_null_different_letter_case_and_no_access_fail_closed()
    {
        var sMissing = new AiSourceVersion("doc/missing", "v1");
        var sNull = new AiSourceVersion("doc/null", "v1");
        var sCase = new AiSourceVersion("doc/lower", "v1");
        var sDenied = new AiSourceVersion("doc/denied", "v1");
        var sUnavailable = new AiSourceVersion("doc/unavailable", "v1");

        // The resolver returns a case-insensitive dictionary with changed letter case, a null value and a foreign key.
        var resolver = new StubSourceStateResolver(new Dictionary<string, AiSourceResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["DOC/LOWER"] = AiSourceResolution.Available("v1"),
            ["doc/null"] = null!,
            ["doc/denied"] = AiSourceResolution.AccessDenied(),
            ["doc/unavailable"] = AiSourceResolution.Unavailable(),
            ["doc/foreign"] = AiSourceResolution.Available("v9"),
        });

        var report = await AiEvidenceFreshnessChecker.CheckAsync(
            "firma-A",
            [sMissing, sNull, sCase, sDenied, sUnavailable],
            resolver,
            timeProvider: new FixedTimeProvider(FixedNow),
            cancellationToken: Ct);

        Assert.Equal(AiEvidenceFreshnessStatus.Invalidated, report.Status);
        Assert.Equal(5, report.InvalidatedSourceCount);
        Assert.Equal(AiSourceFreshnessStatus.Unavailable, Assert.Single(report.Sources, s => s.Recorded == sMissing).Status);
        Assert.Equal(AiSourceFreshnessStatus.Unavailable, Assert.Single(report.Sources, s => s.Recorded == sNull).Status);
        Assert.Equal(AiSourceFreshnessStatus.Unavailable, Assert.Single(report.Sources, s => s.Recorded == sCase).Status);
        Assert.Equal(AiSourceFreshnessStatus.AccessDenied, Assert.Single(report.Sources, s => s.Recorded == sDenied).Status);
        Assert.Equal(AiSourceFreshnessStatus.Unavailable, Assert.Single(report.Sources, s => s.Recorded == sUnavailable).Status);
    }

    [Fact]
    public async Task Faulty_resolver_cancellation_and_a_default_date_from_TimeProvider()
    {
        var source = new AiSourceVersion("poufne/id-999", "v1");
        var nullEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AiEvidenceFreshnessChecker.CheckAsync("poufna-firma", [source], new NullMapResolver(), cancellationToken: Ct));
        Assert.DoesNotContain("poufna-firma", nullEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("poufne/id-999", nullEx.Message, StringComparison.Ordinal);

        var dupEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AiEvidenceFreshnessChecker.CheckAsync("poufna-firma", [source], new DuplicateKeyResolver(source.Id), cancellationToken: Ct));
        Assert.DoesNotContain("poufna-firma", dupEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("poufne/id-999", dupEx.Message, StringComparison.Ordinal);

        // Cancellation before the call (for both empty and non-empty sources).
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        var stub = new StubSourceStateResolver(new Dictionary<string, AiSourceResolution>(StringComparer.Ordinal));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AiEvidenceFreshnessChecker.CheckAsync("firma-A", Array.Empty<AiSourceVersion>(), stub, cancellationToken: canceledCts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AiEvidenceFreshnessChecker.CheckAsync("firma-A", [source], stub, cancellationToken: canceledCts.Token));
        Assert.Equal(0, stub.CallCount);

        // Cancellation during the call, when the resolver swallows the token and returns a partial map, must throw OperationCanceledException.
        using var midCallCts = new CancellationTokenSource();
        var swallowingResolver = new CancelMidCallResolver(midCallCts);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AiEvidenceFreshnessChecker.CheckAsync("firma-A", [source], swallowingResolver, cancellationToken: midCallCts.Token));

        // A TimeProvider that returns default (DateTimeOffset.MinValue) throws InvalidOperationException.
        stub.States[source.Id] = AiSourceResolution.Available("v1");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AiEvidenceFreshnessChecker.CheckAsync("firma-A", [source], stub, timeProvider: new FixedTimeProvider(default), cancellationToken: Ct));
    }

    [Fact]
    public async Task Freshness_limits_duplicates_immutability_and_argument_validation()
    {
        var resolver = new StubSourceStateResolver(new Dictionary<string, AiSourceResolution>(StringComparer.Ordinal));
        var s1 = new AiSourceVersion("doc/1", "v1");

        // An invalid tenant is rejected even when the sources are empty.
        await Assert.ThrowsAsync<ArgumentException>(() => AiEvidenceFreshnessChecker.CheckAsync(" ", Array.Empty<AiSourceVersion>(), resolver, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => AiEvidenceFreshnessChecker.CheckAsync("bad\ntenant", Array.Empty<AiSourceVersion>(), resolver, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => AiEvidenceFreshnessChecker.CheckAsync("firma-A", [s1], null!, cancellationToken: Ct));

        // Duplicate (Id, Version) pairs and duplicate ClaimId values are rejected.
        Assert.Throws<ArgumentException>(() => new AiDependentClaim("c1", [s1, new AiSourceVersion("doc/1", "v1")]));
        await Assert.ThrowsAsync<ArgumentException>(() => AiEvidenceFreshnessChecker.CheckAsync("firma-A", [s1, new AiSourceVersion("doc/1", "v1")], resolver, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => AiEvidenceFreshnessChecker.CheckClaimsAsync("firma-A", [new AiDependentClaim("c1", [s1]), new AiDependentClaim("c1", [])], resolver, cancellationToken: Ct));

        // Exceeded limits: MaxSources, MaxClaims, MaxRequiredSources, MaxUniqueSourceIds, and a union > MaxSources in CheckClaimsAsync.
        var tooManySources = Enumerable.Range(0, AiOperationEvidence.MaxSources + 1).Select(i => new AiSourceVersion($"s/{i}", "v1")).ToArray();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => AiEvidenceFreshnessChecker.CheckAsync("firma-A", tooManySources, resolver, cancellationToken: Ct));

        var tooManyRequired = Enumerable.Range(0, AiDependentClaim.MaxRequiredSources + 1).Select(i => new AiSourceVersion($"r/{i}", "v1")).ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiDependentClaim("c", tooManyRequired));

        var tooManyClaims = Enumerable.Range(0, AiEvidenceFreshnessReport.MaxClaims + 1).Select(i => new AiDependentClaim($"c/{i}", [])).ToArray();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => AiEvidenceFreshnessChecker.CheckClaimsAsync("firma-A", tooManyClaims, resolver, cancellationToken: Ct));

        // 5 claims with 60 unique sources each = 300 > 256 in CheckClaimsAsync.
        var unionOverflowClaims = Enumerable.Range(0, 5)
            .Select(g => new AiDependentClaim($"cg/{g}", Enumerable.Range(0, 60).Select(i => new AiSourceVersion($"u/{g}-{i}", "v1")).ToArray()))
            .ToArray();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => AiEvidenceFreshnessChecker.CheckClaimsAsync("firma-A", unionOverflowClaims, resolver, cancellationToken: Ct));

        // More than 1024 unique source identifiers in CheckAsync and in the report constructor.
        var uniqueOverflowClaims = Enumerable.Range(0, 20)
            .Select(g => new AiDependentClaim($"ug/{g}", Enumerable.Range(0, 55).Select(i => new AiSourceVersion($"id/{g}-{i}", "v1")).ToArray()))
            .ToArray();
        var uniqueEx = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => AiEvidenceFreshnessChecker.CheckAsync("firma-A", [s1], resolver, uniqueOverflowClaims, cancellationToken: Ct));
        Assert.Equal("dependentClaims", uniqueEx.ParamName);

        var uniqueOverflowClaimEvals = Enumerable.Range(0, 20)
            .Select(g => new AiDependentClaimEvaluation(
                $"ug/{g}",
                AiDependentClaimStatus.Valid,
                Enumerable.Range(0, 55).Select(i => new AiSourceFreshnessItem(new AiSourceVersion($"id/{g}-{i}", "v1"), AiSourceFreshnessStatus.Current, "v1")).ToArray()))
            .ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AiEvidenceFreshnessReport(AiEvidenceFreshnessStatus.Fresh, [new AiSourceFreshnessItem(s1, AiSourceFreshnessStatus.Current, "v1")], uniqueOverflowClaimEvals, FixedNow));

        // The defensive copies are truly read-only.
        var claim = new AiDependentClaim("c1", [s1]);
        Assert.Throws<NotSupportedException>(() => ((IList<AiSourceVersion>)claim.RequiredSources).Clear());
    }

    [Fact]
    public void Freshness_report_serializes_through_sourcegen_and_rejects_forged_contradictory_or_incomplete_JSON()
    {
        var s1 = new AiSourceVersion("akt/1", "v1");
        var s2 = new AiSourceVersion("akt/2", "v1");
        var item1 = new AiSourceFreshnessItem(s1, AiSourceFreshnessStatus.Current, "v1");
        var item2 = new AiSourceFreshnessItem(s2, AiSourceFreshnessStatus.StaleRevision, "v2");
        var claimDef = new AiDependentClaim("claim-1", [s2, s1]);
        var claimEval = new AiDependentClaimEvaluation("claim-1", AiDependentClaimStatus.Stale, [item1, item2]);
        var report = new AiEvidenceFreshnessReport(
            AiEvidenceFreshnessStatus.Stale,
            [item1, item2],
            [claimEval],
            FixedNow,
            "ev-1");

        // Round trip of the report, the claim definitions (single and as a list) and AiSourceResolution.
        var reportJson = JsonSerializer.Serialize(report, AiEvidenceFreshnessJson.Default.AiEvidenceFreshnessReport);
        var restored = JsonSerializer.Deserialize(reportJson, AiEvidenceFreshnessJson.Default.AiEvidenceFreshnessReport);
        Assert.Equal(report, restored);
        Assert.Equal(report.GetHashCode(), restored!.GetHashCode());

        var claimJson = JsonSerializer.Serialize(claimDef, AiEvidenceFreshnessJson.Default.AiDependentClaim);
        Assert.Equal(claimDef, JsonSerializer.Deserialize(claimJson, AiEvidenceFreshnessJson.Default.AiDependentClaim));

        IReadOnlyList<AiDependentClaim> claimList = [claimDef];
        var claimListJson = JsonSerializer.Serialize(claimList, AiEvidenceFreshnessJson.Default.IReadOnlyListAiDependentClaim);
        Assert.Equal(claimList, JsonSerializer.Deserialize(claimListJson, AiEvidenceFreshnessJson.Default.IReadOnlyListAiDependentClaim));

        var resAvail = AiSourceResolution.Available("v7");
        var resJson = JsonSerializer.Serialize(resAvail, AiEvidenceFreshnessJson.Default.AiSourceResolution);
        Assert.Equal(resAvail, JsonSerializer.Deserialize(resJson, AiEvidenceFreshnessJson.Default.AiSourceResolution));

        // A forged main status (Fresh despite StaleRevision, with the claim status untouched) is rejected on deserialization.
        var firstStatusIndex = reportJson.IndexOf("\"status\":\"Stale\"", StringComparison.Ordinal);
        Assert.True(firstStatusIndex >= 0);
        var forgedStatus = string.Concat(
            reportJson.AsSpan(0, firstStatusIndex),
            "\"status\":\"Fresh\"",
            reportJson.AsSpan(firstStatusIndex + "\"status\":\"Stale\"".Length));
        Assert.Throws<ArgumentException>(() =>
            JsonSerializer.Deserialize(forgedStatus, AiEvidenceFreshnessJson.Default.AiEvidenceFreshnessReport));

        // An unknown field is rejected (UnmappedMemberHandling.Disallow).
        var extraField = reportJson.Insert(reportJson.Length - 1, ",\"unexpected\":true");
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize(extraField, AiEvidenceFreshnessJson.Default.AiEvidenceFreshnessReport));

        // Omitted [JsonRequired] fields are rejected by the deserializer.
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"sources\":[],\"claims\":[],\"checkedAt\":\"2026-11-29T10:15:00Z\"}", AiEvidenceFreshnessJson.Default.AiEvidenceFreshnessReport));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"status\":\"NoSources\",\"claims\":[],\"checkedAt\":\"2026-11-29T10:15:00Z\"}", AiEvidenceFreshnessJson.Default.AiEvidenceFreshnessReport));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"currentVersion\":\"v1\"}", AiEvidenceFreshnessJson.Default.AiSourceResolution));

        // The strict enumeration converter rejects numbers (0, 999) and comma-joined values ("Available, Revoked").
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"kind\":0}", AiEvidenceFreshnessJson.Default.AiSourceResolution));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"kind\":1,\"currentVersion\":\"v1\"}", AiEvidenceFreshnessJson.Default.AiSourceResolution));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"kind\":\"Available, Revoked\"}", AiEvidenceFreshnessJson.Default.AiSourceResolution));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"recorded\":{\"id\":\"doc/1\",\"version\":\"v1\"},\"status\":1,\"currentVersion\":\"v1\"}", AiEvidenceFreshnessJson.Default.AiSourceFreshnessItem));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"claimId\":\"c1\",\"status\":\"Valid, Stale\",\"sources\":[]}", AiEvidenceFreshnessJson.Default.AiDependentClaimEvaluation));

        // Contradictory state of the same source identifier in one snapshot (within one claim, and between the sources and a claim).
        var dupV1 = new AiSourceFreshnessItem(new AiSourceVersion("doc/1", "v1"), AiSourceFreshnessStatus.Current, "v1");
        var dupV2 = new AiSourceFreshnessItem(new AiSourceVersion("doc/1", "v2"), AiSourceFreshnessStatus.Current, "v2");
        Assert.Throws<ArgumentException>(() => new AiDependentClaimEvaluation("claim-sprzeczny", AiDependentClaimStatus.Valid, [dupV1, dupV2]));

        var forgedClaimJson = "{\"claimId\":\"claim-sprzeczny\",\"status\":\"Valid\",\"sources\":["
            + "{\"recorded\":{\"id\":\"doc/1\",\"version\":\"v1\"},\"status\":\"Current\",\"currentVersion\":\"v1\"},"
            + "{\"recorded\":{\"id\":\"doc/1\",\"version\":\"v2\"},\"status\":\"Current\",\"currentVersion\":\"v2\"}]}";
        Assert.Throws<ArgumentException>(() =>
            JsonSerializer.Deserialize(forgedClaimJson, AiEvidenceFreshnessJson.Default.AiDependentClaimEvaluation));

        var revokedSameId = new AiSourceFreshnessItem(new AiSourceVersion("akt/1", "v2"), AiSourceFreshnessStatus.Revoked);
        var conflictingClaim = new AiDependentClaimEvaluation("claim-konflikt", AiDependentClaimStatus.Invalidated, [revokedSameId]);
        Assert.Throws<ArgumentException>(() =>
            new AiEvidenceFreshnessReport(AiEvidenceFreshnessStatus.Invalidated, [item1], [conflictingClaim], FixedNow));

        // Inconsistent AiSourceResolution / AiSourceFreshnessItem / AiDependentClaimEvaluation instances are rejected.
        Assert.Throws<ArgumentException>(() => new AiSourceResolution(AiSourceResolutionKind.Available, null));
        Assert.Throws<ArgumentException>(() => new AiSourceResolution(AiSourceResolutionKind.Revoked, "v1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiSourceResolution((AiSourceResolutionKind)0));
        Assert.Throws<ArgumentException>(() => new AiSourceFreshnessItem(s1, AiSourceFreshnessStatus.Current, "v2"));
        Assert.Throws<ArgumentException>(() => new AiSourceFreshnessItem(s1, AiSourceFreshnessStatus.StaleRevision, "v1"));
        Assert.Throws<ArgumentException>(() => new AiSourceFreshnessItem(s1, AiSourceFreshnessStatus.Revoked, "v1"));
        Assert.Throws<ArgumentException>(() => new AiDependentClaimEvaluation("c", AiDependentClaimStatus.Valid, []));
        Assert.Throws<ArgumentException>(() => new AiEvidenceFreshnessReport(AiEvidenceFreshnessStatus.NoSources, [], [], default));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubSourceStateResolver(Dictionary<string, AiSourceResolution> states) : IAiSourceStateResolver
    {
        public Dictionary<string, AiSourceResolution> States { get; } = states;

        public int CallCount { get; private set; }

        public string? LastTenant { get; private set; }

        public IReadOnlyList<string> LastSourceIds { get; private set; } = [];

        public Task<IReadOnlyDictionary<string, AiSourceResolution>> ResolveCurrentStatesAsync(
            string tenant,
            IReadOnlyCollection<string> sourceIds,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastTenant = tenant;
            LastSourceIds = [.. sourceIds];
            return Task.FromResult<IReadOnlyDictionary<string, AiSourceResolution>>(States);
        }
    }

    private sealed class CancelMidCallResolver(CancellationTokenSource cts) : IAiSourceStateResolver
    {
        public Task<IReadOnlyDictionary<string, AiSourceResolution>> ResolveCurrentStatesAsync(
            string tenant,
            IReadOnlyCollection<string> sourceIds,
            CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return Task.FromResult<IReadOnlyDictionary<string, AiSourceResolution>>(new Dictionary<string, AiSourceResolution>(StringComparer.Ordinal));
        }
    }

    private sealed class NullMapResolver : IAiSourceStateResolver
    {
        public Task<IReadOnlyDictionary<string, AiSourceResolution>> ResolveCurrentStatesAsync(
            string tenant,
            IReadOnlyCollection<string> sourceIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, AiSourceResolution>>(null!);
    }

    private sealed class DuplicateKeyResolver(string key) : IAiSourceStateResolver
    {
        public Task<IReadOnlyDictionary<string, AiSourceResolution>> ResolveCurrentStatesAsync(
            string tenant,
            IReadOnlyCollection<string> sourceIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, AiSourceResolution>>(new DuplicateReadOnlyDictionary(key));

        private sealed class DuplicateReadOnlyDictionary(string duplicatedKey) : IReadOnlyDictionary<string, AiSourceResolution>
        {
            private readonly KeyValuePair<string, AiSourceResolution>[] _entries =
            [
                new(duplicatedKey, AiSourceResolution.Available("v1")),
                new(duplicatedKey, AiSourceResolution.Revoked()),
            ];

            public AiSourceResolution this[string key] => _entries[0].Value;
            public IEnumerable<string> Keys => _entries.Select(e => e.Key);
            public IEnumerable<AiSourceResolution> Values => _entries.Select(e => e.Value);
            public int Count => _entries.Length;
            public bool ContainsKey(string key) => string.Equals(key, duplicatedKey, StringComparison.Ordinal);
            public bool TryGetValue(string key, out AiSourceResolution value)
            {
                value = _entries[0].Value;
                return ContainsKey(key);
            }
            public IEnumerator<KeyValuePair<string, AiSourceResolution>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, AiSourceResolution>>)_entries).GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
