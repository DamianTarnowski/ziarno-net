using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

/// <summary>
/// Exact counting of Claude input tokens: <c>POST /v1/messages/count_tokens</c> with the body of an ordinary Messages call
/// (<see cref="AnthropicRequest.Build"/> without streaming and without the server-side fallback): system, messages, tools, thinking,
/// images and PDF, structured output schema, minus the fields the endpoint does not accept (output limit, stream, stop sequences,
/// metadata, server-side fallback). Free of charge, with a separate limit of requests per minute. Anthropic describes the result as an
/// estimate; it may differ slightly from the usage in the response.
/// </summary>
internal sealed class AnthropicTokenCountProvider(AnthropicSettings settings, IHttpClientFactory httpClientFactory, IChatClient? chatClient)
    : ITokenCountProvider
{
    /// <summary>
    /// Messages body fields accepted by <c>count_tokens</c> (Anthropic API documentation). <c>output_config</c> stays: a structured output
    /// schema counts toward the input (November 2026: a short message is 19 tokens, with a two-field schema 232).
    /// </summary>
    private static readonly HashSet<string> Accepted = new(StringComparer.Ordinal)
    {
        "model", "messages", "system", "tools", "tool_choice", "thinking", "mcp_servers", "output_config", "cache_control",
    };

    public async Task<ProviderTokenCount> CountInputTokensAsync(IReadOnlyList<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken)
    {
        var model = options.ModelId!;
        var body = Body(messages, options, settings, chatClient);
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = settings.CreateRequest(
            HttpMethod.Post, new Uri(settings.BaseUri, "v1/messages/count_tokens"),
            new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        using var response = await ProviderHttp.SendAsync(http, request, settings.HeadersTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        string payload;
        try
        {
            payload = await ProviderHttp.ReadStringAsync(response, settings.HeadersTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException) when (!response.IsSuccessStatusCode)
        {
            payload = "";
        }

        if (!response.IsSuccessStatusCode)
        {
            throw AnthropicErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, model);
        }

        return new(Parse(payload, settings.ProviderName, model));
    }

    /// <summary>Body of the counting request: the body of an ordinary call without fields that are not on the endpoint's list.</summary>
    internal static JsonObject Body(IReadOnlyList<ChatMessage> messages, ChatOptions options, AnthropicSettings settings, IChatClient? client)
    {
        var body = AnthropicRequest.Build(messages, options, settings, stream: false, useFallback: false, client);
        foreach (var key in body.Select(p => p.Key).Where(k => !Accepted.Contains(k)).ToList())
        {
            body.Remove(key);
        }

        return body;
    }

    /// <summary>The <c>{"input_tokens":N}</c> response.</summary>
    internal static long Parse(string payload, string provider, string model)
    {
        return ProviderHttp.ParseJson(payload, provider, model, root =>
            root.TryGetProperty("input_tokens", out var tokens) && tokens.TryGetInt64(out var count)
                ? count
                : throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the count_tokens response has no token count.", provider, model));
    }
}
