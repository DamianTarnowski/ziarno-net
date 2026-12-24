using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Extraction;
using Ziarno.Generation;
using Ziarno.Testing;
using Ziarno.Ui;

namespace Ziarno.Tests;

#pragma warning disable ZIARNO017, ZIARNO018

/// <summary>Answers that can be read but do not match the schema: only a provider that enforces the schema excludes them.</summary>
public sealed class StructuredOutputMatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum InvoiceStatus { Open, Paid }

    public sealed record InvoiceLine(string Name, decimal Net);

    public sealed record Invoice(string Number, decimal Total, string? Note, [property: JsonConverter(typeof(JsonStringEnumConverter<InvoiceStatus>))] InvoiceStatus Status,
        IReadOnlyList<InvoiceLine> Lines, string Currency = "PLN");

    public sealed record Screen(string Title, JsonElement Props);

    public sealed class ScreenWithOptionalProps
    {
        public required string Title { get; init; }

        public JsonElement Props { get; init; }
    }

    [JsonDerivedType(typeof(TextBlock), "text")]
    [JsonDerivedType(typeof(TableBlock), "table")]
    public abstract record Block;

    public sealed record TextBlock(string Data) : Block;

    public sealed record TableBlock(TableData Data, string Title) : Block;

    public sealed record TableData(int Rows);

    private const string Valid = """{"number":"F/1","total":0,"note":null,"status":"Paid","lines":[{"name":"a","net":1.5}]}""";

    private static FaultyReply Reply(string text) => FaultyReply.Body(
        $$$"""{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"text","text":{{{JsonSerializer.Serialize(text)}}}}],"stop_reason":"end_turn","usage":{"input_tokens":1000,"output_tokens":100}}""");

    private static ServiceProvider Host(FaultyProvider server)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = "Anthropic", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "p", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    private static async Task<ExtractionAttempt<T>> ExtractAsync<T>(string text) where T : class
    {
        await using var server = new FaultyProvider(Reply(text));
        await using var host = Host(server);
        var result = await host.GetRequiredService<IZiarno>().ExtractAsync<T>([new ChatMessage(ChatRole.User, "x")], _ => [], AIJsonUtilities.DefaultOptions,
            new ExtractionOptions { Tasks = ["default"] }, Ct);
        return Assert.Single(result.Attempts);
    }

    [Theory]
    [InlineData(Valid)]
    [InlineData("```json\n" + Valid + "\n```")]
    [InlineData("""{"number":"F/1","total":0,"status":"paid","lines":[]}""")]   // the nullable note is missing, another letter case
    public async Task Matching_answer_is_read(string text)
    {
        var attempt = await ExtractAsync<Invoice>(text);

        Assert.Null(attempt.Failure);
        Assert.Equal(("F/1", 0m, InvoiceStatus.Paid, "PLN"), (attempt.Value!.Number, attempt.Value.Total, attempt.Value.Status, attempt.Value.Currency));
    }

    [Theory]
    [InlineData("""{"number":"F/1","note":null,"status":"Paid","lines":[]}""", "total is missing")]
    [InlineData("""{"number":null,"total":1,"status":"Paid","lines":[]}""", "number is null")]
    [InlineData("""{"number":"F/1","total":1,"status":"Paid","lines":null}""", "lines is null")]
    [InlineData("""{"number":"F/1","total":1,"status":"Paid","lines":[{"name":"a","net":1},{"name":"b"}]}""", "lines[1].net is missing")]
    [InlineData("""{"number":"F/1","total":1,"status":99,"lines":[]}""", "status is not one of the allowed values")]
    [InlineData("{\"type\":\"object\"}\nHope it helps", "number is missing")]
    public async Task Field_that_the_model_did_not_give_is_not_read_as_a_default(string text, string problem)
    {
        var attempt = await ExtractAsync<Invoice>(text);

        Assert.Equal(ExtractionFailure.InvalidJson, attempt.Failure);
        Assert.Contains(problem, attempt.Error, StringComparison.Ordinal);
        Assert.Null(attempt.Value);
    }

    /// <summary>The reader takes the last of repeated names, also when they differ only in letter case.</summary>
    [Theory]
    [InlineData("""{"number":"F/1","total":1,"status":"Paid","lines":[],"NUMBER":null}""", "number is null")]
    [InlineData("""{"number":"F/1","total":1,"status":"Paid","lines":[{"name":"a","net":1,"Name":null}]}""", "lines[0].name is null")]
    [InlineData("""{"number":null,"total":1,"status":"Paid","lines":[],"Number":"F/1"}""", null)]
    public async Task Repeated_field_is_checked_in_the_occurrence_that_is_read(string text, string? problem)
    {
        var attempt = await ExtractAsync<Invoice>(text);

        Assert.Equal(problem is null ? "F/1" : null, attempt.Value?.Number);
        Assert.Contains(problem ?? "", attempt.Error ?? "", StringComparison.Ordinal);
    }

    /// <summary>The model says something, calls a tool, and gives the result in the last message.</summary>
    [Theory]
    [InlineData("", "")]
    [InlineData("```json\n", "\n```")]
    public void Result_after_a_tool_call_is_read_and_checked_in_the_last_message(string before, string after)
    {
        static ChatResponse<Invoice> Turn(string text) => new(new ChatResponse([
            new(ChatRole.Assistant, [new TextContent("I will check the invoice first."), new FunctionCallContent("c1", "find")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "F/1")]),
            new(ChatRole.Assistant, text)]), AIJsonUtilities.DefaultOptions);

        var valid = Turn(before + Valid + after);
        Assert.True(StructuredOutputs.TryRead(valid, AIJsonUtilities.DefaultOptions, null, out var invoice));
        Assert.Equal("F/1", invoice!.Number);
        Assert.Null(StructuredOutputs.Mismatch<Invoice>(valid, AIJsonUtilities.DefaultOptions, null));

        var incomplete = Turn(before + """{"number":"F/1","status":"Paid","lines":[]}""" + after);
        Assert.Equal("total is missing", StructuredOutputs.Mismatch<Invoice>(incomplete, AIJsonUtilities.DefaultOptions, null));
    }

    /// <summary>What the options of the application let the reader pass over must not switch the check off.</summary>
    [Fact]
    public void Answer_that_starts_with_a_comment_is_checked_when_the_options_allow_comments()
    {
        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions) { ReadCommentHandling = JsonCommentHandling.Skip };
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, """
            ```json
            // Invoice amounts
            {"number":"F/1","status":"Paid","lines":[]}
            ```
            """));

        Assert.Contains("total is missing", StructuredOutputs.Mismatch<Invoice>(response, options, null), StringComparison.Ordinal);
    }

    [Fact]
    public void Answer_with_a_trailing_comma_is_checked_when_the_options_allow_the_comma()
    {
        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions) { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, """
            ```json
            {"data":[{"name":"a",}],} // done
            ```
            """));

        Assert.True(StructuredOutputs.TryRead(new ChatResponse<List<InvoiceLine>>(response, options), options, null, out var lines));
        Assert.Equal(0m, Assert.Single(lines!).Net);
        Assert.Equal("[0].net is missing", StructuredOutputs.Mismatch<List<InvoiceLine>>(response, options, null));
    }

    /// <summary>MEAI asks for an array wrapped in {"data": …}; the model may leave the wrapper out or add a code block.</summary>
    [Theory]
    [InlineData("""{"data":[{"name":"a","net":1.5}]}""", null)]
    [InlineData("""
        ```json
        {"data":[{"name":"a","net":1.5}]}
        ```
        """, null)]
    [InlineData("""
        ```json
        [{"name":"a","net":1.5}]
        ```
        """, null)]
    [InlineData("""
        ```json
        {"data":[{"name":"a"}]}
        ```
        """, "[0].net is missing")]
    public async Task List_is_read_with_its_wrapper_also_from_a_code_block(string text, string? problem)
    {
        var attempt = await ExtractAsync<List<InvoiceLine>>(text);

        Assert.Contains(problem ?? "", attempt.Error ?? "", StringComparison.Ordinal);
        Assert.Equal(problem is null ? [new InvoiceLine("a", 1.5m)] : null, attempt.Value);
    }

    /// <summary>A type with a „data” field of its own is not a wrapped result.</summary>
    [Theory]
    [InlineData("", "")]
    [InlineData("```json\n", "\n```")]
    public async Task Polymorphic_type_with_its_own_data_field_is_read_and_checked_as_itself(string before, string after)
    {
        var table = await ExtractAsync<Block>(before + """{"$type":"table","data":{"rows":2},"title":"x"}""" + after);
        Assert.Equal(new TableBlock(new TableData(2), "x"), table.Value);
        Assert.Equal(new TextBlock("x"), (await ExtractAsync<Block>(before + """{"$type":"text","data":"x"}""" + after)).Value);

        var incomplete = await ExtractAsync<Block>(before + """{"$type":"table","data":{"rows":2}}""" + after);
        Assert.Contains("title is missing", incomplete.Error, StringComparison.Ordinal);
    }

    /// <summary>JSON has one notation of numbers, whatever the culture of the server is.</summary>
    [Fact]
    public async Task Number_in_place_of_an_enum_name_is_found_in_any_culture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        CultureInfo.CurrentCulture = culture;

        var attempt = await ExtractAsync<Invoice>("""{"number":"F/1","total":1,"status":"-1","lines":[]}""");

        Assert.Contains("status is not one of the allowed values", attempt.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repair_round_names_the_missing_field()
    {
        await using var server = new FaultyProvider(Reply("""{"title":"a"}"""), Reply("""{"title":"a","props":{"x":1}}"""));
        await using var host = Host(server);

        var result = await host.GetRequiredService<IZiarno>().GenerateAsync<Screen>([new ChatMessage(ChatRole.User, "x")], AIJsonUtilities.DefaultOptions,
            new GenerationOptions<Screen> { Task = "default", MaxRepairRounds = 1 }, Ct);

        Assert.Equal(GenerationStopReason.Succeeded, result.StopReason);
        Assert.Contains("props is missing", server.Requests[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Candidate_that_cannot_be_written_as_JSON_goes_to_the_repair_round_as_the_text_of_the_model()
    {
        await using var server = new FaultyProvider(Reply("""{"title":"first"}"""), Reply("""{"title":"second","props":{}}"""));
        await using var host = Host(server);

        var result = await host.GetRequiredService<IZiarno>().GenerateAsync<ScreenWithOptionalProps>([new ChatMessage(ChatRole.User, "x")], AIJsonUtilities.DefaultOptions,
            new GenerationOptions<ScreenWithOptionalProps>
            {
                Task = "default",
                MaxRepairRounds = 1,
                Validate = screen => screen.Title == "first" ? [new ExtractionIssue("title", "too short")] : [],
            }, Ct);

        Assert.Equal(GenerationStopReason.Succeeded, result.StopReason);
        Assert.Equal("second", result.Value!.Title);
    }
}
