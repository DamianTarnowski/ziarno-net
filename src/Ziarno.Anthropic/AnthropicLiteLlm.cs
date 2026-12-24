using System.Net.Http.Headers;
using System.Text.Json;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

internal enum AnthropicLiteLlmMode { Off, Header, Always }

internal static class AnthropicLiteLlm
{
    internal static bool TryMode(string value, out AnthropicLiteLlmMode mode) =>
        Enum.TryParse(value, ignoreCase: true, out mode) && Enum.IsDefined(mode)
        && string.Equals(value.Trim(), mode.ToString(), StringComparison.OrdinalIgnoreCase);

    internal static bool Enabled(AnthropicLiteLlmMode mode, HttpResponseMessage response) =>
        mode == AnthropicLiteLlmMode.Always || (mode == AnthropicLiteLlmMode.Header
            && response.Headers.TryGetValues("x-litellm-version", out var versions) && versions.Any(v => !string.IsNullOrWhiteSpace(v)));

    internal static LlmException? Map(int? status, HttpResponseHeaders? headers, string body, string provider, string model, bool knownGateway = true)
    {
        JsonElement error = default;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                error = (root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root).Clone();
            }
        }
        catch (JsonException)
        {
        }

        var liteLlmType = String(error, "litellm_error_type");
        var type = string.IsNullOrWhiteSpace(liteLlmType) ? String(error, "type") : liteLlmType;
        // On a budget refusal, LiteLLM 1.108.26 returns an explicit type without the version header.
        if (!knownGateway && string.IsNullOrWhiteSpace(liteLlmType)
            && !(status is 422 or 429 && type == "budget_exceeded"))
        {
            return null;
        }

        var message = String(error, "message") ?? "";
        var fields = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("provider_specific_fields", out var guardFields)
            ? guardFields : default;
        var guardrailName = String(fields, "guardrail_name");
        var guardrailMode = String(fields, "guardrail_mode");
        var guardrail = !string.IsNullOrWhiteSpace(guardrailName) && guardrailMode is "pre_call" or "post_call" or "during_call";
        LlmErrorKind? kind = type switch
        {
            "budget_exceeded" => LlmErrorKind.BudgetExceeded,
            "key_model_access_denied" or "team_model_access_denied" => LlmErrorKind.InvalidRequest,
            "auth_error" when message.StartsWith("Authentication Error, database query failed:", StringComparison.Ordinal) => LlmErrorKind.Unavailable,
            _ when guardrail => LlmErrorKind.ContentFiltered,
            _ when status is 401 or 403 => LlmErrorKind.Unauthorized,
            _ when status == 429 && (type == "throttling_error" || headers?.Contains("rate_limit_type") == true) => LlmErrorKind.RateLimited,
            _ => null,
        };
        if (kind is null)
        {
            return null;
        }

        return new LlmException(kind.Value, $"{provider} ({model}): {type} {message}", provider, model, status, type,
            headers is null ? null : ProviderHttp.RetryAfter(headers))
        {
            ProviderMessage = message,
            ProviderStatus = type,
            ProviderGuardrail = kind == LlmErrorKind.ContentFiltered ? guardrailName : null,
            ProviderGuardrailPhase = kind == LlmErrorKind.ContentFiltered ? guardrailMode : null,
            ChatRecovery = status is not null && kind is (LlmErrorKind.RateLimited or LlmErrorKind.Unavailable)
                ? ChatRecoveryMode.SameRouteOnly : ChatRecoveryMode.Stop,
        };
    }

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
