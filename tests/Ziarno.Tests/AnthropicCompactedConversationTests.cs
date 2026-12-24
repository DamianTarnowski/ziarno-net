using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Compaction;
using Ziarno.Testing;
using Ziarno.Tokens;

namespace Ziarno.Tests;

/// <summary>
/// Compaction of a long conversation with a Claude model that thinks: thinking blocks that no longer match the summarized beginning, and
/// hidden thinking in the length of the conversation. The responses are recordings of Claude Haiku 5.5.
/// </summary>
public sealed class AnthropicCompactedConversationTests
{
    private const string Model = "claude-haiku-5-5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>History with a thinking block (recording: thinking + tool_use), a tool result and a new question.</summary>
    private static List<ChatMessage> HistoryWithThinking()
    {
        using var document = JsonDocument.Parse(Fixture("anthropic-thinking-tool.json"));
        var first = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", Model);
        var call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        return
        [
            new(ChatRole.User, "Open mailbox B."),
            first.Messages[0],
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "Mailbox B opened.")]),
            new(ChatRole.User, "What was inside?"),
        ];
    }

    /// <summary>
    /// After the beginning of a conversation is summarized, the thinking blocks of the kept turns do not match the new beginning. Without
    /// dropping them, an account that checks this rejects this turn and every later one.
    /// </summary>
    [Theory]
    [InlineData(null, "drop_block")]
    [InlineData("Observe", "drop_block")]
    [InlineData("Recover", "drop_block")]
    [InlineData("DropBlock", "drop_block")]
    [InlineData("Error", "error")]
    public async Task After_compaction_blocks_that_do_not_match_are_dropped_right_away(string? mode, string expected)
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("anthropic-thinking-dropped.json")));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            if (mode is not null)
            {
                o.Providers["anthropic"].Settings["ThinkingPrefixMismatch"] = mode;
            }

            o.Models["claude"] = new() { Provider = "anthropic", Model = Model };
            o.Tasks["default"] = new() { Model = "claude" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();

        await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync(
            [ChatCompactor.SummaryMessage("Mailbox A is empty.", 4), .. HistoryWithThinking()], cancellationToken: Ct);

        var request = Assert.Single(server.Requests);
        Assert.Equal(expected, (string?)JsonNode.Parse(request.Body)?["thinking"]?["block_binding"]?["prefix_mismatch_behavior"]);
        Assert.Contains(AnthropicThinkingBinding.Beta, request.Headers["anthropic-beta"], StringComparison.Ordinal);
    }

    [Fact]
    public void Hidden_thinking_of_Claude_counts_toward_the_length_of_the_conversation()
    {
        // The thinking block in the recording is empty, but it had 245 tokens, which come back as input in the next turn.
        var message = HistoryWithThinking()[1];
        var bare = message.Clone();
        bare.AdditionalProperties = null;
        var restored = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;

        Assert.All([message, restored], m => Assert.Equal(245, CompactionTokens.Estimate(m) - CompactionTokens.Estimate(bare)));

        static long Count(TokenProfile profile, ChatMessage m) => new TokenEstimator(profile, tokenizer: null, calibrate: false).EstimateRequest([m], null);
        Assert.Equal(245, Count(TokenProfile.Claude, message) - Count(TokenProfile.Claude, bare));

        // A fallback model of another provider does not receive these blocks.
        Assert.Equal(0, Count(TokenProfile.OpenAI, message) - Count(TokenProfile.OpenAI, bare));
        Assert.False(AnthropicModels.KeepsEarlierThinking("claude-haiku-4-5-20251001"));
    }
}
