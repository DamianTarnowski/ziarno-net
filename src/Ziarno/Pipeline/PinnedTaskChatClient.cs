using Microsoft.Extensions.AI;

namespace Ziarno.Pipeline;

/// <summary>Selects one approved pipeline for the whole task call, including tool rounds.</summary>
internal sealed class PinnedTaskChatClient(Func<IChatClient> select) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        select().GetResponseAsync(messages, options, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        select().GetStreamingResponseAsync(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : select().GetService(serviceType, serviceKey);

    // The pipelines belong to ZiarnoClient, which disposes them together with the other clients.
    public void Dispose() { }
}
