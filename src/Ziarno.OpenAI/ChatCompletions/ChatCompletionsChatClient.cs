using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// <see cref="IChatClient"/> on <c>POST {Endpoint}/chat/completions</c> — OpenRouter and OpenAI-compatible servers. The model is selected by
/// <see cref="ChatOptions.ModelId"/> (with OpenRouter e.g. <c>anthropic/claude-haiku-5.5</c>).
/// </summary>
internal sealed class ChatCompletionsChatClient(ChatCompletionsSettings settings, IHttpClientFactory httpClientFactory) : IChatClient
{
    private readonly ChatClientMetadata _metadata = new(settings.TelemetryName, settings.BaseUri);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        messages = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var body = ChatCompletionsRequest.Build(messages, options, settings, stream: false, this, out var thinkingScope);
        var model = options!.ModelId!;
        using var response = await SendAsync(body.ToJsonString(), model, stream: false, cancellationToken).ConfigureAwait(false);
        return await ReadAcceptedJsonAsync(response, model, thinkingScope, CallIds(messages), cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        messages = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var body = ChatCompletionsRequest.Build(messages, options, settings, stream: true, this, out var thinkingScope);
        var model = options!.ModelId!;
        using var response = await SendAsync(body.ToJsonString(), model, stream: true, cancellationToken).ConfigureAwait(false);
        if (string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            // The gateway or server answered a streaming request with plain JSON (e.g. an error in a 200 response); without this the stream
            // would be empty and end with a misleading "no finish_reason".
            var whole = await ReadAcceptedJsonAsync(response, model, thinkingScope, CallIds(messages), cancellationToken).ConfigureAwait(false);
            foreach (var update in whole.ToChatResponseUpdates())
            {
                yield return update;
            }

            yield break;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var context = settings.InBandErrorContext(response);
        var state = new ChatCompletionsStreamState(settings.ProviderName, model, context, thinkingScope, settings.ForwardCacheBreakpoints, CallIds(messages));
        await using var events = StreamReaders.ReadServerSentEventsAsync(
            stream, settings.StreamIdleTimeout, settings.ProviderName, model, cancellationToken).GetAsyncEnumerator(cancellationToken);
        var ended = false;
        try
        {
            while (true)
            {
                IReadOnlyList<ChatResponseUpdate> updates;
                try
                {
                    if (!await events.MoveNextAsync().ConfigureAwait(false)) break;
                    updates = ProviderHttp.ParseStreamEvent(events.Current, settings.ProviderName, model, state.Apply);
                }
                catch (Exception e)
                {
                    BilledUsage.Interrupted(e, state.Received);
                    if (context.LiteLlm && e is LlmException { ChatRecovery: not ChatRecoveryMode.Stop } error)
                        throw error.WithoutRecovery();   // the gateway had accepted the request
                    throw;
                }

                foreach (var update in updates)
                {
                    yield return update;
                }

                if (state.IsDone)
                {
                    break;
                }
            }

            IEnumerable<ChatResponseUpdate> last;
            try
            {
                last = state.Complete();
            }
            catch (LlmException e)
            {
                BilledUsage.Interrupted(e, state.Received);
                if (context.LiteLlm && e.ChatRecovery != ChatRecoveryMode.Stop) throw e.WithoutRecovery();   // the gateway had accepted the request
                throw;
            }

            foreach (var update in last)
            {
                ended |= update.Contents.Any(content => content is UsageContent);
                yield return update;
            }
        }
        finally
        {
            if (!ended) ProviderUsageProgress.StoppedAfter(state.Received);
        }
    }

    private static HashSet<string> CallIds(IEnumerable<ChatMessage> messages) =>
        messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);

    private async Task<ChatResponse> ReadAcceptedJsonAsync(
        HttpResponseMessage response, string model, string? thinkingScope, HashSet<string> usedCallIds, CancellationToken ct)
    {
        var context = settings.InBandErrorContext(response);
        try
        {
            var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, ct).ConfigureAwait(false);
            return ProviderHttp.ParseJson(payload, settings.ProviderName, model, root =>
                ChatCompletionsParser.Parse(root, settings.ProviderName, model, context, thinkingScope, settings.ForwardCacheBreakpoints, usedCallIds));
        }
        catch (LlmException e) when (context.LiteLlm && e.ChatRecovery != ChatRecoveryMode.Stop)
        {
            throw e.WithoutRecovery();   // the gateway had accepted the request
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(ChatClientMetadata) ? _metadata
        : serviceType == typeof(ModelTransportSupport) ? ModelTransportSupport.Complete
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }

    private async Task<HttpResponseMessage> SendAsync(string body, string model, bool stream, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = settings.CreateRequest(body, stream);

        // Without streaming, the headers arrive only after the whole response has been generated.
        var headersTimeout = stream ? settings.HeadersTimeout : settings.RequestTimeout;
        var response = await ProviderHttp.SendAsync(http, request, headersTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            string error;
            try
            {
                error = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (LlmException)
            {
                error = "";
            }

            throw ChatCompletionsErrors.FromHttp((int)response.StatusCode, response.Headers, error, settings.ProviderName, model, settings.UsesLiteLlmErrors(response));
        }
    }
}
