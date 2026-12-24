using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Testing;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>
/// Behavior reported by applications, checked without models: payer limits per person in a tenant, the final round note in the language
/// of the conversation, the verifier with a unit written without a space, and a reranker without credentials.
/// </summary>
public sealed class UserLimitsNumericUnitsAndRerankerStatusTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static BudgetRequest Request(decimal cost, string tenant, string? user) =>
        new(new BudgetSubject(tenant, user), "czat", "haiku", cost, "USD");

    // ---------- Budgets per person ----------

    [Fact]
    public async Task User_limit_from_an_asynchronous_delegate_is_separate_in_each_tenant()
    {
        var calls = new List<BudgetSubject>();
        var budget = new InMemoryLlmBudget(new BudgetLimits(UserDaily: 1m))
        {
            SubjectLimits = async (subject, ct) =>
            {
                await Task.Yield();   // truly asynchronous, like a read from the application database
                lock (calls)
                {
                    calls.Add(subject);
                }

                // Exception only for user jan in tenant A; the same person in tenant B gets the default limits (null).
                return subject is { Tenant: "spolka-a", User: "jan" } ? new BudgetLimits(UserDaily: 0.05m) : null;
            },
        };

        var first = await budget.ReserveAsync(Request(0.04m, "spolka-a", "jan"), Ct);
        var error = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.02m, "spolka-a", "jan"), Ct).AsTask());
        Assert.Contains("user daily", error.Message, StringComparison.Ordinal);

        // User jan in tenant B and user ola in tenant A have their own counters and the default limit of 1 USD.
        await budget.ReserveAsync(Request(0.5m, "spolka-b", "jan"), Ct);
        await budget.ReserveAsync(Request(0.5m, "spolka-a", "ola"), Ct);

        Assert.Equal(0.04m, budget.Spent("spolka-a", "jan").Today);
        Assert.Equal(0.5m, budget.Spent("spolka-b", "jan").Today);
        Assert.Equal(0.54m, budget.Spent("spolka-a").Today);   // the tenant counter is the sum of its users
        await budget.SettleAsync(first, 0.01m, Ct);
        Assert.Equal((0.01m, 0.01m), budget.Spent("spolka-a", "jan"));

        // 30 s cache: the second call of jan in tenant A does not ask the delegate again; the (tenant, user) pair is the key.
        Assert.Single(calls, c => c is { Tenant: "spolka-a", User: "jan" });
        Assert.Single(calls, c => c is { Tenant: "spolka-b", User: "jan" });
    }

    [Fact]
    public async Task Limit_cache_expires_and_InvalidateLimits_takes_effect_immediately()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero));
        var limit = 0.10m;
        var calls = 0;
        var budget = new InMemoryLlmBudget(new BudgetLimits(), clock)
        {
            SubjectLimits = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult<BudgetLimits?>(new BudgetLimits(UserDaily: limit));
            },
            SubjectLimitsCacheDuration = TimeSpan.FromSeconds(30),
        };

        await budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct);
        await budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct);
        Assert.Equal(1, calls);

        limit = 0.02m;   // a change in the application's settings: the old limit applies until the cache entry expires
        await budget.ReserveAsync(Request(0.0m, "spolka-a", "jan"), Ct);
        budget.InvalidateLimits(new BudgetSubject("spolka-a", "jan"));
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct).AsTask());
        Assert.Equal(2, calls);

        clock.Now = clock.Now.AddSeconds(31);
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct).AsTask());
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Invalidating_a_tenant_covers_its_users_and_a_slow_read_from_before_invalidation_does_not_return_to_the_cache()
    {
        var calls = 0;
        var slow = new TaskCompletionSource<BudgetLimits?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var budget = new InMemoryLlmBudget(new BudgetLimits())
        {
            SubjectLimits = (subject, _) =>
            {
                // The first read for jan waits (slow database) and returns the old limit of 100 USD; later reads return the new limit of 0.01 USD.
                return Interlocked.Increment(ref calls) == 1 ? new ValueTask<BudgetLimits?>(slow.Task) : ValueTask.FromResult<BudgetLimits?>(new BudgetLimits(UserDaily: 0.01m));
            },
        };

        var pending = budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct).AsTask();
        budget.InvalidateLimits(new BudgetSubject("spolka-a"));   // settings panel: the tenant limits change during the read
        slow.SetResult(new BudgetLimits(UserDaily: 100m));
        await pending;

        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct).AsTask());
        Assert.Equal(2, calls);   // the old result did not enter the cache, so the second read asks the delegate

        budget.InvalidateLimits(new BudgetSubject("spolka-a"));   // a payer without a user also clears the entries of the users of that tenant
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct).AsTask());
        Assert.Equal(3, calls);

        budget.AnonymizeUser(null, "jan");
        await budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct);   // the user's counters start from zero, so the 0.01 limit still fits
        Assert.Equal(4, calls);   // anonymization also removed the user's entry from the limit cache
    }

    [Fact]
    public async Task Unlimited_cache_duration_does_not_overflow_time()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits())
        {
            SubjectLimits = (_, _) => ValueTask.FromResult<BudgetLimits?>(new BudgetLimits(UserDaily: 1m)),
            SubjectLimitsCacheDuration = TimeSpan.MaxValue,
        };

        await budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct);
        await budget.ReserveAsync(Request(0.01m, "spolka-a", "jan"), Ct);
        Assert.Equal(0.02m, budget.Spent("spolka-a", "jan").Today);
    }

    [Fact]
    public async Task Delegate_without_a_result_yields_the_tenant_limits_and_its_error_reserves_nothing()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m))
        {
            TenantLimits = tenant => tenant == "spolka-a" ? new BudgetLimits(TenantDaily: 0.05m) : null,
            SubjectLimits = (subject, _) => subject.User == "zly"
                ? throw new InvalidOperationException("the settings database is unavailable")
                : ValueTask.FromResult<BudgetLimits?>(null),
            SubjectLimitsCacheDuration = TimeSpan.Zero,
        };

        await budget.ReserveAsync(Request(0.05m, "spolka-a", "jan"), Ct);
        await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(Request(0.01m, "spolka-a", null), Ct).AsTask());   // TenantLimits
        await Assert.ThrowsAsync<InvalidOperationException>(() => budget.ReserveAsync(Request(0.01m, "spolka-b", "zly"), Ct).AsTask());
        Assert.Equal(0m, budget.Spent("spolka-b").Today);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_round_note_from_the_call_is_in_the_language_of_the_conversation(bool streaming)
    {
        const string note = "Tool limit reached — do not call tools anymore. Answer the user now, in English, using the results so far.";
        using var server = new ToolLoopTests.ScriptedServer(
            [streaming ? ToolLoopTests.Reply.ParallelSse : ToolLoopTests.Reply.ParallelJson, streaming ? ToolLoopTests.Reply.TextSse : ToolLoopTests.Reply.TextJson]);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["glowny"] = new() { Type = "OpenAI", Endpoint = server.Url, ApiKey = "nieistotny", TimeoutSeconds = 30 };
            o.Models["glowny"] = new() { Provider = "glowny", Model = "gpt-6.1-sol-eu", Reasoning = "low" };
            o.Tasks["default"] = new TaskOptions { Model = "glowny", MaxToolCalls = 1 };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        var tool = AIFunctionFactory.Create((string litera) => $"Skrzynka {litera}: kartka.", "otworz_skrzynke", "Otwiera skrzynkę o podanej literze.");
        var options = new ChatOptions { Tools = [tool], AdditionalProperties = new() { [ZiarnoKeys.FinalRoundNote] = note } };
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var response = streaming
            ? await chat.GetStreamingResponseAsync("Open the boxes.", options, Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("Open the boxes.", options, Ct);

        Assert.Equal(2, server.Bodies.Count);
        var first = JsonNode.Parse(server.Bodies[0])!;
        var last = JsonNode.Parse(server.Bodies[1])!;
        Assert.Equal("none", (string?)last["tool_choice"]);
        Assert.Equal(note, (string?)last["input"]!.AsArray()[^1]!["content"]![0]!["text"]);
        Assert.DoesNotContain("ziarno.final_round_text", server.Bodies[0], StringComparison.Ordinal);   // the key is not sent to the provider
        Assert.DoesNotContain("ziarno.final_round_text", server.Bodies[1], StringComparison.Ordinal);
        Assert.Null(first["tool_choice"]);
        Assert.DoesNotContain(response.Messages, m => m.Text == note);   // only in the request of the final round, not in the history
    }

    // ---------- Verifier: a unit without a space ----------

    [Theory]
    [InlineData("Moc instalacji to 100 kW [1].", "Instalacja fotowoltaiczna 100kW na dachu hali.")]
    [InlineData("Moc instalacji to 100kW [1].", "Instalacja fotowoltaiczna 100 kW na dachu hali.")]
    [InlineData("Moc instalacji to 100 kW [1].", "Instalacja fotowoltaiczna 100kW na dachu hali.")]
    [InlineData("Moc szczytowa: 49,5 kWp [1].", "Moc szczytowa 49,5kWp, falowniki 2 × 25 kW.")]
    [InlineData("Roczna produkcja 120 MWh [1].", "Produkcja roczna: 120MWh.")]
    [InlineData("Powierzchnia dachu to 250 m² [1].", "Dach: 250m² pokrycia z blachy.")]
    [InlineData("Powierzchnia dachu to 250 m2 [1].", "Dach: 250m2 pokrycia z blachy.")]
    [InlineData("Napięcie 400 V [1].", "Zasilanie 400V, zabezpieczenie 63A.")]
    [InlineData("Zabezpieczenie 63 A [1].", "Zasilanie 400V, zabezpieczenie 63A.")]
    [InlineData("Rabat wynosi 15 % [1].", "Rabat 15% od ceny katalogowej.")]
    [InlineData("Rabat wynosi 15% [1].", "Rabat 15 % od ceny katalogowej.")]
    [InlineData("Cena 12 500 zł [1].", "Cena: 12 500zł netto.")]
    public void Number_with_a_unit_is_the_same_number_with_and_without_a_space(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source], new AnswerVerifierOptions { IgnoreSmallIntegers = false });

        Assert.True(check.AllSupported, check.Describe());
        Assert.NotEmpty(check.Claims);
    }

    [Theory]
    [InlineData("Moc instalacji to 150 kW [1].", "Instalacja fotowoltaiczna 100kW na dachu hali.")]
    [InlineData("Moc instalacji to 100kW [1].", "Instalacja fotowoltaiczna 150 kW na dachu hali.")]
    [InlineData("Powierzchnia 260 m² [1].", "Dach: 250m² pokrycia z blachy.")]
    [InlineData("Rabat 16% [1].", "Rabat 15% od ceny katalogowej.")]
    public void Changed_number_next_to_a_unit_without_a_space_is_still_detected(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        Assert.False(check.AllSupported);
        Assert.Single(check.Unsupported);
    }

    [Theory]
    [InlineData("Zgodnie z art. 12a ust. 3 [1].", "Art. 12a. 3. Wykonawca składa ofertę.")]
    [InlineData("Format A4, faktura FV11 [1].", "Wydruk A4, faktura FV11.")]
    public void Number_joined_to_a_letter_that_is_not_a_unit_is_still_not_a_number(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source], new AnswerVerifierOptions { IgnoreSmallIntegers = false });

        // "12a", "A4" and "FV11" add no new numeric claims (apart from the "3" in "ust. 3", which is present in the source).
        Assert.True(check.AllSupported, check.Describe());
        Assert.DoesNotContain(check.Claims, c => c.Text is "12" or "4" or "11");
    }

    // ---------- Decision models: disabling and checking selected ones ----------

    // ---------- Vertex reranker: status and missing credentials ----------

    [Fact]
    public async Task Reranker_without_an_ADC_file_and_FailOnMissingCredentials_false_has_a_status_instead_of_an_exception()
    {
        var missing = Path.Combine(Path.GetTempPath(), "brak-adc-" + Guid.NewGuid().ToString("N") + ".json");
        var services = new ServiceCollection();
        services.AddZiarno(o => o.FailOnMissingCredentials = false);
        await using var host = services.BuildServiceProvider();

        var ranker = VertexRanker.Create(host, missing, projectId: "projekt-testowy");
        var status = Assert.Single(ranker.Statuses());
        var error = await Assert.ThrowsAsync<LlmException>(() => ranker.RerankAsync("pytanie", ["a", "b"], 1, Ct));
        var check = await ranker.CheckAsync(cancellationToken: Ct);

        Assert.Equal(ModelState.NotConfigured, status.State);
        Assert.Equal("semantic-ranker-default-005", status.Model);
        Assert.Equal("rerank", ranker.StatusGroup);
        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
        Assert.False(check.Ok);
        Assert.Contains("Google credentials file not found", check.Error, StringComparison.Ordinal);

        // By default (FailOnMissingCredentials = true), with neither a project nor an ADC file, creation throws.
        var strict = new ServiceCollection();
        strict.AddZiarno(_ => { });
        await using var strictHost = strict.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => VertexRanker.Create(strictHost, missing));
    }

}
