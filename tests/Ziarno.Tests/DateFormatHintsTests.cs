using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// A <c>DateOnly</c> field without a description made small models return years such as 3115 (measured on gpt-6-luna and gemma4:26b in
/// December 2026). The request now names the format. The effect on real models is checked in Ziarno.LiveTests.
/// </summary>
public sealed class DateFormatHintsTests
{
    private sealed record Line([property: Description("Delivery day")] DateOnly Delivery, TimeOnly? From);

    private sealed record Order(string Number, DateOnly Issued, [property: Description("Payment date, YYYY-MM-DD")] DateOnly Due, List<Line> Lines, DateTimeOffset Created);

    private static readonly ChatOptions Options = new() { ResponseFormat = ChatResponseFormat.ForJsonSchema<Order>() };

    private static readonly List<ChatMessage> Messages = [new(ChatRole.User, "Read the order.")];

    [Fact]
    public void OpenAI_schema_names_the_format_and_keeps_a_description_that_already_has_it()
    {
        var settings = new OpenAISettings(
            "openai", false, new Uri("https://api.openai.com/v1/"), "k", false, true, true, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5));

        var body = ResponsesRequest.Build(Messages, new ChatOptions { ResponseFormat = Options.ResponseFormat, ModelId = "gpt-6-luna" }, settings, stream: false, client: null);

        AssertHints(body["text"]!["format"]!["schema"]!);
    }

    [Fact]
    public void Ollama_gets_the_format_in_the_system_message_because_the_model_does_not_see_the_schema()
    {
        var settings = new OllamaSettings("local", new Uri("http://localhost:11434/"), null, null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5));

        var without = OllamaRequest.Build(Messages, Options, "gemma4:26b", settings, stream: false);
        var with = OllamaRequest.Build(Messages, new ChatOptions { ResponseFormat = Options.ResponseFormat, Instructions = "Answer briefly." }, "gemma4:26b", settings, stream: false);
        var plain = OllamaRequest.Build(Messages, new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema<PlainAnswer>() }, "gemma4:26b", settings, stream: false);

        AssertHints(without["format"]!);
        Assert.Equal(("system", DateFormatHints.Instruction), Message(without, 0));
        Assert.Equal(("user", "Read the order."), Message(without, 1));
        Assert.Equal(("system", "Answer briefly.\n\n" + DateFormatHints.Instruction), Message(with, 0));
        Assert.Equal(2, with["messages"]!.AsArray().Count);
        Assert.Equal(("user", "Read the order."), Message(plain, 0));
    }

    [Fact]
    public void Data_in_the_schema_that_only_looks_like_a_date_field_is_left_alone()
    {
        var schema = JsonNode.Parse("""{"type":"object","properties":{"format":{"type":"string","enum":["date","time"]}},"default":{"format":"date"}}""")!;
        var before = schema.ToJsonString();

        Assert.False(DateFormatHints.Apply(schema));
        Assert.Equal(before, schema.ToJsonString());
    }

    [Fact]
    public void Polish_texts_follow_the_language_setting()
    {
        using var polish = ZiarnoTexts.Use(ZiarnoLanguage.Polish);
        var schema = JsonNode.Parse("""{"type":"string","format":"date","description":"Data wystawienia"}""")!;

        Assert.True(DateFormatHints.Apply(schema));
        Assert.Equal("Data wystawienia. Data w formacie RRRR-MM-DD.", schema["description"]!.GetValue<string>());
        Assert.True(DateFormatHints.Apply(schema));
        Assert.Equal("Data wystawienia. Data w formacie RRRR-MM-DD.", schema["description"]!.GetValue<string>());
    }

    private static void AssertHints(JsonNode schema)
    {
        var fields = schema["properties"]!;
        Assert.Equal("Date in the format YYYY-MM-DD.", Description(fields["issued"]));
        Assert.Equal("Payment date, YYYY-MM-DD", Description(fields["due"]));
        Assert.Null(fields["created"]!["description"]);   // date-time was correct without a hint in the measurement
        var line = fields["lines"]!["items"]!["properties"]!;
        Assert.Equal("Delivery day. Date in the format YYYY-MM-DD.", Description(line["delivery"]));
        Assert.Equal("Time in the format HH:mm:ss (24-hour clock).", Description(line["from"]));
    }

    private static string? Description(JsonNode? field) => field?["description"]?.GetValue<string>();

    private static (string, string) Message(JsonObject body, int index) =>
        (body["messages"]![index]!["role"]!.GetValue<string>(), body["messages"]![index]!["content"]!.GetValue<string>());

    private sealed record PlainAnswer(string Text);
}
