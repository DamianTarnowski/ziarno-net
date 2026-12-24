using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

internal readonly record struct ChatErrorContext(bool LiteLlm, bool ProxyRateLimit, TimeSpan? RetryAfter)
{
    internal static ChatErrorContext ForResponse(HttpResponseHeaders headers, bool liteLlm) => new(liteLlm,
        liteLlm && (Present(headers, "rate_limit_type") || Present(headers, "rate_limited_by")), ProviderHttp.RetryAfter(headers));

    private static bool Present(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) && values.Any(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>
/// <c>chat/completions</c> errors → <see cref="LlmException"/>. The <c>error</c> object has two shapes: OpenAI and compatible servers
/// (<c>code</c> as text, <c>type</c>, <c>message</c>) and OpenRouter (<c>code</c> as a number equal to the HTTP status, <c>metadata</c> with
/// <c>provider_name</c> and <c>raw</c> — the error of the provider behind OpenRouter — or with <c>reasons</c> and <c>flagged_input</c> for
/// moderation). OpenRouter also reports errors in a 200 response (without <c>choices</c>) and in the middle of a stream (<c>error</c> next to
/// <c>finish_reason: "error"</c>); both go to <see cref="FromErrorObject"/>.
/// </summary>
internal static class ChatCompletionsErrors
{
    public static LlmException FromHttp(int status, HttpResponseHeaders headers, string body, string provider, string model, bool liteLlm = false)
    {
        JsonElement error = default;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (liteLlm && root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object)
                    root = detail;
                error = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested.Clone() : root.Clone();
            }
        }
        catch (JsonException)
        {
        }

        return Create(status, error, body, provider, model, ChatErrorContext.ForResponse(headers, liteLlm));
    }

    /// <summary>The <c>error</c> object from a 200 response or a stream event; the status comes from a numeric <c>code</c> (OpenRouter).</summary>
    public static LlmException FromErrorObject(JsonElement error, string provider, string model, ChatErrorContext context = default)
    {
        int? status = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number) && number is >= 400 and < 600
            ? number
            : null;
        if (context.LiteLlm && status is null && int.TryParse(String(error, "code"), NumberStyles.None, CultureInfo.InvariantCulture, out var http)
            && http is >= 400 and < 600)
            status = http;
        return Create(status, error, null, provider, model, context);
    }

    private static LlmException Create(int? status, JsonElement error, string? body, string provider, string model, ChatErrorContext context)
    {
        var code = String(error, "code");
        var type = String(error, "type");
        // OpenAI and OpenRouter: message; FastAPI servers (vLLM): detail; some servers: error as text.
        var message = error.ValueKind == JsonValueKind.String ? error.GetString() : String(error, "message") ?? String(error, "detail") ?? String(error, "error");
        var metadata = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object ? m : default;
        var upstream = String(metadata, "provider_name");
        var raw = metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("raw", out var r)
            ? r.ValueKind == JsonValueKind.String ? r.GetString() : r.GetRawText()
            : null;
        var reasons = Reasons(metadata);

        var kind = status is { } s ? ProviderHttp.KindForStatus(s) : TextKind(code ?? type);
        kind = Refine(kind, status, code, type, message, raw, reasons);
        var recovery = ChatRecoveryMode.Default;
        string? guardrailName = null;
        string? guardrailMode = null;
        var providerBillingFailure = false;
        if (context.LiteLlm)
        {
            string? upstreamCode = null;
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("provider_specific_fields", out var fields))
            {
                guardrailName = String(fields, "guardrail_name");
                guardrailMode = String(fields, "guardrail_mode");
                upstreamCode = String(fields, "code");
            }
            var guardrail = !string.IsNullOrWhiteSpace(guardrailName) && guardrailMode is "pre_call" or "post_call" or "during_call";
            (kind, recovery) = GatewayKind(kind, status, type, message, context.ProxyRateLimit, guardrail,
                !string.IsNullOrWhiteSpace(upstream) || !string.IsNullOrWhiteSpace(raw));
            // LiteLLM 1.112.2 keeps the OpenAI billing code under an HTTP 429 throttling_error envelope.
            if (kind == LlmErrorKind.RateLimited && status == 429 && !context.ProxyRateLimit && recovery != ChatRecoveryMode.Stop
                && OpenAIErrors.IsQuotaCode(upstreamCode))
            {
                kind = LlmErrorKind.QuotaExhausted;
                code = upstreamCode;
                providerBillingFailure = true;
                recovery = ChatRecoveryMode.Default;
            }
            if (body is null)
                // An error in a 200 response or SSE: the gateway accepted the request, and repeating it could charge the client again.
                recovery = ChatRecoveryMode.Stop;
        }
        else
        {
            if (status is null or 429 && kind is LlmErrorKind.RateLimited or LlmErrorKind.ServerError && OpenAIErrors.IsQuotaCode(code))
            {
                kind = LlmErrorKind.QuotaExhausted;
            }

            providerBillingFailure = kind == LlmErrorKind.QuotaExhausted;   // billing codes and HTTP 402; a request limit is RateLimited
        }

        var detail = string.IsNullOrWhiteSpace(message) ? ProviderHttp.Shorten(body) : message;
        if (upstream is { Length: > 0 })
        {
            detail += $" [upstream: {upstream}]";
        }

        if (raw is { Length: > 0 } && !string.Equals(raw, message, StringComparison.Ordinal))
        {
            detail += " " + ProviderHttp.Shorten(raw, 300);
        }

        if (reasons is { Count: > 0 })
        {
            detail = $"[moderation: {string.Join(", ", reasons)}] " + detail;
        }

        var head = status is { } st ? st.ToString(CultureInfo.InvariantCulture) + (code is not null && code != st.ToString(CultureInfo.InvariantCulture) ? " " + code : "") : code ?? "error";
        return new LlmException(kind, $"{provider} ({model}) {head}: {detail}", provider, model, status, code, context.RetryAfter)
        {
            ProviderMessage = message,
            ProviderStatus = type ?? upstream,
            ProviderReasons = reasons ?? [],
            IsProviderBillingFailure = providerBillingFailure,
            ChatRecovery = recovery,
            ProviderGuardrail = kind == LlmErrorKind.ContentFiltered ? guardrailName : null,
            ProviderGuardrailPhase = kind == LlmErrorKind.ContentFiltered ? guardrailMode : null,
        };
    }

    private static (LlmErrorKind Kind, ChatRecoveryMode Recovery) GatewayKind(LlmErrorKind original, int? status, string? type,
        string? message, bool proxyRateLimit, bool guardrail, bool identifiedUpstream)
    {
        if ((status is null or 400 or 422 or 429) && (type == "budget_exceeded" || ((type is null or "None" or "api_error")
            && message?.StartsWith("Budget has been exceeded!", StringComparison.Ordinal) == true
            && message.Contains("Max budget:", StringComparison.Ordinal))))
            return (LlmErrorKind.BudgetExceeded, ChatRecoveryMode.Stop);
        if (status == 429 && type == "throttling_error"
            && message?.StartsWith("Session budget exceeded for session ", StringComparison.Ordinal) == true
            && message.Contains("max_budget_per_session:", StringComparison.Ordinal))
            return (LlmErrorKind.BudgetExceeded, ChatRecoveryMode.Stop);
        if (status == 403 && (type is "key_model_access_denied" or "team_model_access_denied"))
            return (LlmErrorKind.InvalidRequest, ChatRecoveryMode.Stop);
        if ((type == "no_db_connection" && (status is 400 or 503)) ||
            (status == 401 && type == "auth_error" && message?.StartsWith("Authentication Error, database query failed:", StringComparison.Ordinal) == true))
            return (LlmErrorKind.Unavailable, ChatRecoveryMode.SameRouteOnly);
        if (status == 429 && type == "all_deployments_in_cooldown")
            return (LlmErrorKind.Unavailable, ChatRecoveryMode.Default);
        if (status == 499)
            return (LlmErrorKind.Unknown, ChatRecoveryMode.Stop);
        if (status == 408)
            return (LlmErrorKind.Timeout, ChatRecoveryMode.Stop);
        if (status == 500 && type == "internal_server_error")
            return (original, ChatRecoveryMode.Stop);
        if ((status is 401 or 403) && !identifiedUpstream && original is not (LlmErrorKind.QuotaExhausted or LlmErrorKind.ContentFiltered))
            // With an unresolved authorization refusal, another route may have broader permissions.
            return (original, ChatRecoveryMode.Stop);
        if ((status is 400 or null) && (guardrail || ((type is null or "invalid_request_error" or "None")
            && message?.StartsWith("Content blocked: keyword '", StringComparison.Ordinal) == true
            && message.EndsWith("' detected", StringComparison.Ordinal))))
            return (LlmErrorKind.ContentFiltered, ChatRecoveryMode.Stop);
        if (status == 429 && type is ("throttling_error" or "rate_limit_exceeded") && original == LlmErrorKind.RateLimited)
        {
            // Missing headers may be caused by a proxy. Only an explicit provider error allows a fallback route to be considered.
            var upstream = identifiedUpstream || message?.StartsWith("litellm.RateLimitError: RateLimitError:", StringComparison.Ordinal) == true;
            return (original, upstream && !proxyRateLimit ? ChatRecoveryMode.Default : ChatRecoveryMode.SameRouteOnly);
        }
        if (status == 429 && original == LlmErrorKind.RateLimited && type is not ("throttling_error" or "rate_limit_exceeded"))
            return (LlmErrorKind.Unknown, ChatRecoveryMode.Stop);
        return (original, ChatRecoveryMode.Default);
    }

    /// <summary>Text code without an HTTP status (OpenAI in a stream, vLLM), as in <see cref="OpenAIErrors.FromErrorObject"/>.</summary>
    private static LlmErrorKind TextKind(string? code) => code switch
    {
        "rate_limit_exceeded" => LlmErrorKind.RateLimited,
        "insufficient_quota" or "credit_balance_exhausted" => LlmErrorKind.QuotaExhausted,
        "content_filter" => LlmErrorKind.ContentFiltered,
        "context_length_exceeded" => LlmErrorKind.ContextTooLong,
        "timeout" => LlmErrorKind.Timeout,
        "invalid_request_error" or "invalid_value" or "unsupported_value" or "model_not_found" => LlmErrorKind.InvalidRequest,
        _ => LlmErrorKind.ServerError,
    };

    private static LlmErrorKind Refine(LlmErrorKind kind, int? status, string? code, string? type, string? message, string? raw, IReadOnlyList<string>? reasons)
    {
        if (reasons is { Count: > 0 } || code is "content_filter" || type is "content_filter")
        {
            return LlmErrorKind.ContentFiltered;
        }

        var text = message + " " + raw;
        if (code is "context_length_exceeded"
            || (status is 400 or 413 or null && (text.Contains("context length", StringComparison.OrdinalIgnoreCase)
                || text.Contains("context window", StringComparison.OrdinalIgnoreCase)
                || text.Contains("maximum context", StringComparison.OrdinalIgnoreCase))))
        {
            return LlmErrorKind.ContextTooLong;
        }

        if (code is "insufficient_quota" or "credit_balance_exhausted" || type is "insufficient_quota")
        {
            return LlmErrorKind.QuotaExhausted;
        }

        return kind;
    }

    private static List<string>? Reasons(JsonElement metadata)
    {
        if (metadata.ValueKind != JsonValueKind.Object || !metadata.TryGetProperty("reasons", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return [.. list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => s.Length > 0)];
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
