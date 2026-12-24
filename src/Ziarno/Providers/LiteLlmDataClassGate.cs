using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ziarno.Providers;

internal sealed class LiteLlmDataClassGate(LiteLlmDataClassPolicy policy, Uri gateway)
{
    private const int MaxBodyBytes = 32 * 1024 * 1024;
    private const int MaxErrorBytes = 8192;
    private const string ApiBaseHeader = "x-ziarno-route-origin";
    private const string SpendMetadataHeader = "x-litellm-spend-logs-metadata";
    private const string ProbeMetadataField = "ziarno_technical_request";
    private static readonly HashSet<string> ForwardHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "x-api-key", "Accept", "User-Agent", "Accept-Encoding", "anthropic-version", "anthropic-beta", "OpenAI-Beta",
        "x-litellm-end-user-id", "x-litellm-customer-id", "x-litellm-tags", "x-litellm-trace-id", "x-litellm-spend-logs-metadata",
    };
    private static readonly HashSet<string> EmbeddingFields = new(StringComparer.Ordinal)
        { "model", "input", "encoding_format", "dimensions", "user" };
    private static readonly HashSet<string> RerankFields = new(StringComparer.Ordinal)
        { "model", "query", "documents", "texts", "top_n", "top_k", "return_documents", "max_chunks_per_doc" };

    internal async Task<(LiteLlmModelPin Pin, string DataClass)> PrepareAsync(HttpRequestMessage request,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        var path = gateway.MakeRelativeUri(request.RequestUri!).OriginalString;
        if (policy.RequiresEgressAudit && path is "v1/rerank" or "rerank")
            throw Refused("Reranking requires confirmed forwarding of the signature to the egress register.");
        try
        {
            if (request.Content is not { } content || content.Headers.ContentEncoding.Count != 0
                || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw Refused("An unambiguous JSON request was expected.");
            await content.LoadIntoBufferAsync(MaxBodyBytes, ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var body = json.RootElement;
            var fields = path switch
            {
                "v1/embeddings" => EmbeddingFields,
                "rerank" or "v1/rerank" => RerankFields,
                _ => LiteLlmPinnedRequest.FieldsFor(path),
            };
            if (body.ValueKind != JsonValueKind.Object || !String(body, "model", out var requested)
                || body.EnumerateObject().Any(field => !fields.Contains(field.Name)))
                throw Refused("The model or parameters cannot be matched to a known route.");
            LiteLlmPinnedRequest.RequireUniqueKeys(body);

            var rank = policy.CurrentRank();
            if (!policy.TrySelect(requested, rank, out var selected))
                throw Refused("The model route is not allowed for this class.");
            LiteLlmBudgetRoutingScope.RequireApproved(selected);
            var proof = LiteLlmDataClassPolicy.BoundText();
            if (selected.Zone != LiteLlmDataZone.Local && policy.RequiresPseudonymized(rank) && proof?.Pseudonymized is null)
                throw Refused("The data class requires active pseudonymization before leaving the local zone.");
            if (proof is not null)
            {
                if (selected.Zone != LiteLlmDataZone.Local || proof.Pseudonymized is not null)
                {
                    proof.RequireCurrent(policy);
                    CheckApprovedText(path, body, proof);
                }
            }
            else if (selected.Zone != LiteLlmDataZone.Local && policy.RequireClassifiedTextForCloud)
                throw Refused("The text has no clearance to leave the local zone.");
            foreach (var header in request.Headers.Select(pair => pair.Key).ToArray())
                if (!ForwardHeaders.Contains(header)) request.Headers.Remove(header);
            VerifySpendMetadata(request);
            proof?.Pseudonymized?.CheckMetadata(request);
            request.Headers.TryAddWithoutValidation("x-litellm-num-retries", "0");
            var pin = selected.Pin;
            using var catalogRequest = new HttpRequestMessage();
            if (policy.CatalogKey is { } catalogKey) SetKey(catalogRequest, catalogKey);
            else CopyAuthorization(request, catalogRequest);
            var zoneKey = policy.ScopedKey(selected.Zone);
            if (zoneKey is not null)
            {
                SetKey(request, zoneKey);
                await AssertZoneKeyAsync(request, selected, send, ct).ConfigureAwait(false);
            }
            var entry = await LiteLlmCatalogEntry.ReadAsync(send, gateway, catalogRequest, pin.Alias, pin.DeploymentId, ct,
                allowConcreteId: true).ConfigureAwait(false);
            var mode = path switch { "v1/embeddings" => "embedding", "rerank" or "v1/rerank" => "rerank", _ => "chat" };
            if (entry.GuardProtocol is null)
                throw Refused("The catalog entry of the gateway has no model_info.ziarno. LiteLLM alone does not return it; see the description of LiteLlmDataClassOptions.");
            if (!MatchesDeployment(entry, selected) || (entry.Mode != mode && !(path == "v1/responses" && entry.Mode == "responses")))
                throw Refused("The deployment or revision differs from the data class register.");

            var originSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(selected.ApiBase)));
            await AssertDeploymentGuardAsync(request, path, pin, originSha, send, ct).ConfigureAwait(false);
            SetPin(request, pin, pin.ModelRevision, originSha);
            var buffer = new ArrayBufferWriter<byte>();
            using (var output = new Utf8JsonWriter(buffer))
            {
                output.WriteStartObject();
                foreach (var field in body.EnumerateObject())
                {
                    if (field.NameEquals("model")) output.WriteString("model", pin.DeploymentId);
                    else field.WriteTo(output);
                }
                output.WriteEndObject();
            }
            request.Content = JsonContent(buffer.WrittenSpan.ToArray());
            content.Dispose();
            policy.SignEgress(request, selected, rank, path, proof?.Pseudonymized?.CountReplacements(body) ?? 0);
            return (pin, policy.ClassAt(rank));
        }
        catch (Exception error) when (error is JsonException or IOException or HttpRequestException or FormatException or InvalidOperationException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw Refused("Clearance could not be confirmed before sending.");
        }
    }

    internal async Task<(LiteLlmDataClassPolicy.Deployment Deployment, string DataClass)> ConfirmCachedLocalAsync(
        string model, bool embedding, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        var rank = policy.CurrentRank();
        if (!policy.TrySelect(model, rank, out var selected) || selected.Zone != LiteLlmDataZone.Local
            || policy.ScopedKey(LiteLlmDataZone.Local) is not { } zoneKey || policy.CatalogKey is not { } catalogKey)
            throw Refused("The cache requires an allowed local route and a catalog key.");
        LiteLlmBudgetRoutingScope.RequireApproved(selected);

        using var source = new HttpRequestMessage();
        SetKey(source, zoneKey);
        await AssertZoneKeyAsync(source, selected, send, ct).ConfigureAwait(false);
        using var catalog = new HttpRequestMessage();
        SetKey(catalog, catalogKey);
        var pin = selected.Pin;
        var entry = await LiteLlmCatalogEntry.ReadAsync(send, gateway, catalog, pin.Alias, pin.DeploymentId, ct,
            allowConcreteId: true).ConfigureAwait(false);
        if (!MatchesDeployment(entry, selected) || entry.Mode != (embedding ? "embedding" : "chat"))
            throw Refused("The current revision of the cache entry was not confirmed.");
        return (selected, policy.ClassAt(rank));
    }

    private static bool MatchesDeployment(LiteLlmCatalogEntry entry, LiteLlmDataClassPolicy.Deployment selected)
    {
        var pin = selected.Pin;
        return entry.UpstreamModel == pin.UpstreamModel && entry.Revision == pin.ModelRevision
            && entry.ApiBase?.TrimEnd('/') == selected.ApiBase && entry.GatewayRelease == pin.GatewayVersion
            && entry.ConfigurationRevision == pin.ConfigurationRevision && entry.GuardProtocol == LiteLlmPinnedRequest.Protocol;
    }

    private async Task AssertZoneKeyAsync(HttpRequestMessage source, LiteLlmDataClassPolicy.Deployment selected,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(gateway, "key/info"));
        CopyAuthorization(source, request);
        using var response = await send(request, ct).ConfigureAwait(false);
        await ThrowAccessAsync(response, ct).ConfigureAwait(false);
        await ThrowLimitAsync(response, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Refused("The permissions of the zone key were not confirmed.");
        using var json = await BoundedJsonAsync(response, 65536, ct).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Object
            || !json.RootElement.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object
            || !info.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            throw Refused("The zone key has no restricted, verifiable model scope.");
        var allowed = policy.Deployments(selected.Zone).Select(d => d.Pin.DeploymentId).ToHashSet(StringComparer.Ordinal);
        var actual = models.EnumerateArray().Select(model => model.ValueKind == JsonValueKind.String ? model.GetString() : null).ToArray();
        if (!actual.Contains(selected.Pin.DeploymentId, StringComparer.Ordinal) || actual.Any(id => id is null || !allowed.Contains(id))
            || HasValue(info, "aliases") || HasValue(info, "config") || HasValue(info, "team_id") || HasValue(info, "object_permission")
            || HasValue(info, "access_groups") || HasValue(info, "allowed_routes"))
            throw Refused("The zone key allows routes outside the deployment register.");
    }

    private static bool HasValue(JsonElement info, string field) =>
        info.TryGetProperty(field, out var value) && HasValue(value);

    private static bool HasValue(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.False => false,
            JsonValueKind.Object => value.EnumerateObject().Any(property => HasValue(property.Value)),
            JsonValueKind.Array => value.GetArrayLength() > 0,
            JsonValueKind.String => !string.IsNullOrEmpty(value.GetString()),
            _ => true,
        };

    private static async Task AssertDeploymentGuardAsync(HttpRequestMessage source, string path, LiteLlmModelPin pin, string originSha,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        using var probe = new HttpRequestMessage(HttpMethod.Post, source.RequestUri);
        CopyAuthorization(source, probe);
        probe.Headers.TryAddWithoutValidation(SpendMetadataHeader, """{"ziarno_technical_request":"deployment_check"}""");
        SetPin(probe, pin, "!probe", originSha);
        var marker = "ZQA_" + Guid.NewGuid().ToString("N") + " DATA_CLASS_PROBE";
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("model", pin.DeploymentId);
            if (path == "v1/responses")
            {
                json.WriteString("input", marker);
                json.WriteNumber("max_output_tokens", 16);
                json.WriteBoolean("store", false);
            }
            else if (path == "v1/embeddings")
            {
                json.WriteStartArray("input");
                json.WriteStringValue(marker);
                json.WriteEndArray();
            }
            else if (path is "rerank" or "v1/rerank")
            {
                json.WriteString("query", marker);
                json.WriteStartArray("documents");
                json.WriteStringValue("Synthetic material.");
                json.WriteEndArray();
                json.WriteNumber("top_n", 1);
            }
            else
            {
                json.WriteStartArray("messages");
                json.WriteStartObject();
                json.WriteString("role", "user");
                json.WriteString("content", marker);
                json.WriteEndObject();
                json.WriteEndArray();
                json.WriteNumber(path == "v1/messages" ? "max_tokens" : "max_completion_tokens", 16);
            }
            json.WriteEndObject();
        }
        probe.Content = JsonContent(buffer.WrittenSpan.ToArray());
        using var response = await send(probe, ct).ConfigureAwait(false);
        await ThrowAccessAsync(response, ct).ConfigureAwait(false);
        await ThrowLimitAsync(response, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Conflict)
            throw Refused("The gateway did not confirm the deployment check on the selected protocol: it did not refuse a wrong revision with HTTP 409 ziarno_route_revision_mismatch.");
        using var envelope = await BoundedJsonAsync(response, 8192, ct).ConfigureAwait(false);
        if (envelope.RootElement.ValueKind != JsonValueKind.Object
            || !envelope.RootElement.TryGetProperty("error", out var error) || !String(error, "message", out var message)
            || !message.Contains("ziarno_route_revision_mismatch", StringComparison.Ordinal))
            throw Refused("No recognized pinning verdict from the gateway.");
    }

    internal static async Task ThrowAccessAsync(HttpResponseMessage response, CancellationToken ct, bool control = true)
    {
        if (!IsGatewayUnauthorized(response))
            return;

        using var refused = await ReadErrorEnvelopeAsync(response, control, ct).ConfigureAwait(false);
        if (AccessError(refused) is { } error)
            throw error;
    }

    internal static bool IsGatewayUnauthorized(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.Unauthorized && !response.Headers.Contains("x-litellm-model-id");

    internal static async ValueTask<LlmException?> ReadAccessErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is 0 or > MaxErrorBytes)
            return null;

        var buffer = new byte[MaxErrorBytes + 1];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: ct)
                .ConfigureAwait(false);
            return ParseAccessError(buffer, length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    internal static LlmException? ReadAccessError(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is 0 or > MaxErrorBytes)
            return null;

        var buffer = new byte[MaxErrorBytes + 1];
        try
        {
            using var stream = response.Content.ReadAsStream(ct);
            return ParseAccessError(buffer, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static LlmException? ParseAccessError(byte[] buffer, int length)
    {
        if (length is 0 or > MaxErrorBytes)
            return null;

        try
        {
            using var refused = JsonDocument.Parse(buffer.AsMemory(0, length));
            return AccessError(refused);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static LlmException? AccessError(JsonDocument? refused)
    {
        if (refused is null || refused.RootElement.ValueKind != JsonValueKind.Object
            || !refused.RootElement.TryGetProperty("error", out var error) || !String(error, "type", out var type))
            return null;

        if (type == "auth_error" && String(error, "message", out var message)
            && message.StartsWith("Authentication Error, database query failed:", StringComparison.Ordinal))
            return new LlmException(LlmErrorKind.Unavailable, "The LiteLLM gateway could not read the key's permissions.",
                statusCode: 401, providerCode: type) { ChatRecovery = ChatRecoveryMode.SameRouteOnly };

        return type is "token_not_found_in_db" or "expired_key"
            ? new LlmException(LlmErrorKind.Unauthorized, "The LiteLLM gateway rejected the key.",
                statusCode: 401, providerCode: type) { ChatRecovery = ChatRecoveryMode.Stop }
            : null;
    }

    internal static async Task ThrowLimitAsync(HttpResponseMessage response, CancellationToken ct, bool control = true)
    {
        if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests))
            return;

        using var refused = await ReadErrorEnvelopeAsync(response, control, ct).ConfigureAwait(false);
        if (refused is null || refused.RootElement.ValueKind != JsonValueKind.Object
            || !refused.RootElement.TryGetProperty("error", out var details) || !String(details, "type", out var type))
            return;

        if (type == "budget_exceeded")
            throw new LlmException(LlmErrorKind.BudgetExceeded, "The key budget for this data class is exhausted.",
                statusCode: (int)response.StatusCode) { ChatRecovery = ChatRecoveryMode.Stop };

        if (response.StatusCode == HttpStatusCode.TooManyRequests && type is ("throttling_error" or "rate_limit_exceeded")
            && (response.Headers.Contains("rate_limit_type") || response.Headers.Contains("rate_limited_by")))
        {
            var message = control ? "The LiteLLM gateway rate-limited the route check." : "The LiteLLM gateway rate-limited the call.";
            throw new LlmException(LlmErrorKind.RateLimited, message,
                statusCode: 429, providerCode: type, retryAfter: ProviderHttp.RetryAfter(response.Headers) ?? TimeSpan.FromSeconds(2))
            { ChatRecovery = ChatRecoveryMode.SameRouteOnly };
        }
    }

    private static async Task<JsonDocument?> ReadErrorEnvelopeAsync(HttpResponseMessage response, bool control, CancellationToken ct)
    {
        // Our own probe may read a bounded body. A model response of unknown length is left to its parser.
        if (!control && response.Content.Headers.ContentLength is not (>= 0 and <= MaxErrorBytes))
            return null;

        try { return await BoundedJsonAsync(response, MaxErrorBytes, ct).ConfigureAwait(false); }
        catch (JsonException) { return null; }
        catch (HttpRequestException) when (control) { throw Refused("The gateway's refusal cannot be read safely."); }
    }

    internal static void VerifySpendMetadata(HttpRequestMessage request)
    {
        if (request.Content?.Headers.Contains(SpendMetadataHeader) == true)
            throw Refused("Spend metadata belongs in the request headers.");
        if (!request.Headers.TryGetValues(SpendMetadataHeader, out var values))
            return;

        using var entries = values.GetEnumerator();
        if (!entries.MoveNext())
            return;
        var value = entries.Current;
        if (entries.MoveNext() || value.Length > MaxErrorBytes)
            throw Refused("Spend metadata must fit in a single header.");

        try
        {
            using var parsed = JsonDocument.Parse(value);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object || parsed.RootElement.TryGetProperty(ProbeMetadataField, out _))
                throw Refused("Spend metadata must not mark the call as a technical probe.");
        }
        catch (JsonException)
        {
            throw Refused("Spend metadata requires a valid JSON object.");
        }
    }

    private static async Task<JsonDocument> BoundedJsonAsync(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        await response.Content.LoadIntoBufferAsync(maxBytes, ct).ConfigureAwait(false);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
    }

    private static void CheckApprovedText(string path, JsonElement body, ClassifiedTextProof proof)
    {
        string? text = null;
        var messageProperty = path switch
        {
            "v1/chat/completions" or "v1/messages" => "messages",
            "v1/responses" => "input",
            _ => null,
        };
        if (messageProperty is not null && body.TryGetProperty(messageProperty, out var messages)
            && messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() == 1
            && String(messages[0], "role", out var role) && role == "user" && messages[0].TryGetProperty("content", out var content)
            && messages[0].EnumerateObject().Count() == 2)
        {
            if (path == "v1/chat/completions" && content.ValueKind == JsonValueKind.String) text = content.GetString();
            else if (content.ValueKind == JsonValueKind.Array && content.GetArrayLength() == 1
                && String(content[0], "type", out var type) && type == (path == "v1/responses" ? "input_text" : "text")
                && String(content[0], "text", out var single)
                && content[0].EnumerateObject().Count() == 2)
                text = single;
        }
        if (text is null || (path == "v1/responses" && (!body.TryGetProperty("store", out var store) || store.ValueKind != JsonValueKind.False))
            || !body.EnumerateObject().All(field => BoundField(path, field) || proof.Pseudonymized?.Accepts(path, field) == true)
            || AiClassificationResult.Fingerprint(text) != proof.Sha256)
            throw Refused("The cloud request differs from the approved representation of the content.");
        proof.Pseudonymized?.Check(body);
    }

    private static bool BoundField(string path, JsonProperty field) => field.Name switch
    {
        "model" => true,
        "messages" => path is "v1/chat/completions" or "v1/messages",
        "input" => path == "v1/responses",
        "store" => path == "v1/responses" && field.Value.ValueKind == JsonValueKind.False,
        "include" => path == "v1/responses" && field.Value.ValueKind == JsonValueKind.Array && field.Value.GetArrayLength() == 1
            && field.Value[0].ValueKind == JsonValueKind.String && field.Value[0].GetString() == "reasoning.encrypted_content",
        "stream" => field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "stream_options" => field.Value.ValueKind == JsonValueKind.Object && field.Value.EnumerateObject().All(
            option => option.Name == "include_usage" && option.Value.ValueKind is JsonValueKind.True or JsonValueKind.False),
        "max_tokens" or "max_completion_tokens" or "max_output_tokens" or "temperature" or "top_p" or "frequency_penalty" or "presence_penalty" =>
            field.Value.ValueKind == JsonValueKind.Number,
        "reasoning" => path == "v1/responses" && field.Value.ValueKind == JsonValueKind.Object
            && field.Value.EnumerateObject().Count() == 1 && String(field.Value, "effort", out var effort)
            && effort is "none" or "low" or "medium" or "high" or "xhigh",
        "thinking" => path == "v1/messages" && field.Value.ValueKind == JsonValueKind.Object
            && field.Value.EnumerateObject().Count() == 1 && String(field.Value, "type", out var thinking) && thinking == "disabled",
        "reasoning_effort" => field.Value.ValueKind == JsonValueKind.String
            && field.Value.GetString() is "none" or "low" or "medium" or "high" or "xhigh",
        _ => false,
    };

    private static void CopyAuthorization(HttpRequestMessage source, HttpRequestMessage request)
    {
        request.Headers.Authorization = source.Headers.Authorization;
        foreach (var header in new[] { "x-api-key", "anthropic-version" })
            if (source.Headers.TryGetValues(header, out var values))
                request.Headers.TryAddWithoutValidation(header, values);
    }

    private static void SetKey(HttpRequestMessage request, string key)
    {
        request.Headers.Authorization = new("Bearer", key);
        if (request.Headers.Remove("x-api-key")) request.Headers.TryAddWithoutValidation("x-api-key", key);
    }

    private static void SetPin(HttpRequestMessage request, LiteLlmModelPin pin, string revision, string originSha)
    {
        request.Headers.Remove(LiteLlmPinnedRequest.PinHeader);
        request.Headers.Remove(LiteLlmPinnedRequest.RevisionHeader);
        request.Headers.Remove(ApiBaseHeader);
        request.Headers.TryAddWithoutValidation(LiteLlmPinnedRequest.PinHeader, pin.DeploymentId);
        request.Headers.TryAddWithoutValidation(LiteLlmPinnedRequest.RevisionHeader,
            string.Join('/', pin.GatewayVersion, pin.ConfigurationRevision, revision));
        request.Headers.TryAddWithoutValidation(ApiBaseHeader, originSha);
    }

    private static ByteArrayContent JsonContent(byte[] bytes) =>
        new(bytes) { Headers = { ContentType = new("application/json") { CharSet = "utf-8" } } };

    private static bool String(JsonElement element, string property, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
    {
        value = element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var item)
            && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        return value is not null;
    }

    private static LlmException Refused(string reason) => LiteLlmDataClassPolicy.Refused(reason);
}
