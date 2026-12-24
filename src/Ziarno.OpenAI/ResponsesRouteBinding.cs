using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.OpenAI;

internal static class ResponsesRouteBinding
{
    internal const string RevisionSetting = "LiteLlmResponsesRevision";
    internal const string HistoryKey = "ziarno.openai.responses_scope";

    internal static string? ForProvider(string? revision, Uri endpoint, string key) =>
        string.IsNullOrWhiteSpace(revision) ? null : Hash(new JsonArray(revision, endpoint.AbsoluteUri, key));

    internal static string? ForRequest(string? scope, JsonObject request)
    {
        var user = request["user"];
        var safetyId = request["safety_identifier"];
        var metadata = request["metadata"] is JsonObject { Count: 0 } ? null : Canonical(request["metadata"]);
        return scope is null || (user is null && safetyId is null && metadata is null)
            ? scope
            : Hash(new JsonArray(scope, user?.DeepClone(), safetyId?.DeepClone(), metadata));
    }

    internal static void VerifyRequest(JsonObject request, string model, string provider)
    {
        if (request["store"] is not JsonValue store || !store.TryGetValue<bool>(out var stores) || stores
            || request.ContainsKey("previous_response_id") || request.ContainsKey("conversation")
            || request["include"] is not JsonArray fields || !fields.Any(f => JsonNode.DeepEquals(f, JsonValue.Create("reasoning.encrypted_content"))))
        {
            throw Reject(provider, model, "The request does not meet the contract of the stateless Responses route.");
        }
    }

    internal static void VerifyOutput(JsonElement response, string model, string provider)
    {
        var status = ResponsesParser.String(response, "status");
        if (status == "incomplete")
        {
            var filtered = response.TryGetProperty("incomplete_details", out var details)
                && ResponsesParser.String(details, "reason") == "content_filter";
            throw Billed(new LlmException(filtered ? LlmErrorKind.ContentFiltered : LlmErrorKind.OutputTruncated,
                $"{provider} ({model}): the stateless Responses turn ended before it was complete.", provider, model)
            {
                ChatRecovery = ChatRecoveryMode.Stop,
            }, response);
        }

        if (status != "completed"
            || (response.TryGetProperty("store", out var store) && store.ValueKind == JsonValueKind.True)
            || !response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array
            || output.EnumerateArray().Any(item => ResponsesParser.String(item, "type") == "reasoning"
                && string.IsNullOrWhiteSpace(ResponsesParser.String(item, "encrypted_content"))))
        {
            throw Billed(Reject(provider, model, "The stateless Responses response does not contain a complete turn record."), response);
        }
    }

    // The provider has billed the rejected response anyway; without its usage the budget would settle the input alone.
    private static LlmException Billed(LlmException error, JsonElement response) =>
        BilledUsage.Attach(error, ResponsesParser.ReportedUsage(response));

    internal static LlmException Reject(string provider, string model, string message) =>
        new(LlmErrorKind.InvalidRequest, $"{provider} ({model}): {message}", provider, model)
        {
            ChatRecovery = ChatRecoveryMode.Stop,
        };

    private static string Hash(JsonArray value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToJsonString())));

    private static JsonNode? Canonical(JsonNode? value) => value switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Canonical)]),
        _ => value?.DeepClone(),
    };
}
