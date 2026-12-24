using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ziarno.Providers;

internal sealed class LiteLlmAttributionRegistry
{
    private LiteLlmAttributionPolicy? _policy;
    internal LiteLlmAttributionPolicy? Current => Volatile.Read(ref _policy);
    internal void Update(LiteLlmAttributionPolicy? policy) => Volatile.Write(ref _policy, policy);
}

internal sealed class LiteLlmAttributionPolicy(Uri[] gateways, HashSet<string> clients, byte[] key, bool sendUserId)
{
    internal static LiteLlmAttributionPolicy? Read(LiteLlmAttributionOptions? settings,
        IReadOnlyDictionary<string, ProviderOptions> providers, List<string> errors)
    {
        if (settings is null)
        {
            return null;
        }

        var addresses = new List<Uri>();
        foreach (var value in settings.Endpoints ?? [])
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var address) ||
                !(address.Scheme == "https" || (address.Scheme == "http" && address.IsLoopback)) ||
                address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            {
                errors.Add("Transport:LiteLlmAttribution:Endpoints requires HTTPS gateway addresses or local HTTP.");
                return null;
            }
            addresses.Add(address);
        }

        var buffer = new byte[128];
        if (addresses.Count == 0 || !Convert.TryFromBase64String(settings.HmacKey ?? "", buffer, out var size) || size < 32)
        {
            errors.Add("Transport:LiteLlmAttribution requires a gateway address and a Base64-encoded HMAC key (32–128 bytes).");
            return null;
        }
        var clients = new HashSet<string>(settings.AdditionalClientNames ?? [], StringComparer.Ordinal);
        foreach (var (name, provider) in providers)
        {
            if (Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var address) && addresses.Any(g => SameAuthority(g, address)))
            {
                clients.Add(ProviderContext.HttpClientNameFor(name));
            }
        }
        return new(addresses.ToArray(), clients, buffer[..size], settings.SendUserId);
    }

    internal bool UsesClient(string name) => clients.Contains(name);

    internal bool AppliesTo(Uri? address)
    {
        if (address?.IsAbsoluteUri != true)
        {
            return false;
        }

        foreach (var gateway in gateways.Where(g => SameAuthority(g, address)))
        {
            var path = address.AbsolutePath;
            var prefix = gateway.AbsolutePath.TrimEnd('/');
            var matches = InScope(path, prefix, StringComparison.Ordinal);
            if (matches != InScope(NormalizedPath(path), prefix, StringComparison.Ordinal))
            {
                throw Reject("The path to LiteLLM is ambiguous.");
            }
            if (matches)
                return true;
            if (InScope(path, prefix, StringComparison.OrdinalIgnoreCase))
                throw Reject("The request path differs from the LiteLLM address in letter case.");
        }
        return false;
    }

    private static bool SameAuthority(Uri left, Uri right) =>
        string.Equals(left.GetLeftPart(UriPartial.Authority), right.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    private static bool InScope(string path, string prefix, StringComparison comparison) =>
        path.Equals(prefix, comparison) || path.StartsWith(prefix + "/", comparison);

    private static string NormalizedPath(string path)
    {
        var decoded = Uri.UnescapeDataString(path);
        if (decoded == path && !path.Contains("//", StringComparison.Ordinal))
        {
            return path;
        }

        var segments = new List<string>();
        foreach (var part in Uri.UnescapeDataString(decoded).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
            }
            else segments.Add(part);
        }
        return "/" + string.Join('/', segments);
    }

    internal void Stamp(HttpRequestMessage request, ZiarnoContext? context, string? operationTenant)
    {
        foreach (var header in ManagedHeaders)
        {
            request.Headers.Remove(header);
            request.Content?.Headers.Remove(header);
        }

        var tenant = context?.Tenant;
        var user = context?.User;
        var operation = context?.AiOperation;
        if (operationTenant is not null && !string.Equals(tenant, operationTenant, StringComparison.Ordinal))
            throw Reject("The LiteLLM operation belongs to a different tenant.");
        var company = !string.IsNullOrWhiteSpace(tenant) ? Pseudonym("tenant", tenant) : null;
        var actor = company is not null && !string.IsNullOrWhiteSpace(user)
            ? sendUserId ? company + ":" + Uri.EscapeDataString(user) : Pseudonym("user", tenant!, user)
            : null;
        var function = operation is not null ? Uri.EscapeDataString(operation.Name) : null;
        var tags = new List<string>(3);
        if (company is not null) tags.Add("company:" + company);
        if (function is not null) tags.Add("function:" + function);
        if (operation is not null) tags.Add("operation:" + Uri.EscapeDataString(operation.Id));
        if (company is null || operation is null) tags.Add("attribution:incomplete");
        if (actor is not null) request.Headers.TryAddWithoutValidation("x-litellm-end-user-id", actor);
        if (tags.Count > 0) request.Headers.TryAddWithoutValidation("x-litellm-tags", string.Join(',', tags));
        if (operation is not null)
        {
            request.Headers.TryAddWithoutValidation("x-litellm-trace-id", Uri.EscapeDataString(operation.Id));
            request.Headers.TryAddWithoutValidation("x-litellm-spend-logs-metadata",
                new JsonObject { ["ziarno_operation_id"] = operation.Id }.ToJsonString());
        }
    }

    private string Pseudonym(params string[] labels)
    {
        var framed = new JsonArray([.. labels.Select(v => JsonValue.Create(v))]).ToJsonString();
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(framed)));
    }

    private static readonly string[] ManagedHeaders =
    [
        "x-litellm-end-user-id", "x-litellm-customer-id", "x-litellm-tags", "x-litellm-trace-id", "x-litellm-spend-logs-metadata",
        "x-litellm-session-id", "x-litellm-call-id",
    ];

    internal static LlmException Reject(string message) => new(LlmErrorKind.InvalidRequest, message)
    {
        ChatRecovery = ChatRecoveryMode.Stop,
    };
}

internal sealed class LiteLlmAttributionHandler(LiteLlmAttributionRegistry settings, ILogger? logger = null) : DelegatingHandler
{
    private static readonly HashSet<string> OverriddenFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "metadata", "litellm_metadata", "safety_identifier", "end_user", "customer_id", "request_tags", "spend_logs_metadata",
        "tags", "litellm_trace_id", "litellm_call_id", "litellm_session_id", "end_user_id", "extra_headers",
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Options.Set(LiteLlmOnlyHandler.AttributionReceipt, null);
        var policy = settings.Current;
        var pin = Pipeline.ModelTransportObservation.CurrentPin;
        if (pin is not null && policy?.AppliesTo(request.RequestUri) != true)
            throw LiteLlmCatalogEntry.Refused("A pinned deployment requires transport to a configured LiteLLM gateway.");

        if (policy?.AppliesTo(request.RequestUri) == true)
        {
            if (!RedirectDisabled())
            {
                throw new LlmException(LlmErrorKind.InvalidRequest,
                    "LiteLLM metadata transport requires an HTTP client with redirects disabled.")
                { ChatRecovery = ChatRecoveryMode.Stop };
            }
            var context = ZiarnoContext.Capture();
            var operationTenant = AiOperationScope.CurrentTenant;
            try
            {
                await ClearUntrustedBodyAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException error)
            {
                throw new LlmException(LlmErrorKind.InvalidRequest, "Invalid JSON request to LiteLLM.", innerException: error)
                { ChatRecovery = ChatRecoveryMode.Stop };
            }
            policy.Stamp(request, context, operationTenant);
            var receipt = pin is null ? null : await pin.PrepareAsync(request,
                (outgoing, ct) => LiteLlmOnlyHandler.SendControlAsync(InnerHandler, outgoing, base.SendAsync, ct),
                logger ?? NullLogger.Instance, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var terminalObserves = LiteLlmOnlyHandler.ObservesModelAtBoundary(InnerHandler, request);
            if (terminalObserves && receipt is not null) request.Options.Set(LiteLlmOnlyHandler.AttributionReceipt, receipt);
            var observe = terminalObserves ? null : Pipeline.ModelTransportObservation.StartLiteLlmCall(receipt);
            if (observe is not null) request.Options.Set(LiteLlmReliabilityHandler.HasObservation, true);
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (terminalObserves && receipt is not null)
                    request.Options.Set(LiteLlmOnlyHandler.AttributionReceipt, null);
            }
            observe?.Accept(response);
            if (receipt is not null && response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                response.Dispose();
                throw LiteLlmCatalogEntry.Refused("The LiteLLM gateway rejected the revision condition before sending.");
            }
            if (receipt is not null && response.IsSuccessStatusCode
                && (!ExactHeader(response, "x-litellm-model-id", receipt.DeploymentId)
                    || !ExactHeader(response, "x-litellm-version", receipt.GatewayVersion)))
            {
                response.Dispose();
                throw LiteLlmCatalogEntry.Refused("The LiteLLM response indicates a different version or a different deployment.");
            }
            return response;
        }
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static bool ExactHeader(HttpResponseMessage response, string name, string expected) =>
        response.Headers.TryGetValues(name, out var values) && values.ToArray() is [var value]
        && string.Equals(value, expected, StringComparison.Ordinal);

    private bool RedirectDisabled()
    {
        var terminal = InnerHandler;
        while (terminal is DelegatingHandler link) terminal = link.InnerHandler;
        return terminal is SocketsHttpHandler { AllowAutoRedirect: false } or HttpClientHandler { AllowAutoRedirect: false };
    }

    private static async Task ClearUntrustedBodyAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Content is not { } content)
        {
            return;
        }

        var mediaType = content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            && mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) != true)
        {
            if ((mediaType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true
                 && (content is not MultipartContent form || form.Any(part =>
                     OverriddenFields.Contains(part.Headers.ContentDisposition?.Name?.Trim('"') ?? ""))))
                || string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            {
                throw LiteLlmAttributionPolicy.Reject("The form contains attribution fields protected by LiteLLM.");
            }
            return;
        }
        if (content.Headers.ContentEncoding.Count > 0)
        {
            throw LiteLlmAttributionPolicy.Reject("Validating LiteLLM attribution requires JSON without content compression.");
        }

        using var document = JsonDocument.Parse(await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Any(p => OverriddenFields.Contains(p.Name) || RoutingWrapper(p)))
        {
            return;
        }

        var data = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(data))
        {
            WriteFiltered(json, root);
        }
        var replacement = new ByteArrayContent(data.WrittenSpan.ToArray());
        foreach (var header in content.Headers.Where(x => !string.Equals(x.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)))
        {
            replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        request.Content = replacement;
        content.Dispose();
    }

    private static bool RoutingWrapper(JsonProperty property) =>
        property.Value.ValueKind == JsonValueKind.Object
        && (property.Name.Equals("extra_body", StringComparison.OrdinalIgnoreCase) || property.Name.Equals("litellm_params", StringComparison.OrdinalIgnoreCase));

    private static void WriteFiltered(Utf8JsonWriter json, JsonElement obj)
    {
        json.WriteStartObject();
        foreach (var property in obj.EnumerateObject())
        {
            if (OverriddenFields.Contains(property.Name)) continue;
            if (RoutingWrapper(property))
            {
                json.WritePropertyName(property.Name);
                WriteFiltered(json, property.Value);
            }
            else property.WriteTo(json);
        }
        json.WriteEndObject();
    }
}
