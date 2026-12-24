using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Ziarno.Providers;

internal sealed partial class LiteLlmPinnedRequest(
    LiteLlmModelPin pin, LiteLlmTaskApproval? approval, string adapterModel, string task, Uri gateway)
{
    internal const string Protocol = "attempt-v1";
    internal const string RevisionHeader = "x-ziarno-route-revision";
    internal const string PinHeader = "x-ziarno-deployment-pin";
    private static readonly HttpRequestOptionsKey<object> Diagnostic = new("ziarno.litellm.revision-diagnostic");
    private static readonly object DiagnosticIdentity = new();

    internal static bool IsOwnDiagnostic(HttpRequestMessage request) =>
        request.Options.TryGetValue(Diagnostic, out var value) && ReferenceEquals(value, DiagnosticIdentity);

    // The configuration is loaded together with the route, before entering the operation scope.
    private readonly string _alias = pin.Alias;
    private readonly string _deployment = pin.DeploymentId;
    private readonly string _upstreamModel = pin.UpstreamModel;
    private readonly string _modelRevision = pin.ModelRevision;
    private readonly string _gatewayVersion = pin.GatewayVersion;
    private readonly string _configurationRevision = pin.ConfigurationRevision;
    private readonly LiteLlmTaskApproval? _approval = Copy(approval);

    internal bool Matches(LiteLlmModelPin? candidate, LiteLlmTaskApproval? requirements) =>
        candidate is not null && requirements is not null && _approval is not null
        && (candidate.Alias, candidate.DeploymentId, candidate.UpstreamModel, candidate.ModelRevision,
            candidate.GatewayVersion, candidate.ConfigurationRevision)
            == (_alias, _deployment, _upstreamModel, _modelRevision, _gatewayVersion, _configurationRevision)
        && (requirements.PromptSha256, requirements.RequiresImages, requirements.RequiresTools, requirements.RequiresJsonSchema,
            requirements.RequiredInputCapacity, requirements.RequiresExplicitStreamFilterVerdict, requirements.StreamFilterEvidenceScope)
            == (_approval.PromptSha256, _approval.RequiresImages, _approval.RequiresTools, _approval.RequiresJsonSchema,
                _approval.RequiredInputCapacity, _approval.RequiresExplicitStreamFilterVerdict, _approval.StreamFilterEvidenceScope);

    internal async Task CheckAtStartupAsync(HttpClient client, string? key, CancellationToken ct)
    {
        if (_approval is not { } requirements) return;
        using var request = new HttpRequestMessage();
        if (!string.IsNullOrEmpty(key))
            request.Headers.Authorization = new("Bearer", key);
        var catalog = await LiteLlmCatalogEntry.ReadAsync(
            (outgoing, token) => client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, token),
            gateway, request, _alias, _deployment, ct).ConfigureAwait(false);
        CheckCatalog(catalog, requirements);
    }

    internal async Task<Receipt> PrepareAsync(
        HttpRequestMessage request,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            if (request.RequestUri is not { IsAbsoluteUri: true } address || !AtGateway(address)
                || request.Method != HttpMethod.Post || request.Content is not { } content
                || content.Headers.ContentEncoding.Count != 0
                || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                || content.Headers.ContentType?.CharSet is { } charset && !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
                throw Refused("The call does not use an allowed JSON address of the gateway.");

            var path = gateway.MakeRelativeUri(address).OriginalString;
            if (path is not ("v1/chat/completions" or "v1/responses" or "v1/messages"))
                throw Refused("Revision pinning has not been measured for this HTTP route.");

            CheckAuthorization(request);
            using var document = JsonDocument.Parse(await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var body = document.RootElement;
            RequireUniqueKeys(body);
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("model", out var selected)
                || selected.ValueKind != JsonValueKind.String || selected.GetString() != adapterModel
                || body.EnumerateObject().Any(p => !FieldsFor(path).Contains(p.Name)))
                throw Refused("Ambiguous model or additional routing in the request to LiteLLM.");

            if (body.TryGetProperty("stream", out var stream) && stream.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Refused("The stream flag must be a Boolean.");
            var wantsStream = stream.ValueKind == JsonValueKind.True || body.TryGetProperty("stream_options", out _)
                || request.Headers.Accept.Any(value => value.MediaType == "text/event-stream");
            if (path == "v1/responses" && !IsStateless(body))
                throw Refused("Pinned Responses requires a stateless request.");

            var promptSha = PromptSha256(path, body);
            if (_approval is not { } requirements || !string.Equals(promptSha, requirements.PromptSha256, StringComparison.OrdinalIgnoreCase))
                throw Refused("The prompt has not been approved for this route.");

            var catalog = await LiteLlmCatalogEntry.ReadAsync(send, gateway, request, _alias, _deployment, ct).ConfigureAwait(false);
            CheckCatalog(catalog, requirements);
            CheckRequestedCapabilities(body, catalog);

            if (requirements.RequiresExplicitStreamFilterVerdict && wantsStream)
            {
                var scope = await LiteLlmCatalogEntry.KeyScopeAsync(send, gateway, request, _gatewayVersion,
                    _configurationRevision, _deployment, ct).ConfigureAwait(false);
                if (!string.Equals(scope, requirements.StreamFilterEvidenceScope, StringComparison.OrdinalIgnoreCase))
                    throw Refused("There is no current evidence of an explicit filter verdict for the application key.");
            }

            var receipt = new Receipt(_deployment, _modelRevision, _alias, _gatewayVersion, _configurationRevision, _upstreamModel, promptSha);
            if (!AgentStepPin.Observe(task, receipt))
                throw Refused("The durable run started on a different LiteLLM revision.");
            if (!AiOperationScope.PinLiteLlmRevision(task, receipt.Fingerprint))
                throw Refused("The AI operation started on a different revision.");

            await CheckGuardAsync(request, path, send, ct).ConfigureAwait(false);

            var data = new ArrayBufferWriter<byte>();
            using (var json = new Utf8JsonWriter(data))
            {
                json.WriteStartObject();
                foreach (var property in body.EnumerateObject())
                {
                    if (property.NameEquals("model")) json.WriteString("model", _deployment);
                    else property.WriteTo(json);
                }
                json.WriteEndObject();
            }

            var replacement = new ByteArrayContent(data.WrittenSpan.ToArray());
            replacement.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
            request.Content = replacement;
            content.Dispose();

            request.Headers.Remove(PinHeader);
            request.Headers.Remove(RevisionHeader);
            request.Headers.TryAddWithoutValidation(PinHeader, _deployment);
            request.Headers.TryAddWithoutValidation(RevisionHeader, string.Join('/', _gatewayVersion, _configurationRevision, _modelRevision));
            return receipt;
        }
        catch (LlmException error)
        {
            LogChanged(logger, task, _alias, error.Message);
            throw;
        }
        catch (Exception error) when (error is JsonException or HttpRequestException or IOException or FormatException
                                      || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            LogChanged(logger, task, _alias, "The pin could not be confirmed.");
            throw Refused("The LiteLLM pin could not be confirmed.");
        }
    }

    internal void CheckCatalog(LiteLlmCatalogEntry entry, LiteLlmTaskApproval requirements)
    {
        if (entry.UpstreamModel != _upstreamModel || entry.Revision != _modelRevision
            || entry.GatewayRelease != _gatewayVersion || entry.ConfigurationRevision != _configurationRevision
            || entry.GuardProtocol != Protocol || entry.Mode is not ("chat" or "responses"))
            throw Refused("The revision, model or configuration behind the LiteLLM alias has changed.");

        if (requirements.RequiresImages && !entry.Vision
            || requirements.RequiresTools && !entry.Tools
            || requirements.RequiresJsonSchema && !entry.JsonSchema
            || requirements.RequiredInputCapacity is { } capacity && !(entry.InputCapacity >= capacity))
            throw Refused("The LiteLLM deployment does not meet the task requirements.");
    }

    private static void CheckRequestedCapabilities(JsonElement body, LiteLlmCatalogEntry catalog)
    {
        var tools = body.TryGetProperty("tools", out var declarations) && declarations is { ValueKind: JsonValueKind.Array }
            && declarations.GetArrayLength() > 0;
        var schema = body.TryGetProperty("response_format", out var format) && FormatIsSchema(format)
            || body.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.Object
            && text.TryGetProperty("format", out var responseFormat) && FormatIsSchema(responseFormat)
            || body.TryGetProperty("output_config", out var config) && config.ValueKind == JsonValueKind.Object
            && config.TryGetProperty("format", out var outputFormat) && FormatIsSchema(outputFormat);
        if (tools && !catalog.Tools || schema && !catalog.JsonSchema
            || !catalog.Vision && (HasImage(body, "messages") || HasImage(body, "input")))
            throw Refused("The request contains a feature that the pinned LiteLLM deployment does not support.");
    }

    private static bool FormatIsSchema(JsonElement format) => format.ValueKind == JsonValueKind.Object
        && format.TryGetProperty("type", out var tag) && tag.ValueKind == JsonValueKind.String
        && tag.GetString() is "json_schema";

    private static bool HasImage(JsonElement body, string field) =>
        body.TryGetProperty(field, out var messages) && messages.ValueKind == JsonValueKind.Array
        && messages.EnumerateArray().Any(message => message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array
            && parts.EnumerateArray().Any(part => part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out var tag)
                && tag.ValueKind == JsonValueKind.String && tag.GetString() is "input_image" or "image_url" or "image"));

    private async Task CheckGuardAsync(HttpRequestMessage source, string path,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        // The probe does not take over the content, context or attribution headers of the actual request.
        // Its deliberately wrong condition must be rejected by the code that checks the selected deployment.
        using var probe = new HttpRequestMessage(HttpMethod.Post, source.RequestUri);
        probe.Options.Set(Diagnostic, DiagnosticIdentity);
        probe.Options.Set(LiteLlmReliabilityHandler.CatalogProbe, true);
        probe.Headers.Authorization = source.Headers.Authorization;
        foreach (var header in new[] { "x-api-key", "anthropic-version" })
            if (source.Headers.TryGetValues(header, out var values))
                probe.Headers.TryAddWithoutValidation(header, values);
        probe.Headers.TryAddWithoutValidation(PinHeader, _deployment);
        probe.Headers.TryAddWithoutValidation(RevisionHeader, string.Join('/', _gatewayVersion, _configurationRevision, "!probe"));

        var buffer = new ArrayBufferWriter<byte>();
        var text = "ZQA_" + Guid.NewGuid().ToString("N") + " ROUTE_PROBE. Reply with OK only.";
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("model", _deployment);
            if (path == "v1/responses")
            {
                json.WriteString("input", text);
                json.WriteNumber("max_output_tokens", 16);
                json.WriteBoolean("store", false);
            }
            else
            {
                json.WriteStartArray("messages");
                json.WriteStartObject();
                json.WriteString("role", "user");
                json.WriteString("content", text);
                json.WriteEndObject();
                json.WriteEndArray();
                json.WriteNumber(path == "v1/messages" ? "max_tokens" : "max_completion_tokens", 16);
            }
            json.WriteEndObject();
        }
        probe.Content = new ByteArrayContent(buffer.WrittenSpan.ToArray());
        probe.Content.Headers.ContentType = new("application/json");
        using var response = await send(probe, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Conflict)
            throw Refused("The gateway did not confirm the revision check before sending.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = new byte[8193];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
        }
        if (length == bytes.Length)
            throw Refused("The gateway returned an overlong revision check verdict.");

        using var error = JsonDocument.Parse(bytes.AsMemory(0, length));
        if (!error.RootElement.TryGetProperty("error", out var detail) || detail.ValueKind != JsonValueKind.Object
            || !detail.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String
            || message.GetString()?.Contains("ziarno_route_revision_mismatch", StringComparison.Ordinal) != true)
            throw Refused("The gateway returned an unknown revision check verdict.");
    }

    internal static string PromptSha256(string path, JsonElement request)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("path", path);
            foreach (var field in new[] { "instructions", "system", "tools", "response_format", "text", "output_config" })
            {
                if (request.TryGetProperty(field, out var instructions) && instructions.ValueKind != JsonValueKind.Null)
                {
                    json.WritePropertyName(field);
                    LiteLlmCatalogEntry.Canonical(json, instructions);
                }
            }
            json.WriteStartArray("messages");
            var fieldName = path == "v1/responses" ? "input" : "messages";
            if (request.TryGetProperty(fieldName, out var messages) && messages.ValueKind == JsonValueKind.Array)
            {
                foreach (var (message, index) in messages.EnumerateArray().Select((entry, pos) => (entry, pos)))
                {
                    if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("role", out var role)
                        && role.ValueKind == JsonValueKind.String && IsInstructionRole(role.GetString()))
                    {
                        json.WriteStartArray();
                        json.WriteNumberValue(index);
                        LiteLlmCatalogEntry.Canonical(json, message);
                        json.WriteEndArray();
                    }
                }
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static bool IsInstructionRole(string? value) =>
        string.Equals(value, "system", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "developer", StringComparison.OrdinalIgnoreCase);

    internal static void RequireUniqueKeys(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw Refused("The LiteLLM request contains a duplicate JSON field name.");
                RequireUniqueKeys(field.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) RequireUniqueKeys(item);
        }
    }

    internal static async Task CheckIsolatedHistoryAsync(HttpRequestMessage request, LiteLlmOnlyPolicy gateway, CancellationToken ct)
    {
        if (request.RequestUri is not { } address || request.Content is not { } content
            || content.Headers.ContentEncoding.Count != 0
            || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw Refused("Isolated history requires an explicit JSON request to LiteLLM.");

        var path = gateway.Gateway.MakeRelativeUri(address).OriginalString;
        if (path is not ("v1/chat/completions" or "v1/responses" or "v1/messages"))
            throw Refused("Isolated history has not been measured for this model route.");

        try
        {
            using var json = JsonDocument.Parse(await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var body = json.RootElement;
            if (body.ValueKind != JsonValueKind.Object)
                throw Refused("An isolated run requires a JSON object.");
            RequireUniqueKeys(body);
            if (body.EnumerateObject().Any(field => !FieldsFor(path).Contains(field.Name)
                    && !(field.Name == "store" && field.Value.ValueKind == JsonValueKind.False))
                || (path == "v1/responses" && !IsStateless(body)))
                throw Refused("An isolated run requires a request that neither creates nor reads a model session.");
        }
        catch (JsonException)
        {
            throw Refused("The isolated run received an unrecognized request body.");
        }
    }

    private static bool IsStateless(JsonElement body) =>
        body.TryGetProperty("store", out var store) && store.ValueKind == JsonValueKind.False
        && (!body.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Array
            || !input.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String
                && kind.GetString()?.Equals("item_reference", StringComparison.OrdinalIgnoreCase) == true));

    private static void CheckAuthorization(HttpRequestMessage request)
    {
        var bearer = request.Headers.TryGetValues("Authorization", out var bearerValues) ? bearerValues.ToArray() : [];
        var apiKey = request.Headers.TryGetValues("x-api-key", out var apiKeyValues) ? apiKeyValues.ToArray() : [];
        if (bearer.Length + apiKey.Length != 1
            || LiteLlmCatalogEntry.Authorization(request)?.Parameter is not { Length: > 0 and <= 4096 } credential
            || credential.Any(char.IsWhiteSpace) || request.Headers.Host is not null
            || request.Headers.Any(header => AlternateHeaders.Contains(header.Key)
                || header.Key.StartsWith("x-litellm-", StringComparison.OrdinalIgnoreCase) && !LiteLlmHeaders.Contains(header.Key)))
            throw Refused("A pinned route requires a single application key and recognized headers.");
    }

    internal static bool IsRevisionPart(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static Uri? Origin(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var address) || !(address.Scheme == "https" || address is { Scheme: "http", IsLoopback: true })
            || address.UserInfo.Length != 0 || !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
            return null;
        var path = address.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.Ordinal)) path = path[..^3];
        return new(address.GetLeftPart(UriPartial.Authority) + path + "/", UriKind.Absolute);
    }

    private bool AtGateway(Uri address) =>
        string.Equals(gateway.GetLeftPart(UriPartial.Authority), address.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
        && address.AbsolutePath.StartsWith(gateway.AbsolutePath, StringComparison.Ordinal)
        && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0;

    private static LiteLlmTaskApproval? Copy(LiteLlmTaskApproval? value) => value is null ? null : new()
    {
        PromptSha256 = value.PromptSha256,
        RequiresImages = value.RequiresImages,
        RequiresJsonSchema = value.RequiresJsonSchema,
        RequiresTools = value.RequiresTools,
        RequiredInputCapacity = value.RequiredInputCapacity,
        RequiresExplicitStreamFilterVerdict = value.RequiresExplicitStreamFilterVerdict,
        StreamFilterEvidenceScope = value.StreamFilterEvidenceScope,
    };

    private static LlmException Refused(string reason) => LiteLlmCatalogEntry.Refused(reason);

    internal static HashSet<string> FieldsFor(string path) => path switch
    {
        "v1/responses" => ResponsesFields,
        "v1/messages" => MessagesFields,
        _ => ChatFields,
    };

    private static readonly string[] CommonFields = ["model", "stream", "tools", "tool_choice", "temperature", "top_p"];
    private static readonly HashSet<string> ChatFields =
    [
        .. CommonFields, "messages", "stream_options", "max_tokens", "max_completion_tokens", "stop", "seed", "parallel_tool_calls",
        "frequency_penalty", "presence_penalty", "response_format", "reasoning_effort", "reasoning", "top_k", "thinking_blocks",
        "reasoning_details",
    ];
    private static readonly HashSet<string> ResponsesFields =
    [
        .. CommonFields, "input", "instructions", "store", "include", "max_output_tokens", "parallel_tool_calls", "reasoning", "text",
    ];
    private static readonly HashSet<string> MessagesFields =
    [
        .. CommonFields, "messages", "system", "max_tokens", "stop_sequences", "thinking", "output_config", "speed",
    ];
    private static readonly HashSet<string> AlternateHeaders = new(StringComparer.OrdinalIgnoreCase)
    { "x-litellm-api-key", "api-key", "x-goog-api-key", "proxy-authorization", "x-forwarded-host", "x-original-host" };
    private static readonly HashSet<string> LiteLlmHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "x-litellm-end-user-id", "x-litellm-tags", "x-litellm-trace-id", "x-litellm-spend-logs-metadata",
        "x-litellm-include-cost-in-streaming-usage",
    };

    [LoggerMessage(Level = LogLevel.Warning, EventName = "model.alias.changed", Message = "Task {Task}, alias {Alias}. {Reason}")]
    private static partial void LogChanged(ILogger logger, string task, string alias, string reason);

    internal sealed record Receipt(string DeploymentId, string ModelRevision, string Alias, string GatewayVersion, string ConfigurationRevision,
        string UpstreamModel, string PromptSha256)
    {
        internal string Fingerprint => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join('\n', DeploymentId, ModelRevision, Alias, GatewayVersion, ConfigurationRevision, UpstreamModel, PromptSha256))));
    }

    internal sealed class AgentStepPin : IDisposable
    {
        private static readonly AsyncLocal<AgentStepPin?> Current = new();
        private static readonly Lock Gate = new();
        private readonly AgentStepPin? _previous;
        private readonly bool _isolateHistory;
        private readonly string _task;
        private readonly string? _previousFingerprint;
        private Receipt? _receipt;
        private int _disposed;

        internal AgentStepPin(string task, string? previousFingerprint, bool isolateHistory = false)
        {
            _task = task;
            _previousFingerprint = previousFingerprint;
            _previous = Current.Value;
            _isolateHistory = isolateHistory;
            Current.Value = this;
        }

        internal static bool RequiresIsolatedHistory
        {
            get
            {
                for (var scope = Current.Value; scope is not null; scope = scope._previous)
                    if (scope._isolateHistory) return true;
                return false;
            }
        }

        internal static Agents.AgentRunLiteLlmRevision? ReadReceipt(string task)
        {
            lock (Gate)
                return ForTask(task).FirstOrDefault(scope => scope._receipt is not null)?._receipt is { } receipt
                    ? new(receipt.DeploymentId, receipt.ModelRevision, receipt.PromptSha256, receipt.Fingerprint) : null;
        }

        internal static bool Required(string task)
        {
            lock (Gate)
                return ForTask(task).Any(scope => scope._previousFingerprint is not null || scope._receipt is not null);
        }

        internal static bool Observe(string task, Receipt receipt)
        {
            lock (Gate)
            {
                var scopes = ForTask(task).ToArray();
                if (scopes.Length == 0) return true;
                var fingerprint = receipt.Fingerprint;
                if (scopes.Any(scope => (scope._previousFingerprint ?? scope._receipt?.Fingerprint) is { } expected
                    && expected != fingerprint)) return false;
                foreach (var scope in scopes) scope._receipt = receipt;
                return true;
            }
        }

        private static IEnumerable<AgentStepPin> ForTask(string task)
        {
            for (var scope = Current.Value; scope is not null; scope = scope._previous)
                if (Volatile.Read(ref scope._disposed) == 0 && string.Equals(scope._task, task, StringComparison.OrdinalIgnoreCase))
                    yield return scope;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0 || !ReferenceEquals(Current.Value, this)) return;
            var scope = _previous;
            while (scope is not null && Volatile.Read(ref scope._disposed) != 0) scope = scope._previous;
            Current.Value = scope;
        }
    }
}
