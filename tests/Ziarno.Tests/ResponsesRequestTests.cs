using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>Building Responses API requests, without network calls.</summary>
public sealed class ResponsesRequestTests
{
    internal static readonly OpenAISettings Settings = new(
        "azure", true, new Uri("https://example.openai.azure.com/openai/v1/"), "klucz",
        Store: false, StrictTools: true, StrictSchemas: true,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    [Fact]
    public void Approvals_in_the_history_are_skipped()
    {
        // History after an approval in Suggest mode: the approval request and response stay, next to the call and its result.
        var call = new FunctionCallContent("c1", "wystaw_fakture", new Dictionary<string, object?> { ["kwota"] = 1230 });
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Wystaw fakturę na 1230 zł."),
            new(ChatRole.Assistant, [new ToolApprovalRequestContent("r1", call)]),
            new(ChatRole.User, [new ToolApprovalResponseContent("r1", true, call)]),
            new(ChatRole.Assistant, [call]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "Wystawiono FV/1/2026.")]),
            new(ChatRole.Assistant, "Wystawiłem fakturę FV/1/2026."),
            new(ChatRole.User, "Jakie faktury mamy teraz?"),
        ];

        var input = Build(history)["input"]!.AsArray();

        Assert.Equal(2, input.Count(i => i!["role"]?.GetValue<string>() == "user"));
        Assert.Single(input, i => i!["type"]?.GetValue<string>() == "function_call");
        Assert.Single(input, i => i!["type"]?.GetValue<string>() == "function_call_output");
    }

    private static JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
    {
        options ??= new ChatOptions();
        options.ModelId ??= "gpt-6.1-sol-eu";
        return ResponsesRequest.Build(messages, options, Settings, stream: false);
    }

    [Theory]
    [InlineData("application/pdf", "file_url")]
    [InlineData("image/png", "image_url")]
    public void A_file_address_keeps_its_encoding(string mediaType, string field)
    {
        const string address = "https://example.com/akta/Za%C5%82%C4%85cznik%201.pdf?sig=a%2Bb";
        var body = Build([new ChatMessage(ChatRole.User, [new UriContent(address, mediaType)])]);

        Assert.Equal(address, (string?)body["input"]![0]!["content"]![0]![field]);
    }

    [Fact]
    public void Store_false_asks_for_encrypted_reasoning()
    {
        var body = Build([new ChatMessage(ChatRole.User, "Cześć")]);

        Assert.False(body["store"]!.GetValue<bool>());
        Assert.Equal("reasoning.encrypted_content", body["include"]![0]!.GetValue<string>());
        Assert.Equal("gpt-6.1-sol-eu", body["model"]!.GetValue<string>());
    }

    [Fact]
    public void Image_detail_from_AdditionalProperties_goes_to_input_image()
    {
        var high = new DataContent(new byte[] { 1, 2, 3 }, "image/png") { AdditionalProperties = new() { [ZiarnoKeys.ImageDetail] = "HIGH" } };
        var low = new UriContent(new Uri("https://example.com/notatka.jpg"), "image/jpeg") { AdditionalProperties = new() { [ZiarnoKeys.ImageDetail] = "low" } };
        var wrong = new DataContent(new byte[] { 4 }, "image/png") { AdditionalProperties = new() { [ZiarnoKeys.ImageDetail] = "ultra" } };
        var plain = new DataContent(new byte[] { 5 }, "image/png");
        var fromHistory = new DataContent(new byte[] { 6 }, "image/png")
        {
            AdditionalProperties = new() { [ZiarnoKeys.ImageDetail] = JsonSerializer.SerializeToElement("auto") },
        };
        var body = Build(
        [
            new ChatMessage(ChatRole.User, [new TextContent("Przeczytaj notatki."), high, low, wrong, plain, fromHistory]),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "skan", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", new List<AIContent> { high })]),
        ]);

        var parts = body["input"]![0]!["content"]!.AsArray();
        Assert.Equal("high", parts[1]!["detail"]!.GetValue<string>());
        Assert.Equal("low", parts[2]!["detail"]!.GetValue<string>());
        Assert.Null(parts[3]!["detail"]);   // an unknown value is skipped instead of causing a 400 from the API
        Assert.Null(parts[4]!["detail"]);
        Assert.Equal("auto", parts[5]!["detail"]!.GetValue<string>());   // after serialization of the history (JsonElement)
        var toolOutput = body["input"]![2]!["output"]!.AsArray();
        Assert.Equal("high", toolOutput[0]!["detail"]!.GetValue<string>());   // an image from a tool result too
    }

    [Fact]
    public void System_message_user_message_with_an_image_and_tool_result()
    {
        var image = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        var pdf = new DataContent(new byte[] { 4, 5 }, "application/pdf") { Name = "faktura.pdf" };
        var body = Build(
        [
            new ChatMessage(ChatRole.System, "Jesteś księgową."),
            new ChatMessage(ChatRole.User, [new TextContent("Co na zdjęciu?"), image, pdf]),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "kurs", new Dictionary<string, object?> { ["waluta"] = "EUR" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "4.27")]),
        ]);

        var input = body["input"]!.AsArray();
        Assert.Equal("system", input[0]!["role"]!.GetValue<string>());
        var parts = input[1]!["content"]!.AsArray();
        Assert.Equal("input_text", parts[0]!["type"]!.GetValue<string>());
        Assert.StartsWith("data:image/png;base64,", parts[1]!["image_url"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("faktura.pdf", parts[2]!["filename"]!.GetValue<string>());
        Assert.Equal("function_call", input[2]!["type"]!.GetValue<string>());
        Assert.Equal("{\"waluta\":\"EUR\"}", input[2]!["arguments"]!.GetValue<string>());
        Assert.Equal("function_call_output", input[3]!["type"]!.GetValue<string>());
        Assert.Equal("4.27", input[3]!["output"]!.GetValue<string>());
    }

    [Fact]
    public void Recorded_model_turn_comes_back_word_for_word_also_after_history_serialization()
    {
        const string output = """
            [{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"ZASZYFROWANE"},
             {"type":"function_call","id":"fc_1","call_id":"c1","name":"kurs","arguments":"{\"waluta\":\"EUR\"}","status":"completed"}]
            """;
        var assistant = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "kurs", new Dictionary<string, object?> { ["waluta"] = "EUR" })])
        {
            AdditionalProperties = new()
            {
                [ResponsesRequest.OutputKey] = output,
                [ResponsesRequest.OutputModelKey] = "gpt-6.1-sol-eu",
                [ResponsesRequest.OutputProviderKey] = "azure",
            },
        };
        List<ChatMessage> history = [new(ChatRole.User, "Ile to 10 EUR?"), assistant, new(ChatRole.Tool, [new FunctionResultContent("c1", 4.27)])];

        // History saved to a database and read back: AdditionalProperties values come back as JsonElement.
        var json = JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions);
        var restored = JsonSerializer.Deserialize<List<ChatMessage>>(json, AIJsonUtilities.DefaultOptions)!;

        foreach (var messages in new[] { history, restored })
        {
            var input = Build(messages)["input"]!.AsArray();
            Assert.Equal(4, input.Count);
            Assert.Equal("reasoning", input[1]!["type"]!.GetValue<string>());
            Assert.Equal("ZASZYFROWANE", input[1]!["encrypted_content"]!.GetValue<string>());
            Assert.Equal("fc_1", input[2]!["id"]!.GetValue<string>());
            Assert.Equal("function_call_output", input[3]!["type"]!.GetValue<string>());
        }
    }

    [Fact]
    public void Turn_from_another_model_is_rebuilt_from_content_without_reasoning()
    {
        var assistant = new ChatMessage(ChatRole.Assistant, [new TextContent("Sprawdzam."), new FunctionCallContent("c1", "kurs")])
        {
            AdditionalProperties = new()
            {
                [ResponsesRequest.OutputKey] = """[{"type":"reasoning","id":"rs_1","encrypted_content":"X"}]""",
                [ResponsesRequest.OutputModelKey] = "gpt-6-luna-eu",
                [ResponsesRequest.OutputProviderKey] = "azure",
            },
        };

        var input = Build([new ChatMessage(ChatRole.User, "?"), assistant])["input"]!.AsArray();

        Assert.Equal(3, input.Count);
        Assert.Equal("assistant", input[1]!["role"]!.GetValue<string>());
        Assert.Equal("function_call", input[2]!["type"]!.GetValue<string>());
        Assert.DoesNotContain(input, item => item?["type"]?.GetValue<string>() == "reasoning");
    }

    [Fact]
    public void Strict_tools_have_all_fields_required_and_a_closed_schema()
    {
        var tool = AIFunctionFactory.Create(
            ([Description("Miasto")] string miasto, int? dni) => "słonecznie", "pogoda", "Prognoza pogody.");

        var body = Build([new ChatMessage(ChatRole.User, "?")], new ChatOptions { Tools = [tool], ToolMode = ChatToolMode.RequireSpecific("pogoda") });

        var definition = body["tools"]![0]!;
        Assert.Equal("function", definition["type"]!.GetValue<string>());
        Assert.True(definition["strict"]!.GetValue<bool>());
        Assert.False(definition["parameters"]!["additionalProperties"]!.GetValue<bool>());
        var required = definition["parameters"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(["miasto", "dni"], required);
        Assert.Equal("pogoda", body["tool_choice"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void Structured_output_as_strict_json_schema()
    {
        var body = Build([new ChatMessage(ChatRole.User, "?")], new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema<Zamowienie>() });

        var format = body["text"]!["format"]!;
        Assert.Equal("json_schema", format["type"]!.GetValue<string>());
        Assert.True(format["strict"]!.GetValue<bool>());
        Assert.Equal("Zamowienie", format["name"]!.GetValue<string>());
        Assert.False(format["schema"]!["additionalProperties"]!.GetValue<bool>());
    }

    [Fact]
    public void Reasoning_cache_and_an_escape_hatch_for_new_parameters()
    {
        var options = new ChatOptions { ModelId = "gpt-6.1-sol-eu", RawRepresentationFactory = _ => new JsonObject { ["service_tier"] = "flex" } }
            .WithReasoning(ReasoningEffort.ExtraHigh)
            .WithPromptCacheKey("tenant-42");

        var body = ResponsesRequest.Build(
            [new ChatMessage(ChatRole.User, "?")], options.WithSafetyIdentifier("u-1"), Settings, stream: true, new NullClient());

        Assert.Equal("xhigh", body["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Equal("tenant-42", body["prompt_cache_key"]!.GetValue<string>());
        Assert.Equal("u-1", body["safety_identifier"]!.GetValue<string>());
        Assert.Equal("flex", body["service_tier"]!.GetValue<string>());
        Assert.True(body["stream"]!.GetValue<bool>());
    }

    private static ChatMessage Recorded(string text, string? provider = "azure", string output = "") => new(ChatRole.Assistant, text)
    {
        AdditionalProperties = new()
        {
            [ResponsesRequest.OutputKey] = output.Length > 0 ? output
                : $$"""[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"X"},{"type":"message","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"{{text}}","annotations":[]}]}]""",
            [ResponsesRequest.OutputModelKey] = "gpt-6.1-sol-eu",
            [ResponsesRequest.OutputProviderKey] = provider,
        },
    };

    private static bool HasReasoning(JsonObject body) =>
        body["input"]!.AsArray().Any(item => item?["type"]?.GetValue<string>() == "reasoning");

    [Fact]
    public void Matching_turn_record_comes_back_with_reasoning()
    {
        Assert.True(HasReasoning(Build([new ChatMessage(ChatRole.User, "?"), Recorded("Gotowe.")])));
    }

    [Fact]
    public void Turn_from_another_resource_does_not_come_back_even_with_the_same_deployment_name()
    {
        // Reasoning is encrypted with the key of the resource: after failover to another region the provider could not read it.
        Assert.False(HasReasoning(Build([new ChatMessage(ChatRole.User, "?"), Recorded("Gotowe.", provider: "azure-szwecja")])));
    }

    [Fact]
    public void Corrupted_or_outdated_turn_record_is_skipped()
    {
        var corrupted = Recorded("Gotowe.", output: "[{\"type\":\"reasoning\",");
        var edited = Recorded("Gotowe.");
        edited.Contents[0] = new TextContent("Gotowe, PESEL [usunięty].");

        var input = Build([new ChatMessage(ChatRole.User, "?"), corrupted, new ChatMessage(ChatRole.User, "!"), edited])["input"]!.AsArray();

        Assert.DoesNotContain(input, item => item?["type"]?.GetValue<string>() == "reasoning");
        Assert.Equal("Gotowe, PESEL [usunięty].", input[3]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void Dictionary_in_tool_parameters_disables_strict()
    {
        var tool = AIFunctionFactory.Create((Dictionary<string, int> ilosci) => ilosci.Count, "policz", "Liczy pozycje.");

        var definition = Build([new ChatMessage(ChatRole.User, "?")], new ChatOptions { Tools = [tool] })["tools"]![0]!;

        Assert.False(definition["strict"]!.GetValue<bool>());
    }

    [Fact]
    public void Developer_role_does_not_fall_back_to_the_user_role()
    {
        var input = Build([new ChatMessage(new ChatRole("developer"), "Odpowiadaj po polsku."), new ChatMessage(ChatRole.User, "Hi")])["input"]!.AsArray();

        Assert.Equal("developer", input[0]!["role"]!.GetValue<string>());
        Assert.Equal("user", input[1]!["role"]!.GetValue<string>());
    }

    [Fact]
    public void Include_from_the_call_is_merged_with_encrypted_reasoning()
    {
        var options = new ChatOptions
        {
            ModelId = "gpt-6.1-sol-eu",
            AdditionalProperties = new() { ["include"] = new JsonArray("message.output_text.logprobs") },
            RawRepresentationFactory = _ => new JsonObject { ["include"] = new JsonArray("web_search_call.action.sources") },
        };

        var include = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "?")], options, Settings, stream: false, new NullClient())["include"]!
            .AsArray().Select(n => n!.GetValue<string>()).ToList();

        Assert.Equal(["reasoning.encrypted_content", "message.output_text.logprobs", "web_search_call.action.sources"], include);
    }

    [Theory]
    [InlineData("gpt-6-luna", true)]
    [InlineData("gpt-6.1-sol-eu", true)]
    [InlineData("gpt-5.4-mini", false)]
    public void Application_cache_breakpoint_goes_to_GPT_6_on_the_marked_part(string model, bool sent)
    {
        static AdditionalPropertiesDictionary Mark(object value) => new() { [ZiarnoKeys.CacheBreakpoint] = value };
        List<ChatMessage> messages =
        [
            new(ChatRole.System, [new TextContent("Memory.") { AdditionalProperties = Mark(true) }, new TextContent("Page.")]),
            new(ChatRole.User,
            [
                new TextContent("A long document.") { AdditionalProperties = Mark(JsonDocument.Parse("true").RootElement) },
                new DataContent(new byte[] { 1 }, "application/pdf") { AdditionalProperties = Mark(true) },
                new TextContent("Question.") { AdditionalProperties = Mark(false) },
            ]),
        ];

        var input = ResponsesRequest.Build(messages, new ChatOptions { ModelId = model }, Settings, stream: false)["input"]!.AsArray();

        static bool Marked(JsonNode? part) => part!["prompt_cache_breakpoint"]?["mode"]?.GetValue<string>() == "explicit";
        Assert.Equal([sent, sent, false], input[1]!["content"]!.AsArray().Select(Marked));
        if (sent)
        {
            Assert.Equal([true, false], input[0]!["content"]!.AsArray().Select(Marked));
            Assert.Equal(["Memory.", "Page."], input[0]!["content"]!.AsArray().Select(p => p!["text"]!.GetValue<string>()));
        }
        else
        {
            Assert.Equal("Memory.Page.", input[0]!["content"]!.GetValue<string>());
        }
    }

    public sealed record Zamowienie(string Numer, int Ilosc, string? Uwagi);

    /// <summary>Only an argument for RawRepresentationFactory; it does not call a model.</summary>
    private sealed class NullClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public void Turn_cut_off_during_reasoning_leaves_no_orphaned_item()
    {
        // A recording without its function call and with the status of a truncated response: the output limit ran out while the model was thinking.
        var recorded = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-reasoning-function-call.json")))!.AsObject();
        recorded["output"]!.AsArray().RemoveAt(1);
        recorded["status"] = "incomplete";
        recorded["incomplete_details"] = new JsonObject { ["reason"] = "max_output_tokens" };
        using var document = JsonDocument.Parse(recorded.ToJsonString());
        var response = ResponsesParser.Parse(document.RootElement, "azure", "gpt-6.1-sol-eu");
        Assert.Equal(ChatFinishReason.Length, response.FinishReason);

        var body = Build([new ChatMessage(ChatRole.User, "A riddle"), .. response.Messages, new ChatMessage(ChatRole.User, "Then answer briefly.")]);

        Assert.False(HasReasoning(body));
        Assert.Equal(["user", "user"], body["input"]!.AsArray().Select(item => item!["role"]!.GetValue<string>()));
    }
}
