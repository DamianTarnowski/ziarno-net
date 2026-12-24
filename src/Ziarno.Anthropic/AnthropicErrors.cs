using System.Net.Http.Headers;
using System.Text.Json;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

/// <summary>Messages API errors (<c>{"type":"error","error":{"type":…,"message":…}}</c>) → <see cref="LlmException"/>.</summary>
internal static class AnthropicErrors
{
    /// <summary>HTTP error; <paramref name="change"/> is what Ziarno sees as changed since the turn with a thinking block (fingerprint in the history), used in the hint for a 400.</summary>
    public static LlmException FromHttp(int status, HttpResponseHeaders headers, string body, string provider, string model, string? change = null)
    {
        var (type, message, errorCode) = Parse(body);
        var kind = Kind(status, type, message, errorCode);
        var text = $"{provider} ({model}) {status} {type}: {(string.IsNullOrWhiteSpace(message) ? ProviderHttp.Shorten(body) : message)}";
        var code = type;
        if (status == 400 && IsThinkingBindingMismatch(message))
        {
            // The API text alone only mentions a "different conversation", so add what that means in the application and what to do.
            code = LlmException.ThinkingPrefixMismatchCode;
            text += " — " + ThinkingBindingHint
                + (change is null ? "" : $" Ziarno sees a change since the turn with that block: {change}.")
                + (AnthropicThinkingBinding.Diagnosis(headers) is { } diagnosis ? $" API diagnosis: {diagnosis}." : "");
        }
        else if (status == 400 && AnthropicStrictGrammar.IsGrammarMessage(message))
        {
            // Strict schema grammar above the API limit: the client's Recover mode recognizes this code; when the client does not retry, it adds
            // the hint with the tool names (it knows the strict set of the request).
            code = LlmException.StrictGrammarTooLargeCode;
        }

        return new LlmException(
            kind,
            text,
            provider,
            model,
            status,
            code,
            ProviderHttp.RetryAfter(headers))
        {
            ProviderMessage = message,
            ProviderStatus = type,
            IsProviderBillingFailure = kind == LlmErrorKind.QuotaExhausted,   // no credit, a spend limit or HTTP 402; a request rate limit is RateLimited
        };
    }

    /// <summary>The <c>error</c> event in the SSE stream.</summary>
    public static LlmException FromStreamError(string? type, string? message, string provider, string model) =>
        FromType(type, message, "in the stream", provider, model);

    /// <summary>The <c>error</c> object in the body of a response with a success status.</summary>
    public static LlmException FromResponseError(JsonElement error, string provider, string model) =>
        FromType(Str(error, "type"), Str(error, "message"), "in the response", provider, model);

    /// <summary>Error of a single batch request (<c>result.type = errored</c>), with the same mapping of kinds as in the stream.</summary>
    public static LlmException FromBatchError(string? type, string? message, string provider, string model) =>
        FromType(type, message, "in a batch request", provider, model);

    private static LlmException FromType(string? type, string? message, string where, string provider, string model)
    {
        var kind = Kind(type switch { "overloaded_error" => 529, "rate_limit_error" => 429, "api_error" => 500, _ => 400 }, type, message);
        return new(kind, $"{provider} ({model}): {type ?? "error"} {where}: {message ?? "no description"}", provider, model, providerCode: type)
        {
            ProviderMessage = message,
            ProviderStatus = type,
            IsProviderBillingFailure = kind == LlmErrorKind.QuotaExhausted,
        };
    }

    /// <summary>
    /// Ziarno's hint for a 400 "bound to a different conversation". It avoids the words by which other rejections are recognized (the
    /// server-side fallback parameter, fast mode, schema complexity); otherwise the client would retry the request without those parameters.
    /// </summary>
    internal const string ThinkingBindingHint =
        "a Claude reasoning block from an earlier turn does not match the beginning of this request: since that turn the system prompt, " +
        "the tool set or an earlier message has changed (e.g. a date or counter in the instructions, content added to a turn but not saved in the thread, " +
        "a trimmed history). The same request will always get this error. The system prompt and tools of a conversation must stay constant, and variable " +
        "content belongs in the turn (TurnContext); as a safety net, set the provider's Settings:ThinkingPrefixMismatch to Recover or DropBlock.";

    /// <summary>
    /// Whether the message is a 400 from the check that binds thinking blocks to a conversation. The Anthropic documentation says to recognize
    /// it only by the sentence "The block is bound to a different conversation" (the rest of the message may change and the error has no code).
    /// </summary>
    public static bool IsThinkingBindingMismatch(string? message) =>
        message?.Contains("bound to a different conversation", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether a 400 concerns the <c>fallbacks</c> parameter (the client then retries without it).</summary>
    public static bool IsFallbackRejected(LlmException error) =>
        error.StatusCode == 400 && !IsThinkingBinding(error)
        && (error.ProviderMessage ?? error.Message).Contains("fallback", StringComparison.OrdinalIgnoreCase);   // Message also carries the provider and model names

    /// <summary>
    /// A 400 from the thinking block binding check or from the strict grammar is never a rejection of another parameter (the text of the first
    /// carries a diagnosis and names, the text of the second carries tool names).
    /// </summary>
    private static bool IsThinkingBinding(LlmException error) =>
        error.ProviderCode is LlmException.ThinkingPrefixMismatchCode or LlmException.StrictGrammarTooLargeCode;

    /// <summary>Whether a 400 concerns the <c>speed</c> parameter / fast mode (an account without Fast Mode; the client retries in standard mode).</summary>
    public static bool IsSpeedRejected(LlmException error)
    {
        if (error.StatusCode != 400 || error.Kind != LlmErrorKind.InvalidRequest || IsThinkingBinding(error))
        {
            return false;
        }

        var text = error.ProviderMessage ?? error.Message;
        return text.Contains("speed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("fast mode", StringComparison.OrdinalIgnoreCase)
            || text.Contains("fast-mode", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a 400 is a rejection of the strict schema grammar; the code is assigned in <see cref="FromHttp"/>.</summary>
    public static bool IsSchemaTooComplex(LlmException error) => AnthropicStrictGrammar.IsRejected(error);

    private static LlmErrorKind Kind(int status, string? type, string? message, string? errorCode = null)
    {
        // Spend limits (Anthropic documentation, "Errors" and "Rate limits"): the limit an organization or workspace sets for itself is a 400
        // invalid_request_error, recognized by the beginning of the message; the cap of the usage tier is a 429 rate_limit_error with
        // error.details.error_code. Both last until the limit renews, so retrying does not help.
        if (type == "billing_error" || errorCode == "enforced_spend_limit_reached"
            || message?.Contains("credit balance", StringComparison.OrdinalIgnoreCase) == true
            || (message?.Contains("You have reached your specified", StringComparison.OrdinalIgnoreCase) == true
                && message.Contains("API usage limits", StringComparison.OrdinalIgnoreCase)))
        {
            return LlmErrorKind.QuotaExhausted;
        }

        if (status == 400 && (message?.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase) == true
                              || message?.Contains("context window", StringComparison.OrdinalIgnoreCase) == true))
        {
            return LlmErrorKind.ContextTooLong;
        }

        return type switch
        {
            "authentication_error" or "permission_error" => LlmErrorKind.Unauthorized,
            "rate_limit_error" => LlmErrorKind.RateLimited,
            "overloaded_error" => LlmErrorKind.Unavailable,
            "api_error" or "timeout_error" => LlmErrorKind.ServerError,
            "request_too_large" => LlmErrorKind.ContextTooLong,
            "not_found_error" or "invalid_request_error" => LlmErrorKind.InvalidRequest,
            _ => ProviderHttp.KindForStatus(status),
        };
    }

    private static (string? Type, string? Message, string? ErrorCode) Parse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : root;
            var errorCode = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("details", out var details) ? Str(details, "error_code") : null;
            return (Str(error, "type"), Str(error, "message"), errorCode);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
