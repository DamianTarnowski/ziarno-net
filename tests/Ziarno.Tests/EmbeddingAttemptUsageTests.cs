using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// One embedding call made of several requests: every token count reported by the provider is settled, whatever happens to the vectors, and
/// the vectors of one result have one width. The vectors are cut from an Azure recording and put into the response shape of each provider.
/// </summary>
public sealed class EmbeddingAttemptUsageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly float[] Recorded =
        [.. EmbeddingUsageFixture.Response()["data"]![0]!["embedding"]!.AsArray().Take(8).Select(v => v!.GetValue<float>())];

    /// <summary>A response with one vector for every size in <paramref name="sizes"/> and <paramref name="tokens"/> input tokens.</summary>
    private static FaultyReply Vectors(string type, long tokens, params int[] sizes)
    {
        JsonNode[] vectors = [.. sizes.Select(size => new JsonArray([.. Recorded.Take(size).Select(v => (JsonNode)v)]))];
        return FaultyReply.Body((type switch
        {
            "Ollama" => new JsonObject { ["model"] = "e", ["embeddings"] = new JsonArray(vectors), ["prompt_eval_count"] = tokens },
            "GeminiApi" => new JsonObject
            {
                ["embeddings"] = new JsonArray([.. vectors.Select(v => new JsonObject { ["values"] = v })]),
                ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = tokens },
            },
            _ => new JsonObject
            {
                ["data"] = new JsonArray([.. vectors.Select((v, i) => new JsonObject { ["index"] = i, ["embedding"] = v })]),
                ["usage"] = new JsonObject { ["prompt_tokens"] = tokens, ["total_tokens"] = tokens },
            },
        }).ToJsonString());
    }

    private static ServiceProvider Host(FaultyProvider server, string type, ILlmBudget budget, int retries, int batchSize = 1, int? dimensions = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = retries;
            options.Retry.BaseDelayMs = 1;
            options.Providers["p"] = new()
            {
                Type = type, ApiKey = type == "Ollama" ? null : "offline-fixture",
                Endpoint = server.Url + type switch { "Ollama" => "", "GeminiApi" => "v1beta", _ => "v1" },
            };
            options.Embeddings["default"] = new()
            {
                Provider = "p", Model = "e", Dimensions = dimensions, BatchSize = batchSize, Pricing = new() { Currency = "USD", InputPerMillion = 1m },
            };
        }).AddOpenAI().AddGoogle().AddOllama();
        services.AddSingleton(budget);
        return services.BuildServiceProvider();
    }

    private static Task<GeneratedEmbeddings<Embedding<float>>> EmbedAsync(ServiceProvider host, params string[] texts) =>
        host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(texts, cancellationToken: Ct);

    private static void AssertSettled(UsageScope scope, EmbeddingUsageBudget budget, string operation, long tokens)
    {
        var record = Assert.Single(scope.Records);
        Assert.Equal((operation, tokens, UsageTokenSource.Provider), (record.Operation, record.InputTokens, record.TokenSource));
        Assert.Equal(tokens / 1_000_000m, record.Cost);
        Assert.Equal((record.Cost, 1), (budget.SettledCost, budget.Settlements));
    }

    /// <summary>An index search inside a chat turn: the gateway refuses the embedding, and the turn keeps the cost of what it did pay for.</summary>
    [Fact]
    public async Task Embedding_refused_by_the_gateway_does_not_hide_the_cost_of_the_call_around_it()
    {
        await using var server = new FaultyProvider(Vectors("OpenAI", 1000, 8), FaultyReply.BadRequest("{\"error\":{\"message\":\"bad request\"}}"));
        var budget = new EmbeddingUsageBudget();
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Providers["p"] = new() { Type = "OpenAI", ApiKey = "offline-fixture", Endpoint = server.Url + "v1" };
            options.Transport.LiteLlmAttribution = new() { Endpoints = [server.Url + "v1"], HmacKey = Convert.ToBase64String(new byte[32]) };
            options.Embeddings["default"] = new() { Provider = "p", Model = "e", Pricing = new() { Currency = "USD", InputPerMillion = 1m } };
        }).AddOpenAI();
        services.AddSingleton<ILlmBudget>(budget);
        await using var host = services.BuildServiceProvider();
        using var scope = UsageScope.Begin();

        await EmbedAsync(host, "first");
        await Assert.ThrowsAsync<LlmException>(() => EmbedAsync(host, "second"));

        Assert.Equal([("embeddings", true, (decimal?)0.001m), ("embeddings", false, null)], scope.Records.Select(r => (r.Operation, r.Success, r.Cost)));
        Assert.NotNull(scope.Records[1].LiteLlmCalls);
        Assert.Equal((0.001m, "USD"), Ziarno.Pipeline.CallCostChatClient.Total(scope));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_model_cannot_change_while_the_budget_is_asked(bool dimensions)
    {
        await using var server = new FaultyProvider(Vectors("Ollama", 10, 2));
        var options = new EmbeddingGenerationOptions { Dimensions = dimensions ? 2 : null };
        var budget = new EmbeddingUsageBudget { OnReserved = () => { options.ModelId = "other:cloud"; options.Dimensions = 7; } };
        await using var host = Host(server, "Ollama", budget, retries: 0);
        using var payer = LlmBudget.For(new("embedding-attempts", "caller"));

        await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["x"], options, Ct);

        var sent = JsonNode.Parse(Assert.Single(server.Requests).Body)!;
        Assert.Equal("e", (string?)sent["model"]);
        Assert.Equal(dimensions ? 2 : null, (int?)sent["dimensions"]);
    }

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("Ollama")]
    public async Task A_retry_with_vectors_of_another_width_is_an_error_and_everything_is_settled(string type)
    {
        await using var server = new FaultyProvider(Vectors(type, 10, 2), FaultyReply.ServerError(503), Vectors(type, 7, 3));
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, type, budget, retries: 1);
        using var payer = LlmBudget.For(new("embedding-attempts", "caller"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => EmbedAsync(host, "x", "y"));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Empty(error.Data);
        Assert.Equal(3, server.Requests.Count);
        AssertSettled(scope, budget, "abandoned", 17);
    }

    [Theory]
    [InlineData("OpenAI", 3, 2)]
    [InlineData("OpenAI", 2, 0)]
    [InlineData("GeminiApi", 3, 2)]
    [InlineData("Ollama", 3, 2)]
    [InlineData("Ollama", 2, 0)]
    public async Task A_rejected_vector_does_not_hide_the_reported_usage(string type, int requested, int received)
    {
        await using var server = new FaultyProvider(Vectors(type, 10, received));
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, type, budget, retries: 0, dimensions: requested);
        using var payer = LlmBudget.For(new("embedding-attempts", "caller"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => EmbedAsync(host, "x"));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        AssertSettled(scope, budget, "abandoned", 10);
    }

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("GeminiApi")]
    [InlineData("Ollama")]
    public async Task A_retry_after_a_rejected_vector_settles_both_answers(string type)
    {
        await using var server = new FaultyProvider(Vectors(type, 10, 3), Vectors(type, 7, 2));
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, type, budget, retries: 1, dimensions: 2);
        using var payer = LlmBudget.For(new("embedding-attempts", "caller"));
        using var scope = UsageScope.Begin();

        Assert.Equal(2, Assert.Single(await EmbedAsync(host, "x")).Vector.Length);

        AssertSettled(scope, budget, "embeddings", 17);
    }

    [Fact]
    public async Task Gemini_batches_of_different_widths_are_retried_as_a_whole_and_settled()
    {
        await using var server = new FaultyProvider(Vectors("GeminiApi", 10, 2), Vectors("GeminiApi", 10, 3), Vectors("GeminiApi", 7, 2));
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, "GeminiApi", budget, retries: 1);
        using var payer = LlmBudget.For(new("embedding-attempts", "caller"));
        using var scope = UsageScope.Begin();

        var result = await EmbedAsync(host, "x", "y");

        Assert.All(result, v => Assert.Equal(2, v.Vector.Length));
        Assert.Equal((2, 4), (result.Count, server.Requests.Count));
        AssertSettled(scope, budget, "embeddings", 34);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(400)]
    public async Task Ollama_keeps_the_finished_batches(int status)
    {
        await using var server = new FaultyProvider(Vectors("Ollama", 10, 2), FaultyReply.Status(status, """{"error":"rejected"}"""), Vectors("Ollama", 7, 2));
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, "Ollama", budget, retries: 1);
        using var payer = LlmBudget.For(new("embedding-attempts", "caller"));
        using var scope = UsageScope.Begin();

        if (status == 503)
        {
            Assert.Equal(2, (await EmbedAsync(host, "x", "y")).Count);
            Assert.Equal(["x", "y", "y"], server.Requests.Select(Input));
            AssertSettled(scope, budget, "embeddings", 17);
        }
        else
        {
            var error = await Assert.ThrowsAsync<LlmException>(() => EmbedAsync(host, "x", "y"));
            Assert.Empty(error.Data);
            AssertSettled(scope, budget, "abandoned", 10);
        }
    }

    [Fact]
    public async Task Ollama_keeps_the_single_texts_finished_after_a_compute_error()
    {
        await using var server = new FaultyProvider(
            FaultyReply.ServerError(500, """{"error":"Compute error."}"""), Vectors("Ollama", 10, 2), FaultyReply.ServerError(503), Vectors("Ollama", 7, 2));
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, "Ollama", budget, retries: 1, batchSize: 2);
        using var payer = LlmBudget.For(new("embedding-attempts", "caller"));
        using var scope = UsageScope.Begin();

        Assert.Equal(2, (await EmbedAsync(host, "x", "y")).Count);

        Assert.Equal(["x,y", "x", "y", "y"], server.Requests.Select(Input));
        AssertSettled(scope, budget, "embeddings", 17);
    }

    [Fact]
    public async Task Ollama_settles_the_finished_batches_of_a_cancelled_call()
    {
        await using var server = new FaultyProvider(Vectors("Ollama", 10, 2), FaultyReply.Silent());
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, "Ollama", budget, retries: 1);
        using var payer = LlmBudget.For(new("embedding-attempts", "caller"));
        using var scope = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["x", "y"], cancellationToken: cancel.Token);
        await server.WaitForRequestsAsync(2, cancellationToken: Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        AssertSettled(scope, budget, "abandoned", 10);
    }

    private static string Input(FaultyRequest request) =>
        string.Join(',', JsonNode.Parse(request.Body)!["input"]!.AsArray().Select(v => v!.GetValue<string>()));
}
