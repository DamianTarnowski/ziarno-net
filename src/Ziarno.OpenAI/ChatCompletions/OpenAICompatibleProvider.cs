using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Provider of type <c>OpenAICompatible</c> — chat on the classic <c>POST {Endpoint}/chat/completions</c>: OpenRouter and
/// OpenAI-compatible servers (Ollama <c>/v1</c>, vLLM, llama.cpp, LM Studio, as well as xAI, Mistral, DeepSeek, Groq). Chat only: no
/// embeddings, speech, images, batches or provider-side token counting. Registered by the same <c>AddOpenAI()</c>.
/// <para><c>Endpoint</c> (required) — base address with the API version, e.g. <c>https://openrouter.ai/api/v1</c> or
/// <c>http://localhost:11434/v1</c>. <c>ApiKey</c> is sent as <c>Authorization: Bearer</c>.</para>
/// <para>Settings (<c>Providers:x:Settings</c>):</para>
/// <list type="bullet">
/// <item><c>RequireApiKey</c> (true) — a missing key is a configuration error; false for local servers without a key,</item>
/// <item><c>Header.&lt;Name&gt;</c> — an additional header of every request (OpenRouter: <c>Header.HTTP-Referer</c>,
/// <c>Header.X-Title</c>); it cannot be used for <c>Authorization</c>,</item>
/// <item><c>StructuredOutput</c> (<c>JsonSchema</c>) — response schema: <c>JsonSchema</c> (<c>response_format: json_schema</c>),
/// <c>JsonObject</c> (<c>json_object</c> + the schema in an instruction) or <c>Instructions</c> (the instruction alone, for servers without
/// <c>response_format</c>),</item>
/// <item><c>StrictSchemas</c> (true), <c>StrictTools</c> (false) — strict mode of the response schema and of tools,</item>
/// <item><c>Reasoning</c> (<c>Auto</c>) — how to send the reasoning level: <c>Effort</c> (<c>reasoning_effort</c>), <c>Object</c>
/// (OpenRouter <c>reasoning: {effort}</c>), <c>None</c> (not at all); <c>Auto</c> — <c>Object</c> for openrouter.ai, otherwise
/// <c>Effort</c>,</item>
/// <item><c>MaxTokensParameter</c> (<c>max_tokens</c>) — name of the output limit (<c>max_completion_tokens</c> for servers that
/// reject the old name),</item>
/// <item><c>StreamUsage</c> (true) — <c>stream_options.include_usage</c> in a stream (without it many servers do not report usage),</item>
/// <item><c>ThinkingBlockRevision</c> — identifier of the pinned deployment for replaying signed Claude blocks,</item>
/// <item><c>ForwardCacheBreakpoints</c> (false) — sends the cache breakpoints marked by the application in messages,</item>
/// <item><c>InlinePdfFiles</c> (false) — sends a PDF from <c>DataContent</c> as a part of the user message,</item>
/// <item><c>ExtraBody</c> — JSON object merged into every request (e.g. <c>{"provider":{"order":["anthropic"]}}</c> with OpenRouter),</item>
/// <item><c>LiteLlmErrors</c> (Header) — errors are read as errors of a LiteLLM gateway when the answer has its version header (an exhausted
/// budget is then <see cref="LlmErrorKind.BudgetExceeded"/>); <c>Always</c> for an endpoint known to be a gateway, <c>Off</c> for never,</item>
/// <item><c>PrivateNetwork</c> (<c>false</c>) — transport only within a private network, with DNS pinning and without redirects or proxies,</item>
/// <item><c>HeadersTimeoutSeconds</c> (120), <c>StreamIdleTimeoutSeconds</c> (300) — stream timeouts.</item>
/// </list>
/// <para>The cost from the response (OpenRouter <c>usage.cost</c>) goes into usage as <see cref="ZiarnoKeys.ProviderCostNanos"/>;
/// it is used instead of the rates with <c>Models:x:Pricing:UseProviderCost: true</c>.</para>
/// </summary>
public sealed class OpenAICompatibleProvider : IZiarnoProvider
{
    /// <summary>Provider type in the configuration.</summary>
    public const string Type = "OpenAICompatible";

    public IReadOnlyCollection<string> Types { get; } = [Type];

    public IEnumerable<string> Validate(string name, ProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Endpoint))
        {
            yield return "no Endpoint — the API base address with the version (e.g. https://openrouter.ai/api/v1, http://localhost:11434/v1).";
        }
        else if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            yield return $"Endpoint \"{options.Endpoint}\" is not an HTTP(S) address.";
        }
        else if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            // The chat/completions path is appended to the base address, so a query and a fragment would be lost.
            yield return "Endpoint must not have a ?query or #fragment part — the key goes in ApiKey, headers in Settings:Header.<Name>.";
        }

        foreach (var (key, value) in options.Settings)
        {
            if (!key.StartsWith(ChatCompletionsSettings.HeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var header = key[ChatCompletionsSettings.HeaderPrefix.Length..];
            if (header.Length == 0 || header.Any(c => c <= ' ' || c >= 127 || "\"(),/:;<=>?@[\\]{}".Contains(c)))
            {
                yield return $"Settings:{key} — \"{header}\" is not an HTTP header name.";
            }
            else if (ChatCompletionsSettings.IsReservedHeader(header))
            {
                yield return $"Settings:{key} — the {header} header cannot be set here (the key goes in ApiKey, Ziarno sets the content type).";
            }
            else if (value.Any(c => (c < ' ' && c != '\t') || c >= 127))
            {
                // HttpClient rejects non-ASCII values and control characters when sending; better to fail at startup than in every call.
                yield return $"Settings:{key} — a header value may contain only ASCII characters without control characters (no accented letters or new lines).";
            }
        }

        if (Setting(options, "StructuredOutput") is { } structured && !Enum.TryParse<StructuredOutputMode>(structured, ignoreCase: true, out _))
        {
            yield return $"Settings:StructuredOutput \"{structured}\" — allowed: JsonSchema, JsonObject, Instructions.";
        }

        if (Setting(options, "Reasoning") is { } reasoning && !Enum.TryParse<ReasoningParameterMode>(reasoning, ignoreCase: true, out _))
        {
            yield return $"Settings:Reasoning \"{reasoning}\" — allowed: Auto, Effort, Object, None.";
        }

        if (Setting(options, "MaxTokensParameter") is { } maxTokens && maxTokens is not ("max_tokens" or "max_completion_tokens"))
        {
            yield return $"Settings:MaxTokensParameter \"{maxTokens}\" — allowed: max_tokens, max_completion_tokens.";
        }

        if (Setting(options, "ExtraBody") is { } extra && ChatCompletionsSettings.ParseExtraBody(extra) is null)
        {
            yield return "Settings:ExtraBody must be a JSON object (e.g. {\"provider\":{\"order\":[\"anthropic\"]}}).";
        }

        if (Setting(options, "LiteLlmErrors") is { } gateway && !ChatCompletionsSettings.TryErrorMode(gateway, out _))
            yield return "Settings:LiteLlmErrors accepts Off, Header or Always.";

        foreach (var flag in (string[])["RequireApiKey", "StrictSchemas", "StrictTools", "StreamUsage", "ForwardCacheBreakpoints", "InlinePdfFiles"])
        {
            if (Setting(options, flag) is { } text && !bool.TryParse(text, out _))
            {
                yield return $"Settings:{flag} \"{text}\" — allowed: true, false.";
            }
        }
    }

    // The key is checked separately from the structure: with FailOnMissingCredentials = false a missing key disables only this provider's
    // models. A local server without a key sets RequireApiKey: false explicitly; otherwise a forgotten OpenRouter key would give a 401 on
    // the first chat call.
    public IEnumerable<string> ValidateCredentials(string name, ProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var required = !(Setting(options, "RequireApiKey") is { } text && bool.TryParse(text, out var parsed) && !parsed);
        if (required && string.IsNullOrWhiteSpace(options.ApiKey))
        {
            yield return $"no ApiKey — set it in user-secrets or in the environment variable Ziarno__Providers__{name}__ApiKey "
                + "(local server without a key: Settings:RequireApiKey = false).";
        }
    }

    public IChatClient CreateChatClient(ProviderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new ChatCompletionsChatClient(ChatCompletionsSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>());
    }

    public ModelCapabilityProfile? GetChatModelCapabilities(ProviderOptions options, string modelId, DateTimeOffset? asOf = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.Equals(options.Type, Type, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var strictTools = Setting(options, "StrictTools") is { } strictRaw
            && bool.TryParse(strictRaw, out var strictParsed)
            && strictParsed;
        var reasoningDisabled = string.Equals(Setting(options, "Reasoning"), "None", StringComparison.OrdinalIgnoreCase);

        return new ModelCapabilityProfile
        {
            ProviderType = Type,
            ModelId = modelId.Trim(),
            SupportsReasoning = !reasoningDisabled,
            SupportsMaxEffort = false,
            SupportsExtraHighEffort = !reasoningDisabled,
            SupportsMinimalThinking = !reasoningDisabled,
            MinReasoning = null,
            SupportsRefusalFallback = false,
            SupportsFastSpeed = false,
            RequiresFastSpeedBeta = false,
            SupportsPreservedThinking = false,
            RejectsForcedToolChoice = false,
            SupportsDynamicWebSearch = false,
            SupportsStrictTools = strictTools,
            SupportsCustomSampling = true,
            SupportsPromptCaching = false,
            SupportsTokenCounting = false,
            SupportsBatch = false,
        };
    }

    private static string? Setting(ProviderOptions options, string key) =>
        options.Settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}

/// <summary>How to pass the response schema (<c>Settings:StructuredOutput</c>).</summary>
internal enum StructuredOutputMode
{
    JsonSchema,
    JsonObject,
    Instructions,
}

/// <summary>How to pass the reasoning level (<c>Settings:Reasoning</c>).</summary>
internal enum ReasoningParameterMode
{
    Auto,
    Effort,
    Object,
    None,
}

/// <summary>When <c>error</c> objects are read as LiteLLM gateway errors (<c>Settings:LiteLlmErrors</c>).</summary>
internal enum LiteLlmErrorMode { Off, Header, Always }

internal sealed record ChatCompletionsSettings(
    string ProviderName,
    Uri BaseUri,
    string? ApiKey,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    StructuredOutputMode StructuredOutput,
    bool StrictSchemas,
    bool StrictTools,
    ReasoningParameterMode Reasoning,
    string MaxTokensParameter,
    bool StreamUsage,
    System.Text.Json.Nodes.JsonObject? ExtraBody,
    TimeSpan RequestTimeout,
    TimeSpan HeadersTimeout,
    TimeSpan StreamIdleTimeout)
{
    /// <summary>Prefix of settings with additional headers (<c>Header.HTTP-Referer</c>).</summary>
    public const string HeaderPrefix = "Header.";

    private LiteLlmErrorMode ErrorMode { get; init; }
    internal string? ThinkingScope { get; private init; }
    internal bool ForwardCacheBreakpoints { get; private init; }
    internal bool InlinePdfFiles { get; private init; }

    internal static bool TryErrorMode(string value, out LiteLlmErrorMode mode) =>
        Enum.TryParse(value, ignoreCase: true, out mode) && Enum.IsDefined(mode) &&
        value.Trim().Equals(mode.ToString(), StringComparison.OrdinalIgnoreCase);

    public bool UsesLiteLlmErrors(HttpResponseMessage response) => ErrorMode == LiteLlmErrorMode.Always
        || (ErrorMode == LiteLlmErrorMode.Header && response.Headers.TryGetValues("x-litellm-version", out var versions)
            && versions.Any(version => !string.IsNullOrWhiteSpace(version)));

    public ChatErrorContext InBandErrorContext(HttpResponseMessage response) =>
        UsesLiteLlmErrors(response) ? ChatErrorContext.ForResponse(response.Headers, liteLlm: true) : default;

    public static ChatCompletionsSettings From(ProviderContext context)
    {
        var options = context.Options;
        var endpoint = (options.Endpoint ?? "").Trim().TrimEnd('/');
        var baseUri = new Uri(endpoint + "/");
        var reasoning = Enum.TryParse<ReasoningParameterMode>(context.Setting("Reasoning"), ignoreCase: true, out var mode) ? mode : ReasoningParameterMode.Auto;
        if (reasoning == ReasoningParameterMode.Auto)
        {
            // OpenRouter takes the level in the reasoning object (and translates it for each provider); the others know reasoning_effort.
            reasoning = baseUri.Host.EndsWith("openrouter.ai", StringComparison.OrdinalIgnoreCase) ? ReasoningParameterMode.Object : ReasoningParameterMode.Effort;
        }

        var headers = options.Settings
            .Where(s => s.Key.StartsWith(HeaderPrefix, StringComparison.OrdinalIgnoreCase) && s.Key.Length > HeaderPrefix.Length && !IsReservedHeader(s.Key[HeaderPrefix.Length..]))
            .Select(s => KeyValuePair.Create(s.Key[HeaderPrefix.Length..], s.Value))
            .ToList();

        return new ChatCompletionsSettings(
            context.Name,
            baseUri,
            string.IsNullOrWhiteSpace(options.ApiKey) ? null : options.ApiKey.Trim(),
            headers,
            Enum.TryParse<StructuredOutputMode>(context.Setting("StructuredOutput"), ignoreCase: true, out var structured) ? structured : StructuredOutputMode.JsonSchema,
            context.Setting("StrictSchemas", true),
            context.Setting("StrictTools", false),
            reasoning,
            context.Setting("MaxTokensParameter") is { Length: > 0 } maxTokens ? maxTokens.Trim() : "max_tokens",
            context.Setting("StreamUsage", true),
            context.Setting("ExtraBody") is { Length: > 0 } extra ? ParseExtraBody(extra) : null,
            TimeSpan.FromSeconds(options.TimeoutSeconds ?? 600),
            TimeSpan.FromSeconds(context.Setting("HeadersTimeoutSeconds", 120)),
            TimeSpan.FromSeconds(context.Setting("StreamIdleTimeoutSeconds", 300)))
        {
            ForwardCacheBreakpoints = context.Setting("ForwardCacheBreakpoints", false),
            InlinePdfFiles = context.Setting("InlinePdfFiles", false),
            ThinkingScope = ThinkingScopeFor(baseUri, options, context.Setting("ThinkingBlockRevision")),
            ErrorMode = TryErrorMode(context.Setting("LiteLlmErrors") ?? "Header", out var errorMode) ? errorMode
                : throw new InvalidOperationException("Settings:LiteLlmErrors accepts Off, Header or Always."),
        };
    }

    private static string? ThinkingScopeFor(Uri endpoint, ProviderOptions options, string? revision)
    {
        if (string.IsNullOrWhiteSpace(revision)) return null;
        var binding = new JsonArray(endpoint.AbsoluteUri, revision, options.ApiKey?.Trim());
        foreach (var setting in options.Settings.OrderBy(p => p.Key, StringComparer.Ordinal))
            binding.AddNode(new JsonArray(setting.Key, setting.Value));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding.ToJsonString())));
    }

    /// <summary>Provider name in the OpenTelemetry GenAI convention.</summary>
    public string TelemetryName => BaseUri.Host.EndsWith("openrouter.ai", StringComparison.OrdinalIgnoreCase) ? "openrouter" : "openai.compatible";

    internal static bool IsReservedHeader(string name) =>
        name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Host", StringComparison.OrdinalIgnoreCase);

    internal static System.Text.Json.Nodes.JsonObject? ParseExtraBody(string text)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(text) as System.Text.Json.Nodes.JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public HttpRequestMessage CreateRequest(string jsonBody, bool stream)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, "chat/completions"))
        {
            Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json"),
        };
        if (ApiKey is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiKey);
        }

        foreach (var (name, value) in Headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (stream)
        {
            request.Headers.Accept.ParseAdd("text/event-stream");
        }

        return request;
    }

    /// <summary>Without the key and headers, because the record sometimes ends up in logs and messages.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{ProviderName} ({BaseUri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)})");
}
