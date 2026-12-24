using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Extraction;
using Ziarno.Generation;
using Ziarno.Google;
using Ziarno.Testing;
using Ziarno.Tools;
using Ziarno.Ui;

namespace Ziarno.Tests;

/// <summary>
/// Tests of the <see cref="StructuredGeneration.GenerateAsync{T}"/> loop on real Vertex AI recordings
/// (<c>Fixtures/generation/vertex-*.json</c>): skipping the critic when code validators report errors, a repair round that keeps the
/// conversation prefix, wrapping the candidate in <c>&lt;tool_data&gt;</c> for the critic, the <c>FixedIssues</c> report, the
/// <c>MaxCost</c> cap, and integration with <see cref="UiCatalog.ValidateWidgetsAsync"/>.
/// </summary>
public sealed class StructuredGenerationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "generation", name);

    [Fact]
    public async Task Repair_loop_with_a_critic_replays_recorded_Vertex_responses_and_reports_fixed_issues()
    {
        await using var upstream = new FaultyProvider(
            FaultyReply.FromFile(Fixture("vertex-repair-round1.json")),
            FaultyReply.FromFile(Fixture("vertex-critic-approved.json")));

        await using var sp = BuildGeminiHost(upstream);
        var ai = sp.GetRequiredService<IZiarno>();

        var brokenSeed = new OfflineEquationStepSpec(
            Prompt: "Rozwiąż równanie 3x + 4 = 25.",
            CoefficientA: 3,
            ConstantB: 4,
            RightSide: 25,
            AnswerKey: 9,
            Hint: "Odejmij 4 i wpisz gotowy wynik 7.",
            Distractors:
            [
                new OfflineDistractorSpec(7, "kolizja"),
                new OfflineDistractorSpec(7, "duplikat"),
            ]);

        var result = await ai.GenerateAsync<OfflineEquationStepSpec>(
            [new ChatMessage(ChatRole.User, "Przygotuj etap z równaniem 3x + 4 = 25.")],
            StructuredGenTestJsonContext.Default.Options,
            new GenerationOptions<OfflineEquationStepSpec>
            {
                Task = "generator",
                InitialCandidate = brokenSeed,
                Validate = ValidateStep,
                CriticTask = "krytyk",
                CriticRubric = "Podpowiedź nie zdradza x = 7; dystraktory są unikalne i sensowne.",
                MaxRepairRounds = 2,
                MaxCost = 0.25m,
            },
            Ct);

        Assert.True(result.Succeeded);
        Assert.Equal(GenerationStopReason.Succeeded, result.StopReason);
        Assert.Equal(1, result.RepairRoundsUsed);
        Assert.Equal(2, result.Rounds.Count);

        // Round 0 had deterministic errors found by code, so the critic was not called needlessly (only 2 HTTP calls in total: round 1 + critic).
        Assert.Equal(2, upstream.Connections);
        Assert.Empty(result.Rounds[0].CriticIssues);
        Assert.Equal(0m, result.Rounds[0].TotalCost);

        Assert.Equal(7, result.Value!.AnswerKey);
        Assert.Equal(4, result.InitialIssues.Count);
        Assert.Equal(4, result.FixedIssues.Count);
        Assert.Empty(result.Issues);
        Assert.True(result.GeneratorCost > 0m);
        Assert.True(result.CriticCost > 0m);
        Assert.Equal(result.GeneratorCost + result.CriticCost, result.Cost);

        // The repair request contained the previous candidate and the list of issues, and the critic request wrapped the candidate in <tool_data>.
        Assert.Contains("answerKey", upstream.Bodies[0], StringComparison.Ordinal);
        using var criticDoc = JsonDocument.Parse(upstream.Bodies[1]);
        var criticUserText = criticDoc.RootElement
            .GetProperty("contents")[0]
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()!;
        Assert.Contains($"<{UntrustedData.ToolDataTag} source=\"candidate_json\">", criticUserText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaxCost_stops_the_loop_before_the_next_paid_call()
    {
        await using var upstream = new FaultyProvider(
            FaultyReply.FromFile(Fixture("vertex-repair-round1.json")),
            FaultyReply.FromFile(Fixture("vertex-critic-approved.json")));

        await using var sp = BuildGeminiHost(upstream);
        var ai = sp.GetRequiredService<IZiarno>();

        var brokenSeed = new OfflineEquationStepSpec(
            Prompt: "Rozwiąż 3x + 4 = 25.",
            CoefficientA: 3,
            ConstantB: 4,
            RightSide: 25,
            AnswerKey: 9,
            Hint: "Odejmij 4.",
            Distractors: [new OfflineDistractorSpec(21, "brak_dzielenia"), new OfflineDistractorSpec(9, "rachunek")]);

        var result = await ai.GenerateAsync<OfflineEquationStepSpec>(
            [new ChatMessage(ChatRole.User, "Napraw klucz równania 3x + 4 = 25.")],
            StructuredGenTestJsonContext.Default.Options,
            new GenerationOptions<OfflineEquationStepSpec>
            {
                Task = "generator",
                InitialCandidate = brokenSeed,
                Validate = ValidateStep,
                CriticTask = "krytyk",
                CriticRubric = "Sprawdź jakość.",
                MaxRepairRounds = 2,
                // The recorded repair costs about 0.0023 USD (634 input tokens, 665 output tokens with reasoning). It fits under the cap, but
                // the amount spent + the critic estimate (input from the token counter + output of the last call) does not, so the critic is not
                // called. A cap checked only after the fact would let the critic run and end at about 0.0047 USD.
                MaxCost = 0.003m,
            },
            Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(GenerationStopReason.MaxCostReached, result.StopReason);
        Assert.Equal(CriticStatus.NotEvaluated, result.CriticStatus);
        Assert.Equal(1, upstream.Connections); // the critic was not called because it would exceed the cap
        Assert.Equal(0m, result.CriticCost);
        Assert.True(result.Cost <= 0.003m, $"Cost {result.Cost} is above the cap.");
        Assert.NotNull(result.Value);
        Assert.Equal(7, result.Value!.AnswerKey);
    }

    /// <summary>
    /// An attempt that timed out before the fallback answered was paid for as well. It counts once when its price is known, and an attempt
    /// without a price does not make the priced answer free.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Abandoned_attempt_before_a_successful_fallback_counts_once(bool priced)
    {
        await using var upstream = new FaultyProvider(FaultyReply.Silent(), FaultyReply.FromFile(Fixture("vertex-repair-round1.json")));
        await using var sp = BuildGeminiHost(upstream, o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["gemini"].TimeoutSeconds = 2;
            o.Models["slow"] = new()
            {
                Provider = "gemini", Model = "gemini-3.6-flash", Pricing = priced ? new() { InputPerMillion = 0.50m, OutputPerMillion = 3.00m } : null,
            };
            o.Tasks["generator"] = new() { Model = "slow", Fallback = ["flash"] };
        });
        using var usage = UsageScope.Begin();

        var result = await sp.GetRequiredService<IZiarno>().GenerateAsync<OfflineEquationStepSpec>(
            [new ChatMessage(ChatRole.User, "Napraw klucz równania 3x + 4 = 25.")],
            StructuredGenTestJsonContext.Default.Options,
            new GenerationOptions<OfflineEquationStepSpec> { Task = "generator", Validate = ValidateStep, MaxCost = 0.25m },
            Ct);

        Assert.True(result.Succeeded);
        Assert.Equal(2, upstream.Connections);
        var answer = Assert.Single(usage.Records, r => r.Success);
        Assert.Equal(priced, result.Cost > answer.Cost);
        Assert.True(result.Cost > 0m);
        Assert.Equal(usage.TotalCost, result.Cost);
    }

    [Fact]
    public async Task ValidateAsync_integrates_with_UiCatalog_for_step_blocks_outside_chat()
    {
        await using var upstream = new FaultyProvider(FaultyReply.Status(503, """{"error":"unused"}"""));
        await using var sp = BuildGeminiHost(upstream);
        var ai = sp.GetRequiredService<IZiarno>();

        var uiCatalog = new UiCatalog()
            .Register(
                "os_liczbowa",
                "Oś liczbowa.",
                UiCatalogTestJsonContext.Default.NumberLineProps,
                validate: p => p.Min < p.Max ? [] : [new ExtractionIssue("min", "min >= max")]);

        using var badProps = JsonDocument.Parse("""{"min":5,"max":1,"step":1}""");
        var seed = new StepWithWidgetsSpec(
            Title: "Oś liczbowa ułamków",
            Blocks:
            [
                new UiWidgetCall("os_liczbowa", badProps.RootElement),
                new UiWidgetCall("nieistniejacy_widzet", badProps.RootElement),
            ]);

        var result = await ai.GenerateAsync<StepWithWidgetsSpec>(
            [new ChatMessage(ChatRole.User, "Waliduj etap.")],
            StructuredGenTestJsonContext.Default.Options,
            new GenerationOptions<StepWithWidgetsSpec>
            {
                Task = "generator",
                InitialCandidate = seed,
                MaxRepairRounds = 0,
                ValidateAsync = (spec, ct) => uiCatalog.ValidateWidgetsAsync(spec.Blocks, ct, "blocks"),
            },
            Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(GenerationStopReason.MaxRoundsReached, result.StopReason);
        Assert.Equal(0, upstream.Connections);
        Assert.Equal(2, result.Issues.Count);
        Assert.Contains(result.Issues, i => i.Field == "blocks[0].min");
        Assert.Contains(result.Issues, i => i.Field == "blocks[1].type");
    }

    private static ServiceProvider BuildGeminiHost(FaultyProvider upstream, Action<ZiarnoOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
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
            configure?.Invoke(o);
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

        if (step.Distractors.Any(d => d.WrongValue == expected))
        {
            issues.Add(new ExtractionIssue("distractors.collision", "Dystraktor równy kluczowi."));
        }

        if (step.Distractors.Select(d => d.WrongValue).Distinct().Count() != step.Distractors.Length)
        {
            issues.Add(new ExtractionIssue("distractors.dup", "Duplikat dystraktora."));
        }

        return issues;
    }
}

internal sealed record OfflineDistractorSpec(int WrongValue, string MisconceptionId);

internal sealed record OfflineEquationStepSpec(
    string Prompt,
    int CoefficientA,
    int ConstantB,
    int RightSide,
    int AnswerKey,
    string Hint,
    OfflineDistractorSpec[] Distractors);

internal sealed record StepWithWidgetsSpec(string Title, UiWidgetCall[] Blocks);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OfflineDistractorSpec))]
[JsonSerializable(typeof(OfflineEquationStepSpec))]
[JsonSerializable(typeof(UiWidgetCall))]
[JsonSerializable(typeof(StepWithWidgetsSpec))]
internal sealed partial class StructuredGenTestJsonContext : JsonSerializerContext;
