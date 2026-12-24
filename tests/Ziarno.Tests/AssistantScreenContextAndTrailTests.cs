#pragma warning disable ZIARNO012
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Assistant;
using Ziarno.Evidence;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Sanitization rules for BiDi/Format/Unicode Tags/Variation Selectors (<see cref="AssistantScreenRules"/>),
/// navigation history bound to the session owner (<see cref="AssistantScreenTrail"/>) and the structured screen context
/// without form field values (<see cref="AssistantScreenContext"/>), wired to <see cref="ChatTurns"/>, <see cref="TurnContext"/>
/// and <see cref="AssistantContextText"/>.
/// </summary>
public sealed class AssistantScreenContextAndTrailTests
{
    [Fact]
    public void AssistantScreenRules_detects_and_cleans_BiDi_Format_UnicodeTags_selectors_noncharacters_controls_and_surrogates()
    {
        // BiDi overrides (RLO U+202E, LRI U+2066), zero-width (U+200B, U+FEFF), line separators (U+2028/U+2029),
        // C0/C1 control characters, Unicode Tags (U+E0001..U+E007F), Variation Selectors (U+FE00, U+E0100), CGJ (U+034F),
        // noncharacters (U+FDD0, U+FFFE) and invisible Hangul fillers (U+3164).
        var unicodeTag = char.ConvertFromUtf32(0xE0041);
        var vsSupplement = char.ConvertFromUtf32(0xE0100);
        var poisoned = $"Sprawa\u202E 123\u200B\uFEFF{unicodeTag}\uFE00{vsSupplement}\u034F\uFDD0\u2028\u001b[31m  \n\t  \u2066ważna\u2069";

        Assert.True(AssistantScreenRules.ContainsDisallowedChars(poisoned));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\u202Edef"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc" + unicodeTag + "def"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\uFE00def"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc" + vsSupplement + "def"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\u034Fdef"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\uFDD0def"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\uFFFEdef"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\u3164def"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\u0085def"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\u2029def"));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\uD800def")); // unpaired high surrogate
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\uDC00def")); // unpaired low surrogate
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("abc\uD800")); // lone high surrogate at the end

        // allowLayout permits \r/\n/\t but STILL rejects BiDi, Format, Unicode Tags, selectors and C0/C1.
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("wiersz1\nwiersz2", allowLayout: false));
        Assert.False(AssistantScreenRules.ContainsDisallowedChars("wiersz1\nwiersz2\tkolumna", allowLayout: true));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("wiersz1\n\u202Ewiersz2", allowLayout: true));
        Assert.True(AssistantScreenRules.ContainsDisallowedChars("wiersz1\n\uFE00wiersz2", allowLayout: true));

        // Sanitize removes all hidden characters and normalizes white space in single-line mode.
        var clean = AssistantScreenRules.Sanitize(poisoned, maxChars: 100);
        Assert.Equal("Sprawa 123 [31m ważna", clean);
        Assert.False(AssistantScreenRules.ContainsDisallowedChars(clean));

        // allowLayout: true does not waste the maxChars budget on leading spaces.
        Assert.Equal("hello", AssistantScreenRules.Sanitize("     hello  ", maxChars: 5, allowLayout: true));
        Assert.Equal("a\nb", AssistantScreenRules.Sanitize("  a\u202E\nb  ", maxChars: 10, allowLayout: true));
        Assert.Null(AssistantScreenRules.SanitizeOrNull("\u202E\u200B\u3164"));
        Assert.Equal("", AssistantScreenRules.Sanitize("tekst", maxChars: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssistantScreenRules.Sanitize("tekst", maxChars: -1));

        // Unpaired surrogates are removed, while a valid emoji outside the BMP stays intact.
        Assert.Equal("A😀B", AssistantScreenRules.Sanitize("A\uD800😀\uDC00B", maxChars: 20));
        Assert.Equal("abc", AssistantScreenRules.Sanitize("abc\uD800", maxChars: 20));

        // Clip and Sanitize never split a UTF-16 surrogate pair.
        Assert.Equal("A", AssistantScreenRules.Clip("A😀B", 2));
        Assert.Equal("", AssistantScreenRules.Clip("😀B", 1));
        Assert.Equal("", AssistantScreenRules.Clip("abc", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AssistantScreenRules.Clip("abc", -1));
        Assert.Equal("A", AssistantScreenRules.Sanitize("A😀B", maxChars: 2));
        Assert.Equal("A😀", AssistantScreenRules.Sanitize("A😀B", maxChars: 3));

        // Validate checks disallowed characters BEFORE trimming (it rejects leading/trailing \n, \r, \v, \u0085, \u2028, \u2029).
        Assert.Equal("sprawy", AssistantScreenRules.Validate("  sprawy  ", "area", 80));
        Assert.Throws<ArgumentException>(() => AssistantScreenRules.Validate("\nsprawy\r", "area", 80, allowLayout: false));
        Assert.Throws<ArgumentException>(() => AssistantScreenRules.Validate("\u0085\u2028sprawy\u2029\v", "area", 80, allowLayout: true));
        Assert.Throws<ArgumentException>(() => AssistantScreenRules.Validate("sprawy\u202E", "area", 80));
        Assert.Throws<ArgumentException>(() => AssistantScreenRules.Validate("   ", "area", 80));
        Assert.Throws<ArgumentException>(() => AssistantScreenRules.Validate("abcdef", "area", 5));
    }

    [Fact]
    public async Task AssistantScreenTrail_isolates_the_owner_and_withstands_exceptions_reentrancy_and_concurrency()
    {
        var ownerA = new AssistantScreenOwner(tenant: "  firma-1 ", user: "jan", role: "prawnik", sessionRevision: "rev-1");
        var ownerASame = AssistantScreenOwner.FromToolContext(new ToolContext("firma-1", "jan"), role: "prawnik", sessionRevision: "rev-1");
        Assert.Equal(ownerA, ownerASame);
        Assert.True(new AssistantScreenOwner("  ", null, "", "\t").IsEmpty);

        // `with` expressions normalize AssistantScreenOwner and validate disallowed characters.
        var emptied = ownerA with { Tenant = "   ", User = null, Role = "", SessionRevision = "  " };
        Assert.True(emptied.IsEmpty);
        Assert.Throws<ArgumentException>(() => new AssistantScreenOwner(tenant: "\u200B"));
        Assert.Throws<ArgumentException>(() => ownerA with { Role = "admin\u202E" });

        // Limits of maxSteps and the order of argument validation in Record.
        Assert.Throws<ArgumentOutOfRangeException>(() => new AssistantScreenTrail(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AssistantScreenTrail(33));
        var trail = new AssistantScreenTrail(maxSteps: 3);
        Assert.Throws<ArgumentNullException>(() => trail.Record(null!, ""));
        Assert.Throws<ArgumentException>(() => trail.Record(new AssistantScreenOwner(), "cases"));

        var t0 = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.FromHours(1));
        trail.Record(ownerA, "cases", "list", null, "Lista spraw", "searching", t0);
        trail.Record(ownerA, "cases", "details", "case-10", "Sprawa \u202E10", "viewing", t0.AddMinutes(1));
        // Entering the same place again updates the title/time instead of duplicating the entry.
        trail.Record(ownerA, "cases", "details", "case-10", "Sprawa 10 (zaktualizowana)", "viewing", t0.AddMinutes(2));
        Assert.Equal(2, trail.Count);

        trail.Record(ownerA, "cases", "creditors", "case-10", "Wierzyciele", "editing", t0.AddMinutes(3));
        trail.Record(ownerA, "invoices", "details", "inv-99", "Faktura 99", "viewing", t0.AddMinutes(4));
        Assert.Equal(3, trail.Count); // evicted the oldest step ("cases/list")

        var snap = trail.Snapshot(ownerASame);
        Assert.Equal(3, snap.Count);
        Assert.Equal("case-10", snap[0].ResourceId);
        Assert.Equal("Sprawa 10 (zaktualizowana)", snap[0].Title);
        Assert.Equal(TimeSpan.Zero, snap[0].VisitedAt!.Value.Offset);
        Assert.Equal("inv-99", snap[2].ResourceId);

        // Fail-closed: another tenant, user, role, session revision or a null/empty owner sees NO step.
        Assert.Empty(trail.Snapshot(ownerA with { Tenant = "firma-2" }));
        Assert.Empty(trail.Snapshot(ownerA with { User = "anna" }));
        Assert.Empty(trail.Snapshot(ownerA with { Role = "gosc" }));
        Assert.Empty(trail.Snapshot(ownerA with { SessionRevision = "rev-2" }));
        Assert.Empty(trail.Snapshot(null));
        Assert.Empty(trail.Snapshot(new AssistantScreenOwner()));

        // Owner-scoped RemoveMatching does not call the predicate for another owner (steps cannot be observed that way).
        var leakedInvocation = false;
        Assert.Equal(0, trail.RemoveMatching(ownerA with { Tenant = "firma-2" }, _ => { leakedInvocation = true; return true; }));
        Assert.False(leakedInvocation);

        // RemoveMatching withstands an exception in the middle of the predicate: no corrupted or duplicated steps.
        var seenCount = 0;
        Assert.Throws<InvalidOperationException>(() => trail.RemoveMatching(ownerA, step =>
        {
            seenCount++;
            if (seenCount == 1) return true;
            if (seenCount == 2) return false;
            throw new InvalidOperationException("boom");
        }));
        Assert.Equal(3, trail.Count);
        Assert.Equal(["case-10", "case-10", "inv-99"], trail.Snapshot(ownerA).Select(s => s.ResourceId));

        // Re-entrancy: the predicate calls SyncOwner/Clear → no corruption and no resurrection of old steps.
        var ownerB = ownerA with { Tenant = "firma-2" };
        var reentrantRemoved = trail.RemoveMatching(step =>
        {
            trail.SyncOwner(ownerB);
            return true;
        });
        Assert.Equal(0, reentrantRemoved);
        Assert.Equal(0, trail.Count);
        Assert.Equal(ownerB, trail.Owner);

        // Revoking access to a resource for the current owner + switching the owner directly through Record.
        trail.Record(ownerA, "cases", "details", "case-10", "Sprawa 10");
        trail.Record(ownerA, "invoices", "details", "inv-99", "Faktura 99");
        Assert.Equal(1, trail.RemoveMatching(ownerA, s => s.ResourceId == "case-10"));
        Assert.Single(trail.Snapshot(ownerA));

        trail.Record(ownerB, "cases", "list", title: "Lista firmy 2");
        Assert.Empty(trail.Snapshot(ownerA));
        Assert.Single(trail.Snapshot(ownerB));

        trail.SyncOwner(null);
        Assert.Equal(0, trail.Count);
        Assert.Null(trail.Owner);

        // Multithreaded concurrency test: no exceptions and no steps leaking between owners.
        var concurrent = new AssistantScreenTrail(maxSteps: 8);
        var tasks = Enumerable.Range(0, 6).Select(worker => Task.Run(() =>
        {
            var myOwner = new AssistantScreenOwner($"t-{worker % 2}", $"u-{worker % 2}");
            for (var i = 0; i < 60; i++)
            {
                concurrent.Record(myOwner, "cases", "details", $"res-{worker}-{i}", $"Tytuł {worker % 2}");
                var s = concurrent.Snapshot(myOwner);
                foreach (var step in s)
                {
                    Assert.Equal($"Tytuł {worker % 2}", step.Title);
                }

                if (i % 15 == 0)
                {
                    concurrent.RemoveMatching(myOwner, st => st.ResourceId?.EndsWith('0') == true);
                }
            }
        }));
        await Task.WhenAll(tasks);
    }

    private sealed class StubGuard(Func<string, InjectionCheck> evaluate) : IInjectionGuard
    {
        public Task<double> CheckAsync(string content, CancellationToken cancellationToken = default) =>
            Task.FromResult(evaluate(content).Probability);

        public Task<InjectionCheck> InspectAsync(string content, CancellationToken cancellationToken = default) =>
            Task.FromResult(evaluate(content));
    }
}
