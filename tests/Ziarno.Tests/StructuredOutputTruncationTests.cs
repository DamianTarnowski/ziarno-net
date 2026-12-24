using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Extraction;
using Ziarno.Generation;
using Ziarno.Google;
using Ziarno.Testing;

namespace Ziarno.Tests;

public sealed record BillOfQuantitiesItem(string Opis, decimal Ilosc, string Jednostka);

public sealed record BillOfQuantities(List<BillOfQuantitiesItem> Pozycje);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BillOfQuantities))]
internal sealed partial class BillOfQuantitiesJson : JsonSerializerContext;

/// <summary>
/// Offline: a response truncated by the output limit has the cause <see cref="ExtractionFailure.OutputTruncated"/> instead of a general
/// "did not return valid JSON", also when reasoning used up the limit and there is no text. The responses are recordings of real calls
/// (<c>Fixtures/truncation</c>: Haiku 5.5 and Gemini 3.8 Flash on Vertex with a small limit, November 2026) replayed by a local
/// <see cref="FaultyProvider"/>.
/// </summary>
public sealed class StructuredOutputTruncationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "truncation", name));

    private static ChatMessage[] Document => [new(ChatRole.User, "Przepisz wszystkie pozycje przedmiaru.")];

    private static ServiceProvider Host(FaultyProvider provider, string type, int maxOutput)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["lokalny"] = type == AnthropicProvider.Type
                ? new() { Type = type, Endpoint = provider.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 }
                : new() { Type = type, Endpoint = provider.Url + "v1beta", ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["m"] = new()
            {
                Provider = "lokalny", Model = type == AnthropicProvider.Type ? "claude-haiku-5-5" : "gemini-3.8-flash",
                Pricing = new ModelPricing { InputPerMillion = 1m, OutputPerMillion = 4m },
            };
            o.Tasks["odczyt"] = new() { Model = "m", MaxOutputTokens = maxOutput };
            o.Tasks["naprawa"] = new() { Model = "m", MaxOutputTokens = 2000 };
        }).AddAnthropic().AddGoogle();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("Anthropic", "anthropic-haiku-max-tokens-text.json", 60, "characters of the beginning of the JSON")]
    [InlineData("Anthropic", "anthropic-haiku-max-tokens-reasoning.json", 120, "no response text")]
    [InlineData(GoogleProvider.GeminiApiType, "gemini-flash-max-tokens-text.json", 200, "characters of the beginning of the JSON")]
    [InlineData(GoogleProvider.GeminiApiType, "gemini-flash-max-tokens-reasoning.json", 60, "no response text")]
    public async Task Truncation_by_the_limit_is_the_cause_in_the_attempt(string type, string fixture, int limit, string text)
    {
        await using var provider = new FaultyProvider(FaultyReply.Body(Fixture(fixture)));
        await using var host = Host(provider, type, limit);

        var result = await host.GetRequiredService<IZiarno>().ExtractAsync<BillOfQuantities>(Document, _ => [], BillOfQuantitiesJson.Default.Options,
            new ExtractionOptions { Tasks = ["odczyt"] }, Ct);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(ExtractionFailure.OutputTruncated, attempt.Failure);
        Assert.Null(attempt.ErrorKind);
        Assert.Equal(limit, attempt.MaxOutputTokens);
        Assert.NotNull(attempt.Usage?.OutputTokenCount ?? attempt.Usage?.ReasoningTokenCount);
        Assert.True(attempt.Cost > 0);
        Assert.Contains("truncated by the output token limit", attempt.Error, StringComparison.Ordinal);
        Assert.Contains(text, attempt.Error, StringComparison.Ordinal);
        Assert.True(result.OutputTruncated);
        Assert.Null(result.Value);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task Retry_with_a_higher_limit_only_when_set_in_the_options()
    {
        await using var provider = new FaultyProvider(
            FaultyReply.Body(Fixture("anthropic-haiku-max-tokens-text.json")), FaultyReply.Body(Fixture("anthropic-haiku-bill-of-quantities.json")));
        await using var host = Host(provider, AnthropicProvider.Type, 60);

        var result = await host.GetRequiredService<IZiarno>().ExtractAsync<BillOfQuantities>(Document, _ => [], BillOfQuantitiesJson.Default.Options,
            new ExtractionOptions { Tasks = ["odczyt"], MaxOutputTokensAfterTruncation = 2000 }, Ct);

        Assert.Equal(2, result.Attempts.Count);
        Assert.Equal(ExtractionFailure.OutputTruncated, result.Attempts[0].Failure);
        Assert.Null(result.Attempts[1].Failure);
        Assert.Equal(12, result.Value!.Pozycje.Count);
        Assert.Equal(60, JsonNode.Parse(provider.Requests[0].Body)!["max_tokens"]!.GetValue<int>());
        Assert.Equal(2000, JsonNode.Parse(provider.Requests[1].Body)!["max_tokens"]!.GetValue<int>());
        Assert.True(result.OutputTruncated);
    }

    [Fact]
    public async Task Lower_or_equal_limit_does_not_retry()
    {
        await using var provider = new FaultyProvider(FaultyReply.Body(Fixture("anthropic-haiku-max-tokens-text.json")));
        await using var host = Host(provider, AnthropicProvider.Type, 60);

        var result = await host.GetRequiredService<IZiarno>().ExtractAsync<BillOfQuantities>(Document, _ => [], BillOfQuantitiesJson.Default.Options,
            new ExtractionOptions { Tasks = ["odczyt"], MaxOutputTokensAfterTruncation = 60 }, Ct);

        Assert.Single(result.Attempts);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task GenerateAsync_after_truncation_does_not_pay_for_a_repair_with_the_same_limit()
    {
        // Without this rule a truncated response would lead to rounds asking for valid JSON with the same limit, up to MaxRepairRounds
        // (3 calls here).
        await using var provider = new FaultyProvider(FaultyReply.Body(Fixture("anthropic-haiku-max-tokens-text.json")));
        await using var host = Host(provider, AnthropicProvider.Type, 60);

        var result = await host.GetRequiredService<IZiarno>().GenerateAsync(Document, BillOfQuantitiesJson.Default.Options,
            new GenerationOptions<BillOfQuantities> { Task = "odczyt", MaxRepairRounds = 2 }, Ct);

        Assert.Equal(GenerationStopReason.OutputTruncated, result.StopReason);
        Assert.Equal(ExtractionFailure.OutputTruncated, Assert.Single(result.Rounds).Failure);
        Assert.Single(provider.Requests);
        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task GenerateAsync_after_truncation_moves_to_a_repair_task_with_a_higher_limit()
    {
        // A separate repair task (here with a limit of 2000) gets the next round, without a request for valid JSON in the conversation.
        await using var provider = new FaultyProvider(
            FaultyReply.Body(Fixture("anthropic-haiku-max-tokens-text.json")), FaultyReply.Body(Fixture("anthropic-haiku-bill-of-quantities.json")));
        await using var host = Host(provider, AnthropicProvider.Type, 60);

        var result = await host.GetRequiredService<IZiarno>().GenerateAsync(Document, BillOfQuantitiesJson.Default.Options,
            new GenerationOptions<BillOfQuantities> { Task = "odczyt", RepairTask = "naprawa" }, Ct);

        Assert.Equal(GenerationStopReason.Succeeded, result.StopReason);
        Assert.Equal(2000, JsonNode.Parse(provider.Requests[1].Body)!["max_tokens"]!.GetValue<int>());
        Assert.Equal(JsonNode.Parse(provider.Requests[0].Body)!["messages"]!.ToJsonString(),
            JsonNode.Parse(provider.Requests[1].Body)!["messages"]!.ToJsonString());
    }

    [Fact]
    public async Task GenerateAsync_with_a_higher_limit_after_truncation()
    {
        await using var provider = new FaultyProvider(
            FaultyReply.Body(Fixture("anthropic-haiku-max-tokens-text.json")), FaultyReply.Body(Fixture("anthropic-haiku-bill-of-quantities.json")));
        await using var host = Host(provider, AnthropicProvider.Type, 60);

        var result = await host.GetRequiredService<IZiarno>().GenerateAsync(Document, BillOfQuantitiesJson.Default.Options,
            new GenerationOptions<BillOfQuantities> { Task = "odczyt", MaxOutputTokensAfterTruncation = 2000 }, Ct);

        Assert.Equal(GenerationStopReason.Succeeded, result.StopReason);
        Assert.Equal(2, result.Rounds.Count);
        Assert.Equal(12, result.Value!.Pozycje.Count);
        var second = JsonNode.Parse(provider.Requests[1].Body)!;
        Assert.Equal(2000, second["max_tokens"]!.GetValue<int>());
        // No request for valid JSON in the conversation: the same request with a higher limit.
        Assert.Equal(JsonNode.Parse(provider.Requests[0].Body)!["messages"]!.ToJsonString(), second["messages"]!.ToJsonString());
    }

    [Fact]
    public async Task Response_without_required_fields_is_a_failed_attempt()
    {
        // A recorded Haiku response that repeats the schema instead of the data (format sent as an instruction); here an object without
        // the "pozycje" field.
        var echoed = Fixture("anthropic-haiku-bill-of-quantities.json").Replace("{\\\"pozycje\\\":", "{\\\"type\\\":\\\"object\\\",\\\"properties\\\":", StringComparison.Ordinal);
        await using var provider = new FaultyProvider(FaultyReply.Body(echoed));
        await using var host = Host(provider, AnthropicProvider.Type, 2000);
        var validated = 0;

        var result = await host.GetRequiredService<IZiarno>().ExtractAsync<BillOfQuantities>(Document, _ => { validated++; return []; },
            BillOfQuantitiesJson.Default.Options, new ExtractionOptions { Tasks = ["odczyt"] }, Ct);

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(ExtractionFailure.InvalidJson, attempt.Failure);
        Assert.Contains("all required fields are missing: pozycje", attempt.Error, StringComparison.Ordinal);
        Assert.Equal(0, validated);
    }
}
