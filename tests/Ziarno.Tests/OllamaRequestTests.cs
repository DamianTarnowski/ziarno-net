using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Ollama;

namespace Ziarno.Tests;

public sealed class OllamaRequestTests
{
    [Theory]
    [InlineData(false, "mac", "gemma4:26b", true)]
    [InlineData(true, "mac", "gemma4:26b", true)]
    [InlineData(true, "other", "gemma4:26b", false)]
    [InlineData(false, "mac", "different", false)]
    public void Ollama_replays_the_thinking_field_only_for_its_own_tool_followup(bool stream, string provider, string model, bool keep)
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var turn = JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, "ollama-tool-call.json")))!;
        var text = string.Concat(File.ReadLines(Path.Combine(fixtures, "ollama-stream.ndjson"))
            .Where(line => line.Length > 0).Select(line => (string?)JsonNode.Parse(line)!["message"]?["content"]));
        Assert.False(string.IsNullOrWhiteSpace(text));
        turn["message"]!["thinking"] = text;
        using var recorded = JsonDocument.Parse(turn.ToJsonString());
        var hasCalls = false;
        var message = stream
            ? new ChatMessage(ChatRole.Assistant, OllamaChatClient.ParseStreamLine(recorded.RootElement, "mac", "gemma4:26b",
                "stream", ref hasCalls, out _)!.Contents)
            : OllamaChatClient.Parse(recorded.RootElement, "mac", "gemma4:26b").Messages.Single();
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        var request = OllamaRequest.Build(
            [message, new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "ok")])],
            null, model, Settings with { ProviderName = provider }, stream);

        var sent = request["messages"]![0]!;
        Assert.Equal(keep ? text : null, (string?)sent["thinking"]);
        Assert.False(((string?)sent["content"] ?? "").Contains(text, StringComparison.Ordinal));
        Assert.Single(sent["tool_calls"]!.AsArray());
    }

    private static readonly OllamaSettings Settings = new(
        "mac", new Uri("http://mac:11434/"), null, "30m", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5));

    [Fact]
    public void Tool_result_gets_the_function_name_from_the_call()
    {
        var body = OllamaRequest.Build(
        [
            new ChatMessage(ChatRole.User, "Kurs EUR?"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "kurs", new Dictionary<string, object?> { ["waluta"] = "EUR" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "4.27")]),
        ],
        new ChatOptions { Instructions = "Krótko." },
        "gemma4:26b",
        Settings,
        stream: false);

        var messages = body["messages"]!.AsArray();
        Assert.Equal("system", messages[0]!["role"]!.GetValue<string>());
        Assert.Equal("EUR", messages[2]!["tool_calls"]![0]!["function"]!["arguments"]!["waluta"]!.GetValue<string>());
        Assert.Equal("tool", messages[3]!["role"]!.GetValue<string>());
        Assert.Equal("kurs", messages[3]!["tool_name"]!.GetValue<string>());
        Assert.Equal("30m", body["keep_alive"]!.GetValue<string>());
    }

    [Fact]
    public void Thinking_disabled_image_and_json_format()
    {
        var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Json }.WithReasoning(ReasoningEffort.None);
        var body = OllamaRequest.Build(
            [new ChatMessage(ChatRole.User, [new TextContent("Co tu jest?"), new DataContent(new byte[] { 1, 2, 3 }, "image/jpeg")])],
            options,
            "gemma4:26b",
            Settings,
            stream: true);

        Assert.False(body["think"]!.GetValue<bool>());
        Assert.Equal("json", body["format"]!.GetValue<string>());
        Assert.Equal("AQID", body["messages"]![0]!["images"]![0]!.GetValue<string>());
    }

    /// <summary>Ollama does not download files: a skipped attachment would give an answer to the question alone, as if there were no picture.</summary>
    [Fact]
    public void Attachment_given_by_address_or_identifier_is_an_error_and_not_silently_skipped()
    {
        AIContent[] attachments = [new UriContent("https://example.com/invoice.png", "image/png"), new HostedFileContent("file-123")];
        foreach (var attachment in attachments)
        {
            var error = Assert.Throws<NotSupportedException>(() => OllamaRequest.Build(
                [new ChatMessage(ChatRole.User, [new TextContent("What is in the picture?"), attachment])], null, "gemma4:26b", Settings, stream: false));
            Assert.Contains("DataContent", error.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>Ollama has no tool_choice; with the other definitions left out the model can call only the required function.</summary>
    [Fact]
    public void Required_function_is_the_only_definition_sent()
    {
        AITool[] tools = [AIFunctionFactory.Create(() => 1, "first"), AIFunctionFactory.Create(() => 2, "second")];
        string[] Sent(ChatToolMode? mode) =>
            [.. OllamaRequest.Build([new ChatMessage(ChatRole.User, "?")], new ChatOptions { Tools = tools, ToolMode = mode }, "gemma4:26b", Settings, stream: false)
                ["tools"]!.AsArray().Select(t => (string)t!["function"]!["name"]!)];

        Assert.Equal(["second"], Sent(ChatToolMode.RequireSpecific("second")));
        Assert.Equal(["first", "second"], Sent(ChatToolMode.RequireAny));
        Assert.Equal(["first", "second"], Sent(null));
    }

    /// <summary>A history from another provider (reasoning, usage, approvals, a file from the model) must not stop a local fallback model.</summary>
    [Fact]
    public void Technical_content_and_an_assistant_file_from_the_history_are_skipped()
    {
        var body = OllamaRequest.Build(
        [
            new ChatMessage(ChatRole.User,
            [
                new TextContent("Question"), new TextReasoningContent("thought"), new UsageContent(new UsageDetails()), new ErrorContent("error"),
                new ToolApprovalResponseContent("a1", true, new FunctionCallContent("c1", "rate")),
            ]),
            new ChatMessage(ChatRole.Assistant, [new TextContent("Answer"), new HostedFileContent("file-9")]),
        ],
        null, "gemma4:26b", Settings, stream: false);

        Assert.Equal(["Question", "Answer"], body["messages"]!.AsArray().Select(m => m!["content"]!.GetValue<string>()));
    }

    [Fact]
    public void Message_of_technical_content_only_is_not_sent_and_a_developer_message_is_a_system_one()
    {
        var body = OllamaRequest.Build(
        [
            new ChatMessage(new ChatRole("developer"), "Be brief."),
            new ChatMessage(ChatRole.User, "Question"),
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("thought"), new UsageContent(new UsageDetails())]),
        ],
        null, "gemma4:26b", Settings, stream: false);

        Assert.Equal(["system", "user"], body["messages"]!.AsArray().Select(m => (string)m!["role"]!));
    }

    /// <summary>Without these errors the model would answer as if the tool did not exist, and nobody would know that it had been left out.</summary>
    [Fact]
    public void Tool_that_cannot_be_sent_is_an_error()
    {
        ChatMessage[] question = [new(ChatRole.User, "?")];
        Assert.Throws<NotSupportedException>(() => OllamaRequest.Build(
            question, new ChatOptions { Tools = [new HostedWebSearchTool()] }, "gemma4:26b", Settings, stream: false));
        var error = Assert.Throws<LlmException>(() => OllamaRequest.Build(
            question, new ChatOptions { Tools = [AIFunctionFactory.Create(() => 1, "first")], ToolMode = ChatToolMode.RequireSpecific("other") },
            "gemma4:26b", Settings, stream: false));
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
    }

    [Fact]
    public void Penalties_and_the_applications_own_fields_reach_the_options()
    {
        using var client = new OllamaChatClient(Settings, null!);
        var body = OllamaRequest.Build(
            [new ChatMessage(ChatRole.User, "?")],
            new ChatOptions
            {
                FrequencyPenalty = 0.5f, PresencePenalty = 0.25f,
                RawRepresentationFactory = _ => new JsonObject { ["options"] = new JsonObject { ["num_ctx"] = 32768 }, ["keep_alive"] = "5m" },
            },
            "gemma4:26b", Settings, stream: false, client);

        Assert.Equal("""{"frequency_penalty":0.5,"presence_penalty":0.25,"num_ctx":32768}""", body["options"]!.ToJsonString());
        Assert.Equal("5m", (string)body["keep_alive"]!);
    }

    /// <summary>The recorded end of a stream and the recorded call, with the fields that compatible servers send as null or empty.</summary>
    [Fact]
    public void Null_message_or_call_and_an_empty_identifier_do_not_break_the_answer()
    {
        var last = JsonNode.Parse(File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ollama-stream.ndjson")).Last(l => l.Length > 0))!;
        last["message"] = null;
        using var end = JsonDocument.Parse(last.ToJsonString());
        var hasCalls = false;
        var update = OllamaChatClient.ParseStreamLine(end.RootElement, "mac", "gemma4:26b", "id", ref hasCalls, out var done);
        Assert.Equal((true, ChatFinishReason.Stop), (done, update!.FinishReason));
        Assert.Single(update.Contents.OfType<UsageContent>());

        var answer = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ollama-tool-call.json")))!;
        var calls = answer["message"]!["tool_calls"]!.AsArray();
        calls[0]!["id"] = "";
        calls.Add(calls[0]!.DeepClone());
        calls.Add((JsonNode?)null);
        calls.Add((JsonNode)new JsonObject { ["function"] = null });
        using var document = JsonDocument.Parse(answer.ToJsonString());
        var ids = OllamaChatClient.Parse(document.RootElement, "mac", "gemma4:26b").Messages[0].Contents.OfType<FunctionCallContent>().Select(c => c.CallId).ToList();
        Assert.Equal(2, ids.Count);
        Assert.Equal(2, ids.Distinct().Count(id => id.Length > 0));
    }
}
