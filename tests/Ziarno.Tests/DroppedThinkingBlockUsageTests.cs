using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Pipeline;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Offline: counters of dropped reasoning blocks and of Recover mode retries in usage records. A run on recordings of real Claude
/// responses is in <see cref="DroppedThinkingBlockRecordedTests"/>.
/// </summary>
public sealed class DroppedThinkingBlockUsageTests
{
    private static UsageDetails Dropped(params string[] blocks)
    {
        var usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 2, AdditionalCounts = [] };
        usage.AdditionalCounts[ZiarnoKeys.ThinkingDroppedBlocks] = blocks.Length;
        foreach (var block in blocks)
        {
            usage.AdditionalCounts[ZiarnoKeys.ThinkingDroppedBlockPrefix + block] = 1;
        }

        return usage;
    }

    [Fact]
    public void Same_block_in_later_rounds_of_a_call_counts_once_and_fingerprints_disappear_from_usage()
    {
        using var outer = UsageScope.Begin();
        using (UsageScope.BeginCall())
        {
            // Rounds 1 and 2 of the same turn send back the same old blocks; round 3 adds one new block (e.g. a changed tool set).
            var rounds = new[] { Dropped("a", "b"), Dropped("a", "b"), Dropped("a", "c") };
            foreach (var usage in rounds)
            {
                UsageTrackingChatClient.CountDroppedBlocksOncePerCall(usage);
            }

            Assert.Equal([2L, 0L, 1L], rounds.Select(u => u.AdditionalCounts![ZiarnoKeys.ThinkingDroppedBlocks]));
            Assert.All(rounds, u => Assert.DoesNotContain(u.AdditionalCounts!.Keys, k => k.StartsWith(ZiarnoKeys.ThinkingDroppedBlockPrefix, StringComparison.Ordinal)));

            // The sum of the rounds (this is how the MEAI tool loop adds them up) equals the distinct blocks of the turn.
            var total = new UsageDetails();
            foreach (var usage in rounds)
            {
                total.Add(usage);
            }

            Assert.Equal(3, total.AdditionalCounts![ZiarnoKeys.ThinkingDroppedBlocks]);
        }

        // The next turn (a new chat call) counts the same blocks again: they are dropped again and cost again.
        using (UsageScope.BeginCall())
        {
            var next = Dropped("a", "b");
            UsageTrackingChatClient.CountDroppedBlocksOncePerCall(next);
            Assert.Equal(2, next.AdditionalCounts![ZiarnoKeys.ThinkingDroppedBlocks]);
        }
    }

    [Fact]
    public void Nested_call_counts_on_its_own_and_outside_a_call_distinct_blocks_are_counted()
    {
        using (UsageScope.BeginCall())
        {
            var outer = Dropped("a");
            UsageTrackingChatClient.CountDroppedBlocksOncePerCall(outer);
            using (UsageScope.BeginCall())
            {
                // E.g. a tool that calls ai.Chat itself: a separate conversation with separate blocks.
                var nested = Dropped("a");
                UsageTrackingChatClient.CountDroppedBlocksOncePerCall(nested);
                Assert.Equal(1, nested.AdditionalCounts![ZiarnoKeys.ThinkingDroppedBlocks]);
            }

            Assert.Equal(1, outer.AdditionalCounts![ZiarnoKeys.ThinkingDroppedBlocks]);
        }

        var alone = Dropped("x", "x2");
        UsageTrackingChatClient.CountDroppedBlocksOncePerCall(alone);
        Assert.Equal(2, alone.AdditionalCounts![ZiarnoKeys.ThinkingDroppedBlocks]);
    }

    [Fact]
    public void Usage_without_fingerprints_stays_unchanged()
    {
        // A provider that reports only the number (or does not report it): the layer does not guess anything.
        using var call = UsageScope.BeginCall();
        var usage = new UsageDetails { InputTokenCount = 5, AdditionalCounts = new() { [ZiarnoKeys.ThinkingDroppedBlocks] = 4 } };
        UsageTrackingChatClient.CountDroppedBlocksOncePerCall(usage);
        Assert.Equal(4, usage.AdditionalCounts[ZiarnoKeys.ThinkingDroppedBlocks]);
        UsageTrackingChatClient.CountDroppedBlocksOncePerCall(new UsageDetails());
        UsageTrackingChatClient.CountDroppedBlocksOncePerCall(null);
    }

    [Fact]
    public void Fingerprints_of_dropped_blocks_are_distinct_signature_hashes_and_without_a_signature_the_path()
    {
        var body = JsonNode.Parse("""
            {"messages":[
              {"role":"user","content":[{"type":"text","text":"a"}]},
              {"role":"assistant","content":[{"type":"thinking","thinking":"","signature":"PODPIS-1"},{"type":"tool_use","id":"t","name":"n","input":{}}]},
              {"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":"ok"}]},
              {"role":"assistant","content":[{"type":"redacted_thinking","data":"DANE-2"}]}
            ]}
            """)!.AsObject();
        var transformations = JsonNode.Parse("""
            [{"type":"thinking_dropped","path":"messages.1.content.0","reason":"prefix_binding_mismatch"},
             {"type":"thinking_dropped","path":"messages.1.content.0","reason":"prefix_binding_mismatch"},
             {"type":"thinking_dropped","path":"messages.3.content.0","reason":"prefix_binding_mismatch"},
             {"type":"thinking_dropped","path":"messages.9.content.0","reason":"prefix_binding_mismatch"},
             {"type":"thinking_mismatch_allowed","path":"messages.1.content.0","reason":"prefix_binding_mismatch"},
             {"type":"thinking_dropped","path":"messages.3.content.0","reason":"inny_powod"}]
            """)!.AsArray();

        var keys = AnthropicThinkingBinding.DroppedBlockKeys(body, transformations);

        Assert.Equal(3, keys.Count);
        Assert.Equal(16, keys[0].Length);
        Assert.Equal(16, keys[1].Length);
        Assert.NotEqual(keys[0], keys[1]);
        Assert.Equal("messages.9.content.0", keys[2]);   // a path outside the request: the path itself (constant across the rounds of one turn)
    }

    [Fact]
    public void Round_sums_the_counters_of_its_records()
    {
        var round = new UsageRound(1,
        [
            new LlmUsageRecord { Task = "t", Model = "m", Provider = "p", ThinkingDroppedBlocks = 2, ThinkingRecoverRetries = 1 },
            new LlmUsageRecord { Task = "t", Model = "m", Provider = "p", Operation = "abandoned", Success = false },
        ]);
        Assert.Equal(2, round.ThinkingDroppedBlocks);
        Assert.Equal(1, round.ThinkingRecoverRetries);
    }
}

/// <summary>
/// Recordings of real Claude Haiku 5.5 responses from November 2026 (captured with <c>ZIARNO_CAPTURE_DIR</c>) replayed through
/// <see cref="FaultyProvider"/>: turn 1 with two tool rounds leaves three reasoning blocks; turn 2 has a changed system prompt in
/// <c>Recover</c> mode, which gives a 400, a retry with dropping and two more rounds in which the API drops the same three blocks again.
/// </summary>
public sealed class DroppedThinkingBlockRecordedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(int n) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", $"anthropic-thinking-recover-0{n}.json"));

    private static IList<AITool> Tools() =>
    [
        AIFunctionFactory.Create((string waluta) => waluta.Trim().ToUpperInvariant() switch { "EUR" => 4.2735m, "USD" => 3.9120m, _ => 1m },
            "pobierz_kurs", "Zwraca dzisiejszy średni kurs NBP waluty w złotych za 1 jednostkę."),
        AIFunctionFactory.Create((decimal a, decimal b) => a * b, "pomnoz", "Mnoży dwie liczby. Używaj do wszystkich obliczeń."),
        AIFunctionFactory.Create((decimal a, decimal b) => a + b, "dodaj", "Dodaje dwie liczby. Używaj do wszystkich obliczeń."),
    ];

    [Fact]
    public async Task Recover_three_rounds_of_a_turn_records_with_a_retry_and_blocks_counted_once()
    {
        await using var server = FaultyProvider.Create(FaultyScriptExhaustion.RepeatLast,
            FaultyReply.Body(Fixture(1)), FaultyReply.Body(Fixture(2)), FaultyReply.Body(Fixture(3)),
            FaultyReply.BadRequest(Fixture(4)),
            FaultyReply.Body(Fixture(5)), FaultyReply.Body(Fixture(6)), FaultyReply.Body(Fixture(7)));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Providers["anthropic"].Settings["ThinkingPrefixMismatch"] = "Recover";
            o.Models["claude"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 0.10m, OutputPerMillion = 0.50m } };
            o.Tasks["default"] = new() { Model = "claude" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var tools = Tools();

        List<ChatMessage> history = [new(ChatRole.User, "Ile złotych to 250 EUR?")];
        var first = await chat.GetResponseAsync(history, new ChatOptions { Instructions = "Prompt A.", Tools = tools }, Ct);
        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.User, "Teraz kurs USD razy 100."));

        ChatResponse second;
        List<LlmUsageRecord> records;
        using (var turn = UsageScope.Begin())
        {
            second = await chat.GetResponseAsync(history, new ChatOptions { Instructions = "Prompt A z datą.", Tools = tools }, Ct);
            records = [.. turn.Records.Where(r => r.Operation == "chat")];
        }

        Assert.Equal(7, server.Requests.Count);
        Assert.Equal([3L, 0L, 0L], records.Select(r => r.ThinkingDroppedBlocks));
        Assert.Equal([1L, 0L, 0L], records.Select(r => r.ThinkingRecoverRetries));
        Assert.All(records, r => Assert.True(r.Cost > 0m));
        Assert.Equal(3, second.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.ThinkingDroppedBlocks));
        Assert.Equal(1, second.Usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.ThinkingRecoverRetries));
        Assert.DoesNotContain(second.Usage!.AdditionalCounts!.Keys, k => k.StartsWith(ZiarnoKeys.ThinkingDroppedBlockPrefix, StringComparison.Ordinal));

        // Every round of turn 2 has three dropped blocks in its trace (the API drops them again), but the records count them once.
        var traced = second.Messages.Select(m => m.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.ThinkingTransformations) as string)
            .Where(t => t is not null).ToList();
        Assert.Equal(3, traced.Count);
        Assert.All(traced, t => Assert.Equal(3, JsonNode.Parse(t!)!.AsArray().Count));

        // Fingerprints are hashes of the signatures of the blocks in the history (not paths), constant across rounds and turns.
        var body = JsonNode.Parse(server.Requests[4].Body)!.AsObject();
        var keys = AnthropicThinkingBinding.DroppedBlockKeys(body, JsonNode.Parse(traced[0]!)!.AsArray());
        Assert.Equal(3, keys.Count);
        Assert.All(keys, k => Assert.Matches("^[0-9a-f]{16}$", k));
    }
}
