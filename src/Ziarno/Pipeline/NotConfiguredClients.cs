using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Ziarno.Pipeline;

/// <summary>
/// Client of a model whose provider had no credentials at startup (<see cref="ZiarnoOptions.FailOnMissingCredentials"/> = false): every
/// call ends immediately with a <see cref="LlmException"/> of kind <see cref="LlmErrorKind.Unauthorized"/>, without contacting the
/// provider. This kind is not retried, and failover moves on to the next model; in practice failover does not call this model at all while
/// another one exists, so this client answers only when there is no other.
/// </summary>
internal sealed class NotConfiguredChatClient(string provider, string model, string reason) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromException<ChatResponse>(NotConfiguredError.Create(provider, model, reason));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw NotConfiguredError.Create(provider, model, reason);
#pragma warning disable CS0162 // the iterator needs a yield, although it is never reached
        yield break;
#pragma warning restore CS0162
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>Embedding generator of a provider without credentials; works like <see cref="NotConfiguredChatClient"/>.</summary>
internal sealed class NotConfiguredEmbeddingGenerator(string provider, string model, string reason, string? alias = null) : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromException<GeneratedEmbeddings<Embedding<float>>>(NotConfiguredError.Create(provider, model, reason).FillModel(alias, null, null));

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

internal static class NotConfiguredError
{
    /// <summary>Text of the error and of the model status: "missing credentials for provider 'openai': no ApiKey…" (without secrets).</summary>
    public static string Message(string provider, string reason) => $"missing credentials for provider '{provider}': {reason}";

    public static LlmException Create(string provider, string model, string reason) =>
        new(LlmErrorKind.Unauthorized, Message(provider, reason), provider, model, providerCode: "missing_credentials");
}
