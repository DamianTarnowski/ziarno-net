using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Vertex AI and Gemini API errors → <see cref="LlmException"/>. Permanent project errors (billing, missing permissions) are not retried.
/// <para>
/// 429 <c>RESOURCE_EXHAUSTED</c>: Google reports the exceeded limits in <c>details[]</c> —
/// <c>google.rpc.QuotaFailure.violations[].quotaId</c> and <c>google.rpc.RetryInfo.retryDelay</c>.
/// A daily limit (<c>quotaId</c> with <c>PerDay</c>, e.g. <c>GenerateRequestsPerDayPerProjectPerModel-FreeTier</c>; also the limit of 0 for
/// a model unavailable in the free tier) does not go away on retry: <see cref="LlmErrorKind.QuotaExhausted"/> without retries, immediate
/// failover, and <see cref="LlmException.QuotaResetAt"/> keeps the model's circuit breaker open until the limit resets — the next midnight
/// Pacific time, or <c>retryDelay</c> when it falls later ("Requests per day (RPD) quotas reset at midnight Pacific time",
/// https://aistudio.google.com/docs/rate-limits, as of November 2026; in a recorded response <c>retryDelay</c> was 34894 s at 22:18:25 UTC =
/// 08:00 UTC = midnight PST). A per-minute limit (<c>PerMinute</c>) is <see cref="LlmErrorKind.RateLimited"/> with <c>retryDelay</c> as
/// Retry-After when the header is missing. Vertex usually returns a 429 without details (shared model throughput), which stays transient; if
/// it returns <c>QuotaFailure</c> in the same shape, the same classification applies (daily Google Cloud quotas also reset at midnight
/// Pacific time).
/// </para>
/// </summary>
internal static class GoogleErrors
{
    public static LlmException FromHttp(int status, HttpResponseHeaders? headers, string body, string provider, string model, TimeProvider? time = null)
    {
        var error = Parse(body);
        var kind = ProviderHttp.KindForStatus(status);
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var retryAfter = headers is null ? null : ProviderHttp.RetryAfter(headers, time);
        DateTimeOffset? resetAt = null;
        var code = error.Reasons.FirstOrDefault() ?? error.RpcStatus;
        if (error.Reasons.Contains("BILLING_DISABLED") || error.Message?.Contains("billing to be enabled", StringComparison.OrdinalIgnoreCase) == true
            || (status == 429 && IsOutOfMoney(error.Message)))
        {
            kind = LlmErrorKind.QuotaExhausted;
        }
        else if (error.Reasons.Contains("SERVICE_DISABLED") || error.Reasons.Contains("API_DISABLED") || error.Reasons.Contains("CONSUMER_INVALID")
                 || error.Reasons.Contains("PROJECT_NOT_FOUND") || error.Reasons.Contains("IAM_PERMISSION_DENIED")
                 || error.Reasons.Contains("API_KEY_SERVICE_BLOCKED") || error.Reasons.Contains("API_KEY_INVALID") || error.RpcStatus == "PERMISSION_DENIED")
        {
            kind = LlmErrorKind.Unauthorized;
        }
        else if (status == 400 && error.Message?.Contains("token count", StringComparison.OrdinalIgnoreCase) == true
                 && error.Message.Contains("exceeds", StringComparison.OrdinalIgnoreCase))
        {
            kind = LlmErrorKind.ContextTooLong;
        }
        else if (status == 429 || error.RpcStatus == "RESOURCE_EXHAUSTED")
        {
            if (error.QuotaIds.FirstOrDefault(IsDaily) is { } daily)
            {
                kind = LlmErrorKind.QuotaExhausted;
                code = daily;
                // Reset: midnight Pacific time as documented; retryDelay only when it is later (a short retryDelay when the daily and per-minute
                // limits are violated together must not shorten the block to seconds).
                var midnight = NextPacificMidnight(now);
                resetAt = error.RetryDelay is { } delay && delay <= TimeSpan.FromHours(25) && now + delay > midnight ? now + delay : midnight;
                retryAfter = resetAt - now;
            }
            else
            {
                // Per-minute limit or a 429 without details (Vertex: shared model throughput) — transient.
                kind = LlmErrorKind.RateLimited;
                code = error.QuotaIds.FirstOrDefault() ?? code;
                retryAfter ??= error.RetryDelay;
            }
        }

        var hint = status == 404 ? $" Check the model name \"{model}\" and the location (Gemini 3+ is global only)." : "";
        var reset = resetAt is { } until ? $" Daily limit — the model is skipped until {until.UtcDateTime:yyyy-MM-dd HH:mm} UTC." : "";
        return new LlmException(
            kind,
            $"{provider} ({model}) {status} {error.RpcStatus}: {(string.IsNullOrWhiteSpace(error.Message) ? ProviderHttp.Shorten(body) : FirstLine(error.Message))}{reset}{hint}",
            provider,
            model,
            status,
            code,
            retryAfter)
        {
            QuotaResetAt = resetAt,
            ProviderMessage = error.Message,
            ProviderStatus = error.RpcStatus,
            ProviderReasons = error.Reasons,
            IsProviderBillingFailure = IsBillingFailure(status, error),
        };
    }

    private static bool IsBillingFailure(int status, GoogleError error)
    {
        if (status is not (403 or 429))
        {
            return status == 402;
        }

        if (error.Reasons.Exists(reason => reason.Equals("BILLING_DISABLED", StringComparison.OrdinalIgnoreCase)
            || reason.Equals("billingDisabled", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (status == 429 && IsOutOfMoney(error.Message))
        {
            return true;
        }

        return (status == 403 || !error.QuotaIds.Exists(id => IsDaily(id) || id.Contains("PerMinute", StringComparison.OrdinalIgnoreCase)))
            && (error.Message?.Contains("requires billing to be enabled", StringComparison.OrdinalIgnoreCase) == true
                || error.Message?.Contains("billing is not enabled", StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>
    /// Error of a finished long-running operation (Veo <c>predictLongRunning</c>): the <c>error</c> field is a <c>google.rpc.Status</c>,
    /// so <c>code</c> is a gRPC code (3 = INVALID_ARGUMENT, 8 = RESOURCE_EXHAUSTED…), not an HTTP status. Mapping to
    /// <see cref="LlmErrorKind"/>: 3 — content filter or an invalid parameter (by message; the same prompt on a fallback model would not help),
    /// 7 and 16 — permissions, 8 — daily limit (<c>QuotaFailure</c> with <c>PerDay</c>, reset as for HTTP) or a transient one,
    /// 4 — timeout, 13/14 — server error / unavailability. There is no HTTP status (<see cref="LlmException.StatusCode"/> = null);
    /// the code name is in <see cref="LlmException.ProviderCode"/>.
    /// </summary>
    public static LlmException FromOperationStatus(JsonObject status, string provider, string model, TimeProvider? time = null)
    {
        var code = status["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var c) ? c : 2;
        var message = Str(status["message"]) ?? status.ToJsonString();
        var name = RpcCodeName(code);
        var error = Parse(new JsonObject { ["error"] = status.DeepClone() }.ToJsonString());
        DateTimeOffset? resetAt = null;
        TimeSpan? retryAfter = null;
        var providerCode = name;
        var kind = code switch
        {
            1 => LlmErrorKind.Unavailable,                     // CANCELLED — canceled (by us or by the server)
            3 => IsContentFilter(message) ? LlmErrorKind.ContentFiltered : LlmErrorKind.InvalidRequest,
            4 => LlmErrorKind.Timeout,                         // DEADLINE_EXCEEDED
            5 or 6 or 9 or 11 or 12 => LlmErrorKind.InvalidRequest,
            7 or 16 => LlmErrorKind.Unauthorized,              // PERMISSION_DENIED, UNAUTHENTICATED
            8 => LlmErrorKind.RateLimited,                     // RESOURCE_EXHAUSTED — the daily limit is distinguished below
            14 => LlmErrorKind.Unavailable,                    // UNAVAILABLE
            _ => LlmErrorKind.ServerError,                     // UNKNOWN, ABORTED, INTERNAL, DATA_LOSS and unknown codes
        };

        if (error.Reasons.Contains("BILLING_DISABLED"))
        {
            kind = LlmErrorKind.QuotaExhausted;
        }
        else if (code == 8)
        {
            if (error.QuotaIds.FirstOrDefault(IsDaily) is { } daily)
            {
                var now = (time ?? TimeProvider.System).GetUtcNow();
                var midnight = NextPacificMidnight(now);
                kind = LlmErrorKind.QuotaExhausted;
                providerCode = daily;
                resetAt = error.RetryDelay is { } delay && delay <= TimeSpan.FromHours(25) && now + delay > midnight ? now + delay : midnight;
                retryAfter = resetAt - now;
            }
            else
            {
                retryAfter = error.RetryDelay;
            }
        }

        return new LlmException(kind, $"{provider} ({model}) operation {name} ({code}): {FirstLine(message)}", provider, model, statusCode: null, providerCode, retryAfter)
        {
            QuotaResetAt = resetAt,
            ProviderMessage = Str(status["message"]),
            ProviderStatus = error.RpcStatus ?? name,
            ProviderReasons = error.Reasons,
        };
    }

    /// <summary>Rejection message from safety policies (Responsible AI, content filter) with INVALID_ARGUMENT.</summary>
    private static bool IsContentFilter(string message) =>
        ContentFilterWords.Any(word => message.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] ContentFilterWords =
        ["safety", "filtered", "responsible ai", "usage guidelines", "prohibited", "sensitive words", "content policy"];

    private static string RpcCodeName(int code) => code switch
    {
        0 => "OK",
        1 => "CANCELLED",
        2 => "UNKNOWN",
        3 => "INVALID_ARGUMENT",
        4 => "DEADLINE_EXCEEDED",
        5 => "NOT_FOUND",
        6 => "ALREADY_EXISTS",
        7 => "PERMISSION_DENIED",
        8 => "RESOURCE_EXHAUSTED",
        9 => "FAILED_PRECONDITION",
        10 => "ABORTED",
        11 => "OUT_OF_RANGE",
        12 => "UNIMPLEMENTED",
        13 => "INTERNAL",
        14 => "UNAVAILABLE",
        15 => "DATA_LOSS",
        16 => "UNAUTHENTICATED",
        _ => "CODE_" + code.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Daily limit in <c>quotaId</c> (<c>…PerDay…</c>).</summary>
    internal static bool IsDaily(string quotaId) => quotaId.Contains("PerDay", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The next midnight Pacific time (America/Los_Angeles, with daylight saving time); without time zone data (e.g. invariant globalization
    /// on Windows) UTC−8, which is one hour late in summer: skipping the model an hour too long is better than calling before the reset.
    /// </summary>
    internal static DateTimeOffset NextPacificMidnight(DateTimeOffset now)
    {
        if (PacificZone() is not { } zone)
        {
            return new DateTimeOffset(now.ToOffset(TimeSpan.FromHours(-8)).Date.AddDays(1), TimeSpan.FromHours(-8));
        }

        // Midnight never falls on the clock change (2:00 in California), so ConvertTimeToUtc gives a single correct instant.
        var tomorrow = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(1), DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(tomorrow, zone), TimeSpan.Zero);
    }

    private static TimeZoneInfo? PacificZone()
    {
        foreach (var id in new[] { "America/Los_Angeles", "Pacific Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
            }
        }

        return null;
    }

    private static string FirstLine(string message) =>
        message.IndexOf('\n', StringComparison.Ordinal) is > 0 and var end ? message[..end].TrimEnd() : message;

    internal sealed record GoogleError(string? RpcStatus, string? Message, List<string> Reasons, List<string> QuotaIds, TimeSpan? RetryDelay);

    /// <summary>The <c>{"error":…}</c> object; when streaming, Google also returns it as an array <c>[{"error":…}]</c>.</summary>
    internal static GoogleError Parse(string body)
    {
        var empty = new GoogleError(null, null, [], [], null);
        try
        {
            var root = JsonNode.Parse(body);
            if (root is JsonArray array)
            {
                root = array.OfType<JsonObject>().FirstOrDefault(o => o["error"] is JsonObject);
            }

            if (root is not JsonObject obj || obj["error"] is not JsonObject error)
            {
                return empty;
            }

            var details = (error["details"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var reasons = details.Select(d => Str(d["reason"])).OfType<string>().ToList();
            var quotaIds = details
                .SelectMany(d => (d["violations"] as JsonArray ?? []).OfType<JsonObject>())
                .Select(v => Str(v["quotaId"]))
                .OfType<string>()
                .ToList();
            TimeSpan? retryDelay = null;
            foreach (var detail in details)
            {
                if (Str(detail["retryDelay"]) is { } text && ParseDuration(text) is { } delay)
                {
                    retryDelay = delay;
                }
            }

            return new GoogleError(Str(error["status"]), Str(error["message"]), reasons, quotaIds, retryDelay);
        }
        catch (JsonException)
        {
            return empty;
        }
    }

    /// <summary><c>google.protobuf.Duration</c> in JSON: <c>"34894s"</c>, <c>"7.572805615s"</c>.</summary>
    internal static TimeSpan? ParseDuration(string text) =>
        text.EndsWith('s')
        && double.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>A spending cap or used-up prepaid credit of the Gemini API: Google names it only in the message, and a retry does not help.</summary>
    private static bool IsOutOfMoney(string? message) => message is not null
        && (message.Contains("spending cap", StringComparison.OrdinalIgnoreCase)
            || ((message.Contains("prepay", StringComparison.OrdinalIgnoreCase) || message.Contains("prepaid", StringComparison.OrdinalIgnoreCase))
                && message.Contains("credit", StringComparison.OrdinalIgnoreCase)));
}
