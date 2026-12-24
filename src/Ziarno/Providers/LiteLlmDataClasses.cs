using System.Diagnostics.CodeAnalysis;
using System.Text;
using Ziarno.Audit;

namespace Ziarno.Providers;

/// <summary>Processing zone approved for a deployment in the application's register.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public enum LiteLlmDataZone { Local, EuropeanUnion, Other }

/// <summary>A deployment from the LiteLLM register, its zone and the content classes it is approved for.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class LiteLlmDataDeployment
{
    public LiteLlmModelPin? Pin { get; set; }
    /// <summary>Exact address of the recipient as recorded in the operator's deployment register.</summary>
    public string? ApiBase { get; set; }
    public LiteLlmDataZone Zone { get; set; }
    public string[] Classes { get; set; } = [];
}

/// <summary>
/// Data segregation rules for the only trusted LiteLLM address.
/// <para>
/// LiteLLM alone is not enough: the gateway needs an extension that is not a part of these packages. The catalog (<c>/model/info</c>) has to return
/// <c>model_info.ziarno</c> with <c>model_revision</c>, <c>gateway_version</c>, <c>configuration_revision</c> and <c>guard_protocol</c>
/// <c>"attempt-v1"</c>, equal to the pin of the model. A request with the header <c>x-ziarno-route-revision</c> that differs from the revision of the
/// deployment has to end with HTTP 409 and the error <c>ziarno_route_revision_mismatch</c>. Before a call Ziarno checks both, the second one with a
/// request without any text of the application. A gateway without the extension answers that request with the model, which is paid, and every call
/// is refused.
/// </para>
/// <para>Every call needs the class of its data: <see cref="AiDataClassScope"/>.</para>
/// </summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class LiteLlmDataClassOptions
{
    /// <summary>Order from the least restricted class to the most restricted one.</summary>
    public string[] Classes { get; set; } = [];
    public string[] LocalClasses { get; set; } = [];
    public string[] EuropeanUnionClasses { get; set; } = [];
    public bool LocalOnly { get; set; }
    /// <summary>Leaving the local zone requires clearance of the specific text in the current case.</summary>
    public bool RequireClassifiedTextForCloud { get; set; }
    /// <summary>Fraction of the key limit from which a warning based on the LiteLLM headers is logged.</summary>
    public decimal? KeyBudgetWarningFraction { get; set; }
    /// <summary>Classes that may leave the local zone only within an active pseudonymization run.</summary>
    public string[] PseudonymizedClasses { get; set; } = [];
    public string? LocalApiKey { get; set; }
    public string? EuropeanUnionApiKey { get; set; }
    /// <summary>Optional separate key for reading the deployment catalog. Model calls use the zone keys.</summary>
    public string? CatalogApiKey { get; set; }
    /// <summary>Shared Base64 HMAC key for the register of actual egress through the operator's proxy.</summary>
    public string? EgressAuditSigningKey { get; set; }
    public LiteLlmDataDeployment[] Deployments { get; set; } = [];
}

/// <summary>
/// Trusted result of the decision made by the application and the classifier for the data of an operation. The policy picks the higher class.
/// </summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class AiDataClassScope
{
    public static IDisposable Use(string declaredClass, string? classifiedClass = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(declaredClass);
        return AiAuditAmbient<DataClassAssignment>.Use(new(declaredClass, classifiedClass, null, Current));
    }

    internal static DataClassAssignment? Current => AiAuditAmbient<DataClassAssignment>.Current;

    internal static IDisposable UseBound(string classification, ClassifiedTextProof proof) =>
        AiAuditAmbient<DataClassAssignment>.Use(new(classification, classification, proof, Current));
}

internal sealed record ClassifiedTextProof(LiteLlmDataClassPolicy Policy, AiAuditContext Origin, string Sha256)
{
    internal Tools.PseudonymizedWireRequest? Pseudonymized { get; init; }

    internal void RequireCurrent(LiteLlmDataClassPolicy policy)
    {
        if (!ReferenceEquals(policy, Policy) || AiAuditContext.For(Origin.Tenant, Origin.User, Origin.Scope) is not { } current
            || current.ObjectId != Origin.ObjectId)
            throw LiteLlmDataClassPolicy.Refused("The text clearance applies to a different profile or case.");
    }
}

internal sealed record DataClassAssignment(string Declared, string? Classified, ClassifiedTextProof? Proof, DataClassAssignment? Parent);

internal sealed class LiteLlmDataClassPolicy(Dictionary<string, int> names, HashSet<int> localClasses, HashSet<int> euClasses,
    HashSet<int> pseudonymizedClasses,
    bool localOnly, bool requireClassifiedTextForCloud, string localKey, string? euKey, string? catalogKey,
    byte[]? egressKey, decimal? warningFraction,
    Dictionary<string, LiteLlmDataClassPolicy.Deployment> byName)
{
    internal sealed record Deployment(LiteLlmModelPin Pin, string ApiBase, LiteLlmDataZone Zone, HashSet<int> Classes);

    internal static LiteLlmDataClassPolicy? Read(ZiarnoOptions options, List<string> errors)
    {
        if (options.Transport.LiteLlmDataClasses is not { } config) return null;
        if (options.Transport.LiteLlmOnlyEndpoint is null)
            errors.Add("LiteLlmDataClasses requires the LiteLLM-only profile.");
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in config.Classes ?? [])
        {
            if (!ValidName(name) || !ranks.TryAdd(name, ranks.Count))
                errors.Add("LiteLlmDataClasses requires unique class names in order of restriction.");
        }
        if (ranks.Count == 0) errors.Add("LiteLlmDataClasses requires at least one data class.");
        if (config.KeyBudgetWarningFraction is <= 0 or >= 1)
            errors.Add("The key budget warning threshold must be a fraction between zero and one.");
        var restricted = Ranks(config.LocalClasses, ranks, errors);
        var european = Ranks(config.EuropeanUnionClasses, ranks, errors);
        var pseudonymized = Ranks(config.PseudonymizedClasses, ranks, errors);
        european.UnionWith(restricted);
        if (!restricted.Contains(ranks.Count - 1) || !Suffix(restricted, ranks.Count))
            errors.Add("The highest data class requires a local route.");
        if (!Suffix(european, ranks.Count))
            errors.Add("A zone restriction must cover all higher data classes.");
        if (config.LocalApiKey is not { } key || !ValidKey(key))
        {
            errors.Add("LiteLlmDataClasses requires a separate key restricted to local deployments.");
            return null;
        }
        if (options.Providers.Values.Any(p => string.Equals(p.ApiKey, key, StringComparison.Ordinal)))
            errors.Add("The local key must not be the default key of the class transport.");
        var euKey = config.EuropeanUnionApiKey;
        if (config.Deployments?.Any(route => route?.Zone == LiteLlmDataZone.EuropeanUnion) == true
            && (!ValidKey(euKey) || euKey == key || options.Providers.Values.Any(p => p.ApiKey == euKey)))
            errors.Add("EU deployments require a separate key restricted to EU deployments.");
        var catalogKey = config.CatalogApiKey;
        if (catalogKey is not null && (!ValidKey(catalogKey) || catalogKey == key || catalogKey == euKey
            || options.Providers.Values.Any(provider => provider.ApiKey == catalogKey)))
            errors.Add("The LiteLLM catalog requires a key separate from the keys used to call models.");

        var routes = new Dictionary<string, Deployment>(StringComparer.Ordinal);
        foreach (var route in config.Deployments ?? [])
        {
            if (route?.Pin is not { } pin || !LiteLlmPinnedRequest.IsRevisionPart(pin.Alias)
                || !LiteLlmPinnedRequest.IsRevisionPart(pin.DeploymentId) || !LiteLlmPinnedRequest.IsRevisionPart(pin.ModelRevision)
                || !LiteLlmPinnedRequest.IsRevisionPart(pin.ConfigurationRevision) || !LiteLlmPinnedRequest.IsRevisionPart(pin.GatewayVersion)
                || string.IsNullOrWhiteSpace(pin.UpstreamModel) || !Enum.IsDefined(route.Zone) || !ValidApiBase(route.ApiBase))
            {
                errors.Add("A data class deployment requires an alias, identifier, model, revision, gateway version and zone.");
                continue;
            }
            var allowed = Ranks(route.Classes, ranks, errors);
            if (allowed.Count == 0 || route.Zone != LiteLlmDataZone.Local && allowed.Overlaps(restricted)
                || route.Zone == LiteLlmDataZone.Other && allowed.Overlaps(european))
                errors.Add($"Deployment {pin.Alias} has an inconsistent set of data classes.");
            var entry = new Deployment(new LiteLlmModelPin
            {
                Alias = pin.Alias, DeploymentId = pin.DeploymentId, ModelRevision = pin.ModelRevision,
                GatewayVersion = pin.GatewayVersion, ConfigurationRevision = pin.ConfigurationRevision, UpstreamModel = pin.UpstreamModel,
            }, route.ApiBase!.TrimEnd('/'), route.Zone, allowed);
            if (!routes.TryAdd(pin.Alias, entry) || pin.DeploymentId != pin.Alias && !routes.TryAdd(pin.DeploymentId, entry))
                errors.Add("A data class deployment alias or identifier occurs more than once.");
        }
        if (!routes.Values.Any(route => route.Zone == LiteLlmDataZone.Local))
            errors.Add("LiteLlmDataClasses requires at least one local deployment.");
        byte[]? auditKey = null;
        if (config.EgressAuditSigningKey is { } secret)
        {
            var bytes = new byte[32];
            if (!Convert.TryFromBase64String(secret, bytes, out var length) || length != bytes.Length)
                errors.Add("The egress register signing key must be 32 bytes in Base64.");
            else
                auditKey = bytes;
        }
        return new(ranks, restricted, european, pseudonymized, config.LocalOnly, config.RequireClassifiedTextForCloud, key, euKey,
            catalogKey, auditKey, config.KeyBudgetWarningFraction, routes);
    }

    internal IEnumerable<Deployment> Deployments(LiteLlmDataZone zone) =>
        byName.Values.Where(d => d.Zone == zone).Distinct();

    internal int CurrentRank()
    {
        var assignment = AiDataClassScope.Current ?? throw Refused("No explicit data class.");
        var highest = 0;
        for (DataClassAssignment? at = assignment; at is not null; at = at.Parent)
        {
            if (!names.TryGetValue(at.Declared, out var declared)) throw Refused("Unrecognized application data class.");
            highest = Math.Max(highest, declared);
            if (at.Classified is not { } classifier) continue;
            if (!names.TryGetValue(classifier, out var classified)) throw Refused("Unrecognized class from the classifier.");
            highest = Math.Max(highest, classified);
        }
        return highest;
    }

    internal bool TrySelect(string model, int rank, [NotNullWhen(true)] out Deployment? route)
    {
        if (byName.TryGetValue(model, out route) && route.Classes.Contains(rank)
            && (!RequiresLocal(rank) || route.Zone == LiteLlmDataZone.Local)
            && (!euClasses.Contains(rank) || route.Zone != LiteLlmDataZone.Other))
            return true;
        route = null;
        return false;
    }

    internal bool RequiresLocal(int rank) => localOnly || localClasses.Contains(rank);
    internal bool RequiresPseudonymized(int rank) => pseudonymizedClasses.Contains(rank);
    internal IDisposable? AtLeast(int rank)
    {
        if (rank <= CurrentRank()) return null;
        var classification = names.Single(pair => pair.Value == rank).Key;
        return AiDataClassScope.Use(classification);
    }

    internal int HighestRank => names.Count - 1;
    internal string HighestClass => ClassAt(HighestRank);
    internal string ClassAt(int rank) => names.Single(pair => pair.Value == rank).Key;
    internal bool RequireClassifiedTextForCloud => requireClassifiedTextForCloud;
    internal decimal? KeyBudgetWarningFraction => warningFraction;
    internal bool RequiresEgressAudit => egressKey is not null;
    internal string? CatalogKey => catalogKey;
    internal void SignEgress(HttpRequestMessage request, Deployment deployment, int rank, string protocol, int replacements)
    {
        if (egressKey is null) return;
        LiteLlmEgressContext.Sign(request, deployment, names.Single(pair => pair.Value == rank).Key, protocol, replacements, egressKey);
    }
    internal bool TryRank(string value, out int rank) => names.TryGetValue(value, out rank);

    internal static ClassifiedTextProof? BoundText()
    {
        ClassifiedTextProof? proof = null;
        for (var scope = AiDataClassScope.Current; scope is not null; scope = scope.Parent)
        {
            if (scope.Proof is not { } next) continue;
            if (proof is not null && next != proof) throw Refused("Different approved representations in a single call.");
            proof = next;
        }
        return proof;
    }
    internal string? ScopedKey(LiteLlmDataZone zone) =>
        zone switch { LiteLlmDataZone.Local => localKey, LiteLlmDataZone.EuropeanUnion => euKey, _ => null };

    private static bool ValidKey(string? key) => key is { Length: > 0 and <= 512 } && !key.Any(char.IsWhiteSpace);

    private static bool Suffix(HashSet<int> set, int count) => set.Count == 0 || set.Count == count - set.Min();

    private static HashSet<int> Ranks(IEnumerable<string>? classes, Dictionary<string, int> order, List<string> errors)
    {
        var result = new HashSet<int>();
        foreach (var name in classes ?? [])
        {
            if (name is null || !order.TryGetValue(name, out var rank)) errors.Add("The register uses an unrecognized data class.");
            else result.Add(rank);
        }
        return result;
    }

    private static bool ValidName(string? name) => name is { Length: > 0 and <= 80 } && name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_')
        && name.IsNormalized(NormalizationForm.FormC);

    private static bool ValidApiBase(string? value) => value is { Length: > 0 and <= 1024 }
        && Uri.TryCreate(value, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
        && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0;

    internal static LlmException Refused(string reason) =>
        new(LlmErrorKind.InvalidRequest, $"LiteLLM data class rule. {reason}",
            providerCode: LlmException.LiteLlmDataClassRejectedCode)
        { ChatRecovery = ChatRecoveryMode.Stop, IsLiteLlmDataClassRejected = true };
}
