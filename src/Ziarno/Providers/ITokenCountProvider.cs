using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>Input tokens of a request from a provider's counting endpoint.</summary>
/// <param name="Tokens">All input tokens of the request, together with <paramref name="EstimatedTokens"/>.</param>
/// <param name="EstimatedTokens">The part of <paramref name="Tokens"/> that the endpoint does not count and the provider class estimated; 0 = an exact count.</param>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public readonly record struct ProviderTokenCount(long Tokens, long EstimatedTokens = 0);

/// <summary>
/// Exact counting of input tokens through the provider's free endpoint: OpenAI <c>POST /v1/responses/input_tokens</c>,
/// Anthropic <c>POST /v1/messages/count_tokens</c>, Vertex <c>:countTokens</c>. The request body is built by the same builder as a regular
/// chat call (messages, instructions, tools, files), without the fields the endpoint does not accept. Tokens the endpoint skips are added
/// from an estimate and reported in <see cref="ProviderTokenCount.EstimatedTokens"/>. Ziarno calls it once per application
/// request, without retries (the endpoints have separate, low request limits); report an error as <see cref="LlmException"/>, and the counter
/// then falls back to the estimate. No usage records: counting costs nothing.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public interface ITokenCountProvider
{
    /// <summary>
    /// Input tokens of a request. <paramref name="options"/> are merged with the task and the model (as in chat:
    /// <see cref="ChatOptions.ModelId"/>, task instructions, tools).
    /// </summary>
    Task<ProviderTokenCount> CountInputTokensAsync(IReadOnlyList<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken);
}
