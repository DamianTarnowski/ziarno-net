using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Counting of Gemini input tokens in Vertex: <c>…/models/{model}:countTokens</c> with the content of a regular call
/// (<see cref="GeminiRequest.Build"/>, without cache markers) — <c>contents</c>, <c>systemInstruction</c>, <c>tools</c>. Free of charge,
/// limited to 3000 requests per minute. Measured in November 2026: without tools the count equals the usage of the call (Vertex adds no
/// message overhead); with tools the endpoint skips schemas in <c>parametersJsonSchema</c> and the declaration template. Schemas compatible
/// with OpenAPI are therefore sent for counting in the <c>parameters</c> field, and the template is covered by adding
/// <see cref="UncountedTokensPerTool"/> per tool (within ±5% of usage). A schema outside OpenAPI (a type with <c>null</c> in an array,
/// <c>$ref</c>/<c>$defs</c>, <c>oneOf</c> — Vertex rejects it in <c>parameters</c> with a 400 error) stays in <c>parametersJsonSchema</c>,
/// and its tokens are added from the Gemini profile estimate. A Vertex count with tools therefore contains an estimated part
/// (<see cref="ProviderTokenCount.EstimatedTokens"/>) and is not exact.
/// <para>Gemini API: <c>models/{model}:countTokens</c> accepts the call content only in <c>generateContentRequest</c> (with a
/// <c>model</c> field; <c>generationConfig</c> at the top level gives a 400). Measured in November 2026 on gemini-3.6-flash: the count equals
/// <c>promptTokenCount</c> of the call, also with tools (107 = 107 with one tool in <c>parametersJsonSchema</c>, 26 = 26 without). The endpoint
/// counts the schemas and the declaration template, so schemas are not moved and <see cref="UncountedTokensPerTool"/> is not added.</para>
/// </summary>
internal sealed class GeminiTokenCountProvider(VertexSettings settings, GoogleAccessTokens tokens, IHttpClientFactory httpClientFactory, IChatClient? chatClient)
    : ITokenCountProvider
{
    /// <summary>generateContent body fields accepted by <c>countTokens</c> (Vertex v1 <c>CountTokensRequest</c>).</summary>
    private static readonly HashSet<string> Accepted = new(StringComparer.Ordinal) { "contents", "systemInstruction", "tools" };

    /// <summary>
    /// Tokens per function declaration that <c>countTokens</c> does not count but <c>generateContent</c> does (the declaration template).
    /// Measured in November 2026 on gemini-3.8-flash with 40 tools of an application: usage − count = 13 (1 tool), 38 (2), 93 (5), 500 (20),
    /// 1016 (40).
    /// </summary>
    internal const int UncountedTokensPerTool = 25;

    public async Task<ProviderTokenCount> CountInputTokensAsync(IReadOnlyList<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken)
    {
        var model = options.ModelId!;
        var body = settings.IsGeminiApi
            ? GeminiApiBody(messages, options, settings, chatClient)
            : Body(messages, options, settings.ProviderName, chatClient, out _);
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = await settings.CreateRequestAsync(tokens, settings.ModelUri(model, "countTokens"), body.ToJsonString(), cancellationToken)
            .ConfigureAwait(false);
        using var response = await ProviderHttp.SendAsync(http, request, settings.HeadersTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        string payload;
        try
        {
            payload = await ProviderHttp.ReadStringAsync(response, settings.HeadersTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException) when (!response.IsSuccessStatusCode)
        {
            payload = "";
        }

        if (!response.IsSuccessStatusCode)
        {
            throw GoogleErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, model);
        }

        var counted = Parse(payload, settings.ProviderName, model);
        var estimated = settings.IsGeminiApi ? 0 : (UncountedTokensPerTool * CountDeclarations(body)) + EstimatedSchemaTokens(body);
        return new(counted + estimated, estimated);
    }

    private static int CountDeclarations(JsonObject body) => Declarations(body).Count();

    /// <summary>
    /// Counting body for the Gemini API: <c>{"generateContentRequest":{"model":"models/…", contents, systemInstruction, tools}}</c> —
    /// the same fields as in Vertex (no declarations in NONE mode); schemas stay in <c>parametersJsonSchema</c> (the endpoint counts them).
    /// </summary>
    internal static JsonObject GeminiApiBody(IReadOnlyList<ChatMessage> messages, ChatOptions options, VertexSettings settings, IChatClient? client)
    {
        var body = GeminiRequest.Build(messages, options, settings.ProviderName, client);
        GeminiContextCache.StripMarkers(body);
        GeminiRequest.AdaptForGeminiApi(body, settings.ProviderName);
        if (body["toolConfig"]?["functionCallingConfig"]?["mode"] is JsonValue mode && mode.TryGetValue<string>(out var value) && value == "NONE")
        {
            body.Remove("tools");
        }

        foreach (var key in body.Select(p => p.Key).Where(k => !Accepted.Contains(k)).ToList())
        {
            body.Remove(key);
        }

        var request = new JsonObject { ["model"] = settings.ModelResource(options.ModelId!) };
        foreach (var key in body.Select(p => p.Key).ToList())
        {
            var field = body[key];
            body.Remove(key);
            request[key] = field;
        }

        return new JsonObject { ["generateContentRequest"] = request };
    }

    /// <summary>Schemas the endpoint does not count (left in <c>parametersJsonSchema</c>): Gemini profile estimate with the tool multiplier.</summary>
    internal static long EstimatedSchemaTokens(JsonObject body)
    {
        var profile = Tokens.TokenProfile.Gemini;
        var estimator = Tokens.TokenEstimator.ForProviderType(GoogleProvider.VertexType);
        long tokens = 0;
        foreach (var declaration in Declarations(body))
        {
            if (declaration["parametersJsonSchema"] is { } schema)
            {
                tokens += (long)Math.Ceiling(estimator.EstimateText(schema.ToJsonString()) * profile.ToolTextScale);
            }
        }

        return tokens;
    }

    private static IEnumerable<JsonObject> Declarations(JsonObject body) =>
        body["tools"] is JsonArray tools
            ? tools.OfType<JsonObject>().Select(t => t["functionDeclarations"]).OfType<JsonArray>().SelectMany(d => d).OfType<JsonObject>()
            : [];

    /// <summary>
    /// Whether the schema can be sent in the <c>parameters</c> field (OpenAPI 3.0 in Vertex): no types in an array (as of November 2026
    /// <c>["string","null"]</c> → 400 "Proto field is not repeating"), no keywords starting with <c>$</c> (<c>$ref</c>, <c>$defs</c>,
    /// <c>$schema</c>), no <c>enum</c> of anything but texts and no compositions missing from the Vertex <c>Schema</c>. <c>additionalProperties</c> and <c>anyOf</c> are accepted.
    /// A property may be called like a keyword, except for names starting with <c>$</c>, which have not been tried in this field.
    /// </summary>
    internal static bool FitsOpenApiSchema(JsonNode? node) => node switch
    {
        JsonObject obj => obj.All(p => !p.Key.StartsWith('$') && !UnsupportedKeywords.Contains(p.Key)
            && !(p.Key == "type" && p.Value is JsonArray)
            && !(p.Key == "enum" && p.Value is JsonArray values && values.Any(v => v?.GetValueKind() != JsonValueKind.String))
            && (p.Key is "enum" or "required" or "example" or "default"
                || (p.Key == "properties" && p.Value is JsonObject fields ? fields.All(f => !f.Key.StartsWith('$') && FitsOpenApiSchema(f.Value)) : FitsOpenApiSchema(p.Value)))),
        JsonArray array => array.All(FitsOpenApiSchema),
        _ => true,
    };

    private static readonly HashSet<string> UnsupportedKeywords = new(StringComparer.Ordinal)
    {
        "oneOf", "allOf", "not", "const", "if", "then", "else", "patternProperties", "dependentSchemas", "prefixItems", "definitions",
    };

    /// <summary>
    /// Counting request body: the body of a regular call without cache markers and without fields the endpoint does not accept;
    /// <paramref name="declarations"/> — function declarations that end up in the prompt.
    /// </summary>
    internal static JsonObject Body(IReadOnlyList<ChatMessage> messages, ChatOptions options, string providerName, IChatClient? client, out int declarations)
    {
        var body = GeminiRequest.Build(messages, options, providerName, client);
        GeminiContextCache.StripMarkers(body);

        // NONE mode (e.g. the last round after the tool limit): Vertex does not put declarations into the prompt. Measured in November 2026:
        // a call with 5 tools in NONE mode uses 12 tokens, the same as without tools.
        if (body["toolConfig"]?["functionCallingConfig"]?["mode"] is JsonValue mode && mode.TryGetValue<string>(out var value) && value == "NONE")
        {
            body.Remove("tools");
        }

        foreach (var key in body.Select(p => p.Key).Where(k => !Accepted.Contains(k)).ToList())
        {
            body.Remove(key);
        }

        // countTokens skips schemas in parametersJsonSchema (November 2026: 10 tools — 1796 tokens against 3358 in the usage of the call),
        // but counts the same schema in the parameters field (3139); generateContent counts both fields the same way.
        declarations = 0;
        foreach (var declaration in Declarations(body))
        {
            declarations++;
            if (declaration["parametersJsonSchema"] is { } schema && FitsOpenApiSchema(schema))
            {
                declaration.Remove("parametersJsonSchema");
                declaration["parameters"] = schema;
            }
        }

        return body;
    }

    /// <summary>Response <c>{"totalTokens":N,"totalBillableCharacters":…,"promptTokensDetails":[…]}</c>.</summary>
    internal static long Parse(string payload, string provider, string model)
    {
        return ProviderHttp.ParseJson(payload, provider, model, root =>
            root.TryGetProperty("totalTokens", out var tokens) && tokens.TryGetInt64(out var count)
                ? count
                : throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): countTokens response without a token count.", provider, model));
    }
}
