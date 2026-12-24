using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Tokens;

/// <summary>
/// Token estimate of one model: a local tokenizer (o200k_base for GPT, when registered) or measured tokens per character of
/// the model family, plus the overhead of the request, messages and tools. <see cref="EstimateRequest"/> is deterministic.
/// <see cref="EstimateForBudget"/> adds a calibration from real usage (only with ratios; a tokenizer does not need it) and serves
/// budget reservations, the record of an interrupted call, skipping of hedging, and batches. Never use it for compaction cuts, which
/// rely on <c>CompactionTokens</c>, independent of the model.
/// </summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class TokenEstimator
{
    private readonly IZiarnoTokenizer? _tokenizer;
    private readonly TokenCalibration? _calibration;

    public TokenEstimator(TokenProfile profile, IZiarnoTokenizer? tokenizer, bool calibrate = true)
    {
        Profile = profile;
        _tokenizer = tokenizer;
        _calibration = tokenizer is null && calibrate ? new TokenCalibration() : null;
    }

    /// <summary>Estimate without a tokenizer and without calibration for models of no known family (decision models, Ollama).</summary>
    public static TokenEstimator Default { get; } = new(TokenProfile.Other, tokenizer: null, calibrate: false);

    private static readonly TokenEstimator OpenAIRatio = new(TokenProfile.OpenAI, tokenizer: null, calibrate: false);
    private static readonly TokenEstimator GeminiRatio = new(TokenProfile.Gemini, tokenizer: null, calibrate: false);
    private static readonly TokenEstimator ClaudeRatio = new(TokenProfile.Claude, tokenizer: null, calibrate: false);

    /// <summary>
    /// Estimate from the ratios of the provider family, without a tokenizer and without calibration. For estimates outside the chat
    /// pipeline (embeddings, image descriptions, text for speech synthesis), where the model has a different tokenizer than chat or does not report text tokens.
    /// </summary>
    public static TokenEstimator ForProviderType(string? providerType) => TokenProfile.ForProviderType(providerType) switch
    {
        var p when ReferenceEquals(p, TokenProfile.OpenAI) => OpenAIRatio,
        var p when ReferenceEquals(p, TokenProfile.Gemini) => GeminiRatio,
        var p when ReferenceEquals(p, TokenProfile.Claude) => ClaudeRatio,
        _ => Default,
    };

    public TokenProfile Profile { get; }

    public TokenCountMethod Method => _tokenizer is null ? TokenCountMethod.Ratio : TokenCountMethod.Tokenizer;

    /// <summary>Description of the method (family or tokenizer) for logs and diagnostics.</summary>
    public string Description => _tokenizer is null ? Profile.Family : $"{_tokenizer.Name} ({Profile.Family})";

    /// <summary>Calibration (null with a tokenizer); for tests and diagnostics.</summary>
    internal TokenCalibration? Calibration => _calibration;

    /// <summary>Tokens of the text without message overhead.</summary>
    public long EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        return _tokenizer is not null ? _tokenizer.CountTokens(text) : (long)Math.Ceiling(TextFeatures.Of(text).Tokens(Profile));
    }

    /// <summary>Deterministic estimate of the input tokens of a request.</summary>
    public long EstimateRequest(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var onDemand = Tools.OnDemandToolSession.From(options);
        var messageList = onDemand is not null ? (messages as IReadOnlyList<ChatMessage> ?? [.. messages]) : null;
        long total = Profile.RequestOverhead;
        if (options?.Instructions is { Length: > 0 } instructions)
        {
            total += Profile.InstructionsOverhead + EstimateText(instructions);
        }

        foreach (var message in messageList ?? messages)
        {
            total += message.Role == ChatRole.Assistant ? Profile.AssistantOverhead
                : message.Role == ChatRole.System || message.Role.Value == "developer" ? Profile.InstructionsOverhead
                : Profile.MessageOverhead;
            long reasoningText = 0;
            foreach (var content in message.Contents)
            {
                if (content is TextReasoningContent reasoning)
                {
                    reasoningText += EstimateText(reasoning.Text);
                }
                else
                {
                    total += EstimateContent(content);
                }
            }

            // Claude counts the full reasoning of earlier turns as input, although it returns the blocks empty; other providers do not receive these blocks.
            total += Profile.Family == TokenProfile.Claude.Family
                ? Math.Max(reasoningText, Compaction.CompactionTokens.KeptReasoning(message)) + Compaction.CompactionTokens.ServerToolResults(message)
                : reasoningText;
        }

        var effectiveTools = onDemand is not null
            ? onDemand.OfferedToolsCore(messageList, options?.ToolMode, onDemand.ExtractExtraNonFunctionTools(options?.Tools))
            : options?.Tools;

        var tools = 0;
        long toolText = 0;
        foreach (var tool in effectiveTools ?? [])
        {
            tools++;
            toolText += EstimateText(tool.Name) + EstimateText(tool.Description)
                + (tool is AIFunctionDeclaration { JsonSchema.ValueKind: not System.Text.Json.JsonValueKind.Undefined } function
                    ? EstimateText(function.JsonSchema.GetRawText()) : 0);
        }

        return tools == 0 ? total
            : total + (long)Math.Ceiling(toolText * Profile.ToolTextScale) + ((long)tools * Profile.ToolOverhead) + Profile.ToolsOverhead;
    }

    /// <summary>Estimate for the budget and records: deterministic, multiplied by the model calibration (when present).</summary>
    public long EstimateForBudget(IEnumerable<ChatMessage> messages, ChatOptions? options) =>
        Calibrate(EstimateRequest(messages, options));

    /// <summary>The estimate multiplied by the calibration (when present and with enough samples).</summary>
    public long Calibrate(long estimate) => _calibration?.Apply(estimate) ?? estimate;

    /// <summary>
    /// Usage reported by the provider against the deterministic estimate of the same request, for calibration. Only requests without
    /// files and images (their constant estimates would skew the ratio for text) and without provider tools (with web search, results
    /// from outside the history enter the usage).
    /// </summary>
    public void Observe(IEnumerable<ChatMessage> messages, ChatOptions? options, long reportedInputTokens)
    {
        if (_calibration is null || reportedInputTokens <= 0 || options?.Tools?.Any(t => t is not AIFunctionDeclaration) == true)
        {
            return;
        }

        var list = messages as IList<ChatMessage> ?? [.. messages];
        if (list.Any(m => m.Contents.Any(IsMedia)))
        {
            return;
        }

        _calibration.Observe(EstimateRequest(list, options), reportedInputTokens);
    }

    /// <summary>Best estimate of a request: calibrated when there are enough samples (<see cref="TokenCountMethod.Calibrated"/>), otherwise deterministic.</summary>
    public (long Tokens, TokenCountMethod Method) EstimateBest(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var estimate = EstimateRequest(messages, options);
        return _calibration is { Factor: not 1 } calibration ? (calibration.Apply(estimate), TokenCountMethod.Calibrated) : (estimate, Method);
    }

    private long EstimateContent(AIContent content) => content switch
    {
        TextContent text => EstimateText(text.Text),
        TextReasoningContent reasoning => EstimateText(reasoning.Text),
        FunctionCallContent call => Profile.MessageOverhead + EstimateText(call.Name) + EstimateText(ZiarnoJson.SerializeArguments(call.Arguments)),
        FunctionResultContent result => Profile.MessageOverhead + ZiarnoJson.RestoreToolResult(result.Result) switch
        {
            AIContent file and (DataContent or UriContent) => MediaTokens(file),
            IEnumerable<AIContent> parts => parts.Sum(EstimateContent),
            var value => EstimateText(ZiarnoJson.ToolResultToString(value)),
        },
        DataContent or UriContent or HostedFileContent => MediaTokens(content),
        _ => 0,
    };

    /// <summary>
    /// Attachment tokens: an image has a constant cost at providers (about 1600 tokens regardless of bytes), a PDF about 1 token per 50 B
    /// (a page is about 1,500–2,000 tokens), a text file (text/*) counts like ordinary text, because providers insert its full content,
    /// anything else about 1 token per 100 B. For a file given by address with no known size, only an image counts.
    /// </summary>
    private long MediaTokens(AIContent? content) => content switch
    {
        DataContent data when data.HasTopLevelMediaType("image") => TokenProfile.ImageTokens,
        DataContent data when data.MediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) => data.Data.Length / 50,
        DataContent data when data.HasTopLevelMediaType("text") => EstimateText(System.Text.Encoding.UTF8.GetString(data.Data.Span)),
        DataContent data => data.Data.Length / 100,
        UriContent uri when uri.HasTopLevelMediaType("image") => TokenProfile.ImageTokens,
        HostedFileContent { MediaType: { } type } when type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) => TokenProfile.ImageTokens,
        _ => 0,
    };

    private static bool IsMedia(AIContent content) =>
        content is DataContent or UriContent or HostedFileContent || (content is FunctionResultContent result && ZiarnoJson.RestoreToolResult(result.Result) is AIContent or IEnumerable<AIContent>);
}

/// <summary>
/// Calibration of the estimate of one model: an exponential moving average (α = 0.2) of the ratio of provider-reported usage to the
/// estimate, clamped to 0.5–2, used only after 3 samples and only for requests of at least 50 tokens (short ones are mostly overhead).
/// No state in a database: every instance learns from scratch, and until then the measured profile applies.
/// </summary>
internal sealed class TokenCalibration
{
    internal const double Alpha = 0.2;
    internal const double MinFactor = 0.5;
    internal const double MaxFactor = 2.0;
    internal const int MinSamples = 3;
    internal const long MinEstimate = 50;

    private readonly Lock _lock = new();
    private double _factor = 1;
    private int _samples;

    public double Factor
    {
        get
        {
            lock (_lock)
            {
                return _samples >= MinSamples ? _factor : 1;
            }
        }
    }

    public int Samples
    {
        get
        {
            lock (_lock)
            {
                return _samples;
            }
        }
    }

    public void Observe(long estimate, long actual)
    {
        if (estimate < MinEstimate || actual <= 0)
        {
            return;
        }

        var ratio = Math.Clamp(actual / (double)estimate, MinFactor, MaxFactor);
        lock (_lock)
        {
            _factor = _samples == 0 ? ratio : Math.Clamp(_factor + (Alpha * (ratio - _factor)), MinFactor, MaxFactor);
            _samples++;
        }
    }

    public long Apply(long estimate)
    {
        var factor = Factor;
        return factor == 1 ? estimate : (long)Math.Ceiling(estimate * factor);
    }
}

/// <summary>
/// Character counts of a text by kind. A UTF-16 surrogate pair (an emoji) counts as one character. The Polish indicator is
/// the share of Polish letters with diacritics and the share of the letters z, w, y, k, j among ASCII letters (Polish about 20%,
/// English about 5%), so text without Polish characters (slang, chat) is recognized too. ASCII letters are weighted between the
/// English and Polish rates of the profile.
/// </summary>
internal readonly record struct TextFeatures(
    long AsciiLetters, long PolishLetters, long OtherLetters, long Digits, long Punctuation, long Other, long Spaces, long PolishHints)
{
    private const string Polish = "ąćęłńóśźżĄĆĘŁŃÓŚŹŻ";

    // Thresholds of the Polish indicator (the smallest combined error of three families in a grid search): full Polish weight at 2%
    // of letters with diacritics or at 14% of the letters z/w/y/k/j among ASCII letters; below 8% the text is English.
    internal const double FullDiacriticShare = 0.02;
    internal const double EnglishHintShare = 0.08;
    internal const double PolishHintShare = 0.14;

    public static TextFeatures Of(string text)
    {
        long ascii = 0, polish = 0, otherLetters = 0, digits = 0, punctuation = 0, other = 0, spaces = 0, hints = 0;
        foreach (var c in text)
        {
            if (c < 128)
            {
                if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
                {
                    ascii++;
                    if (c is 'z' or 'w' or 'y' or 'k' or 'j' or 'Z' or 'W' or 'Y' or 'K' or 'J')
                    {
                        hints++;
                    }
                }
                else if (c is >= '0' and <= '9')
                {
                    digits++;
                }
                else if (c is ' ' or '\t' or '\n' or '\r')
                {
                    spaces++;
                }
                else
                {
                    punctuation++;
                }
            }
            else if (char.IsLowSurrogate(c))
            {
                // second half of a surrogate pair; the character was counted with the first half
            }
            else if (Polish.Contains(c, StringComparison.Ordinal))
            {
                polish++;
            }
            else if (char.IsLetter(c))
            {
                otherLetters++;
            }
            else if (char.IsWhiteSpace(c))
            {
                spaces++;
            }
            else
            {
                other++;
            }
        }

        return new(ascii, polish, otherLetters, digits, punctuation, other, spaces, hints);
    }

    /// <summary>Weight of Polish, 0–1, for ASCII letters.</summary>
    public double PolishWeight
    {
        get
        {
            var letters = AsciiLetters + PolishLetters;
            if (letters == 0)
            {
                return 0;
            }

            var byDiacritics = PolishLetters / (double)letters / FullDiacriticShare;
            var byHints = AsciiLetters == 0 ? 0 : ((PolishHints / (double)AsciiLetters) - EnglishHintShare) / (PolishHintShare - EnglishHintShare);
            return Math.Clamp(Math.Max(byDiacritics, byHints), 0, 1);
        }
    }

    public double Tokens(TokenProfile profile)
    {
        var weight = PolishWeight;
        var letter = profile.EnglishLetter + (weight * (profile.PolishLetter - profile.EnglishLetter));
        return (AsciiLetters * letter) + (PolishLetters * profile.PolishDiacritic) + (OtherLetters * profile.OtherLetter)
            + (Digits * profile.Digit) + (Punctuation * profile.Punctuation) + (Other * profile.OtherSymbol) + (Spaces * profile.Space);
    }
}
