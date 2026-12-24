using System.Buffers;
using System.Globalization;
using System.Text;

namespace Ziarno.Tools;

/// <summary>Why a user message was classified as pasted external text (<see cref="UntrustedData.AssessPastedText"/>).</summary>
public enum PastedTextTrigger
{
    /// <summary>The message is an ordinary, short user utterance (below the pasted text thresholds).</summary>
    None = 0,

    /// <summary>The number of visible characters reached or exceeded <see cref="PastedTextOptions.MinTotalChars"/>.</summary>
    TotalChars = 1,

    /// <summary>The number of visible characters reached <see cref="PastedTextOptions.MinMultilineChars"/> with at least <see cref="PastedTextOptions.MinNonEmptyLines"/> non-empty lines.</summary>
    MultilineChars = 2,
}

/// <summary>
/// Thresholds for the deterministic detection of pasted external text in a user message: by default from 500 visible characters,
/// or from 200 characters in at least 4 non-empty lines.
/// </summary>
public sealed record PastedTextOptions
{
    public const int DefaultMinTotalChars = 500;
    public const int DefaultMinMultilineChars = 200;
    public const int DefaultMinNonEmptyLines = 4;
    public const int MaxAllowedThresholdChars = 1_000_000;
    public const int MaxAllowedLines = 10_000;

    /// <summary>Minimum number of visible characters (hidden characters and leading and trailing white space excluded) for detection regardless of line count (default 500).</summary>
    public int MinTotalChars { get; init; } = DefaultMinTotalChars;

    /// <summary>Minimum number of visible characters for multi-line detection (default 200; must not exceed <see cref="MinTotalChars"/>).</summary>
    public int MinMultilineChars { get; init; } = DefaultMinMultilineChars;

    /// <summary>Minimum number of non-empty lines for multi-line detection (default 4, range 2–10,000).</summary>
    public int MinNonEmptyLines { get; init; } = DefaultMinNonEmptyLines;

    internal void Validate()
    {
        if (MinTotalChars < 1 || MinTotalChars > MaxAllowedThresholdChars)
        {
            throw new ArgumentOutOfRangeException(nameof(MinTotalChars), MinTotalChars, $"MinTotalChars must be in the range [1, {MaxAllowedThresholdChars}].");
        }

        if (MinMultilineChars < 1 || MinMultilineChars > MinTotalChars)
        {
            throw new ArgumentOutOfRangeException(nameof(MinMultilineChars), MinMultilineChars, $"MinMultilineChars must be in the range [1, {MinTotalChars}].");
        }

        if (MinNonEmptyLines < 2 || MinNonEmptyLines > MaxAllowedLines)
        {
            throw new ArgumentOutOfRangeException(nameof(MinNonEmptyLines), MinNonEmptyLines, $"MinNonEmptyLines must be in the range [2, {MaxAllowedLines}].");
        }
    }
}

/// <summary>Result of the deterministic check whether a user message is pasted external text.</summary>
public sealed record PastedTextAssessment
{
    public PastedTextAssessment(
        bool isPastedExternalText,
        PastedTextTrigger trigger,
        int visibleCharCount,
        int nonEmptyLineCount)
    {
        if (!Enum.IsDefined(trigger))
        {
            throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "Unknown PastedTextTrigger value.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(visibleCharCount);
        ArgumentOutOfRangeException.ThrowIfNegative(nonEmptyLineCount);

        IsPastedExternalText = isPastedExternalText;
        Trigger = trigger;
        VisibleCharCount = visibleCharCount;
        NonEmptyLineCount = nonEmptyLineCount;
    }

    public bool IsPastedExternalText { get; }

    public PastedTextTrigger Trigger { get; }

    public int VisibleCharCount { get; }

    public int NonEmptyLineCount { get; }

    /// <summary>
    /// Short, safe length marker that replaces pasted text in the history of older turns. It limits repeated injection of instructions
    /// and context usage.
    /// </summary>
    public string FormatHistoryPlaceholder() =>
        (ZiarnoTexts.Polish
                ? string.Create(CultureInfo.InvariantCulture, $"[wklejony tekst zewnętrzny — {VisibleCharCount} {PolishPlural(VisibleCharCount, "znak", "znaki", "znaków")}, {NonEmptyLineCount} {PolishPlural(NonEmptyLineCount, "wiersz", "wiersze", "wierszy")}]")
                : string.Create(CultureInfo.InvariantCulture, $"[pasted external text — {VisibleCharCount} {(VisibleCharCount == 1 ? "character" : "characters")}, {NonEmptyLineCount} {(NonEmptyLineCount == 1 ? "line" : "lines")}]"));

    private static string PolishPlural(int count, string one, string few, string many)
    {
        var abs = Math.Abs((long)count);
        if (abs == 1)
        {
            return one;
        }

        var mod10 = abs % 10;
        var mod100 = abs % 100;
        return mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14) ? few : many;
    }
}

public static partial class UntrustedData
{
    /// <summary>
    /// Decides deterministically, in a single O(N) pass, whether a user message looks like pasted external text (for example a job posting,
    /// an email or part of a contract). Recognizes all line terminators
    /// (<c>\r\n</c>, <c>\n</c>, <c>\r</c>, <c>\v</c>, <c>\f</c>, <c>U+0085</c>, <c>U+2028</c>, <c>U+2029</c>) and
    /// skips other hidden Unicode characters (<see cref="IsHiddenRune"/>), unpaired surrogates, and leading and trailing white space.
    /// </summary>
    public static PastedTextAssessment AssessPastedText(string? text, PastedTextOptions? options = null)
    {
        var opts = options ?? new PastedTextOptions();
        opts.Validate();

        if (string.IsNullOrEmpty(text))
        {
            return new PastedTextAssessment(false, PastedTextTrigger.None, 0, 0);
        }

        var visibleChars = 0;
        var pendingInterveningWs = 0;
        var seenFirstVisible = false;
        var lineHasVisible = false;
        var nonEmptyLines = 0;

        var i = 0;
        while (i < text.Length)
        {
            var status = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed);
            if (status != OperationStatus.Done)
            {
                i++;
                continue;
            }

            i += consumed;
            var cp = rune.Value;

            // Line breaks (including \v from Word/Docs, \f from PDF and NEL U+0085) are counted BEFORE the IsHiddenRune skip.
            if (cp is '\r' or '\n' or '\v' or '\f' or 0x0085 or 0x2028 or 0x2029)
            {
                if (cp == '\r' && i < text.Length && text[i] == '\n')
                {
                    i++;
                }

                if (lineHasVisible)
                {
                    nonEmptyLines++;
                    lineHasVisible = false;
                }

                if (seenFirstVisible)
                {
                    pendingInterveningWs++;
                }

                continue;
            }

            if (IsHiddenRune(rune))
            {
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                if (seenFirstVisible)
                {
                    pendingInterveningWs++;
                }

                continue;
            }

            if (seenFirstVisible)
            {
                visibleChars += pendingInterveningWs;
                pendingInterveningWs = 0;
            }
            else
            {
                seenFirstVisible = true;
            }

            visibleChars++;
            lineHasVisible = true;
        }

        if (lineHasVisible)
        {
            nonEmptyLines++;
        }

        if (visibleChars >= opts.MinTotalChars)
        {
            return new PastedTextAssessment(true, PastedTextTrigger.TotalChars, visibleChars, nonEmptyLines);
        }

        if (visibleChars >= opts.MinMultilineChars && nonEmptyLines >= opts.MinNonEmptyLines)
        {
            return new PastedTextAssessment(true, PastedTextTrigger.MultilineChars, visibleChars, nonEmptyLines);
        }

        return new PastedTextAssessment(false, PastedTextTrigger.None, visibleChars, nonEmptyLines);
    }

    /// <summary>
    /// Replaces pasted external text from an older history turn with a short length marker
    /// (<see cref="PastedTextAssessment.FormatHistoryPlaceholder"/>) and leaves ordinary short utterances unchanged.
    /// </summary>
    public static string ReplacePastedTextInHistory(string? text, PastedTextOptions? options = null)
    {
        var assessment = AssessPastedText(text, options);
        return assessment.IsPastedExternalText ? assessment.FormatHistoryPlaceholder() : text ?? "";
    }
}

/// <summary>
/// Current, versioned snapshot of the user's write mode setting. A missing setting means
/// <see cref="ToolWriteMode.Suggest"/>, and a change of mode or version during a turn holds the automatic write.
/// </summary>
public sealed record ToolWritePolicySnapshot
{
    public const int MaxVersionChars = 128;

    public ToolWritePolicySnapshot(ToolWriteMode mode, string version)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown ToolWriteMode value.");
        }

        Mode = mode;
        Version = ToolWritePolicy.ValidateVersion(version, nameof(version));
    }

    public ToolWriteMode Mode { get; }

    public string Version { get; }

    /// <summary>Safe fail-closed default snapshot (<see cref="ToolWriteMode.Suggest"/>) for a user who has not saved a choice yet.</summary>
    public static ToolWritePolicySnapshot DefaultSuggest(string version = "default") =>
        new(ToolWriteMode.Suggest, version);
}

/// <summary>Why automatic writes are restricted or held, determined at the start of the turn.</summary>
public enum ToolWriteHoldReason
{
    /// <summary>No restrictions from the input: <see cref="ToolWriteMode.AutoExecute"/> is active.</summary>
    None = 0,

    /// <summary>No explicit user setting (<see langword="null"/>): the safe default mode <see cref="ToolWriteMode.Suggest"/>.</summary>
    DefaultSuggest = 1,

    /// <summary>The user deliberately chose <see cref="ToolWriteMode.Suggest"/>.</summary>
    UserSuggest = 2,

    /// <summary>The account or role is read-only (<see cref="ToolWriteMode.ReadOnly"/>).</summary>
    ReadOnly = 3,

    /// <summary>The current user message was recognized as pasted external text.</summary>
    PastedExternalText = 4,

    /// <summary>The previous turn contained untrusted data (the protection carries over to the next turn).</summary>
    PreviousTurnUntrusted = 5,

    /// <summary>The application explicitly marked the turn input as untrusted (for example an email, an attachment or a webhook).</summary>
    ExplicitUntrustedInput = 6,
}

/// <summary>Input of the deterministic write policy evaluation for a single turn (<see cref="ToolWritePolicy.EvaluateTurn"/>).</summary>
public sealed record ToolWriteTurnOptions
{
    /// <summary>The user's saved mode; <see langword="null"/> means no setting and a safe fallback to <see cref="ToolWriteMode.Suggest"/>.</summary>
    public ToolWriteMode? ConfiguredMode { get; init; }

    /// <summary>Optional policy version pinned at the start of the turn (checked live by <see cref="PolicyVerifierAsync"/> before every <see cref="ToolWriteMode.AutoExecute"/> write).</summary>
    public string? PolicyVersion { get; init; }

    /// <summary>
    /// Optional server-side check of the current write policy, called by <see cref="Toolbox"/> right before it runs
    /// a write tool in <see cref="ToolWriteMode.AutoExecute"/>: a change of mode or
    /// setting version during the response holds the write (fail-closed). When the resulting <see cref="ToolWriteTurnEvaluation.EffectiveMode"/>
    /// drops to <see cref="ToolWriteMode.Suggest"/> or <see cref="ToolWriteMode.ReadOnly"/>, the delegate is not assigned to
    /// <see cref="ToolContext.WritePolicyVerifierAsync"/>.
    /// </summary>
    public Func<ToolContext, CancellationToken, ValueTask<ToolWritePolicySnapshot?>>? PolicyVerifierAsync { get; init; }

    /// <summary>The current user message, assessed by <see cref="UntrustedData.AssessPastedText"/>.</summary>
    public string? UserMessage { get; init; }

    /// <summary>Optional thresholds for detecting pasted external text.</summary>
    public PastedTextOptions? PastedTextOptions { get; init; }

    /// <summary>Whether the previous turn contained pasted external text or an untrusted tool result (carries the write hold over to the next turn).</summary>
    public bool PreviousTurnHadUntrustedData { get; init; }

    /// <summary>Explicitly marks the input of this turn as untrusted (for example content from outside the application).</summary>
    public bool ExplicitUntrustedInput { get; init; }

    /// <summary>
    /// Optional list of exact write tool names (Ordinal, without leading, trailing or inner white space) exempt
    /// only from the hold caused by pasted text in the current message (for example <c>add_offer</c>).
    /// The exemption works only in <see cref="ToolWriteMode.AutoExecute"/> with <see cref="UntrustedDataWritePolicy.HoldWrites"/>
    /// and never lifts a hold caused by <see cref="PreviousTurnHadUntrustedData"/>, <see cref="ExplicitUntrustedInput"/>,
    /// an untrusted tool result in this turn, a detected prompt injection, a guard failure or a policy version change.
    /// </summary>
    public IReadOnlyCollection<string>? PastedInputExemptTools { get; init; }

    /// <summary>Additional application data passed to <see cref="ToolContext.Items"/>.</summary>
    public IReadOnlyDictionary<string, object?>? Items { get; init; }

    /// <summary>Optional tenant guard criteria passed to <see cref="ToolContext.GuardCriteria"/>.</summary>
    public InjectionGuardCriteria? GuardCriteria { get; init; }
}

/// <summary>Result of the deterministic write policy evaluation for a turn (<see cref="ToolWritePolicy.EvaluateTurn"/>).</summary>
/// <param name="Context">Turn context ready to pass to <see cref="Toolbox.For"/> or <see cref="Toolbox.ForDrafts(ToolContext, ToolDraftOptions, IToolAuditSink?, Microsoft.Extensions.Logging.ILogger?)"/>.</param>
/// <param name="EffectiveMode">Effective write mode for this turn.</param>
/// <param name="HoldReason">Why the mode was restricted or lowered at the start of the turn.</param>
/// <param name="PastedText">Result of the pasted external text check on the current message.</param>
/// <param name="ShouldCarryOverUntrustedToNextTurn">
/// Whether the input of this turn alone (<c>PastedText.IsPastedExternalText || ExplicitUntrustedInput</c>) requires carrying the protection
/// over to the next turn. The application should combine this signal (OR) with whether an untrusted tool ran during the turn
/// before it passes <see cref="ToolWriteTurnOptions.PreviousTurnHadUntrustedData"/> to the next turn.
/// </param>
/// <param name="HasPastedInputExemptions">Whether the narrow <see cref="ToolContext.UntrustedInputExemptTools"/> exemptions are active in this turn.</param>
public sealed record ToolWriteTurnEvaluation(
    ToolContext Context,
    ToolWriteMode EffectiveMode,
    ToolWriteHoldReason HoldReason,
    PastedTextAssessment PastedText,
    bool ShouldCarryOverUntrustedToNextTurn,
    bool HasPastedInputExemptions);

/// <summary>
/// Deterministic write policy calculator for a single turn, used together
/// with <see cref="Toolbox"/>: missing setting → <see cref="ToolWriteMode.Suggest"/>, detection of pasted external
/// text with the protection carried over to the next turn, optional narrow per-tool exemptions only for the pasted
/// message, and pinning of the policy version <see cref="ToolContext.WritePolicyVersion"/>, which is checked live before a write.
/// </summary>
public static class ToolWritePolicy
{
    /// <summary>
    /// Builds a ready <see cref="ToolContext"/> and the hold reason for a single conversation turn.
    /// </summary>
    public static ToolWriteTurnEvaluation EvaluateTurn(string tenant, string? user = null, ToolWriteTurnOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant, nameof(tenant));
        var opts = options ?? new ToolWriteTurnOptions();
        if (opts.ConfiguredMode is { } mode && !Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(options), mode, "Unknown ToolWriteMode value.");
        }

        var validatedVersion = opts.PolicyVersion is null ? null : ValidateVersion(opts.PolicyVersion, nameof(options));
        var exemptTools = ValidateExemptToolsCopy(opts.PastedInputExemptTools, nameof(options));
        var pasted = UntrustedData.AssessPastedText(opts.UserMessage, opts.PastedTextOptions);
        var carryOverNext = pasted.IsPastedExternalText || opts.ExplicitUntrustedInput;

        ToolWriteMode effectiveMode;
        ToolWriteHoldReason holdReason;
        bool untrustedInput;
        IReadOnlyCollection<string>? attachedExemptions = null;

        if (opts.ConfiguredMode is null)
        {
            effectiveMode = ToolWriteMode.Suggest;
            holdReason = ToolWriteHoldReason.DefaultSuggest;
            untrustedInput = opts.ExplicitUntrustedInput || opts.PreviousTurnHadUntrustedData || pasted.IsPastedExternalText;
        }
        else if (opts.ConfiguredMode == ToolWriteMode.ReadOnly)
        {
            effectiveMode = ToolWriteMode.ReadOnly;
            holdReason = ToolWriteHoldReason.ReadOnly;
            untrustedInput = opts.ExplicitUntrustedInput || opts.PreviousTurnHadUntrustedData || pasted.IsPastedExternalText;
        }
        else if (opts.ConfiguredMode == ToolWriteMode.Suggest)
        {
            effectiveMode = ToolWriteMode.Suggest;
            holdReason = ToolWriteHoldReason.UserSuggest;
            untrustedInput = opts.ExplicitUntrustedInput || opts.PreviousTurnHadUntrustedData || pasted.IsPastedExternalText;
        }
        else
        {
            // ConfiguredMode == AutoExecute: check the untrusted input triggers from the strongest down.
            if (opts.ExplicitUntrustedInput)
            {
                effectiveMode = ToolWriteMode.Suggest;
                holdReason = ToolWriteHoldReason.ExplicitUntrustedInput;
                untrustedInput = true;
            }
            else if (opts.PreviousTurnHadUntrustedData)
            {
                effectiveMode = ToolWriteMode.Suggest;
                holdReason = ToolWriteHoldReason.PreviousTurnUntrusted;
                untrustedInput = true;
            }
            else if (pasted.IsPastedExternalText)
            {
                holdReason = ToolWriteHoldReason.PastedExternalText;
                untrustedInput = true;
                if (exemptTools is { Count: > 0 })
                {
                    // Narrow per-tool exemption (for example add_offer from the same pasted message): the mode stays AutoExecute
                    // with UntrustedInput = true, and Toolbox (UntrustedWritePolicy.HoldWrites) holds all other writes.
                    effectiveMode = ToolWriteMode.AutoExecute;
                    attachedExemptions = exemptTools;
                }
                else
                {
                    // No exemptions -> fail-closed drop to Suggest, which works even without HoldWrites on the Toolbox.
                    effectiveMode = ToolWriteMode.Suggest;
                }
            }
            else
            {
                effectiveMode = ToolWriteMode.AutoExecute;
                holdReason = ToolWriteHoldReason.None;
                untrustedInput = false;
            }
        }

        var context = new ToolContext(tenant, user, effectiveMode)
        {
            Items = opts.Items,
            GuardCriteria = opts.GuardCriteria,
            UntrustedInput = untrustedInput,
            WritePolicyVersion = validatedVersion,
            WritePolicyVerifierAsync = effectiveMode == ToolWriteMode.AutoExecute ? opts.PolicyVerifierAsync : null,
            UntrustedInputExemptTools = attachedExemptions,
        };

        return new ToolWriteTurnEvaluation(
            context,
            effectiveMode,
            holdReason,
            pasted,
            carryOverNext,
            HasPastedInputExemptions: attachedExemptions is { Count: > 0 });
    }

    internal static string ValidateVersion(string version, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version, paramName);
        if (version.Length > ToolWritePolicySnapshot.MaxVersionChars)
        {
            throw new ArgumentException($"The write policy version must have 1 to {ToolWritePolicySnapshot.MaxVersionChars} characters.", paramName);
        }

        if (!string.Equals(version, version.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("The write policy version must not have leading or trailing white space.", paramName);
        }

        var span = version.AsSpan();
        while (!span.IsEmpty)
        {
            var status = Rune.DecodeFromUtf16(span, out var rune, out var consumed);
            if (status != OperationStatus.Done
                || UntrustedData.IsHiddenRune(rune)
                || rune.Value is '\r' or '\n' or '\t' or 0x2028 or 0x2029)
            {
                throw new ArgumentException("The write policy version contains disallowed control characters, hidden characters, line breaks or unpaired surrogates.", paramName);
            }

            span = span[consumed..];
        }

        return version;
    }

    internal static void ValidateVersionVerifierPairing(ToolContext context, string paramName)
    {
        if (context.Mode == ToolWriteMode.AutoExecute
            && context.WritePolicyVersion is not null
            && context.WritePolicyVerifierAsync is null)
        {
            throw new InvalidOperationException(
                "ToolContext.WritePolicyVersion in AutoExecute mode requires ToolContext.WritePolicyVerifierAsync to be set " +
                "(without a verifier the pinned version would not be checked during the turn).");
        }
    }

    internal static IReadOnlyCollection<string>? ValidateExemptToolsCopy(IReadOnlyCollection<string>? tools, string paramName)
    {
        if (tools is null || tools.Count == 0)
        {
            return null;
        }

        var list = new List<string>(tools.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in tools)
        {
            var valid = ValidateExemptToolName(raw, paramName);
            if (seen.Add(valid))
            {
                list.Add(valid);
            }
        }

        return Array.AsReadOnly(list.ToArray());
    }

    internal static HashSet<string>? BuildExemptToolSet(
        IReadOnlyCollection<string>? tools,
        UntrustedDataWritePolicy writePolicy,
        string paramName)
    {
        if (tools is null || tools.Count == 0)
        {
            return null;
        }

        if (writePolicy != UntrustedDataWritePolicy.HoldWrites)
        {
            throw new InvalidOperationException(
                "ToolContext.UntrustedInputExemptTools requires Toolbox.UntrustedWritePolicy = UntrustedDataWritePolicy.HoldWrites " +
                "(otherwise the other write tools would not be held).");
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in tools)
        {
            set.Add(ValidateExemptToolName(raw, paramName));
        }

        return set;
    }

    private static string ValidateExemptToolName(string raw, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(raw, paramName);
        if (raw.Length > 128)
        {
            throw new ArgumentException("The exempt tool name must have 1 to 128 characters.", paramName);
        }

        if (!string.Equals(raw, raw.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("The exempt tool name must not have leading or trailing white space.", paramName);
        }

        var span = raw.AsSpan();
        while (!span.IsEmpty)
        {
            var status = Rune.DecodeFromUtf16(span, out var rune, out var consumed);
            if (status != OperationStatus.Done
                || UntrustedData.IsHiddenRune(rune)
                || Rune.IsWhiteSpace(rune)
                || rune.Value is '\r' or '\n' or '\t' or 0x2028 or 0x2029)
            {
                throw new ArgumentException("The exempt tool name contains disallowed white space, control characters, hidden characters or unpaired surrogates.", paramName);
            }

            span = span[consumed..];
        }

        return raw;
    }
}
