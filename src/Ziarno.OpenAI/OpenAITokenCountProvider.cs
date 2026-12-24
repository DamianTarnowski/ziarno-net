using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Exact OpenAI input token counting: <c>POST /v1/responses/input_tokens</c> with the body of a regular Responses call
/// (<see cref="ResponsesRequest.Build"/>), that is messages, instructions, tools, files and images, reasoning, without the fields that
/// the endpoint does not accept (streaming, storage, output limit, temperature). It is free of charge (checked in November 2026 with
/// gpt-6-luna and gpt-6.1-sol: the response has no rate limit headers). Azure OpenAI v1 does not have this endpoint (November 2026:
/// 400 "This model is not supported by Responses API" for a gpt-6-luna deployment); there the counter uses the local o200k_base tokenizer.
/// </summary>
internal sealed class OpenAITokenCountProvider(OpenAISettings settings, IHttpClientFactory httpClientFactory, IChatClient? chatClient)
    : ITokenCountProvider
{
    /// <summary>Responses body fields accepted by <c>/responses/input_tokens</c> (OpenAI API documentation).</summary>
    private static readonly HashSet<string> Accepted = new(StringComparer.Ordinal)
    {
        "model", "input", "instructions", "tools", "tool_choice", "parallel_tool_calls", "reasoning", "text", "truncation",
        "previous_response_id", "conversation",
    };

    public async Task<ProviderTokenCount> CountInputTokensAsync(IReadOnlyList<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken)
    {
        var model = options.ModelId!;
        var body = Body(messages, options, settings, chatClient);
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = await settings.CreateRequestAsync("responses/input_tokens", body.ToJsonString(), stream: false, cancellationToken).ConfigureAwait(false);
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
            throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, model);
        }

        return new(Parse(payload, settings.ProviderName, model));
    }

    /// <summary>Body of the counting request: the body of a regular call without the fields that the endpoint does not list.</summary>
    internal static JsonObject Body(IReadOnlyList<ChatMessage> messages, ChatOptions options, OpenAISettings settings, IChatClient? client)
    {
        var body = ResponsesRequest.Build(messages, options, settings, stream: false, client);
        foreach (var key in body.Select(p => p.Key).Where(k => !Accepted.Contains(k)).ToList())
        {
            body.Remove(key);
        }

        return body;
    }

    /// <summary>Response <c>{"object":"response.input_tokens","input_tokens":N}</c>.</summary>
    internal static long Parse(string payload, string provider, string model)
    {
        return ProviderHttp.ParseJson(payload, provider, model, root =>
            root.TryGetProperty("input_tokens", out var tokens) && tokens.TryGetInt64(out var count)
                ? count
                : throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the input_tokens response has no token count.", provider, model));
    }
}
