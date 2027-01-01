using Microsoft.Extensions.AI;
using Ziarno.OpenAI;
using Ziarno.Providers;

internal sealed class GatewayClientFactory
{
    private readonly OpenAICompatibleProvider _protocol = new();
    private int _created;

    // The sample counts provider clients in this container only.
    public int Created => Volatile.Read(ref _created);

    public IChatClient Create(ProviderContext context)
    {
        var client = _protocol.CreateChatClient(context);
        Interlocked.Increment(ref _created);
        return client;
    }
}
