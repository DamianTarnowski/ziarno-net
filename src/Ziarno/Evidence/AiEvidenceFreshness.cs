using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ziarno.Evidence;

/// <summary>
/// Strict JSON converter for <c>Ziarno.Evidence</c> enums: accepts only the exact text names of defined values
/// (no numbers, commas or bit flags) and is fully compatible with Native AOT, without reflection.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed class AiEvidenceEnumJsonConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("An AI evidence enum value in JSON must be an exact string.");
        }

        var raw = reader.GetString();
        if (string.IsNullOrEmpty(raw) || !IsAsciiIdentifier(raw))
        {
            throw new JsonException("An AI evidence enum value in JSON is empty or has an invalid format.");
        }

        if (!Enum.TryParse<TEnum>(raw, ignoreCase: false, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw new JsonException("Unknown AI evidence enum value in JSON.");
        }

        return parsed;
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        var name = Enum.GetName(value)
            ?? throw new JsonException("Cannot write an undefined AI evidence enum value.");
        writer.WriteStringValue(name);
    }

    private static bool IsAsciiIdentifier(string value)
    {
        if (!char.IsAsciiLetter(value[0]))
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Current state of a source, read from the application's store when evidence freshness is verified.
/// Value 0 is not defined, so a field missing from older JSON does not pass for an available source.
/// </summary>
[JsonConverter(typeof(AiEvidenceEnumJsonConverter<AiSourceResolutionKind>))]
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public enum AiSourceResolutionKind
{
    /// <summary>The source exists, the current context has access to it and its current version is known.</summary>
    Available = 1,

    /// <summary>The source has been withdrawn, deleted or invalidated by the application.</summary>
    Revoked = 2,

    /// <summary>The current user or context no longer has permission to read the source.</summary>
    AccessDenied = 3,

    /// <summary>The state of the source is unknown, or the source was not found when reading.</summary>
    Unavailable = 4,
}

/// <summary>
/// Current state of a single source returned by <see cref="IAiSourceStateResolver"/>.
/// Contains only the kind of state and the current version, if any; no source content or personal data.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiSourceResolution
{
    private static readonly AiSourceResolution RevokedInstance = new(AiSourceResolutionKind.Revoked);
    private static readonly AiSourceResolution AccessDeniedInstance = new(AiSourceResolutionKind.AccessDenied);
    private static readonly AiSourceResolution UnavailableInstance = new(AiSourceResolutionKind.Unavailable);

    public AiSourceResolution(AiSourceResolutionKind kind, string? currentVersion = null)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown current state of an AI evidence source.");
        }

        if (kind == AiSourceResolutionKind.Available)
        {
            if (currentVersion is null)
            {
                throw new ArgumentException("An available source must declare its current version.", nameof(currentVersion));
            }

            CurrentVersion = AiEvidenceValues.Check(currentVersion, nameof(currentVersion), 100);
        }
        else if (currentVersion is not null)
        {
            throw new ArgumentException("An unavailable, revoked or access-denied source must not declare a current version.", nameof(currentVersion));
        }

        Kind = kind;
    }

    public AiSourceResolutionKind Kind { get; }

    /// <summary>Current version of the source for <see cref="AiSourceResolutionKind.Available"/>; null for the other states.</summary>
    public string? CurrentVersion { get; }

    public static AiSourceResolution Available(string currentVersion) => new(AiSourceResolutionKind.Available, currentVersion);

    public static AiSourceResolution Revoked() => RevokedInstance;

    public static AiSourceResolution AccessDenied() => AccessDeniedInstance;

    public static AiSourceResolution Unavailable() => UnavailableInstance;
}

/// <summary>
/// Reads the current state of sources from the application in one batch call for a whole evidence record or thread.
/// The tenant comes from trusted server context and is compared exactly (Ordinal).
/// An identifier missing from the returned map, or a null value, always means <see cref="AiSourceFreshnessStatus.Unavailable"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public interface IAiSourceStateResolver
{
    Task<IReadOnlyDictionary<string, AiSourceResolution>> ResolveCurrentStatesAsync(
        string tenant,
        IReadOnlyCollection<string> sourceIds,
        CancellationToken cancellationToken = default);
}

/// <summary>Result of comparing one recorded source version with its current state in the application.</summary>
[JsonConverter(typeof(AiEvidenceEnumJsonConverter<AiSourceFreshnessStatus>))]
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public enum AiSourceFreshnessStatus
{
    /// <summary>The source is available and its current version exactly matches (Ordinal) the one recorded in the evidence.</summary>
    Current = 1,

    /// <summary>The source is available but has a newer or different version than the one recorded in the evidence.</summary>
    StaleRevision = 2,

    /// <summary>The source has been withdrawn or deleted.</summary>
    Revoked = 3,

    /// <summary>The current context has no access to the source.</summary>
    AccessDenied = 4,

    /// <summary>The state of the source was not confirmed (no entry from the resolver, or an explicit Unavailable).</summary>
    Unavailable = 5,
}

/// <summary>Freshness evaluation of a single recorded source version.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiSourceFreshnessItem
{
    public AiSourceFreshnessItem(AiSourceVersion recorded, AiSourceFreshnessStatus status, string? currentVersion = null)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown freshness status of an AI evidence source.");
        }

        switch (status)
        {
            case AiSourceFreshnessStatus.Current:
                if (currentVersion is null)
                {
                    throw new ArgumentException("A current source must provide a current version matching the recorded one.", nameof(currentVersion));
                }

                CurrentVersion = AiEvidenceValues.Check(currentVersion, nameof(currentVersion), 100);
                if (!string.Equals(CurrentVersion, recorded.Version, StringComparison.Ordinal))
                {
                    throw new ArgumentException("A current source must have a version identical to the one recorded in the evidence.", nameof(currentVersion));
                }
                break;

            case AiSourceFreshnessStatus.StaleRevision:
                if (currentVersion is null)
                {
                    throw new ArgumentException("A stale source revision must provide a current version different from the recorded one.", nameof(currentVersion));
                }

                CurrentVersion = AiEvidenceValues.Check(currentVersion, nameof(currentVersion), 100);
                if (string.Equals(CurrentVersion, recorded.Version, StringComparison.Ordinal))
                {
                    throw new ArgumentException("A stale source revision must have a version other than the one recorded in the evidence.", nameof(currentVersion));
                }
                break;

            default:
                if (currentVersion is not null)
                {
                    throw new ArgumentException("A revoked, access-denied or unavailable source must not provide a current version.", nameof(currentVersion));
                }
                break;
        }

        Recorded = recorded;
        Status = status;
    }

    public AiSourceVersion Recorded { get; }

    public AiSourceFreshnessStatus Status { get; }

    /// <summary>Current version of the source for <see cref="AiSourceFreshnessStatus.Current"/> and <see cref="AiSourceFreshnessStatus.StaleRevision"/>; otherwise null.</summary>
    public string? CurrentVersion { get; }

    [JsonIgnore]
    public bool IsCurrent => Status == AiSourceFreshnessStatus.Current;
}

/// <summary>
/// A named claim or conclusion of a saved thread together with the sources its validity depends on.
/// An empty source list is accepted on input so that the evaluator explicitly marks the claim as <see cref="AiDependentClaimStatus.NoSources"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiDependentClaim
{
    public const int MaxRequiredSources = 64;

    public AiDependentClaim(string id, IReadOnlyList<AiSourceVersion> requiredSources)
    {
        Id = AiEvidenceValues.Check(id, nameof(id), 128);
        RequiredSources = AiEvidenceFreshnessOrdering.CopySources(requiredSources, MaxRequiredSources, nameof(requiredSources));
    }

    public string Id { get; }

    /// <summary>Defensive copy of the required sources, in ordinal order by identifier and version.</summary>
    public IReadOnlyList<AiSourceVersion> RequiredSources { get; }

    public bool Equals(AiDependentClaim? other) =>
        other is not null
        && string.Equals(Id, other.Id, StringComparison.Ordinal)
        && RequiredSources.SequenceEqual(other.RequiredSources);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id, StringComparer.Ordinal);
        foreach (var source in RequiredSources)
        {
            hash.Add(source);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Status of a single dependent claim. The default value 0 (<see cref="NoSources"/>) never means a valid claim.
/// </summary>
[JsonConverter(typeof(AiEvidenceEnumJsonConverter<AiDependentClaimStatus>))]
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public enum AiDependentClaimStatus
{
    /// <summary>The claim has no assigned sources (fail-closed: it is never considered valid).</summary>
    NoSources = 0,

    /// <summary>All sources required by the claim are current (<see cref="AiSourceFreshnessStatus.Current"/>).</summary>
    Valid = 1,

    /// <summary>No required source has been revoked or blocked, but at least one has a different revision.</summary>
    Stale = 2,

    /// <summary>At least one required source has been revoked, is no longer accessible or is unavailable.</summary>
    Invalidated = 3,
}

/// <summary>Result of verifying one dependent claim against the current state of its sources in a single snapshot.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiDependentClaimEvaluation
{
    public AiDependentClaimEvaluation(string claimId, AiDependentClaimStatus status, IReadOnlyList<AiSourceFreshnessItem> sources)
    {
        ClaimId = AiEvidenceValues.Check(claimId, nameof(claimId), 128);
        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown dependent claim status.");
        }

        var copy = AiEvidenceFreshnessOrdering.CopyItems(sources, AiDependentClaim.MaxRequiredSources, nameof(sources));
        AiEvidenceFreshnessOrdering.VerifyItemsConsistency(copy);
        var expected = AiEvidenceFreshnessOrdering.ComputeClaimStatus(copy);
        if (status != expected)
        {
            throw new ArgumentException("The dependent claim status does not match the state of its sources.", nameof(status));
        }

        Status = status;
        Sources = copy;
    }

    public string ClaimId { get; }

    public AiDependentClaimStatus Status { get; }

    /// <summary>Defensive copy of the evaluations of the claim's required sources, in ordinal order by identifier and version.</summary>
    public IReadOnlyList<AiSourceFreshnessItem> Sources { get; }

    [JsonIgnore]
    public bool IsValid => Status == AiDependentClaimStatus.Valid;

    public bool Equals(AiDependentClaimEvaluation? other) =>
        other is not null
        && string.Equals(ClaimId, other.ClaimId, StringComparison.Ordinal)
        && Status == other.Status
        && Sources.SequenceEqual(other.Sources);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ClaimId, StringComparer.Ordinal);
        hash.Add(Status);
        foreach (var source in Sources)
        {
            hash.Add(source);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Overall freshness status of an evidence record or saved thread. The default value 0 (<see cref="NoSources"/>) never means fresh.
/// </summary>
[JsonConverter(typeof(AiEvidenceEnumJsonConverter<AiEvidenceFreshnessStatus>))]
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public enum AiEvidenceFreshnessStatus
{
    /// <summary>
    /// No main sources and no invalidated dependent claims (fail-closed: an empty set of sources is never fresh).
    /// </summary>
    NoSources = 0,

    /// <summary>There is at least one main source, all main sources are current and all evaluated claims are valid.</summary>
    Fresh = 1,

    /// <summary>No source or claim has been invalidated or left without sources, but at least one source has a different version.</summary>
    Stale = 2,

    /// <summary>
    /// At least one main source or dependent claim has been revoked, blocked or is unavailable, or main sources exist and
    /// at least one dependent claim has no assigned sources.
    /// </summary>
    Invalidated = 3,
}

/// <summary>
/// Immutable report on the freshness of evidence and dependent claims in a single point-in-time snapshot (time normalized to UTC).
/// The constructor verifies that statuses are consistent and that one snapshot has no contradictory states for the same source identifier.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiEvidenceFreshnessReport
{
    public const int MaxClaims = 256;

    public const int MaxUniqueSourceIds = 1024;

    public AiEvidenceFreshnessReport(
        AiEvidenceFreshnessStatus status,
        IReadOnlyList<AiSourceFreshnessItem> sources,
        IReadOnlyList<AiDependentClaimEvaluation> claims,
        DateTimeOffset checkedAt,
        string? evidenceId = null)
    {
        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown AI evidence freshness report status.");
        }

        if (checkedAt == default)
        {
            throw new ArgumentException("A freshness report requires an explicit check time.", nameof(checkedAt));
        }

        EvidenceId = evidenceId is null ? null : AiEvidenceValues.Check(evidenceId, nameof(evidenceId), 128);
        var sourceCopy = AiEvidenceFreshnessOrdering.CopyItems(sources, AiOperationEvidence.MaxSources, nameof(sources));
        var claimCopy = AiEvidenceFreshnessOrdering.CopyClaimEvaluations(claims, MaxClaims, nameof(claims));
        AiEvidenceFreshnessOrdering.VerifySnapshotConsistency(sourceCopy, claimCopy);

        var expected = AiEvidenceFreshnessOrdering.ComputeReportStatus(sourceCopy, claimCopy);
        if (status != expected)
        {
            throw new ArgumentException("The freshness report status does not match the state of its sources and claims.", nameof(status));
        }

        Status = status;
        Sources = sourceCopy;
        Claims = claimCopy;
        CheckedAt = checkedAt.ToUniversalTime();

        var currentSources = 0;
        var staleSources = 0;
        var invalidatedSources = 0;
        foreach (var item in sourceCopy)
        {
            switch (item.Status)
            {
                case AiSourceFreshnessStatus.Current:
                    currentSources++;
                    break;
                case AiSourceFreshnessStatus.StaleRevision:
                    staleSources++;
                    break;
                default:
                    invalidatedSources++;
                    break;
            }
        }

        var validClaims = 0;
        var staleClaims = 0;
        var invalidatedClaims = 0;
        var noSourcesClaims = 0;
        foreach (var claim in claimCopy)
        {
            switch (claim.Status)
            {
                case AiDependentClaimStatus.Valid:
                    validClaims++;
                    break;
                case AiDependentClaimStatus.Stale:
                    staleClaims++;
                    break;
                case AiDependentClaimStatus.Invalidated:
                    invalidatedClaims++;
                    break;
                default:
                    noSourcesClaims++;
                    break;
            }
        }

        CurrentSourceCount = currentSources;
        StaleSourceCount = staleSources;
        InvalidatedSourceCount = invalidatedSources;
        ValidClaimCount = validClaims;
        StaleClaimCount = staleClaims;
        InvalidatedClaimCount = invalidatedClaims;
        NoSourcesClaimCount = noSourcesClaims;
    }

    public AiEvidenceFreshnessStatus Status { get; }

    public IReadOnlyList<AiSourceFreshnessItem> Sources { get; }

    public IReadOnlyList<AiDependentClaimEvaluation> Claims { get; }

    /// <summary>Time of the check, normalized to UTC.</summary>
    public DateTimeOffset CheckedAt { get; }

    public string? EvidenceId { get; }

    [JsonIgnore]
    public bool IsFresh => Status == AiEvidenceFreshnessStatus.Fresh;

    /// <summary>Number of main sources with status <see cref="AiSourceFreshnessStatus.Current"/>.</summary>
    [JsonIgnore]
    public int CurrentSourceCount { get; }

    /// <summary>Number of main sources with status <see cref="AiSourceFreshnessStatus.StaleRevision"/>.</summary>
    [JsonIgnore]
    public int StaleSourceCount { get; }

    /// <summary>Number of main sources that are revoked, inaccessible or unavailable (<see cref="AiSourceFreshnessStatus.Revoked"/>, <see cref="AiSourceFreshnessStatus.AccessDenied"/>, <see cref="AiSourceFreshnessStatus.Unavailable"/>).</summary>
    [JsonIgnore]
    public int InvalidatedSourceCount { get; }

    /// <summary>Number of dependent claims with status <see cref="AiDependentClaimStatus.Valid"/>.</summary>
    [JsonIgnore]
    public int ValidClaimCount { get; }

    /// <summary>Number of dependent claims with status <see cref="AiDependentClaimStatus.Stale"/>.</summary>
    [JsonIgnore]
    public int StaleClaimCount { get; }

    /// <summary>Number of dependent claims invalidated because a source is revoked, inaccessible or unavailable (<see cref="AiDependentClaimStatus.Invalidated"/>).</summary>
    [JsonIgnore]
    public int InvalidatedClaimCount { get; }

    /// <summary>Number of dependent claims without any assigned sources (<see cref="AiDependentClaimStatus.NoSources"/>).</summary>
    [JsonIgnore]
    public int NoSourcesClaimCount { get; }

    public bool Equals(AiEvidenceFreshnessReport? other) =>
        other is not null
        && Status == other.Status
        && CheckedAt == other.CheckedAt
        && string.Equals(EvidenceId, other.EvidenceId, StringComparison.Ordinal)
        && Sources.SequenceEqual(other.Sources)
        && Claims.SequenceEqual(other.Claims);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Status);
        hash.Add(CheckedAt);
        hash.Add(EvidenceId, StringComparer.Ordinal);
        foreach (var source in Sources)
        {
            hash.Add(source);
        }

        foreach (var claim in Claims)
        {
            hash.Add(claim);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Checks the freshness of the sources of a saved evidence record or thread, and the validity of dependent claims, with one batch
/// query to <see cref="IAiSourceStateResolver"/>. Does not modify application state and does not call models.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public static class AiEvidenceFreshnessChecker
{
    public static Task<AiEvidenceFreshnessReport> CheckAsync(
        string tenant,
        AiOperationEvidence evidence,
        IAiSourceStateResolver resolver,
        IReadOnlyList<AiDependentClaim>? dependentClaims = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return CheckCoreAsync(tenant, evidence.Id, evidence.Sources, resolver, dependentClaims, timeProvider, cancellationToken);
    }

    public static Task<AiEvidenceFreshnessReport> CheckAsync(
        string tenant,
        IReadOnlyList<AiSourceVersion> sources,
        IAiSourceStateResolver resolver,
        IReadOnlyList<AiDependentClaim>? dependentClaims = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        var copiedSources = AiEvidenceFreshnessOrdering.CopySources(sources, AiOperationEvidence.MaxSources, nameof(sources));
        return CheckCoreAsync(tenant, evidenceId: null, copiedSources, resolver, dependentClaims, timeProvider, cancellationToken);
    }

    /// <summary>
    /// Verifies a set of dependent claims without a separate list of main sources: the union of all sources required by the claims
    /// becomes <see cref="AiEvidenceFreshnessReport.Sources"/>. An empty claim list, or claims without sources, give <see cref="AiEvidenceFreshnessStatus.NoSources"/>.
    /// </summary>
    public static Task<AiEvidenceFreshnessReport> CheckClaimsAsync(
        string tenant,
        IReadOnlyList<AiDependentClaim> dependentClaims,
        IAiSourceStateResolver resolver,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        var copiedClaims = AiEvidenceFreshnessOrdering.CopyClaims(dependentClaims, AiEvidenceFreshnessReport.MaxClaims, nameof(dependentClaims));
        var unionSet = new HashSet<AiSourceVersion>();
        foreach (var claim in copiedClaims)
        {
            foreach (var source in claim.RequiredSources)
            {
                unionSet.Add(source);
            }
        }

        if (unionSet.Count > AiOperationEvidence.MaxSources)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dependentClaims),
                unionSet.Count,
                $"The union of claim sources exceeds the limit of {AiOperationEvidence.MaxSources} sources.");
        }

        var unionArray = new AiSourceVersion[unionSet.Count];
        unionSet.CopyTo(unionArray);
        Array.Sort(unionArray, AiEvidenceFreshnessOrdering.CompareSourceVersions);
        return CheckValidatedAsync(tenant, evidenceId: null, Array.AsReadOnly(unionArray), copiedClaims, resolver, timeProvider, cancellationToken);
    }

    private static Task<AiEvidenceFreshnessReport> CheckCoreAsync(
        string tenant,
        string? evidenceId,
        IReadOnlyList<AiSourceVersion> validatedSources,
        IAiSourceStateResolver resolver,
        IReadOnlyList<AiDependentClaim>? dependentClaims,
        TimeProvider? timeProvider,
        CancellationToken cancellationToken)
    {
        var copiedClaims = dependentClaims is null
            ? Array.AsReadOnly(Array.Empty<AiDependentClaim>())
            : AiEvidenceFreshnessOrdering.CopyClaims(dependentClaims, AiEvidenceFreshnessReport.MaxClaims, nameof(dependentClaims));
        return CheckValidatedAsync(tenant, evidenceId, validatedSources, copiedClaims, resolver, timeProvider, cancellationToken);
    }

    private static Task<AiEvidenceFreshnessReport> CheckValidatedAsync(
        string tenant,
        string? evidenceId,
        IReadOnlyList<AiSourceVersion> sources,
        IReadOnlyList<AiDependentClaim> claims,
        IAiSourceStateResolver resolver,
        TimeProvider? timeProvider,
        CancellationToken cancellationToken)
    {
        var checkedTenant = AiEvidenceValues.Check(tenant, nameof(tenant), 200);
        ArgumentNullException.ThrowIfNull(resolver);

        var uniqueIdSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            uniqueIdSet.Add(source.Id);
        }

        foreach (var claim in claims)
        {
            foreach (var source in claim.RequiredSources)
            {
                uniqueIdSet.Add(source.Id);
            }
        }

        if (uniqueIdSet.Count > AiEvidenceFreshnessReport.MaxUniqueSourceIds)
        {
            throw new ArgumentOutOfRangeException(
                "dependentClaims",
                uniqueIdSet.Count,
                $"The number of unique source identifiers exceeds the limit of {AiEvidenceFreshnessReport.MaxUniqueSourceIds}.");
        }

        return ExecuteAsync(checkedTenant, evidenceId, sources, claims, uniqueIdSet, resolver, timeProvider, cancellationToken);
    }

    private static async Task<AiEvidenceFreshnessReport> ExecuteAsync(
        string checkedTenant,
        string? evidenceId,
        IReadOnlyList<AiSourceVersion> sources,
        IReadOnlyList<AiDependentClaim> claims,
        HashSet<string> uniqueIdSet,
        IAiSourceStateResolver resolver,
        TimeProvider? timeProvider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Dictionary<string, AiSourceResolution> resolvedById;
        if (uniqueIdSet.Count == 0)
        {
            resolvedById = new Dictionary<string, AiSourceResolution>(0, StringComparer.Ordinal);
        }
        else
        {
            var uniqueIds = new string[uniqueIdSet.Count];
            uniqueIdSet.CopyTo(uniqueIds);
            Array.Sort(uniqueIds, StringComparer.Ordinal);

            var resolved = await resolver
                .ResolveCurrentStatesAsync(checkedTenant, Array.AsReadOnly(uniqueIds), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (resolved is null)
            {
                throw new InvalidOperationException("The AI evidence source state resolver did not return a state map.");
            }

            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            resolvedById = new Dictionary<string, AiSourceResolution>(uniqueIdSet.Count, StringComparer.Ordinal);
            foreach (var pair in resolved)
            {
                if (pair.Key is null || !uniqueIdSet.Contains(pair.Key))
                {
                    continue;
                }

                if (!seenKeys.Add(pair.Key))
                {
                    throw new InvalidOperationException("The source state resolver returned a duplicate source identifier.");
                }

                if (pair.Value is not null)
                {
                    resolvedById.Add(pair.Key, pair.Value);
                }
            }
        }

        var checkedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (checkedAt == default)
        {
            throw new InvalidOperationException("The time provider returned the default date, which is not a snapshot timestamp.");
        }

        var evaluatedSources = EvaluateSources(sources, resolvedById);
        var evaluatedClaims = new AiDependentClaimEvaluation[claims.Count];
        for (var i = 0; i < claims.Count; i++)
        {
            var claim = claims[i];
            var claimSources = EvaluateSources(claim.RequiredSources, resolvedById);
            var claimStatus = AiEvidenceFreshnessOrdering.ComputeClaimStatus(claimSources);
            evaluatedClaims[i] = new AiDependentClaimEvaluation(claim.Id, claimStatus, claimSources);
        }

        var reportStatus = AiEvidenceFreshnessOrdering.ComputeReportStatus(evaluatedSources, evaluatedClaims);
        return new AiEvidenceFreshnessReport(reportStatus, evaluatedSources, evaluatedClaims, checkedAt, evidenceId);
    }

    private static AiSourceFreshnessItem[] EvaluateSources(
        IReadOnlyList<AiSourceVersion> sources,
        Dictionary<string, AiSourceResolution> resolvedById)
    {
        if (sources.Count == 0)
        {
            return [];
        }

        var items = new AiSourceFreshnessItem[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var recorded = sources[i];
            if (!resolvedById.TryGetValue(recorded.Id, out var current))
            {
                items[i] = new AiSourceFreshnessItem(recorded, AiSourceFreshnessStatus.Unavailable);
                continue;
            }

            items[i] = current.Kind switch
            {
                AiSourceResolutionKind.Available when string.Equals(current.CurrentVersion, recorded.Version, StringComparison.Ordinal) =>
                    new AiSourceFreshnessItem(recorded, AiSourceFreshnessStatus.Current, current.CurrentVersion),
                AiSourceResolutionKind.Available =>
                    new AiSourceFreshnessItem(recorded, AiSourceFreshnessStatus.StaleRevision, current.CurrentVersion),
                AiSourceResolutionKind.Revoked =>
                    new AiSourceFreshnessItem(recorded, AiSourceFreshnessStatus.Revoked),
                AiSourceResolutionKind.AccessDenied =>
                    new AiSourceFreshnessItem(recorded, AiSourceFreshnessStatus.AccessDenied),
                _ =>
                    new AiSourceFreshnessItem(recorded, AiSourceFreshnessStatus.Unavailable),
            };
        }

        return items;
    }
}

internal static class AiEvidenceFreshnessOrdering
{
    internal static int CompareSourceVersions(AiSourceVersion left, AiSourceVersion right)
    {
        var id = string.Compare(left.Id, right.Id, StringComparison.Ordinal);
        return id != 0 ? id : string.Compare(left.Version, right.Version, StringComparison.Ordinal);
    }

    internal static IReadOnlyList<AiSourceVersion> CopySources(IReadOnlyList<AiSourceVersion> sources, int maxCount, string paramName)
    {
        ArgumentNullException.ThrowIfNull(sources, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sources.Count, maxCount, paramName);
        if (sources.Count == 0)
        {
            return Array.AsReadOnly(Array.Empty<AiSourceVersion>());
        }

        var copy = new AiSourceVersion[sources.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = sources[i] ?? throw new ArgumentException("An evidence source must not be null.", paramName);
        }

        Array.Sort(copy, CompareSourceVersions);
        for (var i = 1; i < copy.Length; i++)
        {
            if (copy[i] == copy[i - 1])
            {
                throw new ArgumentException("A source identifier and version pair must not repeat.", paramName);
            }
        }

        return Array.AsReadOnly(copy);
    }

    internal static IReadOnlyList<AiSourceFreshnessItem> CopyItems(IReadOnlyList<AiSourceFreshnessItem> items, int maxCount, string paramName)
    {
        ArgumentNullException.ThrowIfNull(items, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(items.Count, maxCount, paramName);
        if (items.Count == 0)
        {
            return Array.AsReadOnly(Array.Empty<AiSourceFreshnessItem>());
        }

        var copy = new AiSourceFreshnessItem[items.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = items[i] ?? throw new ArgumentException("A source evaluation must not be null.", paramName);
        }

        Array.Sort(copy, static (left, right) => CompareSourceVersions(left.Recorded, right.Recorded));
        for (var i = 1; i < copy.Length; i++)
        {
            if (copy[i].Recorded == copy[i - 1].Recorded)
            {
                throw new ArgumentException("A source identifier and version pair must not repeat in freshness evaluations.", paramName);
            }
        }

        return Array.AsReadOnly(copy);
    }

    internal static IReadOnlyList<AiDependentClaim> CopyClaims(IReadOnlyList<AiDependentClaim> claims, int maxCount, string paramName)
    {
        ArgumentNullException.ThrowIfNull(claims, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(claims.Count, maxCount, paramName);
        if (claims.Count == 0)
        {
            return Array.AsReadOnly(Array.Empty<AiDependentClaim>());
        }

        var copy = new AiDependentClaim[claims.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = claims[i] ?? throw new ArgumentException("A dependent claim must not be null.", paramName);
        }

        Array.Sort(copy, static (left, right) => string.Compare(left.Id, right.Id, StringComparison.Ordinal));
        for (var i = 1; i < copy.Length; i++)
        {
            if (string.Equals(copy[i].Id, copy[i - 1].Id, StringComparison.Ordinal))
            {
                throw new ArgumentException("A dependent claim identifier must not repeat.", paramName);
            }
        }

        return Array.AsReadOnly(copy);
    }

    internal static IReadOnlyList<AiDependentClaimEvaluation> CopyClaimEvaluations(
        IReadOnlyList<AiDependentClaimEvaluation> claims,
        int maxCount,
        string paramName)
    {
        ArgumentNullException.ThrowIfNull(claims, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(claims.Count, maxCount, paramName);
        if (claims.Count == 0)
        {
            return Array.AsReadOnly(Array.Empty<AiDependentClaimEvaluation>());
        }

        var copy = new AiDependentClaimEvaluation[claims.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = claims[i] ?? throw new ArgumentException("A dependent claim evaluation must not be null.", paramName);
        }

        Array.Sort(copy, static (left, right) => string.Compare(left.ClaimId, right.ClaimId, StringComparison.Ordinal));
        for (var i = 1; i < copy.Length; i++)
        {
            if (string.Equals(copy[i].ClaimId, copy[i - 1].ClaimId, StringComparison.Ordinal))
            {
                throw new ArgumentException("A dependent claim identifier must not repeat in the report.", paramName);
            }
        }

        return Array.AsReadOnly(copy);
    }

    internal static void VerifyItemsConsistency(IReadOnlyList<AiSourceFreshnessItem> items)
    {
        if (items.Count <= 1)
        {
            return;
        }

        var observed = new Dictionary<string, (AiSourceResolutionKind Kind, string? CurrentVersion)>(StringComparer.Ordinal);
        CheckItems(items, observed);
    }

    internal static void VerifySnapshotConsistency(
        IReadOnlyList<AiSourceFreshnessItem> sources,
        IReadOnlyList<AiDependentClaimEvaluation> claims)
    {
        var observed = new Dictionary<string, (AiSourceResolutionKind Kind, string? CurrentVersion)>(StringComparer.Ordinal);
        CheckItems(sources, observed);
        foreach (var claim in claims)
        {
            CheckItems(claim.Sources, observed);
        }

        if (observed.Count > AiEvidenceFreshnessReport.MaxUniqueSourceIds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(claims),
                observed.Count,
                $"The number of unique source identifiers in the report exceeds the limit of {AiEvidenceFreshnessReport.MaxUniqueSourceIds}.");
        }
    }

    private static void CheckItems(
        IReadOnlyList<AiSourceFreshnessItem> items,
        Dictionary<string, (AiSourceResolutionKind Kind, string? CurrentVersion)> observed)
    {
        foreach (var item in items)
        {
            var resolution = item.Status switch
            {
                AiSourceFreshnessStatus.Current or AiSourceFreshnessStatus.StaleRevision =>
                    (AiSourceResolutionKind.Available, item.CurrentVersion),
                AiSourceFreshnessStatus.Revoked => (AiSourceResolutionKind.Revoked, (string?)null),
                AiSourceFreshnessStatus.AccessDenied => (AiSourceResolutionKind.AccessDenied, (string?)null),
                _ => (AiSourceResolutionKind.Unavailable, (string?)null),
            };

            if (observed.TryGetValue(item.Recorded.Id, out var existing))
            {
                if (existing.Kind != resolution.Item1
                    || !string.Equals(existing.CurrentVersion, resolution.Item2, StringComparison.Ordinal))
                {
                    throw new ArgumentException("The freshness report contains contradictory current states for the same source identifier in one snapshot.");
                }
            }
            else
            {
                observed.Add(item.Recorded.Id, resolution);
            }
        }
    }

    internal static AiDependentClaimStatus ComputeClaimStatus(IReadOnlyList<AiSourceFreshnessItem> sources)
    {
        if (sources.Count == 0)
        {
            return AiDependentClaimStatus.NoSources;
        }

        var hasStale = false;
        foreach (var item in sources)
        {
            switch (item.Status)
            {
                case AiSourceFreshnessStatus.Current:
                    break;
                case AiSourceFreshnessStatus.StaleRevision:
                    hasStale = true;
                    break;
                default:
                    return AiDependentClaimStatus.Invalidated;
            }
        }

        return hasStale ? AiDependentClaimStatus.Stale : AiDependentClaimStatus.Valid;
    }

    internal static AiEvidenceFreshnessStatus ComputeReportStatus(
        IReadOnlyList<AiSourceFreshnessItem> sources,
        IReadOnlyList<AiDependentClaimEvaluation> claims)
    {
        if (sources.Count == 0)
        {
            // An active invalidation of a dependent claim (Revoked / AccessDenied / Unavailable) must not be masked by the NoSources
            // status, even when the evidence itself declared no main sources.
            foreach (var claim in claims)
            {
                if (claim.Status == AiDependentClaimStatus.Invalidated)
                {
                    return AiEvidenceFreshnessStatus.Invalidated;
                }
            }

            return AiEvidenceFreshnessStatus.NoSources;
        }

        var hasStale = false;
        foreach (var item in sources)
        {
            switch (item.Status)
            {
                case AiSourceFreshnessStatus.Current:
                    break;
                case AiSourceFreshnessStatus.StaleRevision:
                    hasStale = true;
                    break;
                default:
                    return AiEvidenceFreshnessStatus.Invalidated;
            }
        }

        foreach (var claim in claims)
        {
            switch (claim.Status)
            {
                case AiDependentClaimStatus.Valid:
                    break;
                case AiDependentClaimStatus.Stale:
                    hasStale = true;
                    break;
                default:
                    return AiEvidenceFreshnessStatus.Invalidated;
            }
        }

        return hasStale ? AiEvidenceFreshnessStatus.Stale : AiEvidenceFreshnessStatus.Fresh;
    }
}

/// <summary>Explicit JSON codec for the evidence freshness report that revalidates snapshot consistency after reading; compatible with Native AOT.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(AiEvidenceFreshnessReport))]
[JsonSerializable(typeof(AiDependentClaim))]
[JsonSerializable(typeof(IReadOnlyList<AiDependentClaim>))]
[JsonSerializable(typeof(AiDependentClaimEvaluation))]
[JsonSerializable(typeof(AiSourceFreshnessItem))]
[JsonSerializable(typeof(AiSourceResolution))]
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed partial class AiEvidenceFreshnessJson : JsonSerializerContext;
