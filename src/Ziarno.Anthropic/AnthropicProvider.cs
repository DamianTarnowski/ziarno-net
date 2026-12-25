using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

/// <summary>
/// Provider of type <c>Anthropic</c>: Claude through the Messages API (<c>POST /v1/messages</c>).
/// <para>Settings (<c>Providers:x:Settings</c>):</para>
/// <list type="bullet">
/// <item><c>ApiVersion</c> (<c>2026-10-21</c>): the <c>anthropic-version</c> header,</item>
/// <item><c>PromptCaching</c> (true): automatic prefix cache (<c>cache_control</c> at request level),</item>
/// <item><c>PromptCacheTtl</c> (<c>5m</c>): lifetime of the prompt cache (<c>5m</c> or <c>1h</c>); <c>1h</c> adds <c>ttl: "1h"</c> to the <c>cache_control</c> markers,</item>
/// <item><c>RefusalFallback</c> (true) enables server-side fallback on supported models. With a reported <c>fallback_message</c>,
/// the usage record includes the billed attempts. Matching aliases of the serving model under this provider must agree on the charge
/// in the same currency. Otherwise the requested model's rate applies. Set this option to false to prevent this fallback.</item>
/// <item><c>StrictTools</c> (true): tools with <c>strict: true</c> when the schema allows it,</item>
/// <item><c>MaxStrictTools</c> (20, or 256 for models later than Claude 5.5): maximum number of strict tools per request (API limit); tools
/// above the limit are sent without strict, with priority given by <c>ZiarnoKeys.StrictToolPriority</c>, then by tool order; 0 means no limit,</item>
/// <item><c>MaxStrictUnionParameters</c> (16) and <c>MaxStrictOptionalParameters</c> (24; neither has a limit for models later than Claude 5.5):
/// API limits for all strict schemas of a request together (structured output and strict tools): fields with <c>anyOf</c> or a type array
/// (every nullable field) and fields not listed in <c>required</c>. A structured output schema above the limit is sent as a format
/// instruction, a tool is sent without strict, with one log warning per set; 0 means no limit,</item>
/// <item><c>StrictGrammarTooLarge</c> (<c>Recover</c>): behavior on a 400 about the strict schema grammar ("The compiled grammar is too
/// large", "Schema is too complex"): <c>Recover</c> retries with a smaller set of strict tools (half the weight, a quarter, no strict,
/// finally no response schema) and remembers the set for this tool catalog in the process and in the conversation history; <c>Fail</c>
/// throws an exception with the code <c>strict_grammar_too_large</c> and the names of the strict tools. For a single call use
/// <c>ZiarnoKeys.StrictGrammarTooLarge</c>,</item>
/// <item><c>WebSearchMaxUses</c> (5), <c>MaxPauseContinuations</c> (5), <c>HeadersTimeoutSeconds</c> (120), <c>StreamIdleTimeoutSeconds</c> (300),</item>
/// <item><c>FastModeModels</c> (empty): additional models with fast mode and no beta header (comma-separated identifiers), for when Anthropic
/// adds it to a model that Ziarno's table does not know yet; built-in table: <c>AnthropicModels</c>,</item>
/// <item><c>ThinkingPrefixMismatch</c> (<c>Default</c>): behavior of Claude with reasoning when a thinking block does not match the beginning
/// of the conversation: <c>Default</c> (no beta header), <c>Observe</c>, <c>Error</c>, <c>DropBlock</c>, <c>Recover</c> (recommended for
/// assistants). Applies only to models with preserved thinking; for a single call use <c>ZiarnoKeys.ThinkingPrefixMismatch</c>,</item>
/// <item><c>PreservedThinkingModels</c> (empty): additional models with preserved thinking (comma-separated identifiers) not in Ziarno's table,</item>
/// <item><c>LiteLlmErrors</c> (Header): errors are interpreted as LiteLLM errors based on its version header or refusal field; <c>Always</c> is for an endpoint known to be a LiteLLM gateway.</item>
/// </list>
/// </summary>
public sealed class AnthropicProvider : IZiarnoProvider
{
    public const string Type = "Anthropic";

    public IReadOnlyCollection<string> Types { get; } = [Type];

    // The key is the only thing this provider checks; with FailOnMissingCredentials = false a missing key only disables the models.
    public IEnumerable<string> ValidateCredentials(string name, ProviderOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            yield return $"ApiKey is missing; set it in user secrets or in the Ziarno__Providers__{name}__ApiKey environment variable.";
        }
    }

    public IEnumerable<string> Validate(string name, ProviderOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Endpoint)
            && !(Uri.TryCreate(options.Endpoint.Trim(), UriKind.Absolute, out var address) && address.Scheme is "http" or "https"))
        {
            yield return $"Endpoint '{options.Endpoint}' is not an HTTP/HTTPS address (it starts with https://).";
        }

        if (options.Settings.TryGetValue("LiteLlmErrors", out var liteLlmMode) && !AnthropicLiteLlm.TryMode(liteLlmMode, out _))
        {
            yield return "Settings:LiteLlmErrors accepts Off, Header or Always.";
        }

        if (options.Settings.TryGetValue("ThinkingPrefixMismatch", out var mode) && !AnthropicThinkingBinding.TryParse(mode, out _))
        {
            yield return $"Settings:ThinkingPrefixMismatch = \"{mode}\"; allowed values: Default, Observe, Error, DropBlock, Recover.";
        }

        if (options.Settings.TryGetValue("StrictGrammarTooLarge", out var grammar) && !AnthropicStrictGrammar.TryParse(grammar, out _))
        {
            yield return $"Settings:StrictGrammarTooLarge = \"{grammar}\"; allowed values: Recover, Fail.";
        }

        if (options.Settings.TryGetValue("PromptCacheTtl", out var ttl) && !string.IsNullOrWhiteSpace(ttl))
        {
            var normalized = ttl.Trim();
            if (!string.Equals(normalized, "5m", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(normalized, "1h", StringComparison.OrdinalIgnoreCase))
            {
                yield return $"Settings:PromptCacheTtl = '{ttl}' is not allowed; use 5m or 1h.";
            }
        }
    }

    public IChatClient CreateChatClient(ProviderContext context) =>
        new AnthropicChatClient(
            AnthropicSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>(),
            context.Services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Ziarno.Anthropic"),
            context.Services.GetService<TimeProvider>());

    /// <summary>The Message Batches API is supported.</summary>
    public string? BatchUnsupportedReason(ProviderOptions options) => null;

    public IBatchProvider CreateBatchProvider(ProviderContext context) =>
        new AnthropicBatchProvider(AnthropicSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>(), CreateChatClient(context));

    /// <summary>Token counting: <c>/v1/messages/count_tokens</c>, free of charge, with a separate request limit.</summary>
    public bool SupportsTokenCounting(ProviderOptions options) => true;

    public ITokenCountProvider CreateTokenCountProvider(ProviderContext context) =>
        new AnthropicTokenCountProvider(AnthropicSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>(), CreateChatClient(context));

    public ModelCapabilityProfile? GetChatModelCapabilities(ProviderOptions options, string modelId, DateTimeOffset? asOf = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.Equals(options.Type, Type, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        var now = asOf ?? DateTimeOffset.UtcNow;
        var extraFast = options.Settings.TryGetValue("FastModeModels", out var fastRaw)
            ? AnthropicModels.ParseList(fastRaw)
            : null;
        var extraPreserved = options.Settings.TryGetValue("PreservedThinkingModels", out var preservedRaw)
            ? AnthropicModels.ParseList(preservedRaw)
            : null;
        var strictTools = !options.Settings.TryGetValue("StrictTools", out var strictRaw)
            || !bool.TryParse(strictRaw, out var strictParsed)
            || strictParsed;
        var promptCaching = !options.Settings.TryGetValue("PromptCaching", out var cacheRaw)
            || !bool.TryParse(cacheRaw, out var cacheParsed)
            || cacheParsed;
        var refusalFallback = !options.Settings.TryGetValue("RefusalFallback", out var fallbackRaw)
            || !bool.TryParse(fallbackRaw, out var fallbackParsed)
            || fallbackParsed;

        var fastMode = AnthropicModels.FastModeFor(trimmed, now, extraFast);
        var effortMax = AnthropicModels.Effort(trimmed, "max");
        var effortXHigh = AnthropicModels.Effort(trimmed, "xhigh");
        var supportsEffort = effortMax is not null;
        var canDisableThinking = supportsEffort && AnthropicRequest.ThinkingCanBeDisabled(trimmed);

        return new ModelCapabilityProfile
        {
            ProviderType = Type,
            ModelId = trimmed,
            SupportsReasoning = supportsEffort,
            SupportsMaxEffort = string.Equals(effortMax, "max", StringComparison.Ordinal),
            SupportsExtraHighEffort = string.Equals(effortXHigh, "xhigh", StringComparison.Ordinal),
            SupportsMinimalThinking = canDisableThinking,
            MinReasoning = supportsEffort && !canDisableThinking ? ReasoningEffort.Low : null,
            SupportsRefusalFallback = refusalFallback && AnthropicModels.SupportsFallback(trimmed),
            SupportsFastSpeed = fastMode != AnthropicModels.FastMode.None,
            RequiresFastSpeedBeta = fastMode == AnthropicModels.FastMode.Beta,
            SupportsPreservedThinking = AnthropicModels.HasPreservedThinking(trimmed, extraPreserved),
            RejectsForcedToolChoice = AnthropicModels.RejectsForcedToolChoice(trimmed),
            SupportsDynamicWebSearch = AnthropicModels.SupportsDynamicWebSearch(trimmed),
            SupportsStrictTools = strictTools,
            SupportsCustomSampling = false, // AnthropicRequest never sends temperature/top_p/top_k (API 2026-10-21 rejects them with a 400)
            SupportsPromptCaching = promptCaching,
            SupportsTokenCounting = true,
            SupportsBatch = true,
        };
    }
}

internal sealed record AnthropicSettings(
    string ProviderName,
    Uri BaseUri,
    string ApiKey,
    string ApiVersion,
    bool PromptCaching,
    bool RefusalFallback,
    bool StrictTools,
    int WebSearchMaxUses,
    int MaxPauseContinuations,
    TimeSpan RequestTimeout,
    TimeSpan HeadersTimeout,
    TimeSpan StreamIdleTimeout)
{
    public const string FallbackBeta = "server-side-fallback-2026-07-01";

    /// <summary>Models with fast mode outside the built-in table (<c>Settings:FastModeModels</c>), with normalized identifiers.</summary>
    public IReadOnlySet<string> FastModeModels { get; init; } = AnthropicModels.ParseList(null);

    /// <summary>Behavior when a thinking block does not match the beginning of the conversation (<c>Settings:ThinkingPrefixMismatch</c>).</summary>
    public ThinkingBindingMode ThinkingPrefixMismatch { get; init; }

    /// <summary>Behavior on a 400 about the strict schema grammar (<c>Settings:StrictGrammarTooLarge</c>); default <c>Recover</c>.</summary>
    public StrictGrammarMode StrictGrammarTooLarge { get; init; }

    /// <summary>Models with preserved thinking outside the built-in table (<c>Settings:PreservedThinkingModels</c>).</summary>
    public IReadOnlySet<string> PreservedThinkingModels { get; init; } = AnthropicModels.ParseList(null);

    /// <summary>
    /// Limit of strict tools in one Messages API request for models up to and including Claude 5.5 (as of November 2026: 20; above it, a 400
    /// "Too many strict tools").
    /// </summary>
    public const int DefaultMaxStrictTools = 20;

    /// <summary>Maximum number of tools with <c>strict: true</c> per request (<c>Settings:MaxStrictTools</c>); 0 or less means no limit.</summary>
    public int MaxStrictTools { get => ConfiguredMaxStrictTools ?? DefaultMaxStrictTools; init => ConfiguredMaxStrictTools = value; }

    internal int? ConfiguredMaxStrictTools { get; init; }

    /// <summary>The same limit for models later than Claude 5.5 (as of December 2026: 256; measured: 250 accepted, 257 rejected with a 400).</summary>
    public const int DefaultMaxStrictToolsLater = 256;

    /// <summary>
    /// Strict limits for a model: the configured ones or the API defaults, which are 20 tools, 16 fields with a union and 24 optional fields
    /// up to and including Claude 5.5, and 256 tools without field limits on later models.
    /// </summary>
    internal (int Tools, int Unions, int Optional) StrictLimits(string model)
    {
        var later = AnthropicModels.IsLaterThan55(model);
        return (ConfiguredMaxStrictTools ?? (later ? DefaultMaxStrictToolsLater : DefaultMaxStrictTools),
            ConfiguredMaxStrictUnionParameters ?? (later ? 0 : DefaultMaxStrictUnionParameters),
            ConfiguredMaxStrictOptionalParameters ?? (later ? 0 : DefaultMaxStrictOptionalParameters));
    }

    /// <summary>Limit of fields with a union (<c>anyOf</c> or a type array) across all strict schemas of a request (as of November 2026: 16).</summary>
    public const int DefaultMaxStrictUnionParameters = 16;

    /// <summary>Limit of optional fields (not in <c>required</c>) across all strict schemas of a request (as of November 2026: 24).</summary>
    public const int DefaultMaxStrictOptionalParameters = 24;

    /// <summary><c>Settings:MaxStrictUnionParameters</c>; 0 or less means no limit.</summary>
    public int MaxStrictUnionParameters { get => ConfiguredMaxStrictUnionParameters ?? DefaultMaxStrictUnionParameters; init => ConfiguredMaxStrictUnionParameters = value; }

    internal int? ConfiguredMaxStrictUnionParameters { get; init; }

    /// <summary><c>Settings:MaxStrictOptionalParameters</c>; 0 or less means no limit.</summary>
    public int MaxStrictOptionalParameters { get => ConfiguredMaxStrictOptionalParameters ?? DefaultMaxStrictOptionalParameters; init => ConfiguredMaxStrictOptionalParameters = value; }

    internal int? ConfiguredMaxStrictOptionalParameters { get; init; }

    /// <summary>The provider's default prompt cache lifetime (<c>Settings:PromptCacheTtl</c>: <c>5m</c> or <c>1h</c>).</summary>
    public string? PromptCacheTtl { get; init; }

    internal AnthropicLiteLlmMode LiteLlmErrors { get; init; }

    public static AnthropicSettings From(ProviderContext context)
    {
        // Null: the limit is not set or is not a number, so the default for the model applies.
        int? Number(string key) => int.TryParse(
            context.Setting(key), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
        return new(
            context.Name,
            new Uri((context.Options.Endpoint?.Trim() is { Length: > 0 } custom ? custom : "https://api.anthropic.com").TrimEnd('/') + "/"),
            context.Options.ApiKey ?? "",
            context.Setting("ApiVersion") is { Length: > 0 } version ? version : "2026-10-21",
            context.Setting("PromptCaching", true),
            context.Setting("RefusalFallback", true),
            context.Setting("StrictTools", true),
            context.Setting("WebSearchMaxUses", 5),
            context.Setting("MaxPauseContinuations", 5),
            TimeSpan.FromSeconds(context.Options.TimeoutSeconds ?? 600),
            TimeSpan.FromSeconds(context.Setting("HeadersTimeoutSeconds", 120)),
            TimeSpan.FromSeconds(context.Setting("StreamIdleTimeoutSeconds", 300)))
        {
            FastModeModels = AnthropicModels.ParseList(context.Setting("FastModeModels")),
            ThinkingPrefixMismatch = AnthropicThinkingBinding.ParseOrDefault(context.Setting("ThinkingPrefixMismatch")),
            StrictGrammarTooLarge = AnthropicStrictGrammar.ParseOrDefault(context.Setting("StrictGrammarTooLarge")),
            PreservedThinkingModels = AnthropicModels.ParseList(context.Setting("PreservedThinkingModels")),
            ConfiguredMaxStrictTools = Number("MaxStrictTools"),
            ConfiguredMaxStrictUnionParameters = Number("MaxStrictUnionParameters"),
            ConfiguredMaxStrictOptionalParameters = Number("MaxStrictOptionalParameters"),
            PromptCacheTtl = context.Setting("PromptCacheTtl") is { Length: > 0 } cacheTtl ? cacheTtl.Trim().ToLowerInvariant() : null,
            LiteLlmErrors = AnthropicLiteLlm.TryMode(context.Setting("LiteLlmErrors") ?? "Header", out var mode) ? mode
                : throw new InvalidOperationException("Settings:LiteLlmErrors accepts Off, Header or Always."),
        };
    }

    public HttpRequestMessage CreateRequest(string jsonBody, bool stream, bool fallbackBeta, bool fastModeBeta = false, bool bindingBeta = false,
        bool toolChangesBeta = false)
    {
        var request = CreateRequest(HttpMethod.Post, new Uri(BaseUri, "v1/messages"), new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json"));
        if (fallbackBeta)
        {
            request.Headers.Add("anthropic-beta", FallbackBeta);
        }

        if (bindingBeta)
        {
            // Check that binds thinking blocks to a conversation: the block_binding field and input_transformations in the response.
            request.Headers.Add("anthropic-beta", AnthropicThinkingBinding.Beta);
        }

        if (toolChangesBeta)
        {
            request.Headers.Add("anthropic-beta", ToolChanges.Beta);
        }

        if (fastModeBeta)
        {
            // Opus 5 and Opus 4.8: fast mode in research preview requires a beta header (several values are sent as separate headers).
            request.Headers.Add("anthropic-beta", AnthropicModels.FastModeBeta);
        }

        if (stream)
        {
            request.Headers.Accept.ParseAdd("text/event-stream");
        }

        return request;
    }

    /// <summary>Request with the key and the API version; also used for GET (Message Batches API).</summary>
    public HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, uri) { Content = content };
        request.Headers.Add("x-api-key", ApiKey);
        request.Headers.Add("anthropic-version", ApiVersion);
        return request;
    }
}
