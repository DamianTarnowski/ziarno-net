using System.Security.Cryptography;
using System.Text;
using Ziarno.Audit;
using Ziarno.Budgets;

namespace Ziarno.Tests;

public sealed class TextGuardTests
{
    private static readonly AiAuditContext Origin = new("spolka-1", "osoba-1", "sprawa-1");
    private static TextGuard Guard(int max = 1024) => new(s => s.Contains("materiał zamknięty", StringComparison.Ordinal)
        ? new("private") : s.Contains("do oceny", StringComparison.Ordinal) ? new("review", false) : null, max);

    [Fact]
    public void No_match_creates_no_event()
    {
        var result = Guard().CheckInput("Dokument nr S-1");
        Assert.Equal("Dokument nr S-1", result.Text);
        Assert.False(result.Blocked);
        Assert.Null(result.Match);
        Assert.Null(result.ToAuditEvent(Origin, "katalog"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Event_does_not_contain_the_text_and_has_a_hash_of_the_original(bool block)
    {
        using var tenant = LlmBudget.For(new BudgetSubject(Origin.Tenant, Origin.User!) { Scope = Origin.Scope });
        using var operation = AiOperationScope.Begin("analiza", "numer-1");
        var text = (block ? "materiał zamknięty" : "do oceny") + " dokument-kontrolny-143";
        var result = Guard().CheckInput(text);
        Assert.Equal(block, result.Blocked);
        Assert.Equal(block ? null : text, result.Text);
        var audit = Assert.IsType<AiAuditEvent>(result.ToAuditEvent(Origin, "analiza"));
        Assert.Equal("guardrail.triggered", audit.Type);
        Assert.Equal(Origin.Scope, audit.Scope);
        Assert.Equal("numer-1", audit.Document.GetProperty("correlation").GetString());
        Assert.Equal("pre_call", audit.Document.GetProperty("phase").GetString());
        Assert.Equal(block ? "block" : "flag", audit.Document.GetProperty("action").GetString());
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
            audit.Document.GetProperty("content_hash").GetString());
        Assert.DoesNotContain("dokument-kontrolny-143", audit.Document.GetRawText());
        Assert.DoesNotContain("dokument-kontrolny-143", result.ToString());
    }

    [Fact]
    public void Check_failure_or_a_code_with_text_content_releases_no_response()
    {
        var invalid = new TextGuard(_ => new("treść dokumentu", false)).CheckOutput("materiał");
        Assert.True(invalid.Blocked);
        Assert.Equal("invalid_rule", invalid.Match?.Code);
        var broken = new TextGuard(_ => throw new InvalidOperationException("tajne")).CheckInput("tekst");
        Assert.True(broken.Blocked);
        Assert.Equal("filter_unavailable", broken.Match?.Code);
        Assert.Throws<ArgumentException>(() => broken.ToAuditEvent(Origin, "funkcja z treścią"));
        Assert.Throws<ArgumentException>(() => broken.ToAuditEvent(new("spolka-1"), "katalog"));
        Assert.DoesNotContain("tajne", broken.ToAuditEvent(Origin, "katalog")!.Document.GetRawText());
        Assert.True(Guard().CheckOutput("odpowiedź\ud800").Blocked);
    }

    [Fact]
    public void Event_does_not_inherit_the_correlation_of_another_case()
    {
        using var tenant = LlmBudget.For(new BudgetSubject(Origin.Tenant, Origin.User!) { Scope = "sprawa-2" });
        using var operation = AiOperationScope.Begin("analiza", "numer-2");
        var audit = Guard().CheckOutput("materiał zamknięty").ToAuditEvent(Origin, "analiza")!;
        Assert.Equal(audit.Id.ToString("N"), audit.Document.GetProperty("correlation").GetString());
        Assert.Equal(Origin.Scope, audit.Document.GetProperty("scope").GetString());
        Assert.Equal("post_call", audit.Document.GetProperty("phase").GetString());
    }

    private static async IAsyncEnumerable<string> Split(string text, int cut)
    {
        yield return text[..cut];
        await Task.Yield();
        yield return text[cut..];
    }

    [Fact]
    public async Task Full_text_is_checked_for_every_split_including_inside_a_utf16_pair()
    {
        var guard = Guard();
        foreach (var text in new[] { "Opinia 🟦 materiał zamknięty nr 3", "Próba 🟦 śruby M12" })
        {
            var reference = guard.CheckOutput(text);
            for (var split = 0; split <= text.Length; split++)
            {
                var result = await guard.BufferOutputAsync(Split(text, split), TestContext.Current.CancellationToken);
                Assert.Equal(reference.Text, result.Text);
                Assert.Equal(reference.Match?.Code, result.Match?.Code);
                Assert.Equal(reference.Match?.Block, result.Match?.Block);
            }
        }
    }

    [Fact]
    public async Task Interrupted_source_returns_no_prefix()
    {
        static async IAsyncEnumerable<string> Incomplete()
        {
            yield return "Nie wydawaj.";
            await Task.Yield();
            throw new IOException();
        }
        await Assert.ThrowsAsync<IOException>(() =>
            Guard().BufferOutputAsync(Incomplete(), TestContext.Current.CancellationToken));
        using var cts = new CancellationTokenSource();
        var cancel = new TextGuard(_ => { cts.Cancel(); return null; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancel.BufferOutputAsync(Split("opis", 2), cts.Token));
    }

    [Fact]
    public async Task Limit_stops_reading_and_marks_the_hash_as_a_prefix_hash()
    {
        var calls = 0;
        var guard = new TextGuard(_ => { calls++; return null; }, 5);
        var oversized = guard.CheckInput("tekst 1234");
        var stream = await guard.BufferOutputAsync(Split("tekst 1234", 2), TestContext.Current.CancellationToken);
        var expected = "sha256:" + Convert.ToHexStringLower(SHA256.HashData("tekst"u8));
        foreach (var result in new[] { oversized, stream })
        {
            Assert.True(result.Blocked);
            Assert.Equal("text_limit", result.Match?.Code);
            var evt = result.ToAuditEvent(Origin, "opis")!.Document;
            Assert.False(evt.TryGetProperty("content_hash", out _));
            Assert.Equal(expected, evt.GetProperty("prefix_hash").GetString());
        }
        Assert.Equal(0, calls);
        Assert.Equal("tekst", (await guard.BufferOutputAsync(Split("tekst", 3), TestContext.Current.CancellationToken)).Text);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void No_match_does_not_bypass_metadata_validation()
    {
        var result = Guard().CheckOutput("tekst jawny");
        Assert.Throws<ArgumentException>(() => result.ToAuditEvent(new("spolka-1"), "klasyfikacja"));
        Assert.Throws<ArgumentException>(() =>
            result.ToAuditEvent(Origin with { SourceAddress = "brak-adresu" }, "klasyfikacja"));
    }

    [Fact]
    public void Link_to_an_operation_requires_the_same_actor_from_the_start()
    {
        var result = Guard().CheckInput("materiał zamknięty");
        using var outer = LlmBudget.For(new BudgetSubject(Origin.Tenant, "u2") { Scope = "sprawa-2" });
        using var operation = AiOperationScope.Begin("analiza", "cudza-operacja");
        using var inner = LlmBudget.For(new BudgetSubject(Origin.Tenant, Origin.User) { Scope = Origin.Scope });
        var audit = result.ToAuditEvent(Origin, "analiza")!;
        Assert.Equal(audit.Id.ToString("N"), audit.Document.GetProperty("correlation").GetString());
        using var own = AiOperationScope.Begin("analiza", "wlasna-operacja");
        Assert.Equal("wlasna-operacja", result.ToAuditEvent(Origin, "analiza")!.Document.GetProperty("correlation").GetString());
        using var mismatch = (Origin with { Scope = "inna" }).Use();
        var different = result.ToAuditEvent(Origin, "analiza")!;
        Assert.Equal(different.Id.ToString("N"), different.Document.GetProperty("correlation").GetString());
    }

    [Fact]
    public async Task Empty_fragments_and_a_broken_surrogate_pair_stop_reading()
    {
        static async IAsyncEnumerable<string> Empty()
        {
            await Task.Yield();
            for (var i = 0; i < 1025; ++i) yield return "";
            throw new InvalidOperationException("The empty fragment limit was exceeded.");
        }
        static async IAsyncEnumerable<string> Broken()
        {
            yield return "a\ud83d";
            await Task.Yield();
            yield return null!;
            throw new InvalidOperationException("A fragment was read after the refusal.");
        }
        static async IAsyncEnumerable<string> Excess()
        {
            yield return "🟦";
            await Task.Yield();
            throw new InvalidOperationException("Reading did not stop after the limit was exceeded.");
        }
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("invalid_fragment", (await Guard().BufferOutputAsync(Empty(), ct)).Match?.Code);
        var broken = await Guard().BufferOutputAsync(Broken(), ct);
        var tooLong = await Guard(1).BufferOutputAsync(Excess(), ct);
        Assert.Equal("invalid_fragment", broken.Match?.Code);
        Assert.Equal("text_limit", tooLong.Match?.Code);
        static string? Hash(TextGuard.Result result) =>
            result.ToAuditEvent(Origin, "odczyt")!.Document.GetProperty("prefix_hash").GetString();
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData("a"u8)), Hash(broken));
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(""u8)), Hash(tooLong));
    }

    [Fact]
    public async Task Cancellation_between_fragments_withholds_the_text()
    {
        using var source = new CancellationTokenSource();
        async IAsyncEnumerable<string> Interrupted()
        {
            yield return "Jawne";
            await Task.Yield();
            source.Cancel();
            yield return "poufne";
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Guard().BufferOutputAsync(Interrupted(), source.Token));
    }

    [Fact]
    public void Hash_of_many_utf8_chunks_matches_the_whole()
    {
        var text = new string('a', 4095) + "🟦" + new string('ó', 1024 * 512) + " materiał zamknięty";
        var check = Guard(1_000_000).CheckInput(text);
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
            check.ToAuditEvent(Origin, "analiza")!.Document.GetProperty("content_hash").GetString());
    }
}
