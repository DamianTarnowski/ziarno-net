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
