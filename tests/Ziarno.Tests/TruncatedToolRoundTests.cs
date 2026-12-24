using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Google;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// A response cut off by the output limit together with a tool call, from a chat client that does not report it itself. The recording is a
/// real Gemini response with a call to <c>otworz_skrzynke</c>; the test changes only its finish reason, after parsing.
/// </summary>
public sealed class TruncatedToolRoundTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ChatResponse Recorded(ChatFinishReason finish, string file = "gemini-function-call.json")
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)));
        var response = GeminiParser.Parse(document.RootElement, "gemini", "gemini-3.8-flash");
        response.FinishReason = finish;
        return response;
    }

    private sealed class Replay(Func<ChatResponse> response) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(response());
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            var recorded = response();

            // The finish reason comes in its own update after the calls, as in provider streams.
            var finish = recorded.FinishReason;
            recorded.FinishReason = null;
            foreach (var update in recorded.ToChatResponseUpdates())
            {
                await Task.Yield();
                yield return update;
            }

            yield return new ChatResponseUpdate { FinishReason = finish };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static ToolLoopChatClient Loop(IChatClient model, bool strict) => new(
        new ToolRoundChatClient(model, NullLogger.Instance), new ToolLoopSettings("default", 5, null, strict), null, null);

    private static Task<ChatResponse> RunAsync(IChatClient chat, ChatOptions options, bool streaming) => streaming
        ? chat.GetStreamingResponseAsync("Open box B.", options, Ct).ToChatResponseAsync(Ct)
        : chat.GetResponseAsync("Open box B.", options, Ct);

    public static TheoryData<bool, bool, string> Cases()
    {
        var data = new TheoryData<bool, bool, string>();
        foreach (var streaming in new[] { false, true })
        {
            foreach (var strict in new[] { false, true })
            {
                foreach (var tool in new[] { "function", "approval", "declaration", "unknown" })
                {
                    data.Add(streaming, strict, tool);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_call_from_a_cut_off_response_does_not_run_and_the_usage_is_kept(bool streaming, bool strict, string kind)
    {
        var executed = 0;
        var function = AIFunctionFactory.Create((string? litera = null) => { executed++; return "ok"; }, kind == "unknown" ? "other" : "otworz_skrzynke");
        AITool tool = kind switch
        {
            "approval" => new ApprovalRequiredAIFunction(function),
            "declaration" => function.AsDeclarationOnly(),
            _ => function,
        };
        var model = new Replay(() => Recorded(ChatFinishReason.Length));
        using var loop = Loop(model, strict);

        var error = await Assert.ThrowsAsync<LlmException>(() => RunAsync(loop, new ChatOptions { Tools = [tool] }, streaming));

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
        Assert.Equal(0, executed);
        Assert.Equal(1, model.Calls);
        var usage = Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]);   // the key of BilledUsage
        Assert.Equal(203, usage.InputTokenCount);
        Assert.Equal(774, usage.TotalTokenCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cut_off_text_response_is_returned_as_before(bool streaming)
    {
        using var loop = Loop(new Replay(() => Recorded(ChatFinishReason.Length, "gemini-text-after-limit.json")), strict: false);

        var response = await RunAsync(loop, new ChatOptions { Tools = [AIFunctionFactory.Create(() => "ok", "otworz_skrzynke")] }, streaming);

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_invalid_call_in_a_complete_response_still_ends_a_strict_turn(bool streaming)
    {
        using var loop = Loop(new Replay(() => Recorded(ChatFinishReason.ToolCalls)), strict: true);

        var error = await Assert.ThrowsAsync<ToolCallException>(() =>
            RunAsync(loop, new ChatOptions { Tools = [AIFunctionFactory.Create(() => "ok", "other")] }, streaming));

        Assert.Equal(ToolCallFailure.Unknown, error.Reason);
    }
}
