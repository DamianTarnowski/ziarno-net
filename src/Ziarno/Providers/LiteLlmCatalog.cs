using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ziarno.Providers;

internal sealed record LiteLlmCatalogEntry(
    string Alias,
    string DeploymentId,
    string UpstreamModel,
    string? Mode,
    string? Revision,
    string? GatewayRelease,
    string? ConfigurationRevision,
    string? GuardProtocol,
    bool Vision,
    bool Tools,
    bool JsonSchema,
    long? InputCapacity,
    string? ApiBase = null)
{
    internal const int MaxCatalogBytes = 2 * 1024 * 1024;

    internal static async Task<LiteLlmCatalogEntry> ReadAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        Uri origin, HttpRequestMessage authorizedRequest, string alias, string deployment,
        CancellationToken cancellationToken, bool allowConcreteId = false)
    {
        using var models = await ReadDocumentAsync(send, origin, authorizedRequest, "v1/models", cancellationToken).ConfigureAwait(false);
        if (!Entries(models.RootElement).Any(row => Text(row, "id") == alias || allowConcreteId && Text(row, "id") == deployment))
            throw Refused($"Alias {alias} is not available to the application key.");

        using var info = await ReadDocumentAsync(send, origin, authorizedRequest, "v1/model/info", cancellationToken).ConfigureAwait(false);
        var rows = Entries(info.RootElement).ToArray();
        var matches = rows.Where(row => Text(Field(row, "model_info"), "id") == deployment).ToArray();
        if (matches is not [var matched] || ReadEntry(matched) is not { } entry || entry.Alias != alias
            || rows.Any(row => Text(row, "model_name") == deployment && deployment != alias))
            throw Refused($"The LiteLLM catalog does not contain an unambiguous deployment for alias {alias}.");
        return entry;
    }

    internal static async Task<string> KeyScopeAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        Uri origin, HttpRequestMessage authorizedRequest, string gatewayVersion, string configuration, string deployment,
        CancellationToken cancellationToken)
    {
        using var document = await ReadDocumentAsync(send, origin, authorizedRequest, "key/info", cancellationToken).ConfigureAwait(false);
        var info = Field(document.RootElement, "info");
        var credential = Authorization(authorizedRequest)?.Parameter;
        if (info.ValueKind != JsonValueKind.Object || string.IsNullOrEmpty(credential))
            throw Refused("LiteLLM did not confirm the scope of the application key.");

        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartArray();
            json.WriteStringValue(gatewayVersion);
            json.WriteStringValue(configuration);
            json.WriteStringValue(deployment);
            foreach (var field in KeyPolicyFields)
            {
                var value = Field(info, field);
                if (value.ValueKind == JsonValueKind.Undefined) json.WriteNullValue();
                else Canonical(json, value);
            }
            json.WriteEndArray();
        }
        return Convert.ToHexStringLower(HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(credential), buffer.WrittenSpan));
    }

    internal static void Canonical(Utf8JsonWriter json, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                json.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    json.WritePropertyName(property.Name);
                    Canonical(json, property.Value);
                }
                json.WriteEndObject();
                break;
            case JsonValueKind.Array:
                json.WriteStartArray();
                foreach (var item in value.EnumerateArray()) Canonical(json, item);
                json.WriteEndArray();
                break;
            default:
                value.WriteTo(json);
                break;
        }
    }

    private static LiteLlmCatalogEntry? ReadEntry(JsonElement row)
    {
        var info = Field(row, "model_info");
        var backend = Field(row, "litellm_params");
        var pin = Field(info, "ziarno");
        return (Text(row, "model_name"), Text(info, "id"), Text(backend, "model")) is (string alias, string id, string model)
            ? new(alias, id, model, Text(info, "mode"), Text(pin, "model_revision"), Text(pin, "gateway_version"),
                Text(pin, "configuration_revision"), Text(pin, "guard_protocol"), Flag(info, "supports_vision"),
                Flag(info, "supports_function_calling"), Flag(info, "supports_response_schema"), Number(info, "max_input_tokens"),
                Text(backend, "api_base"))
            : null;
    }

    private static IEnumerable<JsonElement> Entries(JsonElement root)
    {
        var rows = Field(root, "data");
        if (rows.ValueKind != JsonValueKind.Array)
            throw Refused("LiteLLM returned a catalog without a deployment array.");
        return rows.EnumerateArray();
    }

    private static async Task<JsonDocument> ReadDocumentAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        Uri origin, HttpRequestMessage authorizedRequest, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
        request.Headers.Authorization = Authorization(authorizedRequest);

        using var response = await send(request, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            await LiteLlmDataClassGate.ThrowAccessAsync(response, ct).ConfigureAwait(false);
            await LiteLlmDataClassGate.ThrowLimitAsync(response, ct).ConfigureAwait(false);
            throw Refused($"LiteLLM refused to read {path} (HTTP {(int)response.StatusCode}).");
        }

        if (response.Content.Headers.ContentLength > MaxCatalogBytes)
            throw Refused("The LiteLLM catalog exceeds the allowed size.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var block = new byte[16 * 1024];
        while (await stream.ReadAsync(block, ct).ConfigureAwait(false) is var length and > 0)
        {
            if (buffer.Length + length > MaxCatalogBytes)
                throw Refused("The LiteLLM catalog exceeds the allowed size.");
            await buffer.WriteAsync(block.AsMemory(0, length), ct).ConfigureAwait(false);
        }
        try { return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length)); }
        catch (JsonException) { throw Refused("LiteLLM returned invalid catalog JSON."); }
    }

    internal static AuthenticationHeaderValue? Authorization(HttpRequestMessage request)
    {
        if (request.Headers.Authorization is { } authorization && authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            return authorization;
        if (request.Headers.TryGetValues("x-api-key", out var values) && values.ToArray() is [var key])
            return new("Bearer", key);
        return null;
    }

    private static readonly string[] KeyPolicyFields =
    [
        "key_id", "user_id", "team_id", "organization_id", "project_id", "models", "aliases", "allowed_routes",
        "permissions", "policies", "access_group_ids", "blocked", "status", "expires", "settings_updated_at",
        "metadata", "guardrails", "object_permission", "object_permission_id", "config", "enforced_params", "router_settings",
        "allowed_cache_controls",
    ];

    internal static LlmException Refused(string message) => new(LlmErrorKind.Unavailable, message)
    {
        ChatRecovery = ChatRecoveryMode.Stop,
    };

    private static JsonElement Field(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement root, string name) => Field(root, name) is { ValueKind: JsonValueKind.String } element
        && element.GetString() is { Length: > 0 and <= 256 } value && !value.Any(char.IsControl) ? value : null;

    private static bool Flag(JsonElement root, string name) => Field(root, name).ValueKind == JsonValueKind.True;
    private static long? Number(JsonElement root, string name) => Field(root, name) is { ValueKind: JsonValueKind.Number } element
        && element.TryGetInt64(out var number) && number > 0 ? number : null;
}
