using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The provider turn record in a stream with two model rounds in one call: the Ziarno loop with an executable tool runs a round with
/// the call, executes the tool and runs a second round. The turn record (thinking with a signature, encrypted reasoning,
/// <c>thoughtSignature</c>) travels in the properties of the last update of a round, with the <c>MessageId</c> of that round. After
/// <c>ToChatResponse()</c> every assistant message must have its own record, and the second round must receive from Ziarno the first turn
/// replayed from the record (not rebuilt from content). The responses are stream recordings of three providers (Fixtures).
/// </summary>
public sealed class StreamTurnRecordTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>Type, model, recordings of the round with a call and of the round with text, the key of the turn record, and a fragment found only in the record.</summary>
    private static (string Type, string Model, string ToolRound, string TextRound, string RecordKey, string RecordOnly) Recording(string provider) => provider switch
    {
        "anthropic" => ("Anthropic", "claude-haiku-5-5", "anthropic-thinking-tool.sse", "anthropic-web-search-stream.sse", AnthropicRequest.ContentKey, "\"signature\""),
        "openai" => ("OpenAI", "gpt-6.1-sol-eu", "responses-reasoning-function-call.sse", "responses-text-stream.sse", ResponsesRequest.OutputKey, "\"encrypted_content\""),
        "google" => (GoogleProvider.GeminiApiType, "gemini-3.8-flash", "gemini-function-call.sse", "gemini-text-after-tools.sse", GeminiRequest.ContentKey, "AY89a19ccSpLjxnGHoSaZca53"),
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    [InlineData("google")]
    public async Task Two_rounds_in_a_stream_every_message_has_its_own_record_and_the_second_round_replays_the_first(string provider)
    {
        var (type, model, toolRound, textRound, recordKey, recordOnly) = Recording(provider);
        await using var server = new FaultyProvider(
            FaultyReply.Stream(Fixture(toolRound), "text/event-stream"),
            FaultyReply.Stream(Fixture(textRound), "text/event-stream"));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new()
            {
                Type = type,
                Endpoint = type == GoogleProvider.GeminiApiType ? server.Url + "v1beta" : type == "Anthropic" ? server.Url.TrimEnd('/') : server.Url,
                ApiKey = "offline-fixture",
                TimeoutSeconds = 10,
            };
            o.Models["m"] = new() { Provider = "p", Model = model, Reasoning = type == "OpenAI" ? "low" : null };
            o.Tasks["czat"] = new() { Model = "m", EmptyTurnNudge = "" };
        }).AddOpenAI().AddGoogle().AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var options = new ChatOptions
        {
            Tools =
            [
                AIFunctionFactory.Create((string litera) => $"Skrzynka {litera} otwarta.", "otworz_skrzynke", "Otwiera skrzynkę."),
                AIFunctionFactory.Create((int a, int b) => a * b, "pomnoz", "Mnoży dwie liczby."),
            ],
        };

        var response = await host.GetRequiredService<IZiarno>().Chat("czat")
            .GetStreamingResponseAsync("Otwórz skrzynkę B.", options, Ct).ToChatResponseAsync(Ct);

        Assert.Equal(2, server.Requests.Count);
        Assert.Contains(recordOnly, server.Bodies[1], StringComparison.Ordinal);   // the first turn comes from the record, not from content

        var assistant = response.Messages.Where(m => m.Role == ChatRole.Assistant).ToList();
        Assert.Equal(2, assistant.Count);
        Assert.All(assistant, m => Assert.True(m.AdditionalProperties?.ContainsKey(recordKey) == true,
            $"message {m.MessageId} without a turn record; response keys: {string.Join(", ", response.AdditionalProperties?.Keys ?? [])}"));
        Assert.Contains(recordOnly, (string)assistant[0].AdditionalProperties![recordKey]!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Anthropic_context_window_overflow_is_a_ContextTooLong_exception_and_not_a_normal_finish(bool hasCalls)
    {
        // stop_reason: model_context_window_exceeded. BuildResponse (with and without streaming) calls ThrowIfFailed before mapping the finish
        // reason, so FinishReason never receives this value.
        var error = Assert.Throws<LlmException>(() =>
            AnthropicParser.ThrowIfFailed("model_context_window_exceeded", hasCalls, "anthropic", "claude-haiku-5-5"));

        Assert.Equal(LlmErrorKind.ContextTooLong, error.Kind);
    }
}
