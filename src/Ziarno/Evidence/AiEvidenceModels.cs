namespace Ziarno.Evidence;

/// <summary>Outcome of a single check. A missing outcome, also in older JSON, never means that the check passed.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public enum AiValidationOutcome
{
    /// <summary>The check was not run, for example because values required to verify totals were missing.</summary>
    NotRun = 0,

    /// <summary>The check was run and passed.</summary>
    Passed = 1,

    /// <summary>The check was run and reported a warning that needs attention.</summary>
    Warning = 2,

    /// <summary>The check was run and failed.</summary>
    Failed = 3,
}

/// <summary>Identifier and version of an application source, without its content. The version can be a hash of the actual source bytes.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiSourceVersion
{
    public AiSourceVersion(string id, string version)
    {
        Id = AiEvidenceValues.Check(id, nameof(id), 128);
        Version = AiEvidenceValues.Check(version, nameof(version), 100);
    }

    public string Id { get; }

    public string Version { get; }
}

/// <summary>Identifier and version of a result stored by the application. Does not contain the values read by the model.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiResultVersion
{
    public AiResultVersion(string id, string version)
    {
        Id = AiEvidenceValues.Check(id, nameof(id), 128);
        Version = AiEvidenceValues.Check(version, nameof(version), 100);
    }

    public string Id { get; }

    public string Version { get; }
}

/// <summary>
/// A named check with a rule version and an explicit outcome. The field holds a schema name, never a read value; the name and version
/// should come from application code. Free-form validation messages can contain personal data and do not belong in evidence.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiValidationCheck
{
    private readonly string? _field;

    public AiValidationCheck(string name, string version, AiValidationOutcome outcome)
    {
        Name = AiEvidenceValues.Check(name, nameof(name), 200);
        Version = AiEvidenceValues.Check(version, nameof(version), 100);
        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown AI evidence check outcome.");
        }

        Outcome = outcome;
    }

    public string Name { get; }

    public string Version { get; }

    public AiValidationOutcome Outcome { get; }

    /// <summary>Optional schema field name (up to 200 characters), without data values. Null means a check of the whole result.</summary>
    public string? Field
    {
        get => _field;
        init => _field = value is null ? null : AiEvidenceValues.Check(value, nameof(Field), 200);
    }
}

/// <summary>
/// Immutable evidence of where a result came from: the operation, an explicit application configuration version, sources, the result
/// and the checks that were run. Contains metadata only: no prompts, source content, result values or credentials. Does not run a model or tools.
/// </summary>
/// <remarks>
/// Sources and checks are sets: the constructor makes defensive copies, rejects duplicates and orders the keys ordinally.
/// A different order of the same elements does not change the evidence. Empty checks do not mean that the result was verified.
/// The configuration version is declared by the application; it is not an automatic hash of the full provider request.
/// Metadata text, including that of the operation passed in, must have valid UTF-16 pairs, so that UTF-8 encoding cannot turn different keys into the replacement character.
/// </remarks>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiOperationEvidence
{
    public const int MaxSources = 256;

    public const int MaxChecks = 256;

    public AiOperationEvidence(
        string id,
        AiOperationContext operation,
        string configurationVersion,
        AiResultVersion? result,
        IReadOnlyList<AiSourceVersion> sources,
        IReadOnlyList<AiValidationCheck> checks)
    {
        Id = AiEvidenceValues.Check(id, nameof(id), 128);
        ArgumentNullException.ThrowIfNull(operation);
        operation.Validate();
        AiEvidenceValues.Check(operation.Id, nameof(operation.Id), 128);
        AiEvidenceValues.Check(operation.Name, nameof(operation.Name), 200);
        if (operation.ParentId is not null)
        {
            AiEvidenceValues.Check(operation.ParentId, nameof(operation.ParentId), 128);
        }

        if (operation.Version is not null)
        {
            AiEvidenceValues.Check(operation.Version, nameof(operation.Version), 100);
        }

        Operation = operation;
        ConfigurationVersion = AiEvidenceValues.Check(configurationVersion, nameof(configurationVersion), 100);
        Result = result;
        Sources = CopySources(sources);
        Checks = CopyChecks(checks);
    }

    /// <summary>Application evidence identifier (up to 128 characters), unique within a tenant in the store.</summary>
    public string Id { get; }

    public AiOperationContext Operation { get; }

    /// <summary>Explicit version of the application logic or configuration, up to 100 characters.</summary>
    public string ConfigurationVersion { get; }

    /// <summary>Result stored in the application; null when no result was produced.</summary>
    public AiResultVersion? Result { get; }

    /// <summary>Defensive copy ordered by source identifier and version, case-sensitive.</summary>
    public IReadOnlyList<AiSourceVersion> Sources { get; }

    /// <summary>Defensive copy ordered by check name, version and field; a null field precedes other names.</summary>
    public IReadOnlyList<AiValidationCheck> Checks { get; }

    public bool Equals(AiOperationEvidence? other) =>
        other is not null
        && string.Equals(Id, other.Id, StringComparison.Ordinal)
        && Equals(Operation, other.Operation)
        && string.Equals(ConfigurationVersion, other.ConfigurationVersion, StringComparison.Ordinal)
        && Equals(Result, other.Result)
        && Sources.SequenceEqual(other.Sources)
        && Checks.SequenceEqual(other.Checks);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id, StringComparer.Ordinal);
        hash.Add(Operation);
        hash.Add(ConfigurationVersion, StringComparer.Ordinal);
        hash.Add(Result);
        foreach (var source in Sources)
        {
            hash.Add(source);
        }

        foreach (var check in Checks)
        {
            hash.Add(check);
        }

        return hash.ToHashCode();
    }

    private static IReadOnlyList<AiSourceVersion> CopySources(IReadOnlyList<AiSourceVersion> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sources.Count, MaxSources, nameof(sources));
        var copy = new AiSourceVersion[sources.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = sources[i] ?? throw new ArgumentException("An evidence source must not be null.", nameof(sources));
        }

        Array.Sort(copy, static (left, right) =>
        {
            var id = string.Compare(left.Id, right.Id, StringComparison.Ordinal);
            return id != 0 ? id : string.Compare(left.Version, right.Version, StringComparison.Ordinal);
        });
        for (var i = 1; i < copy.Length; i++)
        {
            if (copy[i] == copy[i - 1])
            {
                throw new ArgumentException("A source identifier and version pair must not repeat in evidence.", nameof(sources));
            }
        }

        return Array.AsReadOnly(copy);
    }

    private static IReadOnlyList<AiValidationCheck> CopyChecks(IReadOnlyList<AiValidationCheck> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(checks.Count, MaxChecks, nameof(checks));
        var copy = new AiValidationCheck[checks.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = checks[i] ?? throw new ArgumentException("An evidence check must not be null.", nameof(checks));
        }

        Array.Sort(copy, static (left, right) =>
        {
            var name = string.Compare(left.Name, right.Name, StringComparison.Ordinal);
            if (name != 0)
            {
                return name;
            }

            var version = string.Compare(left.Version, right.Version, StringComparison.Ordinal);
            return version != 0 ? version : string.Compare(left.Field, right.Field, StringComparison.Ordinal);
        });
        for (var i = 1; i < copy.Length; i++)
        {
            var previous = copy[i - 1];
            var current = copy[i];
            if (previous.Name == current.Name && previous.Version == current.Version && previous.Field == current.Field)
            {
                throw new ArgumentException("A check name, version and field must not repeat in evidence.", nameof(checks));
            }
        }

        return Array.AsReadOnly(copy);
    }
}

/// <summary>Shared validation of metadata keys; deliberately does not change letter case or truncate values.</summary>
internal static class AiEvidenceValues
{
    public static string Check(string value, string parameter, int maxLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        if (value.Length > maxLength)
        {
            throw new ArgumentException($"The value must have at most {maxLength} characters and must not contain control characters.", parameter);
        }

        for (var i = 0; i < value.Length; i++)
        {
            var current = value[i];
            if (char.IsControl(current))
            {
                throw new ArgumentException("Evidence metadata must not contain control characters.", parameter);
            }

            if (char.IsHighSurrogate(current))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw new ArgumentException("Evidence metadata must contain valid UTF-16 character pairs.", parameter);
                }

                i++;
            }
            else if (char.IsLowSurrogate(current))
            {
                throw new ArgumentException("Evidence metadata must contain valid UTF-16 character pairs.", parameter);
            }
        }

        return value;
    }
}
