using System.Net.Http;
using System.Text;
using Microsoft.Extensions.AI;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>
/// Skipping inserted page markers and footers in quotes that cross a page boundary in <see cref="AnswerVerifier"/>: a fallback after
/// exact matching, masking of marker numbers in <c>VerifyPages</c>, support for CR/LF and hyphenated words, and fail-closed behavior
/// for ordinary prose, the Polish "p. 14" and parts that are too short.
/// </summary>
public sealed class CrossPageQuoteTests
{

    // ---------------------------------------------------------------- AnswerVerifier: a quote across a page boundary

    [Fact]
    public void VerifyEvidence_VerifyPages_and_LocateQuote_match_a_quote_across_pages_with_markers_and_footers()
    {
        SourcePage[] pages =
        [
            new(13, "Wymagane jest świadectwo kwalifikacyjne uprawniające do zajmowania się eksploatacją urządzeń na stanowisku dozoru o"),
            new(14, "napięciu powyżej 1kV dla stacji transformatorowych oraz linii kablowych."),
        ];

        // The model inserted "[strona 14]\nstr. 14" between the pages.
        const string crossPageQuote = "dozoru o\n[strona 14]\nstr. 14\nnapięciu powyżej 1kV";
        var evidence = AnswerVerifier.VerifyEvidence(
            crossPageQuote,
            [new EvidenceValue("napiecie", 1m)],
            pages,
            statedPage: 13,
            new EvidenceOptions { QuoteParts = true });

        Assert.True(evidence.Quote.Found);
        Assert.Equal(QuoteCoverage.Whole, evidence.Quote.Coverage);
        Assert.Equal(13, evidence.Quote.Page);
        Assert.Equal(14, evidence.Quote.LastPage);
        Assert.Equal(EvidenceLocation.InQuote, Assert.Single(evidence.Values).Location);

        // LocateQuote returns exact UTF-16 ranges on pages 13–14 and the original text without invented markers.
        var located = AnswerVerifier.LocateQuote(crossPageQuote, pages, new QuoteLocateOptions { StatedPage = 13 });
        Assert.True(located.Found);
        Assert.True(located.IsUnique);
        Assert.Equal(13, located.Page);
        Assert.Equal(14, located.LastPage);
        Assert.Contains("dozoru o", located.OriginalText, StringComparison.Ordinal);
        Assert.Contains("napięciu powyżej 1kV", located.OriginalText, StringComparison.Ordinal);

        // All marker variants (including CRLF, CR alone, a comment + footer on one line, p. 14 of 25, [str.14]).
        string[] variants =
        [
            "dozoru o\n<!-- strona 14 -->\nnapięciu powyżej 1kV",
            "dozoru o [strona 14] napięciu powyżej 1kV",
            "dozoru o [str.14] napięciu powyżej 1kV",
            "dozoru o\nStrona 14 z 25\nnapięciu powyżej 1kV",
            "dozoru o\ns. 14\nnapięciu powyżej 1kV",
            "dozoru o\n- 14 -\nnapięciu powyżej 1kV",
            "dozoru o\n[page 14 of 25]\nPage 14\np. 14 of 25\nnapięciu powyżej 1kV",
            "dozoru o\r[strona 14]\rstr. 14\rnapięciu powyżej 1kV",
            "dozoru o\n<!-- strona 14 --> str. 14\nnapięciu powyżej 1kV",
        ];
        foreach (var variant in variants)
        {
            var check = AnswerVerifier.VerifyEvidence(variant, [], pages, statedPage: 13);
            Assert.True(check.Quote.Found, $"Variant not found: {variant}");
            Assert.Equal(13, check.Quote.Page);
            Assert.Equal(14, check.Quote.LastPage);
        }

        // A hyphenated word across a page boundary with a marker in the middle.
        SourcePage[] hyphenPages =
        [
            new(13, "Wykonawca przedłoży dokumenty dotyczące zabezpie-"),
            new(14, "czenia należytego wykonania umowy w terminie."),
        ];
        var hyphenCheck = AnswerVerifier.VerifyEvidence(
            "dotyczące zabezpie-\n[strona 14]\nstr. 14\nczenia należytego wykonania",
            [],
            hyphenPages,
            statedPage: 13);
        Assert.True(hyphenCheck.Quote.Found);
        Assert.Equal(13, hyphenCheck.Quote.Page);
        Assert.Equal(14, hyphenCheck.Quote.LastPage);

        // VerifyPages with a quote that has an inline [strona 14] marker: the number 14 from the removed marker does not leak as
        // an unsupported numeric claim (even with IgnoreSmallIntegers = false), and the number from the quote (1) is supported.
        var inlineCheck = AnswerVerifier.VerifyPages(
            "Dokument wymaga „dozoru o [strona 14] napięciu powyżej 1kV”.",
            pages,
            new AnswerVerifierOptions { IgnoreSmallIntegers = false, NumbersInQuotedFragment = true });
        Assert.True(inlineCheck.AllSupported, inlineCheck.Describe());
        Assert.Equal(13, inlineCheck.Claims.First(c => c.Kind == ClaimKind.Quote).Page);
        Assert.DoesNotContain(inlineCheck.Claims, c => c.Kind == ClaimKind.Number && c.Text == "14");

        // The number 14 outside the quote, in prose, is still not masked (fail-closed).
        var leakedOutside = AnswerVerifier.VerifyPages(
            "Na pozycji 14 dokument wymaga „dozoru o [strona 14] napięciu powyżej 1kV”.",
            pages);
        Assert.False(leakedOutside.AllSupported);
        Assert.Contains(leakedOutside.Unsupported, c => c.Kind == ClaimKind.Number && c.Text == "14");

        // LocateQuote with MaxMatches = 1 and StatedPage uses the cleaned quote also in the targeted search.
        SourcePage[] repeatedPages =
        [
            new(1, "Pierwsze wystąpienie na stanowisku dozoru o"),
            new(2, "napięciu powyżej 1kV w części wstępnej."),
            new(13, "Drugie wystąpienie na stanowisku dozoru o"),
            new(14, "napięciu powyżej 1kV w załączniku technicznym."),
        ];
        var targeted = AnswerVerifier.LocateQuote(
            crossPageQuote,
            repeatedPages,
            new QuoteLocateOptions { StatedPage = 13, MaxMatches = 1 });
        Assert.True(targeted.Found);
        Assert.True(targeted.MatchesTruncated);
        Assert.False(targeted.IsUnique);
        Assert.Equal(13, targeted.Page);
        Assert.Equal(14, targeted.LastPage);
    }

    [Fact]
    public void QuoteParts_handles_page_boundaries_and_ellipses_with_a_marker_and_blocks_too_short_parts()
    {
        var filler = string.Join(' ', Enumerable.Repeat("Dodatkowy akapit opisu przedmiotu zamówienia bez szukanej frazy.", 25));
        SourcePage[] distantPages =
        [
            new(1, "Zamawiający wymaga wniesienia wadium w wysokości 30 000 zł. " + filler),
            new(13, "Inny akapit. Na stanowisku dozoru o"),
            new(14, "napięciu powyżej 1kV wymagany jest wpis do rejestru."),
        ];

        // Distance > 800 characters (MaxEvidenceSpan): Whole is not enough, so QuoteParts applies and finds both parts (part 2 across pages).
        var partsEvidence = AnswerVerifier.VerifyEvidence(
            "wniesienia wadium w wysokości 30 000 zł […] dozoru o\n[strona 14]\nstr. 14\nnapięciu powyżej 1kV",
            [new EvidenceValue("wadium", 30_000m)],
            distantPages,
            statedPage: 1,
            new EvidenceOptions { QuoteParts = true });
        Assert.False(partsEvidence.Quote.Found);
        Assert.Equal(QuoteCoverage.AllParts, partsEvidence.Quote.Coverage);
        Assert.Equal(2, partsEvidence.Quote.Parts.Count);
        Assert.Equal(1, partsEvidence.Quote.Parts[0].Page);
        Assert.Equal(13, partsEvidence.Quote.Parts[1].Page);
        Assert.Equal(14, partsEvidence.Quote.Parts[1].LastPage);
        Assert.Equal(EvidenceLocation.InQuote, Assert.Single(partsEvidence.Values).Location);

        // A page label alone between two ellipses does not degrade AllParts to SomeParts.
        var betweenEllipses = AnswerVerifier.VerifyEvidence(
            "wniesienia wadium w wysokości 30 000 zł […] [strona 14] […] napięciu powyżej 1kV wymagany",
            [],
            distantPages,
            statedPage: 1,
            new EvidenceOptions { QuoteParts = true });
        Assert.Equal(QuoteCoverage.AllParts, betweenEllipses.Quote.Coverage);
        Assert.Equal(2, betweenEllipses.Quote.Parts.Count);

        // A marker alone after an ellipsis at the end of an existing quote (like "quote […]") reduces to the literal quote on page 1.
        var trailingMarker = AnswerVerifier.VerifyEvidence(
            "wniesienia wadium w wysokości 30 000 zł […] [strona 14]",
            [],
            distantPages,
            statedPage: 1,
            new EvidenceOptions { QuoteParts = true });
        Assert.True(trailingMarker.Quote.Found);
        Assert.Equal(QuoteCoverage.Whole, trailingMarker.Quote.Coverage);
        Assert.Equal(1, trailingMarker.Quote.Page);
        Assert.Equal(1, trailingMarker.Quote.LastPage);

        // A nonexistent part + a page marker alone gives < 2 real parts, so Coverage = None (fail-closed);
        // a real part + a marker + an invented part gives SomeParts (2 parts, no false AllParts).
        var noRealParts = AnswerVerifier.VerifyEvidence(
            "nieistniejący fragment umowy […] [strona 14]",
            [],
            distantPages,
            statedPage: 1,
            new EvidenceOptions { QuoteParts = true });
        Assert.Equal(QuoteCoverage.None, noRealParts.Quote.Coverage);
        Assert.Empty(noRealParts.Quote.Parts);

        var mixedWithMarker = AnswerVerifier.VerifyEvidence(
            "wniesienia wadium w wysokości 30 000 zł […] [strona 14] […] wymyślony fragment bez pokrycia",
            [],
            distantPages,
            statedPage: 1,
            new EvidenceOptions { QuoteParts = true });
        Assert.Equal(QuoteCoverage.SomeParts, mixedWithMarker.Quote.Coverage);
        Assert.Equal(2, mixedWithMarker.Quote.Parts.Count);
        Assert.True(mixedWithMarker.Quote.Parts[0].Found);
        Assert.False(mixedWithMarker.Quote.Parts[1].Found);

        // The part "[strona 14]\nwynosi" has < MinPartWords (1 < 2) after the marker is removed, so it fails and reports TooShort = true.
        SourcePage[] shortGuardPages =
        [
            new(1, "Kwota wadium wynosi pięćdziesiąt tysięcy złotych. " + filler),
            new(2, "Termin płatności wynosi czternaście dni od daty doręczenia faktury."),
        ];
        var guarded = AnswerVerifier.VerifyEvidence(
            "Kwota wadium wynosi pięćdziesiąt […] [strona 2]\nwynosi",
            [],
            shortGuardPages,
            statedPage: 1,
            new EvidenceOptions { QuoteParts = true, MinPartWords = 2 });
        Assert.Equal(QuoteCoverage.SomeParts, guarded.Quote.Coverage);
        Assert.Equal(2, guarded.Quote.Parts.Count);
        Assert.True(guarded.Quote.Parts[0].Found);
        Assert.False(guarded.Quote.Parts[1].Found);
        Assert.True(guarded.Quote.Parts[1].TooShort);
    }

    [Fact]
    public void Skipping_page_markers_works_only_as_a_fallback_and_does_not_cut_prose_or_the_Polish_point_reference()
    {
        // 1. When the source literally contains "[strona 14]", the exact match with this text wins.
        SourcePage[] literalSource = [new(5, "W instrukcji wpisano znacznik [strona 14] jako przykład.")];
        var literal = AnswerVerifier.LocateQuote("znacznik [strona 14] jako przykład", literalSource);
        Assert.True(literal.Found);
        Assert.Equal("znacznik [strona 14] jako przykład", literal.OriginalText);

        // 2. In Verify with several sources, an exact match in source 1 wins over the fallback in source 0.
        var multi = AnswerVerifier.Verify(
            "Cytat: „znacznik [strona 14] jako przykład”.",
            ["Tekst zawiera znacznik jako przykład bez numeru.", "W instrukcji wpisano znacznik [strona 14] jako przykład."]);
        var quoteClaim = Assert.Single(multi.Claims, c => c.Kind == ClaimKind.Quote);
        Assert.True(quoteClaim.Supported);
        Assert.Equal(1, quoteClaim.Source);

        // 3. Ordinary inline prose, the Polish "p. 14" (a point or item, not a page), joined "strona14"/"page14", "art. 14", "FV 14/25"
        //    and non-ASCII digits are never cut out.
        SourcePage[] contract = [new(1, "Szczegóły zawiera umowa w załączniku bez odwołania do numeru.")];
        string[] mustStayFailClosed =
        [
            "Szczegóły zawiera str. 14 umowa",
            "Szczegóły zawiera art. 14 umowa",
            "Szczegóły zawiera\nFV 14/25\numowa",
            "Szczegóły zawiera\np. 14\numowa",
            "Szczegóły zawiera\nstrona14\numowa",
            "Szczegóły zawiera\npage14\numowa",
            "Szczegóły zawiera\nstr. \u0661\u0664\numowa",
        ];
        foreach (var candidate in mustStayFailClosed)
        {
            Assert.False(AnswerVerifier.VerifyEvidence(candidate, [], contract).Quote.Found, $"Must not match: {candidate}");
        }
    }

    private sealed class StubChatClient(Func<IEnumerable<ChatMessage>, CancellationToken, Task<ChatResponse>> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            handler(messages, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    /// <summary>A deterministic test clock with manual time advance for <see cref="CancellationTokenSource(TimeSpan, TimeProvider)"/>.</summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> due = [];
            lock (_lock)
            {
                _now += delta;
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    if (_timers[i].DueAt <= _now)
                    {
                        due.Add(_timers[i]);
                        _timers.RemoveAt(i);
                    }
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        private void Schedule(ManualTimer timer, TimeSpan dueTime)
        {
            var fireNow = false;
            lock (_lock)
            {
                _timers.Remove(timer);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    return;
                }

                if (dueTime <= TimeSpan.Zero)
                {
                    fireNow = true;
                }
                else
                {
                    timer.DueAt = _now + dueTime;
                    _timers.Add(timer);
                }
            }

            if (fireNow)
            {
                timer.Fire();
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;
            public DateTimeOffset DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                owner.Schedule(this, dueTime);
                return true;
            }

            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    callback(state);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    owner.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

}
