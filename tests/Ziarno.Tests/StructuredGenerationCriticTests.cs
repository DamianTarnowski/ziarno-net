using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Extraction;
using Ziarno.Generation;
using Ziarno.Google;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Critic states and the cost cap in <see cref="StructuredGeneration.GenerateAsync{T}"/>: an unreadable verdict and a critic error
/// neither produce a false success nor use up repair rounds, budget and authorization errors propagate to the caller, and
/// <c>MaxCost</c> is checked before every paid call. Model responses are only real Vertex recordings replayed by
/// <see cref="FaultyProvider"/>: <c>generation/vertex-*.json</c> and <c>gemini-text-after-limit.json</c>, a real response in prose
/// instead of JSON, that is, a verdict that cannot be read. Transport errors come from <see cref="FaultyProvider"/> itself.
/// </summary>
public sealed class StructuredGenerationCriticTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_critic_does_not_hide_a_rechecked_local_fix(bool accept)
    {
        await using var upstream = new FaultyProvider(RepairedCandidate(), FaultyReply.ServerError());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(BrokenStep) with { AcceptWhenCriticUnavailable = accept });

        Assert.Equal(accept, result.Succeeded);
        Assert.Equal(CriticStatus.Unavailable, result.CriticStatus);
        Assert.Contains(result.FixedIssues, issue => issue.Field == "answerKey");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_skipped_check_only_leaves_its_own_findings_unconfirmed(bool failFirst, bool remaining)
    {
        await using var upstream = new FaultyProvider(RepairedCandidate());
        await using var sp = BuildHost(upstream);
        var calls = 0;
        var options = Options(BrokenStep) with
        {
            CriticTask = null,
            CriticRubric = null,
            MaxRepairRounds = 1,
            Validate = step => step.AnswerKey != 7
                ? [new ExtractionIssue("key", "Wrong answer."), new ExtractionIssue("hint", "Try again.")]
                : remaining ? [new ExtractionIssue("hint", "Try again.")] : [],
            ValidateAsync = (_, _) => ++calls == (failFirst ? 1 : 2)
                ? throw new LlmException(LlmErrorKind.Unavailable, "Temporarily unavailable.")
                : ValueTask.FromResult<IReadOnlyList<ExtractionIssue>>(failFirst ? [] : [new ExtractionIssue("picture", "Check the diagram.")]),
        };

        var result = await Generate(sp, options);

        Assert.Equal(2, calls);
        Assert.Equal(7, result.Value!.AnswerKey);
        Assert.Equal(remaining ? new[] { "key" } : ["key", "hint"], result.FixedIssues.Select(issue => issue.Field));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static FaultyReply ApprovedVerdict() => FaultyReply.FromFile(Fixture("generation/vertex-critic-approved.json"));

    private static FaultyReply RepairedCandidate() => FaultyReply.FromFile(Fixture("generation/vertex-repair-round1.json"));

    /// <summary>A real Vertex response in prose (a list of boxes); it cannot be read as a critic verdict.</summary>
    private static FaultyReply ProseInsteadOfVerdict() => FaultyReply.FromFile(Fixture("gemini-text-after-limit.json"));

    private static readonly OfflineEquationStepSpec ValidStep = new(
        Prompt: "Rozwiąż równanie 3x + 4 = 25.",
        CoefficientA: 3,
        ConstantB: 4,
        RightSide: 25,
        AnswerKey: 7,
        Hint: "Odejmij 4 od obu stron, a potem podziel przez 3.",
        Distractors: [new OfflineDistractorSpec(21, "brak_dzielenia"), new OfflineDistractorSpec(9, "rachunek")]);

    private static readonly OfflineEquationStepSpec BrokenStep = ValidStep with { AnswerKey = 9, Hint = "Odejmij 4." };

    [Fact]
    public async Task Unreadable_verdict_twice_gives_CriticUnavailable_without_success_or_repair()
    {
        await using var upstream = new FaultyProvider(ProseInsteadOfVerdict());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(ValidStep));

        Assert.False(result.Succeeded);
        Assert.Equal(GenerationStopReason.CriticUnavailable, result.StopReason);
        Assert.Equal(CriticStatus.Unavailable, result.CriticStatus);
        Assert.Equal(2, upstream.Connections);              // first attempt + one retry, no generator call
        Assert.Equal(0, result.RepairRoundsUsed);
        Assert.Single(result.Rounds);
        Assert.Equal(7, result.Value!.AnswerKey);            // there is a candidate, but it is not approved
        Assert.True(result.CriticCost > 0m);                 // both unreadable responses are paid for and counted
        Assert.NotNull(result.Rounds[0].CriticError);
        var warning = Assert.Single(result.Issues);
        Assert.Equal(IssueLevel.Warning, warning.Level);
        Assert.Equal("critic", warning.Field);
    }

    [Fact]
    public async Task Critic_rejection_forces_a_repair_even_when_NeedsRepair_ignores_the_issues()
    {
        // Recordings of real calls: rejection, repair, approval.
        await using var upstream = new FaultyProvider(
            FaultyReply.FromFile(Fixture("generation/vertex-critic-rejected.json")),
            FaultyReply.FromFile(Fixture("generation/vertex-repair-after-rejection.json")),
            ApprovedVerdict());
        await using var sp = BuildHost(upstream);

        var offRubric = ValidStep with { Prompt = "Solve the equation 3x + 4 = 25.", Hint = "Zgadnij." };
        var result = await Generate(sp, Options(offRubric) with { NeedsRepair = static _ => false });

        Assert.Equal(CriticStatus.Rejected, result.Rounds[0].CriticStatus);
        Assert.Contains(result.Rounds[0].CriticIssues, i => i.Field == "hint" && i.Level == IssueLevel.Error);
        Assert.Equal(1, result.RepairRoundsUsed);
        Assert.True(result.Succeeded);
        Assert.Equal(CriticStatus.Approved, result.CriticStatus);
        Assert.Equal(3, upstream.Connections);
        Assert.Contains("[critic]", upstream.Bodies[1], StringComparison.Ordinal);   // the critic's issues reached the repair round
        Assert.StartsWith("Najpierw odejmij 4", result.Value!.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unreadable_verdict_followed_by_approval_succeeds_after_one_retry()
    {
        await using var upstream = new FaultyProvider(ProseInsteadOfVerdict(), ApprovedVerdict());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(ValidStep));

        Assert.True(result.Succeeded);
        Assert.Equal(CriticStatus.Approved, result.CriticStatus);
        Assert.Equal(2, upstream.Connections);
        Assert.Equal(0, result.RepairRoundsUsed);
        Assert.Empty(result.Issues);
    }

    /// <summary>The recorded approval with its verdict text replaced in the test: valid JSON that lacks the decision or has an empty issue.</summary>
    [Theory]
    [InlineData("""{"summary":"ok","issues":[]}""")]
    [InlineData("""{"approved":true,"summary":"ok"}""")]
    [InlineData("""{"approved":true,"summary":"ok","issues":null}""")]
    [InlineData("""{"approved":true,"summary":"ok","issues":[null]}""")]
    [InlineData("""{"approved":false,"summary":"no","issues":[{"field":"hint","blocking":true}]}""")]
    [InlineData("{}")]
    public async Task Incomplete_verdict_is_unreadable_and_is_asked_for_again(string verdict)
    {
        var recording = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("generation/vertex-critic-approved.json"), Ct))!;
        recording["candidates"]![0]!["content"]!["parts"]![0]!["text"] = verdict;
        var incomplete = recording.ToJsonString();

        await using var upstream = new FaultyProvider(FaultyReply.Body(incomplete), ApprovedVerdict());
        await using var sp = BuildHost(upstream);
        var result = await Generate(sp, Options(ValidStep));
        Assert.Equal(CriticStatus.Approved, result.CriticStatus);
        Assert.Equal(2, upstream.Connections);

        // The same answer every time: the candidate is neither approved nor rejected.
        await using var stubborn = new FaultyProvider(FaultyReply.Body(incomplete), FaultyReply.Body(incomplete));
        await using var second = BuildHost(stubborn);
        Assert.Equal(CriticStatus.Unavailable, (await Generate(second, Options(ValidStep))).CriticStatus);
    }

    /// <summary>A rejection without the list is still a rejection, and the reason is in the summary.</summary>
    [Theory]
    [InlineData("""{"approved":false,"summary":"The hint gives the answer away."}""")]
    [InlineData("""{"approved":false,"summary":"The hint gives the answer away.","issues":null}""")]
    [InlineData("""{"approved":false,"summary":"The hint gives the answer away.","issues":[]}""")]
    public async Task Rejection_without_a_list_of_issues_leads_to_a_repair_with_the_summary(string verdict)
    {
        var recording = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("generation/vertex-critic-approved.json"), Ct))!;
        recording["candidates"]![0]!["content"]!["parts"]![0]!["text"] = verdict;
        await using var upstream = new FaultyProvider(
            FaultyReply.Body(recording.ToJsonString()), FaultyReply.FromFile(Fixture("generation/vertex-repair-after-rejection.json")), ApprovedVerdict());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(ValidStep));

        Assert.Equal(CriticStatus.Rejected, result.Rounds[0].CriticStatus);
        Assert.Contains("The hint gives the answer away.", upstream.Bodies[1], StringComparison.Ordinal);
        Assert.Equal((1, CriticStatus.Approved, 3), (result.RepairRoundsUsed, result.CriticStatus, upstream.Connections));
    }

    /// <summary>The critic is still asked for the list: only a missing one is not an error.</summary>
    [Fact]
    public void Verdict_schema_requires_the_decision_and_the_issues()
    {
        var schema = ((ChatResponseFormatJson)ChatResponseFormat.ForJsonSchema<CriticVerdict>()).Schema!.Value;

        Assert.Superset(new HashSet<string?> { "approved", "issues" }, schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ToHashSet());
    }

    public static TheoryData<string> CriticFailures => ["500", "429", "zerwanie"];

    [Theory]
    [MemberData(nameof(CriticFailures))]
    public async Task Critic_call_error_uses_no_repair_round_and_is_not_a_success(string failure)
    {
        await using var upstream = new FaultyProvider(Failure(failure));
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(ValidStep));

        Assert.False(result.Succeeded);
        Assert.Equal(GenerationStopReason.CriticUnavailable, result.StopReason);
        Assert.Equal(CriticStatus.Unavailable, result.CriticStatus);
        Assert.Single(result.Rounds);                         // the candidate was not sent for repair
        Assert.Equal(0, result.RepairRoundsUsed);
        Assert.Equal(7, result.Value!.AnswerKey);
        Assert.Contains("The critic could not be called", result.Issues[0].Message, StringComparison.Ordinal);
        Assert.All(upstream.Bodies, body => Assert.Contains("candidate_json", body, StringComparison.Ordinal)); // only the critic
    }

    [Fact]
    public async Task AcceptWhenCriticUnavailable_allows_success_with_Unavailable_status()
    {
        await using var upstream = new FaultyProvider(FaultyReply.ServerError());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(ValidStep) with { AcceptWhenCriticUnavailable = true });

        Assert.True(result.Succeeded);
        Assert.Equal(GenerationStopReason.Succeeded, result.StopReason);
        Assert.Equal(CriticStatus.Unavailable, result.CriticStatus);
        Assert.Equal(0, result.RepairRoundsUsed);
    }

    /// <summary>The caller keeps a paid candidate if its asynchronous validator is temporarily unavailable.</summary>
    [Fact]
    public async Task A_validator_failure_keeps_the_candidate_without_reporting_success()
    {
        await using var upstream = new FaultyProvider(RepairedCandidate());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(initial: null) with
        {
            ValidateAsync = (_, _) => throw new LlmException(LlmErrorKind.Unavailable, "the browser is unavailable"),
            AcceptWhenCriticUnavailable = true,
        });

        Assert.False(result.Succeeded);
        Assert.Equal(GenerationStopReason.CriticUnavailable, result.StopReason);
        Assert.Equal(7, result.Value!.AnswerKey);
        Assert.True(result.Cost > 0m);
        Assert.Equal(1, upstream.Connections);               // generator only
        Assert.Contains(result.Issues, i => i.Field == "validator" && i.Message.Contains("the browser is unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_validator_failure_does_not_block_repair_of_a_local_error()
    {
        await using var upstream = new FaultyProvider(RepairedCandidate(), ApprovedVerdict());
        await using var sp = BuildHost(upstream);
        var calls = 0;

        var result = await Generate(sp, Options(BrokenStep) with
        {
            ValidateAsync = (_, _) => ++calls == 1
                ? throw new LlmException(LlmErrorKind.Unavailable, "browser-failed")
                : ValueTask.FromResult<IReadOnlyList<ExtractionIssue>>([]),
        });

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.RepairRoundsUsed);
        Assert.Contains("answerKey", upstream.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("browser-failed", upstream.Bodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failure_after_repair_does_not_restore_a_rejected_candidate()
    {
        await using var upstream = new FaultyProvider(
            FaultyReply.FromFile(Fixture("generation/vertex-critic-rejected.json")),
            RepairedCandidate());
        await using var sp = BuildHost(upstream);
        var calls = 0;

        var result = await Generate(sp, Options(ValidStep) with
        {
            NeedsRepair = issues => issues.Count > 0,
            ValidateAsync = (_, _) => ++calls == 1
                ? ValueTask.FromResult<IReadOnlyList<ExtractionIssue>>([])
                : throw new LlmException(LlmErrorKind.Unavailable, "the browser is unavailable"),
        });

        Assert.Equal(GenerationStopReason.CriticUnavailable, result.StopReason);
        Assert.Equal(CriticStatus.Rejected, result.Rounds[0].CriticStatus);
        Assert.Contains(result.Issues, i => i.Field == "validator");   // the candidate after repair
        Assert.NotEmpty(result.InitialIssues);
        Assert.Empty(result.FixedIssues);                              // no new verdict on the earlier findings
    }

    [Fact]
    public async Task Validator_budget_errors_propagate()
    {
        await using var upstream = new FaultyProvider(ApprovedVerdict());
        await using var sp = BuildHost(upstream);

        var error = await Assert.ThrowsAsync<LlmException>(() => Generate(sp, Options(ValidStep) with
        {
            ValidateAsync = (_, _) => throw new LlmException(LlmErrorKind.BudgetExceeded, "budget"),
        }));
        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
    }

    [Fact]
    public async Task Critic_authorization_error_propagates_to_the_caller()
    {
        await using var upstream = new FaultyProvider(FaultyReply.Unauthorized("""{"error":{"code":401,"message":"API key not valid.","status":"UNAUTHENTICATED"}}"""));
        await using var sp = BuildHost(upstream);

        var error = await Assert.ThrowsAsync<LlmException>(() => Generate(sp, Options(ValidStep)));
        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
    }

    [Fact]
    public async Task Generator_authorization_error_propagates_to_the_caller()
    {
        await using var upstream = new FaultyProvider(FaultyReply.Unauthorized("""{"error":{"code":401,"message":"API key not valid.","status":"UNAUTHENTICATED"}}"""));
        await using var sp = BuildHost(upstream);

        var error = await Assert.ThrowsAsync<LlmException>(() => Generate(sp, Options(initial: null)));
        Assert.Equal(LlmErrorKind.Unauthorized, error.Kind);
        Assert.Equal(1, upstream.Connections);               // no repair rounds on the same error
    }

    [Fact]
    public async Task Exceeded_critic_budget_propagates_to_the_caller()
    {
        await using var upstream = new FaultyProvider(ApprovedVerdict());
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.000001m));
        await using var sp = BuildHost(upstream, budget);

        using (LlmBudget.For(new BudgetSubject("szkola-n7")))
        {
            var error = await Assert.ThrowsAsync<LlmException>(() => Generate(sp, Options(ValidStep)));
            Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        }

        Assert.Equal(0, upstream.Connections);
    }

    [Fact]
    public async Task Generator_transport_error_does_not_add_a_request_for_valid_JSON_to_the_conversation()
    {
        await using var upstream = new FaultyProvider(FaultyReply.ServerError(), RepairedCandidate(), ApprovedVerdict());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(initial: null));

        Assert.True(result.Succeeded);
        Assert.Equal(CriticStatus.Approved, result.CriticStatus);
        Assert.Equal(3, upstream.Connections);
        Assert.Contains("ServerError", result.Rounds[0].Error, StringComparison.Ordinal);
        Assert.DoesNotContain("The previous attempt", upstream.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaxCost_below_the_estimate_of_the_first_call_does_not_call_the_generator()
    {
        await using var upstream = new FaultyProvider(RepairedCandidate());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(initial: null) with { MaxCost = 0.000001m });

        Assert.False(result.Succeeded);
        Assert.Equal(GenerationStopReason.MaxCostReached, result.StopReason);
        Assert.Null(result.Value);
        Assert.Empty(result.Rounds);
        Assert.Equal(0, upstream.Connections);
        Assert.Equal(0m, result.Cost);
    }

    [Fact]
    public async Task MaxCost_with_an_initial_candidate_returns_it_unapproved_without_a_paid_repair()
    {
        await using var upstream = new FaultyProvider(RepairedCandidate(), ApprovedVerdict());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(BrokenStep) with { MaxCost = 0.000001m });

        Assert.False(result.Succeeded);
        Assert.Equal(GenerationStopReason.MaxCostReached, result.StopReason);
        Assert.Equal(CriticStatus.NotEvaluated, result.CriticStatus);
        Assert.Equal(0, upstream.Connections);
        Assert.Equal(9, result.Value!.AnswerKey);
        Assert.Contains(result.Issues, i => i.Field == "answerKey");
    }

    [Fact]
    public async Task Without_a_critic_the_status_is_NotConfigured_and_validators_decide_success()
    {
        await using var upstream = new FaultyProvider(FaultyReply.ServerError());
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(ValidStep) with { CriticTask = null, CriticRubric = null });

        Assert.True(result.Succeeded);
        Assert.Equal(CriticStatus.NotConfigured, result.CriticStatus);
        Assert.Equal(0, upstream.Connections);
    }

    private static FaultyReply Failure(string kind)
    {
        switch (kind)
        {
            case "500":
                return FaultyReply.ServerError();
            case "429":
                return FaultyReply.RateLimited();
            case "zerwanie":
                return FaultyReply.Drop();
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static GenerationOptions<OfflineEquationStepSpec> Options(OfflineEquationStepSpec? initial) => new()
    {
        Task = "generator",
        InitialCandidate = initial,
        Validate = ValidateStep,
        CriticTask = "krytyk",
        CriticRubric = "Podpowiedź nie zdradza x = 7; dystraktory są unikalne i sensowne.",
        MaxRepairRounds = 2,
    };

    private static Task<GenerationResult<OfflineEquationStepSpec>> Generate(
        ServiceProvider sp, GenerationOptions<OfflineEquationStepSpec> options) =>
        sp.GetRequiredService<IZiarno>().GenerateAsync(
            [new ChatMessage(ChatRole.User, "Przygotuj etap z równaniem 3x + 4 = 25.")],
            StructuredGenTestJsonContext.Default.Options,
            options,
            Ct);

    private static ServiceProvider BuildHost(FaultyProvider upstream, ILlmBudget? budget = null)
    {
        var services = new ServiceCollection();
        if (budget is not null)
        {
            services.AddSingleton(budget);
        }

        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;   // pipeline retries have their own tests; here only the behavior of the generation loop matters
            o.Providers["gemini"] = new()
            {
                Type = GoogleProvider.GeminiApiType,
                ApiKey = "test-key",
                Endpoint = upstream.Url + "v1beta",
                TimeoutSeconds = 10,
            };
            o.Models["flash"] = new()
            {
                Provider = "gemini",
                Model = "gemini-3.8-flash",
                Reasoning = "low",
                Pricing = new() { InputPerMillion = 0.50m, CachedInputPerMillion = 0.05m, OutputPerMillion = 3.00m },
            };
            o.Tasks["generator"] = new() { Model = "flash" };
            o.Tasks["krytyk"] = new() { Model = "flash" };
        }).AddGoogle();
        return services.BuildServiceProvider();
    }

    private static IReadOnlyList<ExtractionIssue> ValidateStep(OfflineEquationStepSpec step)
    {
        var issues = new List<ExtractionIssue>();
        var expected = (step.RightSide - step.ConstantB) / step.CoefficientA;
        if (step.AnswerKey != expected)
        {
            issues.Add(new ExtractionIssue("answerKey", $"Oczekiwano {expected}, jest {step.AnswerKey}."));
        }

        if (Regex.IsMatch(step.Hint, $@"\b{expected.ToString(CultureInfo.InvariantCulture)}\b", RegexOptions.CultureInvariant))
        {
            issues.Add(new ExtractionIssue("hint", $"Podpowiedź zdradza {expected}."));
        }

        if (step.Distractors.Select(d => d.WrongValue).Distinct().Count() != step.Distractors.Length)
        {
            issues.Add(new ExtractionIssue("distractors.dup", "Duplikat dystraktora."));
        }

        return issues;
    }

    [Fact]
    public async Task After_the_last_round_the_candidate_without_validator_errors_wins_despite_a_longer_list_of_critic_issues()
    {
        // Round 0: 1 validator error (key 9 instead of 7), the critic is not called. Round 1: key 7, clean validators, critic: 2 blocking issues.
        await using var upstream = new FaultyProvider(
            RepairedCandidate(),
            FaultyReply.FromFile(Fixture("generation/vertex-critic-rejected.json")));
        await using var sp = BuildHost(upstream);

        var result = await Generate(sp, Options(BrokenStep) with { MaxRepairRounds = 1 });

        Assert.False(result.Succeeded);
        Assert.Equal(GenerationStopReason.MaxRoundsReached, result.StopReason);
        Assert.Equal(2, upstream.Connections);
        Assert.Equal(CriticStatus.NotEvaluated, result.Rounds[0].CriticStatus);
        Assert.Equal(7, result.Value!.AnswerKey);
        Assert.Equal(CriticStatus.Rejected, result.CriticStatus);
        Assert.Contains(result.FixedIssues, i => i.Field == "answerKey");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unreviewed_repair_does_not_resolve_critic_findings(bool acceptWhenUnavailable)
    {
        // The critic rejects the first candidate and cannot review the repair due to availability or cost.
        await using var upstream = new FaultyProvider(
            FaultyReply.FromFile(Fixture("generation/vertex-critic-rejected.json")),
            RepairedCandidate(),
            FaultyReply.ServerError(503));
        await using var sp = BuildHost(upstream);
        var first = await Generate(sp, Options(ValidStep) with { MaxRepairRounds = 1, AcceptWhenCriticUnavailable = true });
        var result = first;
        if (!acceptWhenUnavailable)
        {
            await using var limited = new FaultyProvider(FaultyReply.FromFile(Fixture("generation/vertex-critic-rejected.json")), RepairedCandidate());
            await using var second = BuildHost(limited);
            result = await Generate(second, Options(ValidStep) with { MaxRepairRounds = 1, MaxCost = first.Rounds.Sum(r => r.GeneratorCost + r.CriticCost) + 0.00001m });
        }

        Assert.Equal(acceptWhenUnavailable ? CriticStatus.Unavailable : CriticStatus.NotEvaluated, result.CriticStatus);
        Assert.Equal(2, result.Rounds.Count);
        Assert.NotEmpty(result.InitialIssues);
        Assert.Empty(result.FixedIssues);
    }

#if NET11_0_OR_GREATER
    [Fact]
    public void The_critic_and_repair_prompt_include_the_selected_union_case()
    {
        // This is an application JSON value passed to the serializer, with no model or generated answer.
        const string input = """{"nazwa":"Kabel","ilosc":2,"zrodlo":{"case":"Zalozenie","opis":"x","minimum":1,"maksimum":3},"alternatywa":null}""";
        var plan = Ziarno.Tools.UnionJson.ForStructuredOutput<Unions.PozycjaKosztorysu>(Unions.UnieJson.Default.Options)!;
        var info = plan.SerializerOptions.GetTypeInfo(typeof(Unions.PozycjaKosztorysu));
        var candidate = (Unions.PozycjaKosztorysu)System.Text.Json.JsonSerializer.Deserialize(input, info)!;

        var serialized = StructuredGeneration.CandidateJson(candidate, info, input, hasUnion: true);

        Assert.Equal("Zalozenie", (string?)JsonNode.Parse(serialized)!["zrodlo"]!["case"]);
    }
#endif
}
