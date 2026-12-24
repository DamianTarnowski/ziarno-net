using Microsoft.Extensions.AI;

namespace Ziarno.Tokens;

/// <summary>Where a token count comes from.</summary>
public enum TokenCountMethod
{
    /// <summary>Characters-per-token ratio measured for the model family, separately for letters, Polish characters, digits and the rest.</summary>
    Ratio,

    /// <summary>The measured ratio multiplied by a (clamped) calibration from the real usage of this model.</summary>
    Calibrated,

    /// <summary>Local tokenizer of the model (e.g. o200k_base for GPT) plus the measured message overhead.</summary>
    Tokenizer,

    /// <summary>Exact count from the provider endpoint (OpenAI <c>input_tokens</c>, Anthropic <c>count_tokens</c>, Vertex <c>countTokens</c>).</summary>
    Provider,

    /// <summary>
    /// Count from the provider endpoint plus an estimate of what the endpoint skips (Vertex <c>countTokens</c>: the declaration template of the
    /// tools and some of their schemas).
    /// </summary>
    ProviderWithEstimate,
}

/// <summary>Result of the token counter.</summary>
/// <param name="Tokens">Input tokens (request) or tokens of the text.</param>
/// <param name="Method">Where the count comes from.</param>
/// <param name="ModelAlias">Model from <c>Ziarno:Models</c> the count was made for.</param>
public readonly record struct TokenCount(long Tokens, TokenCountMethod Method, string ModelAlias)
{
    /// <summary>Whether the whole count comes from the provider (<see cref="TokenCountMethod.Provider"/>), without an estimated part.</summary>
    public bool Exact => Method == TokenCountMethod.Provider;

    /// <summary>
    /// When an estimate replaces the provider count: the reason (provider without the endpoint, missing credentials, an error or the rate limit
    /// of the endpoint). Null for a provider count, also with an estimated part, or an ordinary estimate.
    /// </summary>
    public string? FallbackReason { get; init; }
}

/// <summary>
/// Local tokenizer, e.g. <c>o200k_base</c>. The core does not
/// include one (a tokenizer with its data adds several MB to an AOT application); without it the counter uses measured characters-per-token ratios.
/// The implementation must be thread-safe.
/// </summary>
public interface IZiarnoTokenizer
{
    /// <summary>Name used in <c>Models:{m}:Tokenizer</c> (e.g. <c>o200k_base</c>).</summary>
    string Name { get; }

    /// <summary>Tokens of the text alone, without message overhead.</summary>
    int CountTokens(string text);
}

/// <summary>
/// Token counter of a model: <c>ai.Tokens(task)</c> is the primary model of the task with its instructions, <c>ai.ModelTokens(alias)</c>
/// is a model from configuration. The estimate is local, fast and deterministic (a tokenizer or a ratio measured for the model family).
/// <see cref="CountAsync"/> counts exactly through the provider's free endpoint; when there is none or it fails, it returns the estimate
/// with <see cref="TokenCount.Exact"/> = false.
/// </summary>
public interface IZiarnoTokenCounter
{
    /// <summary>Model from <c>Ziarno:Models</c>.</summary>
    string ModelAlias { get; }

    /// <summary>Estimation method of this model: <see cref="TokenCountMethod.Tokenizer"/> or <see cref="TokenCountMethod.Ratio"/>.</summary>
    TokenCountMethod EstimateMethod { get; }

    /// <summary>Whether the model's provider has a counting endpoint (otherwise <see cref="CountAsync"/> returns an estimate).</summary>
    bool CanCountExactly { get; }

    /// <summary>Tokens of the text alone (without message overhead), deterministic.</summary>
    TokenCount Estimate(string? text);

    /// <summary>
    /// Input tokens of a request: messages with overhead, instructions (of the task and <see cref="ChatOptions.Instructions"/>), tool
    /// schemas, files and images (measured constants). Deterministic, without calibration.
    /// </summary>
    TokenCount Estimate(IEnumerable<ChatMessage> messages, ChatOptions? options = null);

    /// <summary>
    /// Exact input tokens from the provider endpoint, without retries (the rate limits of these endpoints are low) and with a timeout. When
    /// the endpoint skips a part of the request, that part is estimated (<see cref="TokenCountMethod.ProviderWithEstimate"/>). When
    /// the endpoint or credentials are missing, or on an error, returns an estimate with the reason in <see cref="TokenCount.FallbackReason"/>. Creates no usage record.
    /// </summary>
    Task<TokenCount> CountAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default);
}
