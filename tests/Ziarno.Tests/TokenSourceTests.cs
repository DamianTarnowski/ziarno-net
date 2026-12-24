using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Source of token counts in usage records. Vertex and Gemini API embeddings with a token count in the response give
/// <see cref="UsageTokenSource.Provider"/>, without one <see cref="UsageTokenSource.Estimate"/> (null in the raw MEAI usage, as for
/// OpenAI); an error before the response gives zero tokens with <see cref="UsageTokenSource.Estimate"/>. Responses come from
/// recordings of real calls (a missing field is the same recording with that field removed).
/// </summary>
public sealed class TokenSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static string Without(string json, string property)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        Assert.True(node.Remove(property), $"recording without the {property} field");
        return node.ToJsonString();
    }

    private sealed class Sink : ILlmUsageSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<LlmUsageRecord> Records { get; } = new();

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            Records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    private static (ServiceProvider Host, Sink Sink) Embeddings(string url, string type, string model)
    {
        var sink = new Sink();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["g"] = new() { Type = type, ApiKey = "k", Endpoint = url + "v1beta" };
            o.Embeddings["default"] = new() { Provider = "g", Model = model, Dimensions = 1536, Pricing = new() { InputPerMillion = 0.20m } };
        }).AddGoogle();
        return (services.BuildServiceProvider(), sink);
    }

    [Fact]
    public async Task Gemini_API_embeddings_use_the_provider_token_count_and_an_estimate_without_it()
    {
        var recorded = Fixture("gemini-api/embed-batch.json");
        var reported = (int)JsonNode.Parse(recorded)!["usageMetadata"]!["promptTokenCount"]!;

        await using (var server = new FaultyProvider(FaultyReply.Body(recorded)))
        {
            var (host, sink) = Embeddings(server.Url, GoogleProvider.GeminiApiType, "gemini-embedding-2");
            using (host)
            {
                var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["Gdzie drzemie kot?"], cancellationToken: Ct);
                Assert.Equal(reported, result.Usage?.InputTokenCount);
                var record = Assert.Single(sink.Records);
                Assert.Equal((UsageTokenSource.Provider, (long)reported), (record.TokenSource, record.InputTokens));
                Assert.Equal(reported * 0.20m / 1_000_000m, record.Cost);
            }
        }

        await using (var server = new FaultyProvider(FaultyReply.Body(Without(recorded, "usageMetadata"))))
        {
            var (host, sink) = Embeddings(server.Url, GoogleProvider.GeminiApiType, "gemini-embedding-2");
            using (host)
            {
                var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["Gdzie drzemie kot?"], cancellationToken: Ct);
                Assert.Null(result.Usage?.InputTokenCount);      // the raw MEAI usage does not pretend to be zero
                var record = Assert.Single(sink.Records);
                Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
                Assert.True(record.InputTokens > 0);
            }
        }
    }

    [Fact]
    public void Vertex_embedContent_response_takes_the_token_count_from_usageMetadata()
    {
        using var document = System.Text.Json.JsonDocument.Parse(Fixture("vertex-embed-content.json"));
        Assert.True(VertexEmbeddingGenerator.PromptTokens(document.RootElement) > 0);
        using var stripped = System.Text.Json.JsonDocument.Parse(Without(Fixture("vertex-embed-content.json"), "usageMetadata"));
        Assert.Null(VertexEmbeddingGenerator.PromptTokens(stripped.RootElement));

        // Protobuf JSON omits a field equal to zero: usageMetadata without promptTokenCount means zero tokens, not a missing count.
        var node = System.Text.Json.Nodes.JsonNode.Parse(Fixture("vertex-embed-content.json"))!;
        node["usageMetadata"]!.AsObject().Remove("promptTokenCount");
        using var zero = System.Text.Json.JsonDocument.Parse(node.ToJsonString());
        Assert.Equal(0, VertexEmbeddingGenerator.PromptTokens(zero.RootElement));
    }

    [Fact]
    public async Task Error_before_the_response_gives_a_record_with_zero_and_an_explicit_estimate()
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest("""{"error":{"message":"zła prośba (test)","type":"invalid_request_error"}}"""));
        var sink = new Sink();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["openai"] = new() { Type = "OpenAI", ApiKey = "k", Endpoint = server.Url };
            o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna", Reasoning = "low", Pricing = new() { InputPerMillion = 0.10m, OutputPerMillion = 0.50m } };
            o.Tasks["default"] = new() { Model = "luna" };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();

        await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Dzień dobry", cancellationToken: Ct));

        var record = Assert.Single(sink.Records);
        Assert.False(record.Success);
        Assert.Equal((UsageTokenSource.Estimate, 0L, 0L), (record.TokenSource, record.InputTokens, record.OutputTokens));
    }
}
