using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>OpenAI/Azure OpenAI errors (HTTP, <c>response.failed</c>, the <c>error</c> stream event) → <see cref="LlmException"/>.</summary>
internal static class OpenAIErrors
{
    public static LlmException FromHttp(int status, HttpResponseHeaders headers, string body, string provider, string model) =>
        FromHttp(status, ProviderHttp.RetryAfter(headers), body, provider, model);

    /// <summary>Error with an HTTP status but no headers, e.g. a Batch API result line (<c>response.status_code</c> + <c>body</c>).</summary>
    public static LlmException FromHttp(int status, TimeSpan? retryAfter, string body, string provider, string model)
    {
        var (code, type, message, filter) = ParseBody(body);
        var kind = ProviderHttp.KindForStatus(status);
        kind = Refine(kind, status, code, type, message);
        var detail = string.IsNullOrWhiteSpace(message) ? ProviderHttp.Shorten(body) : message;
        var hint = status == 404 ? $" Check that the model or deployment '{model}' exists and that Endpoint is complete (for the type OpenAI it ends with /v1)." : "";
        return new LlmException(
            kind,
            $"{provider} ({model}) {status} {code}: {FilterPrefix(filter)}{detail}{hint}",
            provider,
            model,
            status,
            code,
            retryAfter)
        {
            ContentFilter = filter,
            ProviderMessage = message,
            ProviderStatus = type,
            IsProviderBillingFailure = kind == LlmErrorKind.QuotaExhausted,   // only billing codes and HTTP 402 end up here; a request limit is RateLimited
        };
    }

    /// <summary>Filter prefix, e.g. "self_harm (medium)", placed before the error description so that the log shows at once what was blocked.</summary>
    private static string FilterPrefix(ContentFilterDetails? filter) =>
        filter?.Describe() is { Length: > 0 } filtered ? $"[filter: {filtered}] " : "";

    /// <summary>The <c>error</c> object from <c>response.failed</c> or from <c>{"type":"error"}</c> in a stream.</summary>
    public static LlmException FromErrorObject(JsonElement error, string provider, string model)
    {
        var code = String(error, "code");
        var message = String(error, "message") ?? "no description";
        // A code that is not known is not guessed. Without a code the type decides, and the flat stream event has only the type "error": a server error.
        var kind = code is null ? KnownKind(String(error, "type")) ?? LlmErrorKind.ServerError : KnownKind(code) ?? LlmErrorKind.Unknown;
        if (String(error, "type") is "content_filter" || IsFlaggedPrompt(code, message))
        {
            kind = LlmErrorKind.ContentFiltered;
        }

        // Azure reports the filter categories in the same error object as with HTTP 400.
        var filter = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("content_filters", out var filters)
            ? ContentFilterDetails.FromAzure(filters)
            : null;
        return new LlmException(kind, $"{provider} ({model}): {code ?? "error"}: {FilterPrefix(filter)}{message}", provider, model, providerCode: code)
        {
            ContentFilter = filter,
            ProviderMessage = String(error, "message"),
            ProviderStatus = String(error, "type"),
            IsProviderBillingFailure = kind == LlmErrorKind.QuotaExhausted,
        };
    }

    /// <summary>
    /// The kind of an error that came without an HTTP status, from its <c>code</c> or <c>type</c>; a gateway may give the status as the code.
    /// Null for a name that is not known, so that it is not guessed.
    /// </summary>
    internal static LlmErrorKind? KnownKind(string? code) => code switch
    {
        "rate_limit_exceeded" or "rate_limit_error" or "too_many_requests" or "slow_down" => LlmErrorKind.RateLimited,
        _ when IsQuotaCode(code) => LlmErrorKind.QuotaExhausted,
        "server_error" or "internal_error" or "internal_server_error" or "server_is_overloaded" => LlmErrorKind.ServerError,
        "service_unavailable" => LlmErrorKind.Unavailable,
        "timeout" => LlmErrorKind.Timeout,
        "content_filter" or "ResponsibleAIPolicyViolation" => LlmErrorKind.ContentFiltered,
        "context_length_exceeded" => LlmErrorKind.ContextTooLong,
        "invalid_prompt" or "invalid_request_error" or "invalid_value" or "unsupported_value" or "model_not_found" => LlmErrorKind.InvalidRequest,
        _ when int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var status) && status is >= 400 and < 600 =>
            ProviderHttp.KindForStatus(status),
        _ => null,
    };

    private static LlmErrorKind Refine(LlmErrorKind kind, int status, string? code, string? type, string? message)
    {
        // moderation_blocked: refusal by the OpenAI image filter (images/generations, images/edits).
        if (code is "content_filter" or "ResponsibleAIPolicyViolation" or "moderation_blocked" || type is "content_filter"
            || IsFlaggedPrompt(code, message))
        {
            return LlmErrorKind.ContentFiltered;
        }

        if (code is "context_length_exceeded"
            || (status == 400 && message?.Contains("context length", StringComparison.OrdinalIgnoreCase) == true))
        {
            return LlmErrorKind.ContextTooLong;
        }

        if (IsQuotaCode(code) || (status == 429 && type is "insufficient_quota"))
        {
            return LlmErrorKind.QuotaExhausted;
        }

        return kind;
    }

    /// <summary>
    /// Refusal by OpenAI's safeguards: "Invalid prompt: your prompt was flagged as potentially violating our usage policy". The code alone
    /// is not enough, because intermediaries (such as OpenRouter) also use it for an ordinary request error.
    /// </summary>
    internal static bool IsFlaggedPrompt(string? code, string? message) =>
        code is "invalid_prompt" && message?.Contains("usage policy", StringComparison.OrdinalIgnoreCase) == true;

    // Billing codes are decisive; neither the error description nor a short Retry-After means that funds have been renewed.
    internal static bool IsQuotaCode(string? code) => code is "insufficient_quota"
        or "credit_balance_exhausted" or "project_spend_limit_exceeded"
        or "organization_spend_limit_exceeded" or "organization_usage_limit_exceeded" or "billing_hard_limit_reached";

    private static (string? Code, string? Type, string? Message, ContentFilterDetails? Filter) ParseBody(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object
                ? e
                : root;
            var filter = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("content_filters", out var filters)
                ? ContentFilterDetails.FromAzure(filters)
                : null;
            return (String(error, "code"), String(error, "type"), String(error, "message"), filter);
        }
        catch (JsonException)
        {
            return (null, null, null, null);
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;
}
