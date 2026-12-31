using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>From GPT-6.2 the <c>instructions</c> field is always billed at the full rate, so the instructions go as the first message.</summary>
public sealed class InstructionsPlacementTests
{
    /// <summary>The application passes raw request fields through the client; no test calls it.</summary>
    private sealed class Client : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static JsonObject Body(string model, Action<ChatOptions>? configure = null, string? text = "Fixed rules.")
    {
        var options = new ChatOptions { ModelId = model, Instructions = text };
        configure?.Invoke(options);
        return ResponsesRequest.Build(
            [new(ChatRole.System, "Today is Thursday."), new(ChatRole.User, "How many days?")], options, ResponsesRequestTests.Settings, stream: false, new Client());
    }

    [Theory]
    [InlineData("gpt-6.2-sol")]
    [InlineData("gpt-6.2-sol-eu")]
    [InlineData("gpt-6.3-astra")]
    [InlineData("openai/gpt-6.2-astra")]
    [InlineData("gpt-6.10-luna")]
    [InlineData("gpt-7")]
    [InlineData("gpt-6.2.1")]
    public void Instructions_go_first_with_a_cache_breakpoint(string model)
    {
        var body = Body(model);
        var input = body["input"]!.AsArray();

        Assert.False(body.ContainsKey("instructions"));
        Assert.Equal(["developer", "system", "user"], input.Select(m => (string?)m!["role"]));
        var part = Assert.Single(input[0]!["content"]!.AsArray())!;
        Assert.Equal("Fixed rules.", (string?)part["text"]);
        Assert.Equal("explicit", (string?)part["prompt_cache_breakpoint"]!["mode"]);
    }

    [Theory]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6.1-sol-eu")]
    [InlineData("gpt-5.4")]
    [InlineData("gpt-4o")]
    [InlineData("gpt-35-turbo")]
    [InlineData("my-deployment")]
    [InlineData("my-gpt-6.2-astra-eu")]
    public void Older_models_and_unknown_names_do_not_change(string model)
    {
        var body = Body(model);

        Assert.Equal("Fixed rules.", (string?)body["instructions"]);
        Assert.Equal(2, body["input"]!.AsArray().Count);
    }

    [Fact]
    public void A_cache_turned_off_stays_off()
    {
        var body = Body("gpt-6.2-sol", o => o.AdditionalProperties = new() { [ZiarnoKeys.PromptCacheTtl] = "off" });

        Assert.DoesNotContain("prompt_cache_breakpoint", body.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("Fixed rules.", (string?)body["input"]![0]!["content"]![0]!["text"]);
    }

    [Theory]
    [InlineData("previous_response_id", "\"resp_1\"")]
    [InlineData("conversation", "\"conv_1\"")]
    [InlineData("store", "true")]   // the first turn of a conversation that the next one points to with previous_response_id
    public void A_conversation_kept_by_the_provider_keeps_the_instructions_field(string field, string value)
    {
        // The message would stay in the stored conversation for good, while the field applies to this request only.
        var body = Body("gpt-6.2-sol", o => o.RawRepresentationFactory = _ => new JsonObject { [field] = JsonNode.Parse(value) });

        Assert.Equal("Fixed rules.", (string?)body["instructions"]);
    }

    [Fact]
    public void Instructions_from_the_raw_request_take_precedence()
    {
        var body = Body("gpt-6.2-sol", o => o.RawRepresentationFactory = _ => new JsonObject { ["instructions"] = "Rules from the application." });

        Assert.False(body.ContainsKey("instructions"));
        Assert.Equal("Rules from the application.", (string?)body["input"]![0]!["content"]![0]!["text"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_extra_message_without_instructions(string? text) =>
        Assert.Equal(["system", "user"], Body("gpt-6.2-sol", text: text)["input"]!.AsArray().Select(m => (string?)m!["role"]));

    [Fact]
    public void The_word_JSON_in_the_instructions_is_enough_for_json_object()
    {
        var body = Body("gpt-6.2-sol", o => o.ResponseFormat = ChatResponseFormat.Json, "Answer in JSON.");

        Assert.Equal(3, body["input"]!.AsArray().Count);
    }

    [Fact]
    public void The_same_beginning_in_every_round()
    {
        // The cache works only when the beginning of the request is the same byte for byte.
        Assert.Equal(Body("gpt-6.2-sol")["input"]![0]!.ToJsonString(), Body("gpt-6.2-sol", o => o.MaxOutputTokens = 5)["input"]![0]!.ToJsonString());
    }
}
