using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ziarno.Tools;

namespace Ziarno.Assistant;

/// <summary>
/// Server-verified anchor of a source cited by the assistant.
/// The model knows only a short token (<see cref="BracketedToken"/>, for example <c>[S1]</c>) and a server-side description
/// (<see cref="ToToolReferenceLine"/>); an optional relative navigation path (<see cref="Route"/>) is stored
/// and rendered only by the server, after a check by <see cref="AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute"/>.
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed record AssistantSourceAnchor
{
    internal const string WireSchema = "ziarno.assistant-source-anchor.v1";
    internal const int MaxKindChars = 64;
    internal const int MaxResourceIdChars = 128;
    internal const int MaxLabelChars = 160;
    internal const int MaxSubtitleChars = 160;

    internal AssistantSourceAnchor(
        string token,
        int number,
        string kind,
        string resourceId,
        string label,
        string? route,
        string? subtitle)
    {
        Token = token;
        Number = number;
        Kind = kind;
        ResourceId = resourceId;
        Label = label;
        Route = route;
        Subtitle = subtitle;
    }

    /// <summary>Short anchor token without brackets (for example <c>S1</c>).</summary>
    public string Token { get; }

    /// <summary>Ordinal number of the anchor in the turn (from 1).</summary>
    public int Number { get; }

    /// <summary>Token in square brackets for use in the model's answer (for example <c>[S1]</c>).</summary>
    public string BracketedToken => $"[{Token}]";

    /// <summary>Kind of source in the application (for example <c>offer</c>, <c>card</c>, <c>invoice</c>).</summary>
    public string Kind { get; }

    /// <summary>Record identifier in the application (checked for disallowed characters).</summary>
    public string ResourceId { get; }

    /// <summary>Server-side label shown to the user next to the citation.</summary>
    public string Label { get; }

    /// <summary>
    /// Optional, verified relative application path that starts with a single <c>/</c>
    /// (without <c>?</c> query parameters or <c>#</c> fragments, as required by <see cref="AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute"/>).
    /// </summary>
    public string? Route { get; }

    /// <summary>Optional short note (for example a page number or a document date).</summary>
    public string? Subtitle { get; }

    /// <summary>
    /// Short reference line to include in the tool result passed to the model (without the <see cref="Route"/> path and
    /// with <c>&lt;tool_data&gt;</c> markers neutralized in <see cref="Label"/> and <see cref="Subtitle"/>, so that the model
    /// uses only the short <see cref="BracketedToken"/> token).
    /// </summary>
    public string ToToolReferenceLine()
    {
        var safeLabel = UntrustedData.Neutralize(Label);
        return Subtitle is null
            ? $"{BracketedToken} {safeLabel}"
            : $"{BracketedToken} {safeLabel} ({UntrustedData.Neutralize(Subtitle)})";
    }

    /// <summary>
    /// Serializes the anchor without reflection (Native AOT) to compact UTF-8 JSON (API/transport JSON with
    /// <c>UnsafeRelaxedJsonEscaping</c>; do not insert the raw result directly into an HTML <c>&lt;script&gt;</c> tag).
    /// </summary>
    public string ToJson() =>
        JsonSerializer.Serialize(
            new AssistantSourceAnchorWire(WireSchema, Token, Number, Kind, ResourceId, Label, Route, Subtitle),
            AssistantJsonContext.ScreenWire.AssistantSourceAnchorWire);
}

/// <summary>Settings of the source anchor registry of one turn (<see cref="AssistantSourceAnchorRegistry"/>).</summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed record AssistantSourceAnchorOptions
{
    public const int DefaultMaxAnchorsPerTurn = 64;
    public const int MaxAllowedAnchorsPerTurn = 512;
    public const int MaxPrefixLength = 4;

    /// <summary>Prefix of anchor tokens (1-4 ASCII letters, <c>S</c> by default, giving <c>[S1]</c>, <c>[S2]</c>…).</summary>
    public string Prefix { get; init; } = "S";

    /// <summary>Maximum number of anchors registered in one turn (64 by default, range 1-512).</summary>
    public int MaxAnchorsPerTurn { get; init; } = DefaultMaxAnchorsPerTurn;

    /// <summary>
    /// When <see langword="false"/> (the default), registering the same <c>(Kind, ResourceId)</c> pair again returns
    /// the anchor already assigned instead of creating another number.
    /// </summary>
    public bool AllowDuplicateResource { get; init; }

    /// <summary>
    /// When <see langword="true"/> (the default), removes Markdown links that the model attached to an anchor token:
    /// inline links <c>[S1](...)</c> (including multi-line ones, with <c>&lt;...&gt;</c>, titles and nested parentheses),
    /// reference links <c>[S1][ref]</c> / <c>[S1][]</c> (keeping adjacent anchors <c>[S1][S2]</c>),
    /// double brackets <c>[[S1]](...)</c> and reference definitions <c>[S1]: https://...</c> (which are not counted as citations).
    /// </summary>
    public bool StripAdjacentMarkdownLinks { get; init; } = true;

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Prefix, nameof(Prefix));
        if (Prefix.Length > MaxPrefixLength)
        {
            throw new ArgumentException($"The anchor prefix can have at most {MaxPrefixLength} ASCII letters.", nameof(Prefix));
        }

        foreach (var c in Prefix)
        {
            if (!char.IsAsciiLetter(c))
            {
                throw new ArgumentException("The anchor prefix can contain only ASCII letters.", nameof(Prefix));
            }
        }

        if (MaxAnchorsPerTurn < 1 || MaxAnchorsPerTurn > MaxAllowedAnchorsPerTurn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxAnchorsPerTurn),
                MaxAnchorsPerTurn,
                $"MaxAnchorsPerTurn must be in the range [1, {MaxAllowedAnchorsPerTurn}].");
        }
    }
}

/// <summary>
/// Result of verifying and cleaning a model answer with <see cref="AssistantSourceAnchorRegistry.SanitizeAnswer"/>.
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed record AssistantAnchoredAnswer
{
    internal AssistantAnchoredAnswer(
        string text,
        IReadOnlyList<AssistantSourceAnchor> citedAnchors,
        IReadOnlyList<string> strippedTokens,
        int strippedMarkdownLinks)
    {
        Text = text;
        CitedAnchors = citedAnchors;
        StrippedTokens = strippedTokens;
        StrippedMarkdownLinks = strippedMarkdownLinks;
    }

    /// <summary>Answer ready to be saved or displayed (with nonexistent references removed or normalized).</summary>
    public string Text { get; }

    /// <summary>Only the verified anchors actually cited in the answer, in the order of first occurrence (without duplicates).</summary>
    public IReadOnlyList<AssistantSourceAnchor> CitedAnchors { get; }

    /// <summary>Normalized reference tokens found in the answer that have no match in the turn's registry (for example <c>S99</c>, <c>S0</c>).</summary>
    public IReadOnlyList<string> StrippedTokens { get; }

    /// <summary>Number of Markdown links (inline targets, reference links and reference definitions) removed by the server.</summary>
    public int StrippedMarkdownLinks { get; }

    /// <summary>True when the model answer referred to at least one nonexistent token.</summary>
    public bool HadUnresolvedReferences => StrippedTokens.Count > 0;

    public bool Equals(AssistantAnchoredAnswer? other) =>
        other is not null
        && string.Equals(Text, other.Text, StringComparison.Ordinal)
        && StrippedMarkdownLinks == other.StrippedMarkdownLinks
        && CitedAnchors.SequenceEqual(other.CitedAnchors)
        && StrippedTokens.SequenceEqual(other.StrippedTokens, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Text, StringComparer.Ordinal);
        hash.Add(StrippedMarkdownLinks);
        foreach (var anchor in CitedAnchors)
        {
            hash.Add(anchor);
        }

        foreach (var token in StrippedTokens)
        {
            hash.Add(token, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Thread-safe registry of source anchors for one assistant turn, bound to the session owner.
/// Read tools register here only verified records that belong to <see cref="Owner"/> and give the model
/// short tokens <c>[S1]</c>, <c>[S2]</c>; before the answer is saved, <see cref="SanitizeAnswer"/> removes unmatched references,
/// strips any attached links and Markdown reference definitions, and returns the exact list of cited anchors.
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed class AssistantSourceAnchorRegistry
{
    private const int MaxBareDestinationParenDepth = 32;
    private const int MaxStoredUnresolvedDigits = 24;
    private const int MaxSanitizePasses = 5;

    private static readonly SearchValues<char> OpenSquareBrackets = SearchValues.Create(['[', '\uFF3B']);
    private static readonly SearchValues<char> GroupSeparators = SearchValues.Create([',', ';', '\u060C', '\u061B', '\uFF0C', '\uFF1B', '\u3001']);
    private static readonly SearchValues<char> LineBreaks = SearchValues.Create(['\r', '\n']);

    private readonly Lock _lock = new();
    private readonly AssistantSourceAnchorOptions _options;
    private readonly List<AssistantSourceAnchor> _anchors = [];
    private readonly Dictionary<(string Kind, string ResourceId), AssistantSourceAnchor> _byResource = new();

    public AssistantSourceAnchorRegistry(AssistantScreenOwner owner, AssistantSourceAnchorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (owner.IsEmpty)
        {
            throw new ArgumentException("The source anchor registry requires a non-empty session owner.", nameof(owner));
        }

        _options = options is null ? new AssistantSourceAnchorOptions() : options with { };
        _options.Validate();
        Owner = owner;
    }

    public AssistantScreenOwner Owner { get; }

    public string Prefix => _options.Prefix;

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _anchors.Count;
            }
        }
    }

    /// <summary>
    /// Registers a source and returns the anchor assigned to it (or the existing one when <see cref="AssistantSourceAnchorOptions.AllowDuplicateResource"/> = <see langword="false"/>).
    /// Throws <see cref="InvalidOperationException"/> once <see cref="AssistantSourceAnchorOptions.MaxAnchorsPerTurn"/> is reached.
    /// </summary>
    public AssistantSourceAnchor Register(
        string kind,
        string resourceId,
        string label,
        string? route = null,
        string? subtitle = null)
    {
        if (!TryRegister(kind, resourceId, label, out var anchor, route, subtitle))
        {
            throw new InvalidOperationException($"The maximum number of source anchors per turn was exceeded ({_options.MaxAnchorsPerTurn}).");
        }

        return anchor!;
    }

    /// <summary>
    /// Tries to register a source in the turn's registry. Returns <see langword="false"/> only when the
    /// <see cref="AssistantSourceAnchorOptions.MaxAnchorsPerTurn"/> limit is exceeded; invalid metadata or an unsafe
    /// <paramref name="route"/> path throw <see cref="ArgumentException"/> (fail-closed).
    /// </summary>
    public bool TryRegister(
        string kind,
        string resourceId,
        string label,
        [NotNullWhen(true)] out AssistantSourceAnchor? anchor,
        string? route = null,
        string? subtitle = null)
    {
        var validatedKind = AssistantScreenRules.Validate(kind, nameof(kind), AssistantSourceAnchor.MaxKindChars);
        var validatedResourceId = AssistantScreenRules.Validate(resourceId, nameof(resourceId), AssistantSourceAnchor.MaxResourceIdChars);
        var validatedLabel = AssistantScreenRules.Validate(label, nameof(label), AssistantSourceAnchor.MaxLabelChars);
        var validatedSubtitle = ValidateOptionalField(subtitle, nameof(subtitle), AssistantSourceAnchor.MaxSubtitleChars);

        string? normalizedRoute = null;
        if (route is not null)
        {
            if (!AssistantAppActionPolicy.TryNormalizeSafeRelativeRoute(route, out normalizedRoute))
            {
                throw new ArgumentException("The source anchor path did not pass the safe relative path check.", nameof(route));
            }
        }

        lock (_lock)
        {
            var key = (validatedKind, validatedResourceId);
            if (!_options.AllowDuplicateResource && _byResource.TryGetValue(key, out var existing))
            {
                anchor = existing;
                return true;
            }

            if (_anchors.Count >= _options.MaxAnchorsPerTurn)
            {
                anchor = null;
                return false;
            }

            var number = _anchors.Count + 1;
            var token = string.Create(CultureInfo.InvariantCulture, $"{_options.Prefix}{number}");
            anchor = new AssistantSourceAnchor(token, number, validatedKind, validatedResourceId, validatedLabel, normalizedRoute, validatedSubtitle);
            _anchors.Add(anchor);
            if (!_options.AllowDuplicateResource)
            {
                _byResource[key] = anchor;
            }

            return true;
        }
    }

    /// <summary>
    /// Finds a registered anchor by token (for example <c>S1</c>, <c>[S1]</c> or <c>[s01]</c>, case-insensitive).
    /// Rejects tokens that contain disallowed control or hidden characters or unpaired surrogates.
    /// </summary>
    public bool TryGetByToken(string? token, [NotNullWhen(true)] out AssistantSourceAnchor? anchor)
    {
        anchor = null;
        if (string.IsNullOrWhiteSpace(token) || AssistantScreenRules.ContainsDisallowedChars(token))
        {
            return false;
        }

        var trimmed = token.AsSpan().Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        var prefix = _options.Prefix;
        if (trimmed.Length <= prefix.Length || trimmed.Length > prefix.Length + 16)
        {
            return false;
        }

        for (var i = 0; i < prefix.Length; i++)
        {
            var c = trimmed[i];
            if (c > 0x7F || !char.IsAsciiLetter(c) || (c | 0x20) != (prefix[i] | 0x20))
            {
                return false;
            }
        }

        var digits = trimmed[prefix.Length..];
        var number = 0;
        foreach (var d in digits)
        {
            if (d is < '0' or > '9')
            {
                return false;
            }

            if (number > (AssistantSourceAnchorOptions.MaxAllowedAnchorsPerTurn / 10) + 1)
            {
                return false;
            }

            number = number * 10 + (d - '0');
        }

        if (number < 1)
        {
            return false;
        }

        lock (_lock)
        {
            if (number <= _anchors.Count)
            {
                anchor = _anchors[number - 1];
                return true;
            }

            return false;
        }
    }

    /// <summary>Defensive copy of all registered anchors in registration order.</summary>
    public IReadOnlyList<AssistantSourceAnchor> Snapshot()
    {
        lock (_lock)
        {
            return _anchors.Count == 0 ? Array.AsReadOnly(Array.Empty<AssistantSourceAnchor>()) : Array.AsReadOnly(_anchors.ToArray());
        }
    }

    /// <summary>
    /// Verifies <c>[S1]</c> / <c>[S1, S2]</c> references in the model answer in guaranteed linear O(N) time.
    /// Removes tokens that have no match in the turn's registry (or, with <paramref name="keepUnresolvedMarkers"/> = <see langword="true"/>,
    /// keeps them in normalized ASCII form without hidden characters, but still reports them), strips optional attached links
    /// and Markdown reference definitions, and returns only the verified anchors actually cited in the answer.
    /// </summary>
    public AssistantAnchoredAnswer SanitizeAnswer(string? answer, bool keepUnresolvedMarkers = false)
    {
        if (string.IsNullOrEmpty(answer))
        {
            return new AssistantAnchoredAnswer("", [], [], 0);
        }

        AssistantSourceAnchor[] snapshot;
        lock (_lock)
        {
            snapshot = _anchors.ToArray();
        }

        var result = SanitizeOnce(answer, snapshot, keepUnresolvedMarkers);

        // A removed token or link can join the text around it into a new marker with a link ([S1[S99]](url) → [S1](url)) or into a reference
        // definition at the start of a line ([S1](url): url2 → [S1]: url2), so the result is cleaned again. The number of passes is fixed
        // (linear time), and the last ones leave unknown tokens in the text, so that removing them cannot form another link.
        var kept = keepUnresolvedMarkers;
        var changed = result.StrippedMarkdownLinks > 0 || (!kept && result.StrippedTokens.Count > 0);
        for (var pass = 2; changed && pass <= MaxSanitizePasses + 2; pass++)
        {
            var reported = kept;   // tokens left in the text would be reported again by every later pass
            kept |= pass >= MaxSanitizePasses;
            var next = SanitizeOnce(result.Text, snapshot, kept);
            changed = next.StrippedMarkdownLinks > 0 || (!kept && next.StrippedTokens.Count > 0);
            result = new AssistantAnchoredAnswer(
                next.Text,
                next.CitedAnchors,
                reported ? result.StrippedTokens : Array.AsReadOnly(result.StrippedTokens.Concat(next.StrippedTokens).ToArray()),
                result.StrippedMarkdownLinks + next.StrippedMarkdownLinks);
        }

        return result;
    }

    private AssistantAnchoredAnswer SanitizeOnce(string answer, AssistantSourceAnchor[] snapshot, bool keepUnresolvedMarkers)
    {
        var firstOpen = IndexOfOpenSquare(answer, 0);
        if (firstOpen < 0)
        {
            return new AssistantAnchoredAnswer(answer, [], [], 0);
        }

        var sb = new StringBuilder(answer.Length);
        var citedOrder = new List<AssistantSourceAnchor>();
        var citedNumbers = new HashSet<int>();
        var strippedTokens = new List<string>();
        var strippedMarkdownLinks = 0;

        var lastCopied = 0;
        var pos = firstOpen;
        var parsedItems = new List<ParsedAnchorItem>(4);
        var scratchItems = new List<ParsedAnchorItem>(4);
        var emittedTokens = new List<string>(4);
        var validGroupSet = new HashSet<int>();
        var prefixTracker = new LinkRefPrefixTracker();
        var linkScanState = new MarkdownLinkScanState();

        while (pos >= 0 && pos < answer.Length)
        {
            if (TryParseAnchorGroup(answer, pos, _options.Prefix, parsedItems, out var closeExclusive))
            {
                var colonDropped = false;
                if (_options.StripAdjacentMarkdownLinks)
                {
                    prefixTracker.AdvanceTo(answer, pos);
                    if (prefixTracker.IsPrefixValid)
                    {
                        var colonPos = closeExclusive;
                        SkipHiddenOnly(answer, ref colonPos);
                        if (colonPos < answer.Length
                            && answer[colonPos] == ':'
                            && TryConsumeLinkReferenceDefinitionTail(answer, colonPos + 1, prefixTracker.QuoteDepth, ref linkScanState, out var plainWord, out var defEndExclusive))
                        {
                            if (!plainWord)
                            {
                                var copyEnd = Math.Max(lastCopied, prefixTracker.LineStart);
                                sb.Append(answer, lastCopied, copyEnd - lastCopied);
                                if (defEndExclusive == answer.Length && copyEnd == prefixTracker.LineStart)
                                {
                                    TrimSingleTrailingLineBreak(sb);
                                }

                                strippedMarkdownLinks++;
                                lastCopied = defEndExclusive;
                                pos = defEndExclusive < answer.Length ? IndexOfOpenSquare(answer, defEndExclusive) : -1;
                                continue;
                            }

                            // "- [S1]: Contract" in a list of sources is a definition too, but nobody meant an address: without the colon
                            // it is ordinary text, and the word stays in the answer.
                            closeExclusive = colonPos + 1;
                            colonDropped = true;
                            strippedMarkdownLinks++;
                        }
                    }
                }

                var matchStart = pos;
                var afterToken = closeExclusive;
                if (_options.StripAdjacentMarkdownLinks)
                {
                    // The loop also closes chained targets such as [S1][evil](https://evil2) and [[S1](u1)](u2),
                    // so that removing the first link never exposes another active Markdown link.
                    while (true)
                    {
                        if (TryConsumeAdjacentMarkdownLink(answer, afterToken, _options.Prefix, scratchItems, prefixTracker.QuoteDepth, ref linkScanState, out var linkEnd))
                        {
                            afterToken = linkEnd;
                            strippedMarkdownLinks++;
                            continue;
                        }

                        if (TryPeelOuterBracketWithMarkdownLink(
                            answer,
                            lastCopied,
                            matchStart,
                            afterToken,
                            _options.Prefix,
                            scratchItems,
                            prefixTracker.QuoteDepth,
                            ref linkScanState,
                            out var newMatchStart,
                            out var newAfterToken))
                        {
                            matchStart = newMatchStart;
                            afterToken = newAfterToken;
                            strippedMarkdownLinks++;
                            continue;
                        }

                        break;
                    }
                }

                emittedTokens.Clear();
                validGroupSet.Clear();
                foreach (var item in parsedItems)
                {
                    if (item.Number is { } number && number >= 1 && number <= snapshot.Length)
                    {
                        var found = snapshot[number - 1];
                        if (validGroupSet.Add(number))
                        {
                            emittedTokens.Add(found.Token);
                        }

                        if (citedNumbers.Add(number))
                        {
                            citedOrder.Add(found);
                        }
                    }
                    else
                    {
                        strippedTokens.Add(item.CanonicalToken);
                        if (keepUnresolvedMarkers)
                        {
                            emittedTokens.Add(item.CanonicalToken);
                        }
                    }
                }

                sb.Append(answer, lastCopied, matchStart - lastCopied);

                if (emittedTokens.Count > 0)
                {
                    sb.Append('[');
                    for (var j = 0; j < emittedTokens.Count; j++)
                    {
                        if (j > 0)
                        {
                            sb.Append(", ");
                        }

                        sb.Append(emittedTokens[j]);
                    }

                    sb.Append(']');
                    if (colonDropped && !char.IsWhiteSpace(answer[afterToken]))
                    {
                        sb.Append(' ');
                    }
                }
                else
                {
                    // The whole group of nonexistent references is removed without leaving double spaces or an orphaned space at the start or before punctuation.
                    TrimOrphanSpaceAroundRemoval(sb, answer, ref afterToken);
                }

                lastCopied = afterToken;
                pos = afterToken < answer.Length ? IndexOfOpenSquare(answer, afterToken) : -1;
            }
            else
            {
                pos = pos + 1 < answer.Length ? IndexOfOpenSquare(answer, pos + 1) : -1;
            }
        }

        sb.Append(answer, lastCopied, answer.Length - lastCopied);
        return new AssistantAnchoredAnswer(
            sb.ToString(),
            citedOrder.Count == 0 ? Array.AsReadOnly(Array.Empty<AssistantSourceAnchor>()) : Array.AsReadOnly(citedOrder.ToArray()),
            strippedTokens.Count == 0 ? Array.AsReadOnly(Array.Empty<string>()) : Array.AsReadOnly(strippedTokens.ToArray()),
            strippedMarkdownLinks);
    }

    private static void TrimSingleTrailingLineBreak(StringBuilder sb)
    {
        if (sb.Length == 0)
        {
            return;
        }

        if (sb[^1] == '\n')
        {
            sb.Length--;
            if (sb.Length > 0 && sb[^1] == '\r')
            {
                sb.Length--;
            }
        }
        else if (sb[^1] == '\r')
        {
            sb.Length--;
        }
    }

    private static void TrimOrphanSpaceAroundRemoval(StringBuilder sb, string source, ref int nextIndex)
    {
        if (sb.Length > 0 && sb[^1] is ' ' or '\t')
        {
            if (nextIndex >= source.Length)
            {
                sb.Length--;
                return;
            }

            var next = source[nextIndex];
            if (next is ' ' or '\t' or '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '\r' or '\n' or '"' or '”' or '’' or '»' or '\'')
            {
                sb.Length--;
            }

            return;
        }

        if ((sb.Length == 0 || sb[^1] is '\n' or '\r' or '(' or '[' or '{' or '„' or '“' or '«' or '‘' or '"')
            && nextIndex < source.Length
            && source[nextIndex] is ' ' or '\t')
        {
            nextIndex++;
        }
    }

    private static int IndexOfOpenSquare(string text, int startIndex)
    {
        var rel = text.AsSpan(startIndex).IndexOfAny(OpenSquareBrackets);
        return rel < 0 ? -1 : startIndex + rel;
    }

    private static bool TryParseAnchorGroup(
        string text,
        int openIndex,
        string prefix,
        List<ParsedAnchorItem> items,
        out int closeExclusive)
    {
        items.Clear();
        closeExclusive = 0;

        var i = openIndex + 1;
        while (true)
        {
            SkipLabelWhitespace(text, ref i);
            if (i >= text.Length)
            {
                return false;
            }

            // Match the ASCII prefix (also full-width, case-insensitive), skipping hidden characters.
            for (var k = 0; k < prefix.Length; k++)
            {
                if (k > 0)
                {
                    SkipHiddenOnly(text, ref i);
                }

                if (i >= text.Length || !AsciiOrFullwidthLetterEquals(text[i], prefix[k]))
                {
                    return false;
                }

                i++;
            }

            SkipHiddenOnly(text, ref i);

            // A run of decimal digits of any length (ASCII, full-width, BMP and non-BMP Unicode Nd).
            var value = 0;
            var overflow = false;
            var digitCount = 0;
            var significantDigits = 0;
            Span<char> digitBuf = stackalloc char[MaxStoredUnresolvedDigits];
            var digitBufLen = 0;
            var truncatedDigits = false;

            while (i < text.Length)
            {
                int nextDigit;
                int consumed;
                if (digitCount > 0)
                {
                    var probe = i;
                    SkipHiddenOnly(text, ref probe);
                    if (probe < text.Length && TryReadDecimalDigit(text, probe, out nextDigit, out consumed))
                    {
                        i = probe + consumed;
                    }
                    else
                    {
                        break;
                    }
                }
                else
                {
                    if (!TryReadDecimalDigit(text, i, out nextDigit, out consumed))
                    {
                        return false;
                    }

                    i += consumed;
                }

                digitCount++;
                if (significantDigits > 0 || nextDigit != 0)
                {
                    significantDigits++;
                    if (digitBufLen < MaxStoredUnresolvedDigits)
                    {
                        digitBuf[digitBufLen++] = (char)('0' + nextDigit);
                    }
                    else
                    {
                        truncatedDigits = true;
                    }
                }

                if (!overflow)
                {
                    if (value > (int.MaxValue - nextDigit) / 10)
                    {
                        overflow = true;
                    }
                    else
                    {
                        value = value * 10 + nextDigit;
                    }
                }
            }

            if (digitCount == 0)
            {
                return false;
            }

            string canonical;
            int? parsedNumber;
            if (!overflow && value >= 1)
            {
                parsedNumber = value;
                canonical = string.Create(CultureInfo.InvariantCulture, $"{prefix}{value}");
            }
            else if (significantDigits == 0)
            {
                parsedNumber = null;
                canonical = string.Concat(prefix, "0");
            }
            else
            {
                parsedNumber = null;
                canonical = truncatedDigits
                    ? string.Concat(prefix, digitBuf[..digitBufLen], "…")
                    : string.Concat(prefix, digitBuf[..digitBufLen]);
            }

            items.Add(new ParsedAnchorItem(parsedNumber, canonical));
            SkipLabelWhitespace(text, ref i);
            if (i >= text.Length)
            {
                return false;
            }

            if (text[i] is ']' or '\uFF3D')
            {
                closeExclusive = i + 1;
                return items.Count > 0;
            }

            if (GroupSeparators.Contains(text[i]))
            {
                i++;
                continue;
            }

            return false;
        }
    }

    private static bool TryPeelOuterBracketWithMarkdownLink(
        string text,
        int minStart,
        int currentStart,
        int currentEnd,
        string prefix,
        List<ParsedAnchorItem> scratchItems,
        int quoteDepth,
        ref MarkdownLinkScanState state,
        out int peeledStart,
        out int peeledEnd)
    {
        peeledStart = currentStart;
        peeledEnd = currentEnd;

        var left = currentStart;
        var right = currentEnd;
        var bestStart = -1;
        var bestEnd = -1;

        while (true)
        {
            if (!TryStepBackOverOpenBracket(text, minStart, left, out var prevOpen))
            {
                break;
            }

            var probeRight = right;
            SkipHiddenOnly(text, ref probeRight);
            if (probeRight >= text.Length || text[probeRight] is not (']' or '\uFF3D'))
            {
                break;
            }

            left = prevOpen;
            right = probeRight + 1;

            if (TryConsumeAdjacentMarkdownLink(text, right, prefix, scratchItems, quoteDepth, ref state, out var linkEnd))
            {
                bestStart = left;
                bestEnd = linkEnd;
                break;
            }
        }

        if (bestStart >= 0)
        {
            peeledStart = bestStart;
            peeledEnd = bestEnd;
            return true;
        }

        return false;
    }

    private static bool TryStepBackOverOpenBracket(string text, int minStart, int index, out int openBracketIndex)
    {
        openBracketIndex = -1;
        var i = index - 1;
        while (i >= minStart)
        {
            var c = text[i];
            if (c is '[' or '\uFF3B')
            {
                if (IsEscapedByOddBackslashes(text, minStart, i))
                {
                    return false;
                }

                openBracketIndex = i;
                return true;
            }

            if (c < 0x80)
            {
                if ((c < 0x20 && c is not ('\r' or '\n' or '\t')) || c == 0x7F)
                {
                    i--;
                    continue;
                }

                return false;
            }

            // A low surrogate with a matching high one, or a single hidden BMP character.
            var start = i;
            if (char.IsLowSurrogate(c) && i > minStart && char.IsHighSurrogate(text[i - 1]))
            {
                start = i - 1;
            }

            var status = Rune.DecodeFromUtf16(text.AsSpan(start, i - start + 1), out var rune, out _);
            if (status != OperationStatus.Done
                || UntrustedData.IsHiddenRune(rune)
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            {
                i = start - 1;
                continue;
            }

            return false;
        }

        return false;
    }

    private static bool IsEscapedByOddBackslashes(string text, int minStart, int index)
    {
        var count = 0;
        var i = index - 1;
        while (i >= minStart && text[i] == '\\')
        {
            count++;
            i--;
        }

        return (count & 1) == 1;
    }

    private static bool TryConsumeAdjacentMarkdownLink(
        string text,
        int indexAfterBracket,
        string prefix,
        List<ParsedAnchorItem> scratchItems,
        int quoteDepth,
        ref MarkdownLinkScanState state,
        out int endExclusive)
    {
        endExclusive = indexAfterBracket;
        var i = indexAfterBracket;
        SkipHiddenOnly(text, ref i);
        if (i >= text.Length)
        {
            return false;
        }

        if (text[i] == '(')
        {
            return TryConsumeCommonMarkInlineLink(text, i, quoteDepth, ref state, out endExclusive);
        }

        if (text[i] is '[' or '\uFF3B')
        {
            // The adjacent anchor [S1][S2] is not a reference link target; it is left for normal evaluation.
            if (TryParseAnchorGroup(text, i, prefix, scratchItems, out _))
            {
                return false;
            }

            return TryConsumeCommonMarkReferenceLabel(text, i, out endExclusive);
        }

        return false;
    }

    /// <summary>
    /// Parses an inline link target according to CommonMark §6.3: <c>( [ws] [dest] [ws title] [ws] )</c>,
    /// with support for single line breaks (no blank lines), <c>&lt;...&gt;</c> targets, balanced parentheses
    /// (limit of 32 levels, as in cmark), <c>\</c> escapes and <c>"..."</c>, <c>'...'</c>, <c>(...)</c> titles,
    /// in guaranteed linear O(N) time over the whole answer.
    /// </summary>
    private static bool TryConsumeCommonMarkInlineLink(
        string text,
        int openParenIndex,
        int quoteDepth,
        ref MarkdownLinkScanState state,
        out int endExclusive)
    {
        endExclusive = openParenIndex;
        var scan = openParenIndex + 1;

        if (!SkipCommonMarkLinkWhitespace(text, ref scan, quoteDepth))
        {
            return false;
        }

        if (scan >= text.Length)
        {
            return false;
        }

        // Empty parentheses [S1]() or [S1](   ) are a valid CommonMark inline link.
        if (text[scan] == ')')
        {
            endExclusive = scan + 1;
            return true;
        }

        // Link target (required if there is any content before ')').
        if (!TryConsumeLinkDestination(text, ref scan, ref state))
        {
            return false;
        }

        var afterDest = scan;
        if (!SkipCommonMarkLinkWhitespace(text, ref scan, quoteDepth))
        {
            return false;
        }

        if (scan >= text.Length)
        {
            return false;
        }

        if (text[scan] == ')')
        {
            endExclusive = scan + 1;
            return true;
        }

        // An optional title must be separated from the target by at least one whitespace character.
        if (scan == afterDest)
        {
            return false;
        }

        if (!TryConsumeLinkTitle(text, ref scan, ref state))
        {
            return false;
        }

        if (!SkipCommonMarkLinkWhitespace(text, ref scan, quoteDepth))
        {
            return false;
        }

        if (scan < text.Length && text[scan] == ')')
        {
            endExclusive = scan + 1;
            return true;
        }

        return false;
    }

    private static bool TryConsumeCommonMarkReferenceLabel(string text, int openBracketIndex, out int endExclusive)
    {
        endExclusive = openBracketIndex;
        var scan = openBracketIndex + 1;
        if (scan >= text.Length)
        {
            return false;
        }

        // Collapsed reference link [S1][].
        if (text[scan] is ']' or '\uFF3D')
        {
            endExclusive = scan + 1;
            return true;
        }

        var hasNonWhitespace = false;
        var sawLineBreakSinceNonWs = false;
        while (scan < text.Length)
        {
            var c = text[scan];
            if (c == '\\' && scan + 1 < text.Length && IsAsciiPunctuation(text[scan + 1]))
            {
                hasNonWhitespace = true;
                sawLineBreakSinceNonWs = false;
                scan += 2;
                continue;
            }

            if (c is '[' or '\uFF3B')
            {
                // CommonMark §6.5 forbids an unescaped '[' in a reference label; this also guarantees O(N).
                return false;
            }

            if (c is ']' or '\uFF3D')
            {
                if (!hasNonWhitespace)
                {
                    return false;
                }

                endExclusive = scan + 1;
                return true;
            }

            if (c is '\r' or '\n')
            {
                ConsumeSingleLineBreak(text, ref scan);
                if (sawLineBreakSinceNonWs)
                {
                    return false;
                }

                sawLineBreakSinceNonWs = true;
                continue;
            }

            if (c is ' ' or '\t')
            {
                scan++;
                continue;
            }

            hasNonWhitespace = true;
            sawLineBreakSinceNonWs = false;
            scan++;
        }

        return false;
    }

    private static bool TryConsumeLinkReferenceDefinitionTail(
        string text,
        int afterColonIndex,
        int quoteDepth,
        ref MarkdownLinkScanState state,
        out bool plainWord,
        out int defEndExclusive)
    {
        plainWord = false;
        defEndExclusive = afterColonIndex;
        var scan = afterColonIndex;
        if (!SkipCommonMarkLinkWhitespace(text, ref scan, quoteDepth))
        {
            return false;
        }

        if (scan >= text.Length)
        {
            return false;
        }

        var destination = scan;
        if (!TryConsumeLinkDestination(text, ref scan, ref state))
        {
            return false;
        }

        var afterDest = scan;
        plainWord = IsPlainWord(text.AsSpan(destination, afterDest - destination));
        var destEndsAtEol = TrySkipHorizontalSpaceToEol(text, afterDest, out var afterDestLineEnd);

        // Try an optional title (separated by whitespace or a single line break).
        var titleScan = afterDest;
        if (SkipCommonMarkLinkWhitespace(text, ref titleScan, quoteDepth)
            && titleScan > afterDest
            && titleScan < text.Length
            && text[titleScan] is '"' or '\'' or '(')
        {
            var probe = titleScan;
            if (TryConsumeLinkTitle(text, ref probe, ref state)
                && TrySkipHorizontalSpaceToEol(text, probe, out var afterTitleLineEnd))
            {
                defEndExclusive = afterTitleLineEnd;
                return true;
            }
        }

        if (destEndsAtEol)
        {
            defEndExclusive = afterDestLineEnd;
            return true;
        }

        return false;
    }

    /// <summary>A word or a file name ("Contract", "contract.pdf") rather than an address: no scheme, path, escape or entity.</summary>
    private static bool IsPlainWord(ReadOnlySpan<char> destination)
    {
        destination = destination.Trim();
        if (destination is ['„' or '“' or '«' or '"', .., '”' or '“' or '»' or '"']) destination = destination[1..^1];
        if (destination is [.., >= '0' and <= '9', '%']) destination = destination[..^1];
        if (destination is ['§', ..]) destination = destination[1..];
        if (destination.IsEmpty) return false;
        foreach (var c in destination)
        {
            if (!char.IsLetterOrDigit(c) && c is not ('.' or ',' or '-' or '_' or '\u00A0' or '\u202F'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryConsumeLinkDestination(string text, ref int index, ref MarkdownLinkScanState state)
    {
        if (index >= text.Length)
        {
            return false;
        }

        if (text[index] == '<')
        {
            var scan = index + 1;
            if (scan < state.NoCloseAngleUntil)
            {
                return false;
            }

            while (scan < text.Length)
            {
                var c = text[scan];
                if (c is '\r' or '\n' or '<')
                {
                    if (c is '\r' or '\n')
                    {
                        state.NoCloseAngleUntil = Math.Max(state.NoCloseAngleUntil, scan);
                    }

                    return false;
                }

                if (c == '\\' && scan + 1 < text.Length && IsAsciiPunctuation(text[scan + 1]))
                {
                    scan += 2;
                    continue;
                }

                if (c == '>')
                {
                    index = scan + 1;
                    return true;
                }

                scan++;
            }

            state.NoCloseAngleUntil = text.Length;
            return false;
        }

        // Bare target without '<...>' (CommonMark §6.3): non-empty, no whitespace or ASCII control characters, balanced parentheses (limit 32).
        var start = index;
        var pos = index;
        var parenDepth = 0;
        while (pos < text.Length)
        {
            var c = text[pos];
            if (c <= 0x20 || c == 0x7F)
            {
                break;
            }

            if (c == '\\' && pos + 1 < text.Length && IsAsciiPunctuation(text[pos + 1]))
            {
                pos += 2;
                continue;
            }

            if (c == '(')
            {
                parenDepth++;
                if (parenDepth > MaxBareDestinationParenDepth)
                {
                    return false;
                }

                pos++;
                continue;
            }

            if (c == ')')
            {
                if (parenDepth == 0)
                {
                    break;
                }

                parenDepth--;
                pos++;
                continue;
            }

            pos++;
        }

        if (pos == start || parenDepth != 0)
        {
            return false;
        }

        index = pos;
        return true;
    }

    private static bool TryConsumeLinkTitle(string text, ref int index, ref MarkdownLinkScanState state)
    {
        if (index >= text.Length)
        {
            return false;
        }

        var open = text[index];
        char close;
        int noCloseFloor;
        if (open == '"')
        {
            close = '"';
            noCloseFloor = state.NoCloseDoubleQuoteUntil;
        }
        else if (open == '\'')
        {
            close = '\'';
            noCloseFloor = state.NoCloseSingleQuoteUntil;
        }
        else if (open == '(')
        {
            close = ')';
            noCloseFloor = state.NoCloseParenTitleUntil;
        }
        else
        {
            return false;
        }

        var scan = index + 1;
        if (scan < noCloseFloor)
        {
            return false;
        }

        var lineIsBlank = false;
        while (scan < text.Length)
        {
            var c = text[scan];
            if (c == '\\' && scan + 1 < text.Length && IsAsciiPunctuation(text[scan + 1]))
            {
                lineIsBlank = false;
                scan += 2;
                continue;
            }

            if (c == close)
            {
                index = scan + 1;
                return true;
            }

            if (open == '(' && c == '(')
            {
                // CommonMark §6.3: a title in parentheses (...) must not contain an unescaped '('.
                return false;
            }

            if (c is '\r' or '\n')
            {
                ConsumeSingleLineBreak(text, ref scan);
                if (lineIsBlank)
                {
                    RecordNoCloseFloor(open, scan, ref state);
                    return false;
                }

                lineIsBlank = true;
                continue;
            }

            if (c is not (' ' or '\t'))
            {
                lineIsBlank = false;
            }

            scan++;
        }

        RecordNoCloseFloor(open, text.Length, ref state);
        return false;
    }

    private static void RecordNoCloseFloor(char open, int floor, ref MarkdownLinkScanState state)
    {
        if (open == '"')
        {
            state.NoCloseDoubleQuoteUntil = Math.Max(state.NoCloseDoubleQuoteUntil, floor);
        }
        else if (open == '\'')
        {
            state.NoCloseSingleQuoteUntil = Math.Max(state.NoCloseSingleQuoteUntil, floor);
        }
        else if (open == '(')
        {
            state.NoCloseParenTitleUntil = Math.Max(state.NoCloseParenTitleUntil, floor);
        }
    }

    /// <summary>
    /// Whitespace inside a link, with at most one line break. On the next line it also skips the markers of the quote that the link stands in
    /// (<paramref name="quoteDepth"/>). More markers than that begin another quote, so the link does not go on there: "[S1]:⏎> 95%".
    /// </summary>
    private static bool SkipCommonMarkLinkWhitespace(string text, ref int index, int quoteDepth)
    {
        var lineBreaks = 0;
        while (index < text.Length)
        {
            var c = text[index];
            if (c is ' ' or '\t')
            {
                index++;
                continue;
            }

            if (c is '\r' or '\n')
            {
                lineBreaks++;
                if (lineBreaks > 1)
                {
                    return false;
                }

                ConsumeSingleLineBreak(text, ref index);
                SkipOptionalBlockquoteMarkers(text, ref index, quoteDepth);
                var next = index;
                while (next < text.Length && text[next] is ' ' or '\t')
                {
                    next++;
                }

                if (next < text.Length && text[next] == '>')
                {
                    return false;
                }

                continue;
            }

            var beforeHidden = index;
            SkipHiddenOnly(text, ref index);
            if (index > beforeHidden)
            {
                continue;
            }

            break;
        }

        return true;
    }

    /// <summary>
    /// Up to <paramref name="limit"/> quote markers at the start of a next line. The indentation before them is not counted: a quote in a list
    /// item has more of it.
    /// </summary>
    private static void SkipOptionalBlockquoteMarkers(string text, ref int index, int limit)
    {
        for (var probe = index; limit > 0 && probe < text.Length && text[probe] is ' ' or '\t' or '>'; probe++)
        {
            if (text[probe] == '>')
            {
                index = probe + 1;
                limit--;
            }
        }
    }

    private static bool TrySkipHorizontalSpaceToEol(string text, int index, out int afterLineEnd)
    {
        var scan = index;
        while (scan < text.Length)
        {
            var c = text[scan];
            if (c is ' ' or '\t')
            {
                scan++;
                continue;
            }

            if (c is '\r' or '\n')
            {
                ConsumeSingleLineBreak(text, ref scan);
                afterLineEnd = scan;
                return true;
            }

            var beforeHidden = scan;
            SkipHiddenOnly(text, ref scan);
            if (scan > beforeHidden)
            {
                continue;
            }

            afterLineEnd = index;
            return false;
        }

        afterLineEnd = text.Length;
        return true;
    }

    private static void ConsumeSingleLineBreak(string text, ref int index)
    {
        if (text[index] == '\r')
        {
            index++;
            if (index < text.Length && text[index] == '\n')
            {
                index++;
            }
        }
        else if (text[index] == '\n')
        {
            index++;
        }
    }

    private static bool IsAsciiPunctuation(char c) =>
        c is >= '!' and <= '/'
            or >= ':' and <= '@'
            or >= '[' and <= '`'
            or >= '{' and <= '~';

    /// <summary>
    /// Whitespace in the label <c>[S1, S2]</c>, also across a line break: CommonMark collapses it to a space, so "[S1⏎]: url" is a
    /// definition of the same [S1]. An empty line ends the label.
    /// </summary>
    private static void SkipLabelWhitespace(string text, ref int index)
    {
        while (true)
        {
            SkipWsOrHidden(text, ref index);
            if (index >= text.Length || text[index] is not ('\r' or '\n'))
            {
                return;
            }

            var next = index;
            ConsumeSingleLineBreak(text, ref next);
            SkipOptionalBlockquoteMarkers(text, ref next, int.MaxValue);
            SkipWsOrHidden(text, ref next);
            if (next >= text.Length || text[next] is '\r' or '\n')
            {
                return;
            }

            index = next;
        }
    }

    private static void SkipWsOrHidden(string text, ref int index)
    {
        while (index < text.Length)
        {
            var c = text[index];
            if (c is ' ' or '\t')
            {
                index++;
                continue;
            }

            if (c < 0x80)
            {
                if (c < 0x20 && c is not ('\r' or '\n'))
                {
                    index++;
                    continue;
                }

                if (c == 0x7F)
                {
                    index++;
                    continue;
                }

                break;
            }

            var status = Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out var consumed);
            if (status != OperationStatus.Done)
            {
                index++;
                continue;
            }

            if (UntrustedData.IsHiddenRune(rune)
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpaceSeparator)
            {
                index += consumed;
                continue;
            }

            break;
        }
    }

    private static void SkipHiddenOnly(string text, ref int index)
    {
        while (index < text.Length)
        {
            var c = text[index];
            if (c < 0x80)
            {
                if ((c < 0x20 && c is not ('\r' or '\n' or '\t')) || c == 0x7F)
                {
                    index++;
                    continue;
                }

                break;
            }

            var status = Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out var consumed);
            if (status != OperationStatus.Done)
            {
                index++;
                continue;
            }

            if (UntrustedData.IsHiddenRune(rune)
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            {
                index += consumed;
                continue;
            }

            break;
        }
    }

    private static bool AsciiOrFullwidthLetterEquals(char actual, char expected)
    {
        if (actual is >= '\uFF21' and <= '\uFF3A' or >= '\uFF41' and <= '\uFF5A')
        {
            actual = (char)(actual - 0xFEE0);
        }

        return actual <= 0x7F && char.IsAsciiLetter(actual) && (actual | 0x20) == (expected | 0x20);
    }

    private static bool TryReadDecimalDigit(string text, int index, out int digit, out int consumed)
    {
        var c = text[index];
        if (c is >= '0' and <= '9')
        {
            digit = c - '0';
            consumed = 1;
            return true;
        }

        if (c is >= '\uFF10' and <= '\uFF19')
        {
            digit = c - '\uFF10';
            consumed = 1;
            return true;
        }

        if (c < 0x80)
        {
            digit = 0;
            consumed = 0;
            return false;
        }

        var status = Rune.DecodeFromUtf16(text.AsSpan(index), out _, out var utf16Len);
        if (status != OperationStatus.Done)
        {
            digit = 0;
            consumed = 0;
            return false;
        }

        var d = CharUnicodeInfo.GetDecimalDigitValue(text, index);
        if (d >= 0)
        {
            digit = d;
            consumed = utf16Len;
            return true;
        }

        digit = 0;
        consumed = 0;
        return false;
    }

    private static string? ValidateOptionalField(string? value, string paramName, int maxLength)
    {
        if (value is null)
        {
            return null;
        }

        if (AssistantScreenRules.ContainsDisallowedChars(value))
        {
            throw new ArgumentException("An optional source anchor field contains disallowed control or hidden characters or unpaired surrogates.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"An optional source anchor field can have at most {maxLength} characters.", paramName);
        }

        return trimmed;
    }

    private readonly record struct ParsedAnchorItem(int? Number, string CanonicalToken);

    private struct MarkdownLinkScanState
    {
        public int NoCloseAngleUntil;
        public int NoCloseDoubleQuoteUntil;
        public int NoCloseSingleQuoteUntil;
        public int NoCloseParenTitleUntil;
    }

    /// <summary>
    /// Linear O(N) tracker of the start of a line for detecting reference definitions <c>[S1]: https://...</c> without moving the cursor
    /// back. Whitespace, quote markers and list markers may stand before a definition. The indentation is not counted: how many spaces make
    /// a code block depends on the list around it, and removing such a line from code does less harm than a replaced address under [S1].
    /// </summary>
    private struct LinkRefPrefixTracker
    {
        private int _cursor;
        private bool _prefixValid;

        public LinkRefPrefixTracker()
        {
            _cursor = 0;
            LineStart = 0;
            _prefixValid = true;
        }

        public int LineStart { get; private set; }

        public bool IsPrefixValid => _prefixValid;

        /// <summary>Number of quote markers before the text of the current line.</summary>
        public int QuoteDepth { get; private set; }

        public void AdvanceTo(string text, int target)
        {
            while (_cursor < target)
            {
                if (!_prefixValid)
                {
                    var rel = text.AsSpan(_cursor, target - _cursor).IndexOfAny(LineBreaks);
                    if (rel < 0)
                    {
                        _cursor = target;
                        return;
                    }

                    _cursor += rel;
                }

                var c = text[_cursor];
                if (c is '\r' or '\n')
                {
                    ConsumeSingleLineBreak(text, ref _cursor);
                    LineStart = _cursor;
                    QuoteDepth = 0;
                    _prefixValid = true;
                    continue;
                }

                if (c is ' ' or '\t' or '>')
                {
                    QuoteDepth += c == '>' ? 1 : 0;
                    _cursor++;
                    continue;
                }

                if (ListMarkerLength(text.AsSpan(_cursor)) is > 0 and var marker)
                {
                    _cursor += marker;
                    continue;
                }

                if (c < 0x80)
                {
                    if (c < 0x20 || c == 0x7F)
                    {
                        _cursor++;
                        continue;
                    }

                    _prefixValid = false;
                    _cursor++;
                    continue;
                }

                var status = Rune.DecodeFromUtf16(text.AsSpan(_cursor), out var rune, out var consumed);
                if (status != OperationStatus.Done)
                {
                    _cursor++;
                    continue;
                }

                if (UntrustedData.IsHiddenRune(rune)
                    || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
                {
                    _cursor += consumed;
                    continue;
                }

                _prefixValid = false;
                _cursor += consumed;
            }
        }

        /// <summary>A list marker with whitespace after it: "-", "+", "*", "1." or "1)"; 0 when it is not a list marker.</summary>
        private static int ListMarkerLength(ReadOnlySpan<char> text)
        {
            var length = 0;
            if (text[0] is '-' or '+' or '*')
            {
                length = 1;
            }
            else
            {
                while (length < 9 && length < text.Length && char.IsAsciiDigit(text[length]))
                {
                    length++;
                }

                length = length > 0 && length < text.Length && text[length] is '.' or ')' ? length + 1 : 0;
            }

            return length > 0 && length < text.Length && text[length] is ' ' or '\t' ? length : 0;
        }
    }
}
