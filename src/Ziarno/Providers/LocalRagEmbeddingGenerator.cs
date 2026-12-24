using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>Embeddings from a fixed, local vector space through LiteLLM.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class LocalRagEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _inner;
    private readonly LiteLlmDataClassPolicy _policy;
    private readonly string _alias;

    public LocalRagEmbeddingGenerator(IZiarno ai, string name = ZiarnoKeys.DefaultEmbeddings)
    {
        ArgumentNullException.ThrowIfNull(ai);
        if (ai is not ZiarnoClient { DataClassPolicy: { } policy } client)
            throw new InvalidOperationException("The index requires a LiteLLM data class profile.");
        var route = client.EmbeddingConfiguration(name);
        if (route.Dimensions is not > 0 || !client.HasClassifiedTransport(route.Provider)
            || !policy.TrySelect(route.ModelId, policy.HighestRank, out var deployment)
            || deployment.Zone != LiteLlmDataZone.Local)
            throw new InvalidOperationException("The index requires a pinned local route and an embedding dimension.");
        _policy = policy;
        _alias = route.ModelId;
        _inner = ai.Embeddings(name);
        Dimensions = route.Dimensions.Value;
        var pin = deployment.Pin;
        var identity = string.Join("\n", pin.DeploymentId, pin.UpstreamModel, pin.ModelRevision, Dimensions.ToString(CultureInfo.InvariantCulture));
        ModelIdentity = "litellm-sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    /// <summary>Model identity to be stored together with the vectors.</summary>
    public string ModelIdentity { get; }
    public int Dimensions { get; }

    /// <summary>The class inherited by chunks, taking the application's current scope into account.</summary>
    public string ClassForDocument(string? declared)
    {
        if (declared is null || !_policy.TryRank(declared, out _)) return _policy.HighestClass;
        using var scope = AiDataClassScope.Use(declared);
        return _policy.ClassAt(_policy.CurrentRank());
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.ModelId is { } model && model != _alias || options?.Dimensions is int dimensions && dimensions != Dimensions
            || options?.AdditionalProperties?.Any(property => property.Key != ZiarnoKeys.EmbeddingTask
                || property.Value as string is not (ZiarnoKeys.EmbeddingQuery or ZiarnoKeys.EmbeddingDocument)) == true)
            throw LiteLlmDataClassPolicy.Refused("The index has a single approved vector space.");
        using var local = AiDataClassScope.Use(_policy.HighestClass);
        var vectors = await _inner.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
        if (vectors.Any(embedding => embedding.Vector.Length != Dimensions || !Finite(embedding.Vector.Span)))
            throw LiteLlmDataClassPolicy.Refused("The recipient returned a different embedding dimension.");
        return vectors;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is not null) return null;
        if (serviceType.IsInstanceOfType(this)) return this;
        return serviceType == typeof(EmbeddingGeneratorMetadata) ? _inner.GetService(serviceType, serviceKey) : null;
    }

    // The task client is shared and belongs to Ziarno's dependency container.
    public void Dispose() { }

    private static bool Finite(ReadOnlySpan<float> vector)
    {
        foreach (var coordinate in vector)
            if (!float.IsFinite(coordinate)) return false;
        return true;
    }
}
