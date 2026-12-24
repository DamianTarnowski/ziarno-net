using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Splitting the usage of a turn with tools into rounds: <see cref="UsageScope.Rounds"/> on the real pipeline with the OpenAI provider
/// on a local socket (<see cref="FaultyProvider"/>). Recorded Responses API responses: a call to <c>otworz_skrzynke</c> (round 1) and
/// text (round 2); a round with hedging (the primary is silent, the fallback wins, the loser is in the same round); a stop after the first
/// chunk. The sum of the rounds equals the call cost (<c>GetCost()</c>).
/// </summary>
public sealed class UsageRoundsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FaultyReply Recording(string name) => FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static readonly ModelPricing Sol = new() { InputPerMillion = 2.40m, CachedInputPerMillion = 0.12m, CacheWriteInputPerMillion = 3.00m, OutputPerMillion = 12.00m };
    private static readonly ModelPricing Luna = new() { InputPerMillion = 0.12m, CachedInputPerMillion = 0.012m, CacheWriteInputPerMillion = 0.15m, OutputPerMillion = 0.60m };

    private static ServiceProvider Build(FaultyProvider primary, FaultyProvider? fallback = null, double? hedge = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["glowny"] = new()
            {
                Type = "OpenAI", Endpoint = primary.Url, ApiKey = "nieistotny", TimeoutSeconds = 30,
                Settings = { ["HeadersTimeoutSeconds"] = "30", ["StreamIdleTimeoutSeconds"] = "30" },
            };
            o.Models["glowny"] = new() { Provider = "glowny", Model = "gpt-6.1-sol-eu", Reasoning = "low", Pricing = Sol };
            var task = new TaskOptions { Model = "glowny", HedgeAfterSeconds = hedge };
            if (fallback is not null)
            {
                o.Providers["zapas"] = new() { Type = "OpenAI", Endpoint = fallback.Url, ApiKey = "nieistotny" };
                o.Models["zapas"] = new() { Provider = "zapas", Model = "gpt-6-luna", Reasoning = "low", Pricing = Luna };
                task.Fallback.Add("zapas");
            }

            o.Tasks["default"] = task;
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static AIFunction Skrzynka() => AIFunctionFactory.Create((string litera) => $"Skrzynka {litera}: kartka.", "otworz_skrzynke", "Otwiera skrzynkę o podanej literze.");

    private static async Task<ChatResponse> RunAsync(IChatClient chat, bool streaming)
    {
        var options = new ChatOptions { Tools = [Skrzynka()] };
        return streaming
            ? await chat.GetStreamingResponseAsync("Otwórz skrzynkę B.", options, Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("Otwórz skrzynkę B.", options, Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_rounds_of_a_turn_with_a_tool_have_the_model_tokens_and_cost(bool streaming)
    {
        await using var server = new FaultyProvider(
            Recording(streaming ? "responses-reasoning-function-call.sse" : "responses-reasoning-function-call.json"),
            Recording(streaming ? "responses-text-stream.sse" : "responses-cache-write.json"));
        await using var host = Build(server);

        using var usage = UsageScope.Begin();
        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), streaming);

        var rounds = usage.Rounds;
        Assert.Equal([1, 2], rounds.Select(r => r.Round));
        Assert.All(rounds, r => Assert.Equal(("glowny", "glowny", true), (r.Model, r.Provider, r.Success)));
        Assert.All(rounds, r => Assert.True(r.InputTokens > 0 && r.OutputTokens > 0 && r.Cost > 0));
        Assert.Equal(response.GetCost(), rounds.Sum(r => r.Cost));
        Assert.Equal(usage.TotalCost, rounds.Sum(r => r.Cost));
        Assert.All(usage.Records, r => Assert.NotNull(r.Round));
        Assert.Equal(2, server.Connections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Round_with_hedging_has_a_winner_and_a_loser(bool streaming)
    {
        // Round 1: the primary is silent, after 3 s the fallback starts and returns the tool call, so the primary loses (an abandoned record
        // in this round). Round 2: the primary answers with text at once (the fallback has no time to start, also on a busy machine).
        await using var primary = new FaultyProvider(
            FaultyReply.Silent(),
            Recording(streaming ? "responses-text-stream.sse" : "responses-cache-write.json"));
        await using var fallback = new FaultyProvider(Recording(streaming ? "responses-reasoning-function-call.sse" : "responses-reasoning-function-call.json"));
        await using var host = Build(primary, fallback, hedge: 3);

        using var usage = UsageScope.Begin();
        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), streaming);

        // When streaming, the loser's record may arrive after the response; wait for it for at most 2 s.
        for (var i = 0; i < 40 && usage.Rounds.FirstOrDefault()?.Records.Count < 2; i++)
        {
            await Task.Delay(50, Ct);
        }

        var rounds = usage.Rounds;
        Assert.Equal([1, 2], rounds.Select(r => r.Round));
        Assert.Equal("zapas", rounds[0].Model);
        Assert.Equal("glowny", rounds[1].Model);
        var lost = Assert.Single(rounds[0].Records, r => r.Operation == "abandoned");
        Assert.Equal("glowny", lost.Model);
        Assert.True(rounds[0].AbandonedCost > 0);
        Assert.Equal(rounds[0].Answer!.Cost + rounds[0].AbandonedCost, rounds[0].Cost);
        Assert.Single(rounds[1].Records);
        Assert.Equal(usage.TotalCost, rounds.Sum(r => r.Cost));
        if (!streaming)
        {
            Assert.Equal(response.GetCost(), rounds.Sum(r => r.Cost));   // without streaming the response waits for the losers
        }
    }

    [Fact]
    public async Task Stop_during_streaming_gives_a_round_without_a_response_and_with_an_interruption_record()
    {
        // Event 5 of the recording is the first text chunk, followed by silence; the caller stops after the first chunk.
        await using var server = new FaultyProvider(FaultyReply.FromFile(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-text-stream.sse"), breakAfter: 5, then: StreamEnd.Hold));
        await using var host = Build(server);

        using var usage = UsageScope.Begin();
        await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Cześć", cancellationToken: Ct))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                break;
            }
        }

        var round = Assert.Single(usage.Rounds);
        Assert.Equal(1, round.Round);
        Assert.Null(round.Answer);
        Assert.False(round.Success);
        Assert.Equal("glowny", round.Model);
        Assert.Equal("abandoned", Assert.Single(round.Records).Operation);
        Assert.True(round.Cost > 0);
    }

    [Fact]
    public async Task Chat_call_from_inside_a_tool_does_not_interfere_with_the_rounds()
    {
        // Connections: 1 is round 1 of the turn (tool call), 2 is the chat called by the tool, 3 is round 2 of the turn (text).
        await using var server = new FaultyProvider(
            Recording("responses-reasoning-function-call.json"), Recording("responses-cache-write.json"), Recording("responses-cache-write.json"));
        await using var host = Build(server);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        IReadOnlyList<UsageRound>? inner = null;
        var tool = AIFunctionFactory.Create(
            async (string litera) =>
            {
                using var own = UsageScope.Begin();   // a scope opened in the tool sees its own call as a round
                var text = (await chat.GetResponseAsync($"Co jest w skrzynce {litera}?", cancellationToken: Ct)).Text;
                inner = own.Rounds;
                return text;
            },
            "otworz_skrzynke",
            "Otwiera skrzynkę o podanej literze.");

        using var usage = UsageScope.Begin();
        var response = await chat.GetResponseAsync("Otwórz skrzynkę B.", new ChatOptions { Tools = [tool] }, Ct);

        Assert.Equal([1, 2], usage.Rounds.Select(r => r.Round));
        Assert.Equal(3, usage.Records.Count);                                        // the nested call is in the records…
        Assert.True(usage.TotalCost > usage.Rounds.Sum(r => r.Cost));                // …and in the cost of the scope, but not in the rounds
        Assert.Equal(response.GetCost(), usage.TotalCost);                           // the turn cost includes the call made by the tool
        Assert.Equal([1], inner!.Select(r => r.Round));
    }

    [Fact]
    public void Round_cost_is_unknown_without_pricing_or_with_several_currencies()
    {
        static LlmUsageRecord Rec(string op, bool success, decimal? cost, string? currency = "USD", string model = "m") => new()
        {
            Task = "t", Model = model, Provider = "p", Operation = op, Success = success, Cost = cost, Currency = cost is null ? null : currency, Round = 1,
        };

        // The winner has no pricing and the loser has: a zero would understate the ledger.
        Assert.Null(new UsageRound(1, [Rec("chat", true, null, model: "lokalny"), Rec("abandoned", false, 0.001m)]).Cost);
        // Failover between price lists in different currencies.
        Assert.Null(new UsageRound(1, [Rec("chat", true, 0.01m, "PLN"), Rec("abandoned", false, 0.001m, "USD")]).Cost);
        // An error record has no cost and is not an answer; the model comes from the error record.
        var failed = new UsageRound(1, [Rec("abandoned", false, 0.002m, model: "glowny"), Rec("chat", false, null, model: "zapas")]);
        Assert.Null(failed.Answer);
        Assert.False(failed.Success);
        Assert.Equal("zapas", failed.Model);
        Assert.Equal(0.002m, failed.Cost);
        Assert.Equal("", new UsageRound(1, []).Model);
    }

    [Fact]
    public async Task Two_calls_in_one_scope_have_separate_rounds()
    {
        await using var server = new FaultyProvider(Recording("responses-cache-write.json"));
        await using var host = Build(server);
        var chat = host.GetRequiredService<IZiarno>().Chat();

        using var usage = UsageScope.Begin();
        await chat.GetResponseAsync("Pierwsze", cancellationToken: Ct);
        await chat.GetResponseAsync("Drugie", cancellationToken: Ct);

        Assert.Equal([1, 1], usage.Rounds.Select(r => r.Round));
        Assert.All(usage.Rounds, r => Assert.Single(r.Records));
    }
}
