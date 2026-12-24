using Microsoft.Extensions.AI;
using Ziarno.Activities;

namespace Ziarno.Pipeline;

#pragma warning disable ZIARNO026 // Internal integration with the experimental activity registry.

/// <summary>Keeps the accepted activity alive while embedding and while its usage is reported.</summary>
internal sealed class ActivityEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> innerGenerator)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(innerGenerator)
{
    /// <summary>The generator is shared by all its users, so only the library's client disposes the layers below.</summary>
    protected override void Dispose(bool disposing)
    {
    }

    public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        AiActivity.Current is { } activity
            ? GenerateTrackedAsync(activity, values, options, cancellationToken)
            : base.GenerateAsync(values, options, cancellationToken);

    private async Task<GeneratedEmbeddings<Embedding<float>>> GenerateTrackedAsync(
        AiActivity activity, IEnumerable<string> values, EmbeddingGenerationOptions? options, CancellationToken cancellationToken)
    {
        var work = activity.RetainWork();
        try
        {
            using var scope = work.Use();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, activity.CancellationToken);
            linked.Token.ThrowIfCancellationRequested();
            return await base.GenerateAsync(values, options, linked.Token).ConfigureAwait(false);
        }
        finally { await work.DisposeForPipelineAsync().ConfigureAwait(false); }
    }
}
