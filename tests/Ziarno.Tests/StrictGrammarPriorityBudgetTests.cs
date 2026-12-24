using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Offline: after a grammar rejection the strict set is always the beginning of the priority order. When half of the weight does not hold
/// the priority list, the step sends the list alone, and after that is rejected, half of the weight from before it (the list is cut from
/// its end). The rejections come from recordings of real Haiku 5.5 responses through <see cref="FaultyProvider"/>.
/// </summary>
public sealed class StrictGrammarPriorityBudgetTests
{
    private const string Model = "claude-haiku-5-5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static readonly AnthropicSettings Claude = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    /// <summary>A tool with <paramref name="fields"/> required text fields; <c>kosztorys_pozycja_zmien</c> has the fields of the recorded response.</summary>
    private static AIFunctionDeclaration Tool(string name, int fields)
    {
        string[] names = name == "kosztorys_pozycja_zmien" ? ["pozycja", "ilosc", "uzasadnienie"] : [.. Enumerable.Range(1, fields).Select(i => $"p{i}")];
        return AIFunctionFactory.CreateDeclaration(name, "Narzędzie " + name, JsonDocument.Parse(
            $$"""{"type":"object","properties":{{{string.Join(",", names.Select(n => $"\"{n}\":{{\"type\":\"string\"}}"))}}},"required":[{{string.Join(",", names.Select(n => $"\"{n}\""))}}],"additionalProperties":false}""")
            .RootElement.Clone());
    }

    /// <summary>
    /// Write tools (a priority list by name, schemas of different sizes): weights 4, 10, 8, 12, 4, 4, 2, 2, 10, 8, 2, 66 in total.
    /// Plain halving of the rejected set's weight (51) would keep strict on read tools and remove it from <c>radar_decyzja</c> and
    /// <c>wiedza_dodaj</c>.
    /// </summary>
    private static readonly (string Name, int Fields)[] Writes =
    [
        ("energia_raport_udostepnij", 3), ("energia_utworz", 6), ("energia_wariant", 5), ("energia_zmien", 7), ("kosztorys_pozycja_zmien", 3),
        ("kosztorys_wariant", 3), ("pamiec_zapisz", 2), ("pamiec_zapomnij", 2), ("radar_decyzja", 6), ("wiedza_dodaj", 5), ("zespol_rola", 2),
    ];

    private static string[] WriteNames => [.. Writes.Select(w => w.Name)];

    /// <summary>
    /// 11 write tools and 15 read tools with 3 fields each (weight 4): the limit of 20 strict tools gives the write tools and 9 read tools,
    /// weight 66 + 36 = 102.
    /// </summary>
    private static ChatOptions Options() => new()
    {
        Tools = [.. Enumerable.Range(1, 15).Select(i => (AITool)Tool($"odczyt_{i:00}", 3)).Concat(Writes.Select(w => Tool(w.Name, w.Fields)))],
        AdditionalProperties = new() { [ZiarnoKeys.StrictToolPriority] = WriteNames },
    };

    private static (JsonObject Body, StrictComplexityReport Report) Build(ChatOptions options, int? budget = null)
    {
        options.ModelId = Model;
        var report = new StrictComplexityReport();
        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], options, Claude, stream: false, useFallback: false,
            strictReport: report, strictWeightBudget: budget is null ? null : _ => budget);
        return (body, report);
    }

    private static List<string> Strict(JsonObject body) =>
        [.. (body["tools"] as JsonArray ?? []).Where(t => t?["strict"]?.GetValue<bool>() == true).Select(t => t!["name"]!.GetValue<string>())];

    [Fact]
    public void Next_budget_is_the_list_alone_when_half_does_not_hold_it_and_then_half_from_before_the_list()
    {
        Assert.Equal((40, false), AnthropicStrictGrammar.NextBudget(80, 24, 80, 1));    // the list fits in half of the weight
        Assert.Equal((24, true), AnthropicStrictGrammar.NextBudget(40, 24, 40, 2));     // then half (20) does not hold the list: the list alone
        Assert.Equal((66, true), AnthropicStrictGrammar.NextBudget(102, 66, 102, 1));   // a heavy list: the list alone right away
        Assert.Equal((51, false), AnthropicStrictGrammar.NextBudget(66, 66, 102, 2));   // the list alone was rejected: half from before it
        Assert.Equal((20, false), AnthropicStrictGrammar.NextBudget(40, 0, 40, 2));     // without priority: plain halving
        Assert.Equal((0, false), AnthropicStrictGrammar.NextBudget(102, 66, 102, AnthropicStrictGrammar.MaxRetries));
    }

    /// <summary>
    /// The budget takes the longest beginning of the priority order: the first tool over the budget ends the assignment, even if later ones
    /// are smaller. Removal is therefore the reverse of assignment: read tools from the largest, then the list from its end.
    /// </summary>
    [Fact]
    public void Weight_budget_takes_the_beginning_of_the_order_and_the_list_loses_strict_last()
    {
        var (full, fullReport) = Build(Options());
        Assert.Equal(20, Strict(full).Count);
        Assert.Equal(102, fullReport.StrictWeight);
        Assert.Equal(66, fullReport.PriorityWeight);

        // Step 1: half (51) does not hold the list (66), so the list alone: all write tools, no read tool.
        var (step1, listOnly1) = AnthropicStrictGrammar.NextBudget(fullReport.StrictWeight, fullReport.PriorityWeight, fullReport.StrictWeight, 1);
        Assert.True(listOnly1);
        var (listOnly, listReport) = Build(Options(), step1);
        Assert.Equal(WriteNames.Order(StringComparer.Ordinal), Strict(listOnly).Order(StringComparer.Ordinal));
        Assert.Equal(66, listReport.StrictWeight);
        Assert.Equal(66, listReport.PriorityWeight);
        Assert.Equal(9, listReport.GrammarDemoted.Count);

        // Step 2 (the list alone was rejected): half of the weight from before the list, 51. The beginning of the list is
        // 4+10+8+12+4+4+2+2 = 46; radar_decyzja (10) no longer fits, so later write tools do not either, although zespol_rola (2) would fit in
        // the rest of the budget.
        var (step2, _) = AnthropicStrictGrammar.NextBudget(listReport.StrictWeight, listReport.PriorityWeight, fullReport.StrictWeight, 2);
        var (prefix, prefixReport) = Build(Options(), step2);
        Assert.Equal(WriteNames.Take(8), Strict(prefix).Order(StringComparer.Ordinal));
        Assert.Equal(46, prefixReport.StrictWeight);
        Assert.DoesNotContain("zespol_rola", Strict(prefix));

        // Without a priority list the budget also takes the beginning of the order (from the smallest weight).
        var plain = Options();
        plain.AdditionalProperties = null;
        var (plainHalf, _) = Build(plain, 51);
        Assert.All(Strict(plainHalf), name => Assert.True(Writes.All(w => w.Name != name || w.Fields <= 3), name));

        // The same catalog and budget give the same definitions byte for byte.
        Assert.Equal(Build(Options(), 51).Body["tools"]!.ToJsonString(), prefix["tools"]!.ToJsonString());
    }

    private static ServiceProvider Services(FaultyProvider server)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["claude"] = new() { Provider = "anthropic", Model = Model, Pricing = new() { InputPerMillion = 0.10m, OutputPerMillion = 0.50m } };
            o.Tasks["default"] = new() { Model = "claude" };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    private static FaultyReply TooLarge() => FaultyReply.BadRequest(File.ReadAllText(FixturePath("anthropic-strict-grammar-too-large.json")));

    /// <summary>
    /// Recover on recordings: the first retry sends only the write tools (11 strict, 9 read tools demoted), the second sends the beginning of
    /// the list within half of the weight from before the "list alone" step (8 write tools). The marker in the history and the process memory
    /// carry the budget, so the next conversation uses the same set right away.
    /// </summary>
    [Fact]
    public async Task Recover_first_sends_the_list_alone_and_then_the_beginning_of_the_list()
    {
        await using (var server = new FaultyProvider(TooLarge(), FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.json"))))
        await using (var host = Services(server))
        {
            var chat = host.GetRequiredService<IZiarno>().Chat();
            var first = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Zmień ilość pozycji 1.3 na 12.")], Options(), Ct);

            Assert.Equal(2, server.Requests.Count);
            Assert.Equal(20, Strict(JsonNode.Parse(server.Requests[0].Body)!.AsObject()).Count);
            Assert.Equal(WriteNames.Order(StringComparer.Ordinal), Strict(JsonNode.Parse(server.Requests[1].Body)!.AsObject()).Order(StringComparer.Ordinal));
            Assert.Equal(1, first.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarRetries));
            Assert.Equal(9, first.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.StrictGrammarDemotedTools));
            Assert.EndsWith(":66", AnthropicRequest.AsString(first.Messages[0].AdditionalProperties?[AnthropicStrictGrammar.BudgetKey]), StringComparison.Ordinal);
        }

        await using (var server = new FaultyProvider(TooLarge(), TooLarge(), FaultyReply.FromFile(FixturePath("anthropic-strict-tool-use.json"))))
        await using (var host = Services(server))
        {
            var chat = host.GetRequiredService<IZiarno>().Chat();
            var first = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Zmień ilość pozycji 1.3 na 12.")], Options(), Ct);

            Assert.Equal(3, server.Requests.Count);
            Assert.Equal(WriteNames.Take(8), Strict(JsonNode.Parse(server.Requests[2].Body)!.AsObject()).Order(StringComparer.Ordinal));
            Assert.EndsWith(":51", AnthropicRequest.AsString(first.Messages[0].AdditionalProperties?[AnthropicStrictGrammar.BudgetKey]), StringComparison.Ordinal);

            await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "Inna rozmowa.")], Options(), Ct);
            Assert.Equal(4, server.Requests.Count);
            Assert.Equal(JsonNode.Parse(server.Requests[2].Body)!["tools"]!.ToJsonString(), JsonNode.Parse(server.Requests[3].Body)!["tools"]!.ToJsonString());
        }
    }
}
